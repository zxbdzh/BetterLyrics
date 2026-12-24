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
    public double DemoLength => (_rehearsal?.Duration ?? HaloScreenSimulator.DemoDurationMs) / 1000d;
    private HaloRehearsal? _rehearsal;
    [ObservableProperty] public partial string RehearsalText { get; set; } = "";
    [ObservableProperty] public partial string RehearsalStatus { get; set; } = "";
    public bool OriginalDemo => _rehearsal == null;
    public bool HasRehearsal => _rehearsal?.Starts.Length > 0;
    public string[] RehearsalLines => _rehearsal?.Labels ?? [];
    public string LineBudget => HaloRehearsal.Budget(RehearsalText);
    partial void OnRehearsalTextChanged(string value) => OnPropertyChanged(nameof(LineBudget));
    [ObservableProperty] public partial int RehearsalIndex { get; set; } = -1;
    partial void OnRehearsalIndexChanged(int value)
    {
        if (_rehearsal == null || (uint)value >= _rehearsal.Starts.Length || !IsLyricDemo || _simulator == null) return;
        var now = Environment.TickCount64;
        if (_simulator.IsPaused) _simulator.TogglePause(now);
        _simulator.Seek(_rehearsal.Starts[value], now);
        RehearsalStatus = HaloRehearsal.Budget(_rehearsal.Data.LyricsLines[value].PrimaryText);
        RefreshClockPreview();
    }

    [RelayCommand]
    private void Rehearse(string kind)
    {
        if (!IsLyricDemo) return;
        var snapshot = kind == "Instrumental" ? HaloRehearsal.Instrumental()
            : kind == "Song" ? _haloPixelBarService.ReadRehearsal()
            : kind == "Line" ? HaloRehearsal.Single(RehearsalText) : null;
        if (kind != "Demo" && snapshot == null)
        {
            RehearsalStatus = kind == "Song" ? "没有可用的歌词副本，请等待歌词加载完成。" : "请输入一行文字，避免控制字符或过长的组合字符。";
            return;
        }
        if (kind == "Song") BindScore();
        SetRehearsal(snapshot);
        RefreshClockPreview();
    }

    private void SetRehearsal(HaloRehearsal? snapshot)
    {
        _rehearsal = snapshot;
        RehearsalIndex = -1;
        RehearsalStatus = snapshot == null ? "" : !HasRehearsal ? "纯音乐试排 · 60 秒无声循环，两秒片名后按「纯音乐与暂无歌词」布局显示。" : $"{snapshot.Labels.Length} 行 · 仅当前窗口使用";
        _previewDraft = null;
        _updatingSlider = true;
        OnPropertyChanged(nameof(DemoLength));
        OnPropertyChanged(nameof(OriginalDemo));
        OnPropertyChanged(nameof(HasRehearsal));
        OnPropertyChanged(nameof(RehearsalLines));
        _updatingSlider = false;
    }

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

    [ObservableProperty] public partial int SignalMode { get; set; }
    [ObservableProperty] public partial string SignalText { get; set; } = "";
    [ObservableProperty] public partial AppColor[] SignalColors { get; set; } = [];
    private long _signalStart;
    private int _signal = -1;
    partial void OnSignalModeChanged(int value)
    {
        _signal = -1;
        _nextHerdrCheck = 0;
        _signalStart = Environment.TickCount64;
        if (_statusTimer == null) return;
        if (IsHerdrPreview) _statusTimer.Interval = TimeSpan.FromMilliseconds(value > 0 ? 50 : 500);
        RefreshClockPreview();
    }

    private void RenderSignal(long now)
    {
        if (!InSignal || SignalMode <= 0)
        {
            if (SignalColors.Length > 0) SignalColors = [];
            SignalText = "";
            return;
        }
        var utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var state = SignalMode != 1 ? SignalMode - 1 : _herdrSnapshot is { } s && s.Fresh(utc) ? s.Signal : -1;
        if (state != _signal) { _signal = state; _signalStart = now; }
        SignalText = state switch
        {
            5 => "等待回答或批准 · 每分钟再亮一次", 4 => "异常", 3 => "执行中", 2 => "思考中", 1 => "完成",
            0 => "暂无任务", _ => "请在新版提醒栏点击「本次共享任务阶段」。"
        };
        if (SignalMode > 1) SignalText = "示例 · " + SignalText;
        var values = HaloStrip.Signal(state, now - _signalStart);
        if (!values.AsSpan().SequenceEqual(SignalColors)) SignalColors = values;
    }

    private void RenderPreviewFrame(HaloScreenSimulator simulator, long now)
    {
        RenderSignal(now);
        if (IsLab) { DrawLab(now); return; }
        if (IsSpeakerPreview) { DrawSpeaker(); return; }
        if (IsStripPreview) { DrawStrip(now); return; }
        if (IsPixelPreview) { DrawPixels(now); return; }
        var screen = simulator.Render(DateTime.Now, now);
        PreviewFrame = IsLyricDemo ? ScoreScreen(screen, simulator) : screen;
        if (!IsLyricDemo) return;
        // 计时器推动滑块时不走用户拖动路径，避免每帧重置逐字动画。
        _updatingSlider = true;
        try { DemoSeconds = simulator.PositionMs / 100 / 10d; }
        finally { _updatingSlider = false; }
        static string Stamp(int seconds) => $"{seconds / 60:00}:{seconds % 60:00}";
        DemoTime = $"{Stamp(simulator.PositionMs / 1000)} / {Stamp((int)DemoLength)}";
        DemoPlayLabel = simulator.IsPaused ? "继续演示" : "暂停演示";
        if (_demoLight != null)
        {
            var frame = _demoLight.At(simulator.PositionMs);
            DemoLightColor = simulator.IsPaused ? default : ScoreLight(frame.Color);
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
        OnPropertyChanged(nameof(InSignal));
        if (!value) { ShowDemoLight = false; ForgetCover(); }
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
        var rhythm = PreviewRhythm(Rhythm);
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
