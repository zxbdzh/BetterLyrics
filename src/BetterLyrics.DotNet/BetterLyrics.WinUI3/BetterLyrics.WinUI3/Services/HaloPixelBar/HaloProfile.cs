using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.IO;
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

    internal bool Valid() => Lyrics?.Valid() == true && LyricMode is >= 0 and <= 2 && SyncOffsetMs is >= -3000 and <= 3000 &&
        PauseReturnSeconds is >= 0 and <= 60 && ClockStyle is >= 0 and <= 11 &&
        ClockHome is { IsValid: true } && ValidPhrases(Phrases) && Desk?.Valid() == true &&
        Layouts != null && Array.TrueForAll(Enum.GetValues<HaloScene>(),
            scene => Layouts.Get(scene) is not { } row || HaloLayout.Error(row, scene) == null) &&
        Rhythm != null && Brightness is 0 or 20 or 40 or 60;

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
            Add(name + "日期格式", before.Face, after.Face);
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
        Add("内置钟样式", baseline.ClockStyle, ClockStyle);
        Add("钟面来源", baseline.ClockHome.Enabled ? "信息钟" : "内置钟", ClockHome.Enabled ? "信息钟" : "内置钟");
        Add("白天开始", baseline.ClockHome.DayStart, ClockHome.DayStart);
        Add("夜间开始", baseline.ClockHome.NightStart, ClockHome.NightStart);
        Theme("白天", baseline.ClockHome.Day, ClockHome.Day);
        Theme("夜间", baseline.ClockHome.Night, ClockHome.Night);
        Add("Herdr 任务阶段", baseline.SharePhase, SharePhase);
        foreach (var scene in Enum.GetValues<HaloScene>())
        {
            var before = baseline.Layouts.Get(scene);
            var after = Layouts.Get(scene);
            if (HaloLayout.Same(before, after)) continue;
            var name = scene switch { HaloScene.Day => "白天", HaloScene.Night => "夜间", HaloScene.Gap => "间奏与尾奏", _ => "纯音乐与暂无歌词" };
            changes.Add(name + "布局  " + (after == null ? "恢复原布局" : $"已调整 · {after.Columns.Length} 列"));
        }
        if (baseline.Phrases != Phrases) changes.Add("短句内容已修改");
        if (baseline.Desk != Desk) changes.Add("桌面信息来源或顺序已修改");
        if (!Agenda.AsSpan().SequenceEqual(baseline.Agenda))
            changes.Add(Agenda.Length == 0 ? "本次会话日程已清除" : $"本次会话日程已更新，共 {Agenda.Length} 项");
        Add("音乐律动", baseline.MusicLight, MusicLight);
        Add("配色", baseline.FollowCover ? "跟随封面" : "固定主色", FollowCover ? "跟随封面" : "固定主色");
        Add("亮度上限", Level(baseline.Brightness), Level(Brightness));
        Add(FollowCover ? "备用色" : "固定主色", baseline.Rhythm.Accent, Rhythm.Accent);
        Add("低频色", baseline.Rhythm.Bass, Rhythm.Bass);
        Add("高频色", baseline.Rhythm.Treble, Rhythm.Treble);
        Add("律动风格", baseline.Rhythm.Style, Rhythm.Style);
        Add("平滑响应", baseline.Rhythm.Response, Rhythm.Response);
        Add("灵敏度", baseline.Rhythm.Sensitivity, Rhythm.Sensitivity);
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
