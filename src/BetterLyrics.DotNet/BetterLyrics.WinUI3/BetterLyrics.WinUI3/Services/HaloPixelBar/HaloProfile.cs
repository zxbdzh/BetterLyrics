using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 模式互斥，但各自的参数不随切换丢失。旧方案缺少这个字段时仍用智能分屏。
internal sealed record HaloLyricStyle
{
    public int Mode { get; init; }
    public int Alignment { get; init; }
    public int Threshold { get; init; } = 30;
    public int IntervalMs { get; init; } = 3000;
    public int SpeedMs { get; init; } = 100;
    public bool Sync { get; init; } = true;
    public int CompensationMs { get; init; } = 100;

    public bool Valid() => Mode is >= 0 and <= 3 && Alignment is >= 0 and <= 2 &&
        Threshold is >= 4 and <= Protocol.LineCells && IntervalMs is >= 1000 and <= 10000 &&
        SpeedMs is >= 30 and <= 500 && CompensationMs is >= -200 and <= 1000;
}

// 只保存可应用的偏好。预览帧、播放位置、单曲编排、音量和音源不属于方案。
internal sealed record HaloProfile
{
    public static HaloProfile Default { get; } = new();
    public bool ScreenFollowPlayback { get; init; } = true;
    public HaloLyricStyle Lyrics { get; init; } = new();
    public int LyricMode { get; init; }
    public bool DuetAlignment { get; init; } = true;
    public bool ShowCountdown { get; init; } = true;
    public int SyncOffsetMs { get; init; }
    public int PauseReturnSeconds { get; init; } = 10;
    public int ClockStyle { get; init; }
    public HaloClockSettings ClockHome { get; init; } = HaloClockSettings.Information;
    // 未自定义的场景继续用原来的钟面或歌曲进度。旧方案只在编辑时转换，避免改变上屏结果。
    public HaloLayouts Layouts { get; init; } = new();
    public bool SharePhase { get; init; }
    public string Phrases { get; init; } = "";
    public HaloDeskOptions Desk { get; init; } = new();
    // 日历只随本次进程的草稿、待应用和已确认快照流转，不写入方案文件。
    [JsonIgnore] public HaloMeeting[] Agenda { get; init; } = [];
    public bool MusicLight { get; init; }
    public bool FollowCover { get; init; } = true;
    public int Brightness { get; init; }
    public HaloRhythmSettings Rhythm { get; init; } = new();

    internal static HaloProfile Migrate(HaloPixelBarSettings old, string phrases, HaloDeskOptions desk) => new HaloProfile()
    {
        Lyrics = new()
        {
            Mode = old.AlternateSplit ? 3 : old.Typewriter ? 2 : old.AutoScroll ? 1 : old.SavedTypewriterSync == true ? 2 : 0,
            Alignment = Math.Clamp(old.TextAlignment, 0, 2), Threshold = Math.Clamp(old.ScrollThreshold, 4, Protocol.LineCells),
            IntervalMs = Math.Clamp(old.AlternateInterval, 1000, 10000), SpeedMs = Math.Clamp(old.TypewriterSpeed, 30, 500),
            Sync = old.TypewriterSync, CompensationMs = Math.Clamp(old.LatencyCompMs, -200, 1000)
        },
        LyricMode = Math.Clamp(old.LyricMode, 0, 2), DuetAlignment = old.DuetAlignment,
        ShowCountdown = old.ShowCountdown, PauseReturnSeconds = old.PauseReturnSeconds,
        ClockStyle = Math.Clamp(old.ClockStyle, 0, 11),
        ClockHome = old.ClockHome is { IsValid: true } ? old.ClockHome : new(),
        Phrases = ValidPhrases(phrases) ? phrases : "", Desk = desk.Valid() ? desk : new(),
        Rhythm = (old.Rhythm ?? new HaloRhythmSettings()) with { BeatEnabled = false }, FollowCover = old.Rhythm?.UseAccent != true
    }.UpgradeClock();

    internal HaloProfile UpgradeClock()
    {
        if (ClockHome.Day.Order.Length == HaloClockTheme.AllSlots.Length &&
            ClockHome.Night.Order.Length == HaloClockTheme.AllSlots.Length) return this;
        return this with
        {
            ClockHome = ClockHome with { Day = Desk.Upgrade(ClockHome.Day), Night = Desk.Upgrade(ClockHome.Night) },
            Desk = Desk with { Template = 0, Pair = null }
        };
    }

    internal HaloPixelBarSettings ToSettings()
    {
        var settings = new HaloPixelBarSettings();
        Configure(settings);
        return settings;
    }

    internal void Configure(HaloPixelBarSettings settings)
    {
        settings.Enable = true;
        settings.ScreenFollowPlayback = ScreenFollowPlayback;
        settings.LyricMode = LyricMode;
        settings.DuetAlignment = DuetAlignment;
        settings.ShowCountdown = ShowCountdown;
        settings.SyncOffsetMs = SyncOffsetMs;
        settings.PauseReturnSeconds = PauseReturnSeconds;
        settings.ClockStyle = ClockStyle;
        settings.ClockHome = ClockHome;
        settings.Rhythm = Rhythm with { UseAccent = !FollowCover };
        settings.SmoothMusicLight = true;
        settings.TextAlignment = Lyrics.Alignment;
        settings.AutoScroll = Lyrics.Mode == 1;
        settings.Typewriter = Lyrics.Mode == 2;
        settings.AlternateSplit = Lyrics.Mode == 3;
        settings.ScrollThreshold = Lyrics.Threshold;
        settings.AlternateInterval = Lyrics.IntervalMs;
        settings.TypewriterSpeed = Lyrics.SpeedMs;
        settings.TypewriterSync = settings.Typewriter && Lyrics.Sync;
        settings.LatencyCompMs = settings.AutoScroll || settings.TypewriterSync ? Lyrics.CompensationMs : 0;
    }
    private static bool ValidPhrases(string? phrases) => phrases is { Length: <= HaloClockHome.MaxPhraseLength } &&
        Array.TrueForAll(HaloClockHome.Lines(phrases), HaloClockHome.Fits);

    internal static readonly string[] ColorSources = ["跟随封面", "固定主色", "BetterLyrics 主题色", "已唱歌词色", "频谱色"];
    internal string ColorLabel => ColorSources[!FollowCover ? 1 : Rhythm.WindowColor == HaloWindowColor.None ? 0 : (int)Rhythm.WindowColor + 1];

    internal bool Valid() => Lyrics?.Valid() == true && LyricMode is >= 0 and <= 2 && SyncOffsetMs is >= -3000 and <= 3000 &&
        PauseReturnSeconds is >= 0 and <= 60 && ClockStyle is >= 0 and <= 11 &&
        ClockHome is { IsValid: true } && ValidPhrases(Phrases) && Desk?.Valid() == true &&
        Layouts != null && Array.TrueForAll(Enum.GetValues<HaloScene>(),
            scene => Layouts.Get(scene) is not { } row || HaloLayout.Error(row, scene) == null) &&
        Rhythm != null && Enum.IsDefined(Rhythm.WindowColor) &&
        (Rhythm.WindowColor == HaloWindowColor.None || FollowCover && !Rhythm.UseAccent) && Brightness is 0 or 20 or 40 or 60;

    private static void DescribeDesk(List<string> changes, HaloDeskOptions before, HaloDeskOptions after)
    {
        if (before == after) return;
        void Switch(string name, bool old, bool current)
        {
            if (old != current) changes.Add(name + (current ? "：关闭 → 开启" : "：开启 → 关闭"));
        }
        // 只核对私人字段的操作，不把地点、日期或自定义文字带进确认区。
        void PrivateField(string name, object? old, object? current)
        {
            if (!Equals(old, current)) changes.Add(name + (current == null ? "：已清除" : old == null ? "：已设置" : "：已更换"));
        }
        Switch("开机时长", before.Uptime, after.Uptime);
        Switch("电脑电量", before.Battery, after.Battery);
        Switch("硬件与性能", before.Hardware, after.Hardware);
        Switch("外设电量", before.Peripherals, after.Peripherals);
        Switch("游戏帧率", before.Game, after.Game);
        PrivateField("天气地点", before.Place, after.Place);
        Switch("今日高低温", before.TemperatureRange, after.TemperatureRange);
        Switch("降水概率", before.Rain, after.Rain);
        PrivateField("纪念日日期", before.Anniversary, after.Anniversary);
        PrivateField("纪念日名称", before.Label.Length == 0 ? null : before.Label, after.Label.Length == 0 ? null : after.Label);
        Switch("纪念日每年重复", before.Annual, after.Annual);

        var oldPlan = before.MeterPlan ?? new();
        var plan = after.MeterPlan ?? new();
        foreach (var meter in Enum.GetValues<HaloMeter>())
            Switch("单项指标 · " + HaloMeterPlan.Labels[(int)meter], oldPlan.Includes(meter), plan.Includes(meter));
        static string Order(HaloMeterPlan value) => string.Join("、", value.Order.Select(c => HaloMeterPlan.Labels[c - '0']));
        if (oldPlan.Order != plan.Order) changes.Add($"指标顺序：{Order(oldPlan)} → {Order(plan)}");
        static string Pair(HaloDeskPair? value) => value == null ? "无" :
            $"{HaloDeskPair.Labels[(int)value.Left]}、{HaloDeskPair.Labels[(int)value.Right]}";
        if (before.Pair != after.Pair) changes.Add($"自选合页：{Pair(before.Pair)} → {Pair(after.Pair)}");
        if (before.Template != after.Template)
        {
            string[] templates = ["逐项显示", "电脑合页", "日程优先", "自选合页"];
            changes.Add($"桌面信息模板：{templates[before.Template]} → {templates[after.Template]}");
        }
    }

    private static void DescribeLayout(List<string> changes, string scene, HaloRow before, HaloRow after)
    {
        // 模板和旧方案没有稳定 ID。先配对完整相同的项，再按组件匹配，防止中间插入后整段都报替换。
        static int[] Match<T>(T[] old, T[] current, params Func<T, T, bool>[] rules)
        {
            var indices = Enumerable.Repeat(-1, current.Length).ToArray();
            var used = new bool[old.Length];
            foreach (var matches in rules)
                for (int i = 0; i < current.Length; i++)
                {
                    if (indices[i] >= 0) continue;
                    for (int j = 0; j < old.Length; j++)
                    {
                        if (used[j] || !matches(old[j], current[i])) continue;
                        indices[i] = j;
                        used[j] = true;
                        break;
                    }
                }
            return indices;
        }
        static string Interval(int seconds) => seconds == 0 ? "固定" : $"每 {seconds} 秒轮播";
        static string Format(HaloItem item) => item.Part switch
        {
            HaloPart.Time => item.Format == 0 ? "24 小时" : "12 小时",
            HaloPart.Date => item.Format == 0 ? "06/18" : "06月18日",
            HaloPart.Waiting => item.Format == 0 ? "零时跳过" : "显示零",
            _ => item.Format == 0 ? "常规" : "紧凑"
        };
        static string Align(int align) => align switch { 1 => "居中", 2 => "靠右", _ => "靠左" };
        static string Item(HaloItem item) => HaloLayout.Label(item.Part) + (item.Format == 0 ? "" : " · " + Format(item)) +
            (item.Align == 0 ? "" : " · " + Align(item.Align)) + (item.Path == null ? "" : " · 已绑定文件");
        static string Column(HaloColumn column) => string.Join("、", column.Items.Select(Item)) + $"（{column.Width} 格" +
            (column.Seconds == 0 ? "" : "，" + Interval(column.Seconds)) + (column.Primary ? "，托盘常用组" : "") +
            (column.Alert ? "，提醒位置" : "") + "）";
        void Order(string name, int[] indices, Func<int, string> label)
        {
            var kept = indices.Where(i => i >= 0).ToArray();
            if (!kept.SequenceEqual(kept.Order()))
                changes.Add(name + "：" + string.Join("、", kept.Select(i => $"原第 {i + 1} {label(i)}")));
        }

        var old = before.Columns;
        var columns = after.Columns;
        var sources = Match(old, columns,
            (a, b) => a.Width == b.Width && a.Seconds == b.Seconds && a.Primary == b.Primary && a.Alert == b.Alert && a.Items.SequenceEqual(b.Items),
            (a, b) => a.Items.Select(x => x.Part).SequenceEqual(b.Items.Select(x => x.Part)),
            (a, b) => a.Items.Any(x => b.Items.Any(y => x.Part == y.Part)));
        Order(scene + "：列顺序", sources, i => "列「" + string.Join("、", old[i].Items.Select(x => HaloLayout.Label(x.Part))) + "」");
        for (int i = 0; i < old.Length; i++)
            if (!sources.Contains(i)) changes.Add($"{scene}：移除第 {i + 1} 列 {Column(old[i])}");
        for (int i = 0; i < columns.Length; i++)
        {
            string prefix = $"{scene}：第 {i + 1} 列";
            var column = columns[i];
            if (sources[i] < 0)
            {
                changes.Add(prefix + "新增 " + Column(column));
                continue;
            }
            var previous = old[sources[i]];
            if (previous.Width != column.Width) changes.Add($"{prefix}宽度：{previous.Width} 格 → {column.Width} 格");
            if (previous.Seconds != column.Seconds) changes.Add($"{prefix}轮播：{Interval(previous.Seconds)} → {Interval(column.Seconds)}");
            if (previous.Primary != column.Primary) changes.Add(prefix + (column.Primary ? "设为托盘常用组" : "取消托盘常用组"));
            if (previous.Alert != column.Alert) changes.Add(prefix + (column.Alert ? "设为提醒位置" : "取消提醒位置"));
            var items = column.Items;
            var prior = previous.Items;
            var members = Match(prior, items, (a, b) => a == b, (a, b) => a.Part == b.Part);
            Order(prefix + "轮播顺序", members, j => "项「" + HaloLayout.Label(prior[j].Part) + "」");
            for (int j = 0; j < prior.Length; j++)
                if (!members.Contains(j)) changes.Add($"{prefix}移除 {Item(prior[j])}（原第 {j + 1} 项）");
            for (int j = 0; j < items.Length; j++)
            {
                var item = items[j];
                if (members[j] < 0)
                {
                    changes.Add($"{prefix}新增 {Item(item)}（第 {j + 1} 项）");
                    continue;
                }
                var was = prior[members[j]];
                string key = prefix + (items.Length > 1 ? $"第 {j + 1} 项" : "") + " " + HaloLayout.Label(item.Part);
                if (was.Align != item.Align) changes.Add($"{key}对齐：{Align(was.Align)} → {Align(item.Align)}");
                if (was.Format != item.Format) changes.Add($"{key}格式：{Format(was)} → {Format(item)}");
                if (was.Path != item.Path) changes.Add(key + (item.Path == null ? "解除文件绑定" : was.Path == null ? "绑定文件" : "更换绑定文件"));
            }
        }
    }

    public string[] ChangesFrom(HaloProfile baseline)
    {
        List<string> changes = [];
        static string Label(object value) => value switch
        {
            true => "开", false => "关", AppColor c => $"#{c.R:X2}{c.G:X2}{c.B:X2}", _ => value.ToString() ?? ""
        };
        void Add(string name, object before, object after)
        {
            if (!Equals(before, after)) changes.Add($"{name}  {Label(before)} → {Label(after)}");
        }
        static string PageList(HaloClockTheme theme)
        {
            var labels = new List<string>();
            foreach (var key in theme.Order)
            {
                int slot = HaloClockTheme.Slot(key);
                if (theme.Selected(slot)) labels.Add(HaloClockHome.Labels[slot - 1]);
            }
            return labels.Count == 0 ? "无" : string.Join("、", labels);
        }
        void Theme(string name, HaloClockTheme before, HaloClockTheme after)
        {
            Add(name + "轮播间隔", before.RotationSeconds + " 秒", after.RotationSeconds + " 秒");
            Add(name + "星期和日期", before.Date, after.Date);
            string[] faces = ["星期在前", "日期在前", "12 小时制", "中文月日", "周次与星期"];
            Add(name + "时钟排版", faces[before.Face], faces[after.Face]);
            Add(name + "居中", before.CenterTimeOnly, after.CenterTimeOnly);
            Add(name + "提醒", before.Reminders, after.Reminders);
            Add(name + "信息清单", PageList(before), PageList(after));
        }
        static string Language(int mode) => mode switch { 1 => "译文", 2 => "罗马音", _ => "原文" };
        static string Level(int value) => value switch { 20 => "低", 40 => "中", 60 => "高", _ => "自动" };
        Add("屏幕跟随播放", baseline.ScreenFollowPlayback, ScreenFollowPlayback);
        Add("显示语言", Language(baseline.LyricMode), Language(LyricMode));
        var old = baseline.Lyrics;
        static string Effect(int mode) => mode switch { 1 => "横向滚动", 2 => "逐字显示", 3 => "交替显示", _ => "智能分屏" };
        static string Align(int index) => index switch { 1 => "靠左", 2 => "靠右", _ => "居中" };
        Add("显示方式", Effect(old.Mode), Effect(Lyrics.Mode));
        Add("歌词对齐", Align(old.Alignment), Align(Lyrics.Alignment));
        Add("长句阈值", old.Threshold + " 格", Lyrics.Threshold + " 格");
        Add("交替间隔", old.IntervalMs + " 毫秒", Lyrics.IntervalMs + " 毫秒");
        Add("逐字间隔", old.SpeedMs + " 毫秒", Lyrics.SpeedMs + " 毫秒");
        Add("逐字同步", old.Sync, Lyrics.Sync);
        Add("句内补偿", old.CompensationMs + " 毫秒", Lyrics.CompensationMs + " 毫秒");
        Add("左右对唱", baseline.DuetAlignment, DuetAlignment);
        Add("开唱倒数", baseline.ShowCountdown, ShowCountdown);
        Add("同步校准", baseline.SyncOffsetMs + " 毫秒", SyncOffsetMs + " 毫秒");
        Add("暂停回钟", baseline.PauseReturnSeconds + " 秒", PauseReturnSeconds + " 秒");
        static string Clock(int style) => style == 0 ? "沿用音响设置" : $"样式 {style}";
        Add("内置钟样式", Clock(baseline.ClockStyle), Clock(ClockStyle));
        Add("钟面来源", baseline.ClockHome.Enabled ? "信息钟" : "内置钟", ClockHome.Enabled ? "信息钟" : "内置钟");
        Add("白天开始", baseline.ClockHome.DayStart, ClockHome.DayStart);
        Add("夜间开始", baseline.ClockHome.NightStart, ClockHome.NightStart);
        Theme("白天", baseline.ClockHome.Day, ClockHome.Day);
        Theme("夜间", baseline.ClockHome.Night, ClockHome.Night);
        DescribeDesk(changes, baseline.Desk, Desk);
        if (baseline.SharePhase != SharePhase) changes.Add("Herdr 任务阶段" + (SharePhase ? "：关闭 → 开启" : "：开启 → 关闭"));
        foreach (var scene in Enum.GetValues<HaloScene>())
        {
            var before = baseline.Layouts.Get(scene);
            var after = Layouts.Get(scene);
            if (HaloLayout.Same(before, after)) continue;
            var name = scene switch { HaloScene.Day => "白天", HaloScene.Night => "夜间", HaloScene.Gap => "间奏与尾奏", _ => "纯音乐与暂无歌词" };
            // 未自定义的场景按各自快照中的编辑初值核对，恢复时仍须指出已切回原有显示逻辑。
            var original = before ?? HaloLayout.Default(scene, baseline.ClockHome);
            var current = after ?? HaloLayout.Default(scene, ClockHome);
            if (after == null) changes.Add(name + "：恢复原布局");
            else if (before == null && HaloLayout.Same(original, current)) changes.Add(name + "：启用自定义布局");
            DescribeLayout(changes, name, original, current);
        }
        if (baseline.Phrases != Phrases) changes.Add("短句内容已修改");
        if (!Agenda.AsSpan().SequenceEqual(baseline.Agenda))
            changes.Add(Agenda.Length == 0 ? "本次会话日程已清除" : $"本次会话日程已更新，共 {Agenda.Length} 项");
        Add("音乐律动", baseline.MusicLight, MusicLight);
        Add("配色", baseline.ColorLabel, ColorLabel);
        Add("亮度上限", Level(baseline.Brightness), Level(Brightness));
        Add(FollowCover ? "备用色" : "固定主色", baseline.Rhythm.Accent, Rhythm.Accent);
        Add("低频色", baseline.Rhythm.Bass, Rhythm.Bass);
        Add("高频色", baseline.Rhythm.Treble, Rhythm.Treble);
        string[] styles = ["三频混色", "单色起伏", "突出低频", "突出高频"];
        string[] responses = ["标准响应", "低对比", "慢回落"];
        Add("律动风格", styles[baseline.Rhythm.Style], styles[Rhythm.Style]);
        Add("平滑响应", responses[baseline.Rhythm.Response], responses[Rhythm.Response]);
        Add("灵敏度", baseline.Rhythm.Sensitivity + " dB", Rhythm.Sensitivity + " dB");
        static string Strength(int value) => value switch { 0 => "弱", 2 => "强", _ => "中" };
        static string Density(int value) => value switch { 0 => "稀疏", 2 => "紧跟", _ => "标准" };
        Add("试验重拍", baseline.Rhythm.BeatEnabled, Rhythm.BeatEnabled);
        Add("重拍强度", Strength(baseline.Rhythm.BeatStrength), Strength(Rhythm.BeatStrength));
        Add("跟拍密度", Density(baseline.Rhythm.BeatDensity), Density(Rhythm.BeatDensity));
        return changes.ToArray();
    }
}

internal enum HaloControl { Ready, Paused, Yielded }

// 三个快照一起替换，避免重启时把排队之后的新草稿当作已获授权的版本。
internal sealed record HaloProfiles(HaloProfile Confirmed, HaloProfile Draft)
{
    public HaloProfile? Pending { get; init; }
    public bool Enabled { get; init; }
    public string? Target { get; init; }
    public string[]? AmbiguousKeys { get; init; }
    public HaloControl Screen { get; init; }
    public HaloControl Light { get; init; }
    public Protocol.ScreenState? ExpectedScreen { get; init; }
    public byte[]? ExpectedLight { get; init; }
    [JsonIgnore] public HaloProfile Comparison => Pending ?? Confirmed;

    internal HaloProfiles Apply(string? key)
    {
        // 换绑时不能拿上一台音响的画面和灯效快照核对新设备。
        if (!Enabled && Target != key) return new(Draft, Draft) { Target = key, Enabled = true, AmbiguousKeys = AmbiguousKeys };
        return this with { Target = key ?? Target, Enabled = true, Confirmed = Draft, Pending = null };
    }

    internal bool NeedsConfirmation(string? key) => Target == null || key == null ||
        Target == key && AmbiguousKeys != null && Array.IndexOf(AmbiguousKeys, key) >= 0;

    internal HaloProfiles? Reconnect(string? key, bool confirmedOriginal = false)
    {
        // 选择接口不等于授权换绑。缺失或重复的标识必须在本次连接上另行确认。
        if (!Enabled || (NeedsConfirmation(key) ? !confirmedOriginal : Target != key)) return null;
        return this with { Target = Target ?? key, Confirmed = Pending ?? Confirmed, Pending = null };
    }
    internal HaloProfiles Stop() => this with { Enabled = false, Pending = null };
    internal HaloProfiles Discard() => this with { Draft = Comparison };
    internal bool Valid() => Confirmed?.Valid() == true && Draft?.Valid() == true &&
        (Pending == null || Enabled && Pending.Valid()) && Enum.IsDefined(Screen) && Enum.IsDefined(Light) &&
        (AmbiguousKeys == null || Array.TrueForAll(AmbiguousKeys, key => key is { Length: 64 })) &&
        (Target == null || Target.Length == 64) && (ExpectedLight == null || ExpectedLight.Length == 44);
}

// 快速写入路径会将 null 字节数组编码成空字符串，重启后无法区分“未接管”和损坏的灯态。
[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata)]
[JsonSerializable(typeof(HaloProfiles))]
internal partial class HaloProfileJson : JsonSerializerContext { }

internal sealed class HaloProfileStore(string path)
{
    // 重号一旦证实便不能撤销。方案被占用时只追加设备摘要，不复制方案或待应用内容。
    internal void RecordDuplicates(string[] keys) => File.AppendAllLines(path + ".duplicates", keys);

    public HaloProfiles? Load()
    {
        if (!File.Exists(path)) return null;
        using var input = File.OpenRead(path);
        using var document = JsonDocument.Parse(input);
        var root = document.RootElement;
        var saved = root.Deserialize(HaloProfileJson.Default.HaloProfiles) ?? throw new InvalidDataException();
        // 源生成反序列化会用 null/零覆盖缺失的 init 初值。只给确实不含新字段的 .5 快照补默认值。
        HaloProfile Upgrade(string key, HaloProfile? profile)
        {
            if (profile?.Rhythm == null || !root.TryGetProperty(key, out var node)) throw new InvalidDataException();
            if (!node.TryGetProperty(nameof(HaloProfile.Layouts), out _))
                profile = profile with { Layouts = new(), SharePhase = false };
            if (!node.TryGetProperty(nameof(HaloProfile.Lyrics), out _) &&
                !node.TryGetProperty(nameof(HaloProfile.ScreenFollowPlayback), out _) &&
                !node.GetProperty(nameof(HaloProfile.Rhythm)).TryGetProperty(nameof(HaloRhythmSettings.BeatEnabled), out _))
                return profile with { ScreenFollowPlayback = true, Lyrics = new(),
                    Rhythm = profile.Rhythm with { BeatEnabled = false, BeatStrength = 1, BeatDensity = 1 } };
            return profile;
        }
        saved = saved with
        {
            Confirmed = Upgrade(nameof(saved.Confirmed), saved.Confirmed), Draft = Upgrade(nameof(saved.Draft), saved.Draft),
            Pending = saved.Pending == null ? null : Upgrade(nameof(saved.Pending), saved.Pending)
        };
        if (!saved.Valid()) throw new InvalidDataException();
        try
        {
            var keys = File.ReadAllLines(path + ".duplicates");
            if (keys.Length == 0 || Array.Exists(keys, key => key.Length != 64)) throw new InvalidDataException();
            var all = new HashSet<string>(saved.AmbiguousKeys ?? []);
            all.UnionWith(keys);
            saved = saved with { AmbiguousKeys = [.. all] };
        }
        catch (FileNotFoundException) { } // 没有重号补记是正常情况，其他读取错误必须阻止自动接管。
        return saved with
        {
            Confirmed = saved.Confirmed.UpgradeClock(), Draft = saved.Draft.UpgradeClock(),
            Pending = saved.Pending?.UpgradeClock()
        };
    }

    public void Save(HaloProfiles value)
    {
        if (!value.Valid()) throw new InvalidDataException();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + ".tmp";
        using (var output = File.Create(temp)) JsonSerializer.Serialize(output, value, HaloProfileJson.Default.HaloProfiles);
        File.Move(temp, path, true);
    }
}
