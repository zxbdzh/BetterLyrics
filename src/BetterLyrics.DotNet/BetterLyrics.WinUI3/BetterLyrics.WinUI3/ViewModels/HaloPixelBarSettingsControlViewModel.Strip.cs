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
    public bool UseAccent
    {
        get => Rhythm.UseAccent;
        set => ApplyRhythm(Rhythm with { UseAccent = value });
    }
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

    [RelayCommand]
    private void ResetRhythm() => ApplyRhythm(new());

    private void ApplyRhythm(HaloRhythmSettings options)
    {
        if (options == Rhythm) return;
        var previous = IsLab ? SelectedStyle : null;
        Settings.Rhythm = options;
        if (IsLab && previous != SelectedStyle && (LabReady || _comparison != null))
        {
            ResetLab();
            LabHint = "配色已更改，请重新开始对照。";
        }
        NotifyRhythm();
    }

    private void NotifyRhythm()
    {
        OnPropertyChanged(nameof(FollowCoverIndex));
        OnPropertyChanged(nameof(AccentLabel));
        OnPropertyChanged(nameof(ColorStyle));
        OnPropertyChanged(nameof(SmoothResponse));
        OnPropertyChanged(nameof(Sensitivity));
        OnPropertyChanged(nameof(UseAccent));
        OnPropertyChanged(nameof(AccentColor));
        OnPropertyChanged(nameof(BassColor));
        OnPropertyChanged(nameof(TrebleColor));
        _ = PrepareDemoLightAsync();
    }
}
