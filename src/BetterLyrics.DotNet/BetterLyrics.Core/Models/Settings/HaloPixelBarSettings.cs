using BetterLyrics.Core.Models.Domain;
using CommunityToolkit.Mvvm.ComponentModel;
using System.Text.Json.Serialization;

namespace BetterLyrics.Core.Models.Settings;

public partial class HaloPixelBarSettings : ObservableObject
{
    [ObservableProperty] public partial bool Enable { get; set; }
    [ObservableProperty] public partial int ClockStyle { get; set; }
    [ObservableProperty] public partial bool SmoothMusicLight { get; set; } = true;
    [ObservableProperty] public partial HaloRhythmSettings Rhythm { get; set; } = new();

    public int PauseReturnSeconds
    {
        get;
        set => SetProperty(ref field, Math.Clamp(value, 0, 60));
    } = 10;

    // 新首页只在明确启用后替代内置钟。固定页和短句不随设置导出。
    [ObservableProperty] public partial HaloClockSettings ClockHome { get; set; } = new();
    [ObservableProperty] public partial bool ScreenFollowPlayback { get; set; } = true;
    [ObservableProperty] public partial int LyricMode { get; set; }
    [ObservableProperty] public partial bool AutoScroll { get; set; }
    [ObservableProperty] public partial int ScrollThreshold { get; set; } = 30;
    [ObservableProperty] public partial bool Typewriter { get; set; }
    [ObservableProperty] public partial int TypewriterSpeed { get; set; } = 100;
    // 旧版允许只开同步。缺字段沿用逐字模式的默认值，但保存时不能凭空变成明确开启。
    [JsonPropertyName(nameof(TypewriterSync)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [ObservableProperty, NotifyPropertyChangedFor(nameof(TypewriterSync))]
    public partial bool? SavedTypewriterSync { get; set; }
    [JsonIgnore] public bool TypewriterSync { get => SavedTypewriterSync ?? true; set => SavedTypewriterSync = value; }
    [ObservableProperty] public partial int LatencyCompMs { get; set; } = 100;
    // 整句与分页共用校准，正值提前。旧逐字补偿只影响句内，不叠加到换句时间。
    [ObservableProperty] public partial int SyncOffsetMs { get; set; }
    [ObservableProperty] public partial int TextAlignment { get; set; }
    [ObservableProperty] public partial bool DuetAlignment { get; set; } = true;
    [ObservableProperty] public partial bool ShowCountdown { get; set; } = true;
    [ObservableProperty] public partial bool AlternateSplit { get; set; }
    [ObservableProperty] public partial int AlternateInterval { get; set; } = 3000;
}

// None 保留旧方案的封面 / 固定主色选择，窗口算出的颜色不写入方案。
public enum HaloWindowColor { None, Theme, PlayedLyrics, Spectrum }

// 同一首歌使用开始时的快照。0 三频混色，1 单色，2 低频，3 高频。
public sealed record HaloRhythmSettings
{
    public int Style { get; init => field = Math.Clamp(value, 0, 3); }
    // 仅平滑模式使用：标准、低对比、慢回落。旧设置保持标准响应。
    public int Response { get; init => field = Math.Clamp(value, 0, 2); }
    public int Sensitivity { get; init => field = Math.Clamp(value, -12, 12); }
    // 旧方案和平滑模式默认不闪。强度与密度分别对应弱/中/强、稀疏/标准/紧跟。
    public bool BeatEnabled { get; init; }
    public int BeatStrength { get; init => field = Math.Clamp(value, 0, 2); } = 1;
    public int BeatDensity { get; init => field = Math.Clamp(value, 0, 2); } = 1;
    public bool UseAccent { get; init; }
    public HaloWindowColor WindowColor { get; init; }
    public AppColor Accent { get; init; } = new(255, 102, 204, 255);
    public AppColor Bass { get; init; } = new(255, 255, 130, 50);
    public AppColor Treble { get; init; } = new(255, 182, 238, 255);
}
public sealed record HaloClockTheme(bool Date = false, bool Computer = false, bool Phrases = false, bool Reminders = false)
{
    // 不改变旧配置的对齐方式或提高设备写入频率。
    // 旧顺序仍可读。升级时结合本机的合页与监测偏好，再补齐日程、温度、降水和九类读数。
    public const string DefaultOrder = "1234567";
    public const string AllSlots = DefaultOrder + "89ABCDEFGHIJ";
    public const int FirstMeter = 11;
    public const int DeskMask = ((1 << 19) - 1) & ~0b1000011;
    public static int Slot(char key) => AllSlots.IndexOf(key) + 1;
    public string Order
    {
        get;
        init => field = value != null && (value.Length == DefaultOrder.Length && DefaultOrder.All(value.Contains)
            || value.Length == AllSlots.Length && AllSlots.All(value.Contains)) ? value : DefaultOrder;
    } = DefaultOrder;
    public int Hidden { get; init => field = value & ((1 << AllSlots.Length) - 1); }
    public bool Visible(int slot) => (Hidden & (1 << (slot - 1))) == 0;
    public bool Selected(int slot) => Visible(slot) && (slot switch
    {
        1 or 2 => Computer,
        7 => Phrases,
        _ => Desk
    });
    public bool Desk { get; init; }
    public int Face { get; init => field = Math.Clamp(value, 0, 4); }
    public bool CenterTimeOnly { get; init; }
    public int RotationSeconds
    {
        get;
        init => field = Math.Clamp(value, 5, 60);
    } = 5;
}

// 整份替换：编辑和预览期间不触发保存，也不会将未确认的内容发到音响。
public sealed record HaloClockSettings
{
    public static HaloClockSettings Information { get; } = new()
    {
        Enabled = true,
        Day = new(Date: true, Computer: true) { Order = HaloClockTheme.AllSlots, RotationSeconds = 10 },
        Night = new(Date: true) { Order = HaloClockTheme.AllSlots, CenterTimeOnly = true, RotationSeconds = 10 }
    };
    public bool Enabled { get; init; }
    public TimeSpan DayStart { get; init; } = TimeSpan.FromHours(8);
    public TimeSpan NightStart { get; init; } = TimeSpan.FromHours(22);
    public HaloClockTheme Day { get; init; } = new(true, true, true, true);
    public HaloClockTheme Night { get; init; } = new();

    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsValid => Day != null && Night != null && DayStart != NightStart &&
        DayStart >= TimeSpan.Zero && DayStart < TimeSpan.FromDays(1) &&
        NightStart >= TimeSpan.Zero && NightStart < TimeSpan.FromDays(1);

    public HaloClockTheme At(TimeSpan time) => (DayStart < NightStart
        ? time >= DayStart && time < NightStart
        : time >= DayStart || time < NightStart) ? Day : Night;
}
