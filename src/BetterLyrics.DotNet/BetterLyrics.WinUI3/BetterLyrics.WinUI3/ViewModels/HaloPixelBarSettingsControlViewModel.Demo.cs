using BetterLyrics.Core.Models.Domain;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.ViewModels;

// 与设备按钮、灯光快照和真实的跟随会话完全分离。
public partial class HaloPixelBarSettingsControlViewModel
{
    [ObservableProperty] public partial bool IsLyricDemo { get; set; }
    [ObservableProperty] public partial double DemoSeconds { get; set; }
    [ObservableProperty] public partial string DemoTime { get; set; } = "";
    [ObservableProperty] public partial string DemoPlayLabel { get; set; } = "暂停演示";
    public double DemoLength => HaloScreenSimulator.DemoDurationMs / 1000d;
    private bool _updatingSlider;

    partial void OnDemoSecondsChanged(double value)
    {
        if (_updatingSlider || !IsLyricDemo || _simulator == null || !double.IsFinite(value)) return;
        _simulator.Seek((int)Math.Round(value * 1000), Environment.TickCount64);
    }

    [RelayCommand]
    private void ToggleDemoPlayback()
    {
        if (_simulator == null || !IsLyricDemo) return;
        _simulator.TogglePause(Environment.TickCount64);
        RefreshClockPreview();
    }

    [RelayCommand]
    private void JumpDemo(string seconds)
    {
        if (_simulator == null || !IsLyricDemo || !int.TryParse(seconds, out var target)) return;
        var now = Environment.TickCount64;
        if (_simulator.IsPaused) _simulator.TogglePause(now);
        _simulator.Seek(target * 1000, now);
        RefreshClockPreview();
    }

    private void RenderPreviewFrame(HaloScreenSimulator simulator, long now)
    {
        if (IsSpeakerPreview) { DrawSpeaker(); return; }
        if (IsStripPreview) { DrawStrip(now); return; }
        if (IsPixelPreview) { DrawPixels(now); return; }
        PreviewFrame = simulator.Render(DateTime.Now, now);
        if (!IsLyricDemo) return;
        // 计时器推动滑块时不走用户拖动路径，避免每帧重置逐字动画。
        _updatingSlider = true;
        try { DemoSeconds = simulator.PositionMs / 100 / 10d; }
        finally { _updatingSlider = false; }
        DemoTime = $"00:{simulator.PositionMs / 1000:00} / 00:{DemoLength:00}";
        DemoPlayLabel = simulator.IsPaused ? "继续演示" : "暂停演示";
        if (_demoLight != null)
        {
            var frame = _demoLight.At(simulator.PositionMs);
            DemoLightColor = simulator.IsPaused ? default : frame.Color;
            DemoLightStatus = simulator.IsPaused ? "已暂停" : Settings.SmoothMusicLight ? "平滑" : frame.IsPulse ? "重拍" : "底色";
        }
    }

    // 这里只改偏好与虚拟灯。真实跟随会话在开始时固定模式，直到这一首结束。
    public int MusicLightMode
    {
        get => Settings.SmoothMusicLight ? 0 : 1;
        set
        {
            if (value is not (0 or 1) || value == MusicLightMode) return;
            Settings.SmoothMusicLight = value == 0;
            OnPropertyChanged();
            _ = PrepareDemoLightAsync();
        }
    }

    private HaloLightDemo? _demoLight;
    private CancellationTokenSource? _lightPreparation;
    [ObservableProperty] public partial bool ShowDemoLight { get; set; }
    [ObservableProperty] public partial AppColor DemoAccent { get; set; } = new(255, 102, 204, 255);
    [ObservableProperty] public partial AppColor DemoLightColor { get; set; }
    [ObservableProperty] public partial string DemoLightStatus { get; set; } = "";

    partial void OnIsLyricDemoChanged(bool value)
    {
        if (!value) ShowDemoLight = false;
    }

    partial void OnShowDemoLightChanged(bool value) => _ = PrepareDemoLightAsync();
    partial void OnDemoAccentChanged(AppColor value) => _ = PrepareDemoLightAsync();

    private async Task PrepareDemoLightAsync()
    {
        _lightPreparation?.Cancel();
        _lightPreparation = null;
        _demoLight = null;
        DemoLightColor = default;
        DemoLightStatus = "";
        if (!ShowDemoLight || !IsLyricDemo || _statusTimer == null) return;

        using var request = new CancellationTokenSource();
        _lightPreparation = request;
        var accent = DemoAccent;
        var smooth = Settings.SmoothMusicLight;
        var rhythm = Settings.Rhythm;
        DemoLightStatus = "准备中…";
        try
        {
            // 拖动取色器时只分析最后一次选择。切场景、卸载和关灯都取消旧结果。
            await Task.Delay(150, request.Token);
            var token = request.Token;
            var demo = await Task.Run(() => new HaloLightDemo(accent, token, smooth, rhythm), token);
            if (!token.IsCancellationRequested) _demoLight = demo;
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception)
        {
            if (!request.IsCancellationRequested) DemoLightStatus = "请重新开启";
        }
        finally
        {
            if (ReferenceEquals(request, _lightPreparation)) _lightPreparation = null;
        }
    }
}
