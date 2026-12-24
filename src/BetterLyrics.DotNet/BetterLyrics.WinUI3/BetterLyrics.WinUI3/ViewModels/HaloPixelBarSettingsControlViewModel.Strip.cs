using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel
{
    [ObservableProperty] public partial bool IsStripPreview { get; set; }
    [ObservableProperty] public partial int StripMode { get; set; }
    [ObservableProperty] public partial int StripLevel { get; set; } = 2;
    [ObservableProperty] public partial int StripSpeed { get; set; } = 1;
    [ObservableProperty] public partial bool StripPaused { get; set; }
    [ObservableProperty] public partial AppColor StripTint { get; set; } = new(255, 102, 204, 255);
    [ObservableProperty] public partial AppColor[] StripColors { get; set; } = [];
    private long _stripTick;
    private double _stripPhase;

    private void DrawStrip(long now)
    {
        if (!StripPaused)
        {
            double cycle = StripSpeed switch { 0 => 6000, 2 => 1800, _ => 3600 };
            _stripPhase = (_stripPhase + Math.Max(0, now - _stripTick) / cycle) % 1;
        }
        _stripTick = now;
        var mode = (HaloAmbientLightMode)(Math.Clamp(StripMode, 0, 5) + 1);
        var colors = HaloStrip.Preview(mode, StripTint, StripLevel, _stripPhase);
        if (!colors.AsSpan().SequenceEqual(StripColors)) StripColors = colors;
        var text = mode switch
        {
            HaloAmbientLightMode.Breathing => "氛围呼吸",
            HaloAmbientLightMode.RainbowTide => "幻彩潮汐",
            HaloAmbientLightMode.SolidColor => "纯色静光",
            HaloAmbientLightMode.ColorRipple => "炫彩涟漪",
            HaloAmbientLightMode.FlowingTrail => "流光逐影",
            _ => "动态光影"
        };
        PreviewFrame = new(text, Protocol.Layout.Center);
    }

    private HaloRhythmSettings Rhythm => Settings.Rhythm ?? new();
    public int ColorStyle
    {
        get => Rhythm.Style;
        set { if (value is >= 0 and <= 3) ApplyRhythm(Rhythm with { Style = value }); }
    }
    public int SmoothResponse
    {
        get => Rhythm.Response;
        set { if (value is >= 0 and <= 2) ApplyRhythm(Rhythm with { Response = value }); }
    }
    public int Sensitivity
    {
        get => Rhythm.Sensitivity;
        set => ApplyRhythm(Rhythm with { Sensitivity = value });
    }
    // 试灯和实验室只替换本次预览的主色，不把实时读数存成固定色。
    private HaloRhythmSettings PreviewRhythm(HaloRhythmSettings rhythm) =>
        rhythm.WindowColor == HaloWindowColor.None ? rhythm : rhythm with
        {
            WindowColor = HaloWindowColor.None, UseAccent = true, Accent = _haloPixelBarService.ReadWindowColor(rhythm.WindowColor) ?? rhythm.Accent
        };
    public AppColor AccentColor
    {
        get => Rhythm.Accent;
        set => ApplyRhythm(Rhythm with { Accent = value });
    }
    public AppColor BassColor
    {
        get => Rhythm.Bass;
        set => ApplyRhythm(Rhythm with { Bass = value });
    }
    public AppColor TrebleColor
    {
        get => Rhythm.Treble;
        set => ApplyRhythm(Rhythm with { Treble = value });
    }

    // 候选试验入口：默认关，只有单独启用并应用后才上音响；试灯只在电脑预览。
    public bool BeatEnabled
    {
        get => Rhythm.BeatEnabled;
        set => ApplyRhythm(Rhythm with { BeatEnabled = value });
    }
    public int BeatStrength
    {
        get => Rhythm.BeatStrength;
        set { if (value is >= 0 and <= 2) ApplyRhythm(Rhythm with { BeatStrength = value }); }
    }
    public int BeatDensity
    {
        get => Rhythm.BeatDensity;
        set { if (value is >= 0 and <= 2) ApplyRhythm(Rhythm with { BeatDensity = value }); }
    }
    public string BeatCeilingHint => Brightness == 20 ? "低亮度下只改变颜色明暗，不提高亮度档。" : "";

    // 预设、已存编排和重置只换配色与响应；试验重拍的开关和档位沿用当前草稿，不被旧记录悄悄关掉。
    private HaloRhythmSettings KeepBeat(HaloRhythmSettings options) =>
        options with { BeatEnabled = Rhythm.BeatEnabled, BeatStrength = Rhythm.BeatStrength, BeatDensity = Rhythm.BeatDensity };

    [RelayCommand]
    private void ResetRhythm() => ApplyRhythm(KeepBeat(new()));

    private void ApplyRhythm(HaloRhythmSettings options)
    {
        if (options == Rhythm) return;
        var previous = IsLab ? SelectedStyle : null;
        Settings.Rhythm = options;
        MarkDraft();
        if (IsLab && previous != SelectedStyle && (LabReady || _comparison != null))
        {
            ResetLab();
            LabHint = "配色已更改，请重新开始对照。";
        }
        NotifyRhythm();
    }

    private void NotifyRhythm()
    {
        OnPropertyChanged(nameof(ColorSourceIndex));
        OnPropertyChanged(nameof(AccentLabel));
        OnPropertyChanged(nameof(ColorStyle));
        OnPropertyChanged(nameof(SmoothResponse));
        OnPropertyChanged(nameof(Sensitivity));
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(BassColor));
        OnPropertyChanged(nameof(TrebleColor));
        OnPropertyChanged(nameof(BeatEnabled));
        OnPropertyChanged(nameof(BeatStrength));
        OnPropertyChanged(nameof(BeatDensity));
        _ = PrepareDemoLightAsync();
    }
}
