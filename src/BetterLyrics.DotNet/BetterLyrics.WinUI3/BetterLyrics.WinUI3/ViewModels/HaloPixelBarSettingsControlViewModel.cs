using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Interfaces.ViewModels;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using System;

namespace BetterLyrics.WinUI3.ViewModels;

public partial class HaloPixelBarSettingsControlViewModel : ObservableObject, ITransientViewModel, IDisposable
{
    private readonly HaloPixelBarService _haloPixelBarService;
    private DispatcherQueueTimer? _statusTimer;

    public AppSettings AppSettings { get; }
    [ObservableProperty] public partial string DeviceStatusText { get; set; } = "未连接";
    [ObservableProperty] public partial int SpectrumIndex { get; set; }
    [ObservableProperty] public partial bool CanPreview { get; set; }
    [ObservableProperty] public partial bool CanSelectStyle { get; set; } = true;
    [ObservableProperty] public partial string PreviewButtonText { get; set; } = "预览 5 秒";
    private bool _previewing;
    private bool _previewFailed;
    private HaloPixelBarSettings Settings => AppSettings.HaloPixelBarSettings;

    public HaloPixelBarSettingsControlViewModel(ISettingsService settingsService,
        HaloPixelBarService haloPixelBarService)
    {
        AppSettings = settingsService.AppSettings;
        _haloPixelBarService = haloPixelBarService;
    }

    public void StartStatusPolling()
    {
        if (_statusTimer != null) return;
        _statusTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(500);
        _statusTimer.Tick += OnStatusTick;
        _statusTimer.Start();
        RefreshStatus();
    }

    private void OnStatusTick(DispatcherQueueTimer sender, object args) => RefreshStatus();

    private void RefreshStatus()
    {
        var connected = _haloPixelBarService.IsDeviceConnected;
        var yielded = _haloPixelBarService.HasYielded;
        _previewing = _haloPixelBarService.IsPreviewing;
        if (!connected) _previewFailed = false;
        // 预览中样式已下发到设备，再改选会让界面与设备画面不一致；只跟随服务真实状态，请求失败不会锁死选择器。
        CanSelectStyle = !_previewing;
        // 预览中必须保留「结束预览」出口，掉线或被接管时也要能收尾；开始预览仍要求在线且未被接管。
        CanPreview = _previewing || (connected && !yielded);
        PreviewButtonText = _previewing ? "结束预览" : "预览 5 秒";
        DeviceStatusText = yielded ? "画面已变更或无法确认，请重新启用歌词"
            : !connected ? "未连接"
            : _previewFailed ? "无法确认当前画面，未开始预览" : "已连接";
    }

    [RelayCommand]
    private void TogglePreview()
    {
        if (_previewing) _haloPixelBarService.StopPreview();
        else _previewFailed = !_haloPixelBarService.PreviewSpectrum(SpectrumIndex + 1);
        RefreshStatus();
    }

    public void StopStatusPolling()
    {
        if (_statusTimer == null) return;
        _haloPixelBarService.StopPreview();
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTick;
        _statusTimer = null;
    }

    [RelayCommand]
    private void AdjustScrollThreshold(string delta)
    {
        if (int.TryParse(delta, out var amount))
            Settings.ScrollThreshold = Math.Clamp(Settings.ScrollThreshold + amount, 4, 100);
    }

    [RelayCommand]
    private void AdjustTypewriterSpeed(string delta)
    {
        if (int.TryParse(delta, out var amount))
            Settings.TypewriterSpeed = Math.Clamp(Settings.TypewriterSpeed + amount, 30, 500);
    }

    [RelayCommand]
    private void AdjustLatencyComp(string delta)
    {
        if (int.TryParse(delta, out var amount))
            Settings.LatencyCompMs = Math.Clamp(Settings.LatencyCompMs + amount, -200, 1000);
    }

    [RelayCommand]
    private void AdjustAlternateInterval(string delta)
    {
        if (int.TryParse(delta, out var amount))
            Settings.AlternateInterval = Math.Clamp(Settings.AlternateInterval + amount, 1000, 10000);
    }

    public void Dispose() => StopStatusPolling();
}
