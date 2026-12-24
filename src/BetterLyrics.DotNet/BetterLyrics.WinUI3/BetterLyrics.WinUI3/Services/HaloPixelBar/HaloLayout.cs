using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 枚举顺序已用于本机存档和公开模板，新类型只能追加。
internal enum HaloScene { Day, Night, Gap, Instrumental }
internal enum HaloPart
{
    Time, Weekday, Date, Title, Artist, Elapsed, Duration, Progress, Cpu, Memory, Waiting, Phase,
    Weather, Event, Uptime, Battery, Phrase, Agenda, Range, Rain, Network, Disk, Gpu, VideoMemory,
    Fps, CpuTemperature, GpuTemperature, Controller, PeripheralBattery, External, Space
}

internal sealed record HaloItem(HaloPart Part, int Format = 0, int Align = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Path = null);
internal sealed record HaloColumn(int Width, HaloItem[] Items, int Seconds = 0, bool Primary = false, bool Alert = false);
internal sealed record HaloRow(HaloColumn[] Columns);
internal sealed record HaloLayouts(HaloRow? Day = null, HaloRow? Night = null, HaloRow? Gap = null, HaloRow? Instrumental = null)
{
    public HaloRow? Get(HaloScene scene) => scene switch
    {
        HaloScene.Day => Day, HaloScene.Night => Night, HaloScene.Gap => Gap, _ => Instrumental
    };

    public HaloLayouts Set(HaloScene scene, HaloRow? row) => scene switch
    {
        HaloScene.Day => this with { Day = row }, HaloScene.Night => this with { Night = row },
        HaloScene.Gap => this with { Gap = row }, _ => this with { Instrumental = row }
    };
}

internal static partial class HaloLayout
{
    private static readonly string[] Labels = ["时间", "星期", "日期", "歌名", "歌手", "已播时间", "总时长", "播放进度",
        "CPU", "内存", "待处理数", "任务阶段", "天气", "纪念日", "开机时长", "电脑电量", "短句", "日程", "今日高低温",
        "降水概率", .. HaloMeterPlan.Labels, "外部数据", "留白"];

    public static string Label(HaloPart part) => Enum.IsDefined(part) ? Labels[(int)part] : "未知组件";
    public static bool Supports(HaloPart part, HaloScene scene) => Enum.IsDefined(part) &&
        (part is < HaloPart.Title or > HaloPart.Progress || scene is HaloScene.Gap or HaloScene.Instrumental);

    public static int Width(HaloPart part) => part switch
    {
        HaloPart.Space => 1, HaloPart.Weekday => 5, HaloPart.Time or HaloPart.Date => 7,
        HaloPart.Elapsed or HaloPart.Duration or HaloPart.Phase => 8, HaloPart.Cpu or HaloPart.Memory or HaloPart.Battery => 10,
        HaloPart.Waiting => 12, HaloPart.Progress => 16, _ => 16
    };

    // 常见数值要能整项显示。长歌的小时位及动态读数由排版器再按实际长度校验。
    internal static int Minimum(HaloItem item) => item.Part switch
    {
        HaloPart.Space => 1, HaloPart.Weekday => 4, HaloPart.Time => item.Format == 1 ? 7 : 5,
        HaloPart.Date => item.Format == 1 ? 8 : 5, HaloPart.Elapsed or HaloPart.Duration => 5,
        HaloPart.Progress => item.Format == 1 ? 11 : 13, HaloPart.Waiting => 11, HaloPart.Phase => 6,
        HaloPart.Cpu => item.Format == 1 ? 5 : 8, HaloPart.Memory or HaloPart.Battery => item.Format == 1 ? 5 : 9,
        _ => 2
    };

    public static string? Error(HaloRow row, HaloScene scene)
    {
        if (row?.Columns is not { Length: > 0 and <= Protocol.LineCells } columns) return "请放入至少一个组件，整行最多 32 格";
        int width = 0, primary = 0, alert = 0;
        bool content = false;
        foreach (var column in columns)
        {
            if (column?.Items is not { Length: > 0 and <= 32 } items) return "每列需要 1 到 32 个组件";
            if (column.Width is < 1 or > Protocol.LineCells || (width += column.Width) > Protocol.LineCells) return "整行超过 32 格，请缩小列宽或移除组件";
            if (column.Seconds == 0 ? items.Length != 1 || column.Primary : column.Seconds is < 2 or > 60)
                return "轮播组间隔应为 2 到 60 秒，固定列只放一个组件";
            if (column.Primary && ++primary > 1 || column.Alert && ++alert > 1) return "只能指定一个常用组和一个提醒位置";
            foreach (var item in items)
            {
                if (item == null || !Enum.IsDefined(item.Part) || item.Align is < 0 or > 2 || item.Format is < 0 or > 1) return "组件或显示格式无效";
                if (!Supports(item.Part, scene)) return $"{Label(item.Part)}仅可用于播放场景，请替换";
                if (item.Part == HaloPart.Space && column.Seconds != 0) return "请将留白放在独立的一列";
                if (item.Path != null && (item.Part != HaloPart.External || !LocalJson(item.Path))) return "请重新选择本机 JSON 文件";
                if (column.Width < Minimum(item)) return $"{Label(item.Part)}至少需要 {Minimum(item)} 格，请加宽或换用短格式";
                content |= item.Part != HaloPart.Space;
            }
        }
        return content ? null : "请放入留白以外的组件";
    }

    public static bool Same(HaloRow? a, HaloRow? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null || a.Columns.Length != b.Columns.Length) return false;
        for (int i = 0; i < a.Columns.Length; i++)
        {
            var left = a.Columns[i];
            var right = b.Columns[i];
            if (left.Width != right.Width || left.Primary != right.Primary || left.Alert != right.Alert ||
                left.Seconds != right.Seconds || !left.Items.AsSpan().SequenceEqual(right.Items)) return false;
        }
        return true;
    }

    public static HaloRow Default(HaloScene scene, HaloClockSettings clock)
    {
        if (scene == HaloScene.Gap) return new([new(8, [new(HaloPart.Time)]), new(24, [new(HaloPart.Progress, 1)])]);
        if (scene == HaloScene.Instrumental) return new([new(24, [new(HaloPart.Title)]), new(8, [new(HaloPart.Elapsed, Align: 2)])]);
        var theme = scene == HaloScene.Day ? clock.Day : clock.Night;
        HaloPart[] slots = [HaloPart.Cpu, HaloPart.Memory, HaloPart.Weather, HaloPart.Event, HaloPart.Uptime,
            HaloPart.Battery, HaloPart.Phrase, HaloPart.Agenda, HaloPart.Range, HaloPart.Rain, HaloPart.Network,
            HaloPart.Disk, HaloPart.Gpu, HaloPart.VideoMemory, HaloPart.Fps, HaloPart.CpuTemperature,
            HaloPart.GpuTemperature, HaloPart.Controller, HaloPart.PeripheralBattery];
        var pages = theme.Order.Select(HaloClockTheme.Slot).Where(theme.Selected).Select(i => new HaloItem(slots[i - 1])).ToArray();
        int format = theme.Face == 2 ? 1 : 0;
        if (!theme.Date && pages.Length == 0)
            return new([new(32, [new(HaloPart.Time, format, theme.CenterTimeOnly ? 1 : 0)])]);
        List<HaloColumn> columns = [new(format == 1 ? 9 : 7, [new(HaloPart.Time, format)])];
        if (theme.Date)
        {
            if (theme.Face != 1 && theme.Face != 3) columns.Add(new(5, [new(HaloPart.Weekday)]));
            columns.Add(new(theme.Face == 3 ? 10 : 6, [new(HaloPart.Date, theme.Face == 3 ? 1 : 0)]));
            if (theme.Face == 1) columns.Add(new(5, [new(HaloPart.Weekday)]));
        }
        if (pages.Length > 0) columns.Add(new(Protocol.LineCells - columns.Sum(c => c.Width), pages, theme.RotationSeconds, true, true));
        return new([.. columns]);
    }

    public static string[] Presets { get; } = ["简洁时钟", "系统监控", "开发待办", "音乐进度", "夜间极简"];
    public static HaloRow Preset(int index) => index switch
    {
        1 => new([new(8, [new(HaloPart.Time)]), new(12, [new(HaloPart.Cpu)]), new(12, [new(HaloPart.Memory)])]),
        2 => new([new(8, [new(HaloPart.Time)]), new(12, [new(HaloPart.Waiting, 1)]),
            new(12, [new(HaloPart.Phase)])]),
        // 三列都居中，常见读数间隔两格，CPU 100% 和四位待处理数仍隔一格。
        3 => new([new(12, [new(HaloPart.Progress, Format: 1, Align: 1)]), new(9, [new(HaloPart.Cpu, Align: 1)]),
            new(11, [new(HaloPart.Memory, Align: 1), new(HaloPart.Waiting, Align: 1)], 4, Primary: true, Alert: true)]),
        4 => new([new(16, [new(HaloPart.Time, Align: 2)]), new(1, [new(HaloPart.Space)]), new(15, [new(HaloPart.Weekday)])]),
        _ => new([new(8, [new(HaloPart.Time)]), new(6, [new(HaloPart.Weekday)]), new(8, [new(HaloPart.Date)])])
    };

    // 模板没有独立 ID。只让完整的新版排版均分两端余量，旧布局和手动留白仍从左起算。
    private static readonly HaloRow CenteredMusic = Preset(3);
    internal static bool IsCenteredMusic(HaloRow row) => Same(row, CenteredMusic);

    public static string Example(HaloRow row, HaloScene scene, long elapsedMs)
    {
        if (Error(row, scene) != null) return "";
        var home = new HaloClockHome { Computer = (18, 62), Desk = HaloScreenSimulator.ExampleDesk };
        var board = new HaloBoard(home);
        board.Configure(HaloProfile.Default with { Layouts = new HaloLayouts().Set(scene, row), SharePhase = true, Phrases = "起身休息" }, sample: true);
        var local = new DateTime(2025, 6, 18, scene == HaloScene.Night ? 23 : 14, 36, 0);
        return board.Render(scene, local, Math.Max(0, elapsedMs), song: new() { Title = "深海来信", Artist = "小舟", DurationMs = 270000 },
            position: 135000, offset: elapsedMs);
    }
}
