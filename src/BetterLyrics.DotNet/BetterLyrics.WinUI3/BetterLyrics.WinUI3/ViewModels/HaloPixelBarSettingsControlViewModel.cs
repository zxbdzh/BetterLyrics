using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Interfaces.ViewModels;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using System;
using System.Threading;
using System.Threading.Tasks;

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
    private const string LifeHint = "频繁写灯对设备寿命的影响尚未验证。";
    private const string MusicLightHint = "仅跟随 Oh MyGo Music 当前这首歌。请先打开呼吸灯。" + LifeHint;
    [ObservableProperty] public partial string MusicLightDescription { get; set; } = MusicLightHint;
    [ObservableProperty] public partial string MusicLightButtonText { get; set; } = "开始跟随";
    [ObservableProperty] public partial bool CanToggleMusicLight { get; set; }
    private bool _showingStop;
    private HaloAmbientLightSnapshot? _light;
    private CancellationTokenSource? _lightRequest;

    [ObservableProperty] public partial bool LightExpanded { get; set; }
    [ObservableProperty] public partial bool CanReadLight { get; set; }
    [ObservableProperty] public partial bool CanSwitchLight { get; set; }
    [ObservableProperty] public partial bool CanEditLight { get; set; }
    [ObservableProperty] public partial bool LightIsOn { get; set; }
    [ObservableProperty] public partial bool LightKnown { get; set; }
    [ObservableProperty] public partial string LightStatus { get; set; } = "展开后读取音响设置";
    [ObservableProperty] public partial string LightPowerLabel { get; set; } = "开关灯";
    [ObservableProperty] public partial int LightModeIndex { get; set; } = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LightHex))]
    public partial AppColor LightColor { get; set; }
    [ObservableProperty] public partial int BrightnessIndex { get; set; } = -1;
    public string LightHex => $"#{LightColor.R:X2}{LightColor.G:X2}{LightColor.B:X2}";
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
        if (LightExpanded && CanReadLight) _ = ReadLightAsync();
    }

    private void OnStatusTick(DispatcherQueueTimer sender, object args)
    {
        // USB 请求正在持有服务锁时，不让界面计时器同步等待回包。
        if (_lightRequest == null) RefreshStatus();
    }

    private void RefreshStatus()
    {
        var connected = _haloPixelBarService.IsDeviceConnected;
        var yielded = _haloPixelBarService.HasYielded;
        _previewing = _haloPixelBarService.IsPreviewing;
        if (!connected) _previewFailed = false;
        var music = _haloPixelBarService.MusicLightStatus;
        var stopping = music.State == HaloMusicLightState.Stopping;
        var musicRunning = stopping || music.State is HaloMusicLightState.Starting or HaloMusicLightState.Active or HaloMusicLightState.Paused;
        if (_showingStop && !musicRunning && music.Reason is not (HaloMusicLightStopReason.UnsupportedLightState or HaloMusicLightStopReason.UnsupportedAudioFormat))
            ClearLight();
        _showingStop = musicRunning;

        // 只用界面现在能确认的条件禁用按钮；服务独有的原因保留重试入口，避免锁死。
        var blocker = !Settings.Enable ? HaloMusicLightStopReason.SettingsDisabled
            : !connected ? HaloMusicLightStopReason.DeviceUnavailable
            : yielded ? HaloMusicLightStopReason.ControlYielded
            : _previewing ? HaloMusicLightStopReason.PreviewActive
            : HaloMusicLightStopReason.None;
        CanToggleMusicLight = !stopping && (musicRunning || (blocker == HaloMusicLightStopReason.None && _lightRequest == null));
        MusicLightButtonText = stopping ? "正在结束…" : musicRunning ? "结束跟随" : "开始跟随";
        MusicLightDescription = music.State switch
        {
            HaloMusicLightState.Stopping => "正在结束跟随，请稍候。",
            HaloMusicLightState.Starting => "正在检查呼吸灯和播放器音频…",
            HaloMusicLightState.Paused => "已暂停变色，继续播放这首歌时恢复跟随。",
            HaloMusicLightState.Active => $"正在跟随当前歌曲，切歌后停止。{LifeHint}",
            _ when blocker != HaloMusicLightStopReason.None => DescribeMusicLightReason(blocker),
            HaloMusicLightState.Unavailable => $"无法开始：{DescribeMusicLightReason(music.Reason)}。{LifeHint}",
            _ when music.Reason != HaloMusicLightStopReason.None => $"跟随已结束：{DescribeMusicLightReason(music.Reason)}。{LifeHint}",
            _ => MusicLightHint
        };
        // 预览中样式已下发到设备，再改选会让界面与设备画面不一致；只跟随服务真实状态，请求失败不会锁死选择器。
        CanSelectStyle = !_previewing;
        // 预览中必须保留「结束预览」出口，掉线或被接管时也要能收尾；开始预览仍要求在线且未被接管。
        CanPreview = _previewing || (connected && !yielded && !musicRunning && _lightRequest == null);
        // 断开与重连可能都发生在两次轮询之间；旧草稿不能留给新连接。
        if (_light != null && (!connected || yielded || !Settings.Enable || !_haloPixelBarService.IsCurrentLight(_light)))
        {
            ClearLight();
            LightStatus = "连接状态已变，请重新读取";
        }
        // 跟随期间设备正被会话写入，手动读灯和改灯都等结束跟随后再做。
        CanReadLight = Settings.Enable && connected && !yielded && !_previewing && !musicRunning && _lightRequest == null;
        CanSwitchLight = CanReadLight && _light != null;
        CanEditLight = CanReadLight && _light?.IsOn == true;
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

    [RelayCommand]
    private void ToggleMusicLight()
    {
        if (!CanToggleMusicLight) return;
        // 轮询间隙可能刚切歌。点「结束」只能停，不能据后台新状态反向启动下一首。
        if (_showingStop) _haloPixelBarService.StopCurrentSongMusicLight();
        else _showingStop = _haloPixelBarService.StartCurrentSongMusicLight();
        RefreshStatus();
    }

    private static string DescribeMusicLightReason(HaloMusicLightStopReason reason) => reason switch
    {
        HaloMusicLightStopReason.UnsupportedPlayer => "当前播放的不是 Oh MyGo Music，不会改用系统混音",
        HaloMusicLightStopReason.PlaybackNotPlaying => "当前没有正在播放的歌曲",
        HaloMusicLightStopReason.SongPending => "歌曲信息正在更新，请稍后重试",
        HaloMusicLightStopReason.RestoreFailed => "未能确认灯效恢复，请重新读取设备",
        HaloMusicLightStopReason.PlayerProcessNotFound => "找不到可确认的 Oh MyGo Music 播放进程，不会改用系统混音",
        HaloMusicLightStopReason.MultiplePlayerProcesses => "检测到多个 Oh MyGo Music 进程，无法确定音源",
        HaloMusicLightStopReason.DeviceUnavailable => "音响未连接或连接已更换",
        HaloMusicLightStopReason.UnsupportedAudioFormat => "播放器音频格式不支持，不会改用系统混音",
        HaloMusicLightStopReason.UnsupportedLightState => "灯光不是已开灯的呼吸模式，需先在氛围灯里读取并设为呼吸",
        HaloMusicLightStopReason.PreviewActive => "频谱预览中，请先结束预览",
        HaloMusicLightStopReason.ControlYielded => "灯光控制权已让出，请重新启用歌词",
        HaloMusicLightStopReason.SettingsDisabled => "花再音响歌词未启用",
        HaloMusicLightStopReason.SongChanged => "已切歌",
        HaloMusicLightStopReason.SourceChanged => "播放来源已更换",
        HaloMusicLightStopReason.PlaybackEnded => "播放已结束",
        HaloMusicLightStopReason.PlayerExited => "播放器进程已退出",
        HaloMusicLightStopReason.ManualLightChanged => "检测到手动改灯",
        HaloMusicLightStopReason.CaptureFailed => "取音中断",
        HaloMusicLightStopReason.LightNotConfirmed => "无法确认灯光设置，请重新读取设备",
        HaloMusicLightStopReason.UserStopped => "已手动结束",
        HaloMusicLightStopReason.ServiceStopped => "花再功能已退出",
        _ => "原因未知"
    };

    partial void OnLightExpandedChanged(bool value)
    {
        // 展开只读一次。反复折叠不能用设备值覆盖未应用的草稿。
        if (value && _light == null && CanReadLight) _ = ReadLightAsync();
    }

    partial void OnLightModeIndexChanged(int value)
    {
        if (_light is not { IsOn: true } || value is < 0 or > 5) return;
        var preset = _light.Presets[value];
        LightColor = new(255, preset.Red, preset.Green, preset.Blue);
        BrightnessIndex = preset.Brightness switch { 20 => 0, 40 => 1, 60 => 2, _ => -1 };
    }

    [RelayCommand]
    private Task ReadLightAsync() => RunLightAsync(_haloPixelBarService.ReadAmbientLightAsync, "正在读取…");

    [RelayCommand]
    private Task SwitchLightAsync()
    {
        if (!CanSwitchLight || _light is not { } snapshot) return Task.CompletedTask;
        return RunLightAsync(token => _haloPixelBarService.SetAmbientLightPowerAsync(
            snapshot, !snapshot.IsOn, token), snapshot.IsOn ? "正在关灯…" : "正在开灯…");
    }

    [RelayCommand]
    private Task ApplyLightAsync()
    {
        if (!CanEditLight || _light is not { IsOn: true } snapshot) return Task.CompletedTask;
        if (LightModeIndex is < 0 or > 5 || BrightnessIndex is < 0 or > 2)
        {
            LightStatus = "请选择灯效和亮度";
            return Task.CompletedTask;
        }
        var rgb = (uint)(LightColor.R << 16 | LightColor.G << 8 | LightColor.B);
        var mode = snapshot.Presets[LightModeIndex].Mode;
        var brightness = (BrightnessIndex + 1) * 20;
        return RunLightAsync(token => _haloPixelBarService.ApplyAmbientLightAsync(
            snapshot, mode, rgb, brightness, token), "正在应用…");
    }

    private async Task RunLightAsync(Func<CancellationToken, Task<HaloAmbientLightResult>> operation, string progress)
    {
        if (!CanReadLight || _statusTimer == null || _lightRequest != null) return;
        using var request = new CancellationTokenSource();
        _lightRequest = request;
        LightStatus = progress;
        RefreshStatus();
        try
        {
            var result = await operation(request.Token);
            if (request.IsCancellationRequested) return;
            if (result.Status is HaloAmbientLightStatus.Confirmed or HaloAmbientLightStatus.ManualOff
                && result.Snapshot is { } snapshot)
            {
                _light = snapshot;
                LightKnown = true;
                LightIsOn = snapshot.IsOn;
                LightPowerLabel = snapshot.IsOn ? "关灯" : "开灯";
                LightStatus = snapshot.IsOn ? "音响已确认 · 灯光开启" : "灯光已关闭";
                // 刷新时模式可能没变，但颜色和亮度可能已由实体按键或其他软件修改。
                var index = snapshot.IsOn ? (int)snapshot.ActiveMode - 1 : -1;
                if (LightModeIndex == index) OnLightModeIndexChanged(index);
                else LightModeIndex = index;
            }
            else
            {
                ClearLight();
                LightStatus = result.Status switch
                {
                    HaloAmbientLightStatus.NeedsReread => "设备状态已变，请重新读取",
                    HaloAmbientLightStatus.PreviewActive => "请先结束频谱预览",
                    HaloAmbientLightStatus.InvalidRequest => "设置无效，请重新读取",
                    _ => "无法确认灯光状态，请重新读取"
                };
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        finally
        {
            // 页面已离开或重新进入时，旧请求不能解锁下一次操作。
            if (_lightRequest == request)
            {
                _lightRequest = null;
                RefreshStatus();
            }
        }
    }

    private void ClearLight()
    {
        _light = null;
        LightKnown = LightIsOn = false;
        LightStatus = "读取音响设置后可调节";
    }

    public void StopStatusPolling()
    {
        if (_statusTimer == null) return;
        _lightRequest?.Cancel();
        _lightRequest = null;
        ClearLight();
        CanReadLight = CanSwitchLight = CanEditLight = false;
        if (_previewing) _haloPixelBarService.StopPreview();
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
