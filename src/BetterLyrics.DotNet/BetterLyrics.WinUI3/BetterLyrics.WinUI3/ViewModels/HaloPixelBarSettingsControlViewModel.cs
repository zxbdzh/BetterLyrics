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
    private long _nextStatusAt;

    [ObservableProperty] public partial string DeviceStatusText { get; set; } = "未连接";
    [ObservableProperty] public partial int SpectrumIndex { get; set; }
    [ObservableProperty] public partial bool CanPreview { get; set; }
    [ObservableProperty] public partial bool CanSelectStyle { get; set; } = true;
    [ObservableProperty] public partial string PreviewButtonText { get; set; } = "在音响上预览 5 秒";
    private bool _previewing;
    private bool _previewFailed;
    private HaloAmbientLightSnapshot? _light;
    private CancellationTokenSource? _lightRequest;

    [ObservableProperty] public partial bool LightExpanded { get; set; }
    [ObservableProperty] public partial bool CanReadLight { get; set; }
    [ObservableProperty] public partial bool CanEditLight { get; set; }
    [ObservableProperty] public partial bool LightIsOn { get; set; }
    [ObservableProperty] public partial string LightStatus { get; set; } = "展开后读取音响设置";
    [ObservableProperty] public partial int LightModeIndex { get; set; } = -1;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LightHex))]
    public partial AppColor LightColor { get; set; }
    [ObservableProperty] public partial int BrightnessIndex { get; set; } = -1;
    public string LightHex => $"#{LightColor.R:X2}{LightColor.G:X2}{LightColor.B:X2}";
    private HaloPixelBarSettings Settings = new();

    public HaloPixelBarSettingsControlViewModel(HaloPixelBarService haloPixelBarService)
    {
        _haloPixelBarService = haloPixelBarService;
        LoadDraft(haloPixelBarService.DraftProfile);
        _baseline = haloPixelBarService.ComparisonProfile;
        UpdateChanges();
        PropertyChanged += WatchDraft;
        var clock = _draft.ClockHome;
        var scene = _lastScene;
        Section = _lastSection;
        PreviewPeriod = scene ?? (ReferenceEquals(clock.At(DateTime.Now.TimeOfDay), clock.Night) ? 1 : 0);
        SyncSection();
    }

    private void LoadClockDraft(HaloClockSettings clock, string phrases)
    {
        ClockSource = clock.Enabled;
        (_orders[0], _orders[1]) = (clock.Day.Order, clock.Night.Order);
        (_hidden[0], _hidden[1]) = (clock.Day.Hidden, clock.Night.Hidden);
        DayStart = clock.DayStart;
        NightStart = clock.NightStart;
        (DayDate, DayComputer, DayPhrases, DayReminders) = clock.Day;
        (NightDate, NightComputer, NightPhrases, NightReminders) = clock.Night;
        DayFace = clock.Day.Face;
        NightFace = clock.Night.Face;
        DayDesk = clock.Day.Desk;
        NightDesk = clock.Night.Desk;
        DayCenterTime = clock.Day.CenterTimeOnly;
        NightCenterTime = clock.Night.CenterTimeOnly;
        DayRotationSeconds = clock.Day.RotationSeconds;
        NightRotationSeconds = clock.Night.RotationSeconds;
        ClockPhrases = phrases;
    }

    private HaloScreenSimulator? _simulator;
    private (HaloClockSettings Clock, string Phrases, int Period)? _previewDraft;
    [ObservableProperty] public partial TimeSpan DayStart { get; set; }
    [ObservableProperty] public partial int DayFace { get; set; }
    [ObservableProperty] public partial int NightFace { get; set; }
    [ObservableProperty] public partial bool DayDate { get; set; }
    [ObservableProperty] public partial bool DayComputer { get; set; }
    [ObservableProperty] public partial bool DayPhrases { get; set; }
    [ObservableProperty] public partial bool DayReminders { get; set; }
    [ObservableProperty] public partial bool DayCenterTime { get; set; }
    [ObservableProperty] public partial int DayRotationSeconds { get; set; }
    [ObservableProperty] public partial TimeSpan NightStart { get; set; }
    [ObservableProperty] public partial bool NightDate { get; set; }
    [ObservableProperty] public partial bool NightComputer { get; set; }
    [ObservableProperty] public partial bool NightPhrases { get; set; }
    [ObservableProperty] public partial bool NightReminders { get; set; }
    [ObservableProperty] public partial bool NightCenterTime { get; set; }
    [ObservableProperty] public partial int NightRotationSeconds { get; set; }
    [ObservableProperty] public partial int PreviewPeriod { get; set; }
    [ObservableProperty] public partial string ClockPhrases { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(PreviewSize))]
    public partial HaloScreenFrame PreviewFrame { get; set; } = new("", Protocol.Layout.Left);
    [ObservableProperty] public partial string PreviewHint { get; set; } = "";
    [ObservableProperty] public partial bool CanToggleRotation { get; set; }
    [ObservableProperty] public partial bool ShowRotation { get; set; }
    [ObservableProperty] public partial string RotationLabel { get; set; } = "暂停轮播";
    public string PreviewSize => PreviewFrame.Pixels != null ? "256 × 32" : $"{PreviewFrame.Cells} / {Protocol.LineCells} 格";
    [ObservableProperty] public partial string HerdrStatus { get; set; } = "正在检查本机 Herdr…";
    [ObservableProperty] public partial bool CanInstallHerdr { get; set; }
    [ObservableProperty] public partial bool ClockExpanded { get; set; }
    private long _nextHerdrCheck;
    private bool _checkingHerdr;
    private HaloWaitSnapshot? _herdrSnapshot;
    private bool IsHerdrPreview => PreviewPeriod == (int)HaloPreviewScene.Herdr;

    partial void OnClockExpandedChanged(bool value)
    {
        if (value) _nextHerdrCheck = 0;
    }

    [RelayCommand]
    private async Task InstallHerdrAsync()
    {
        if (!CanInstallHerdr) return;
        CanInstallHerdr = false;
        HerdrStatus = "正在添加提醒栏…";
        if (await Task.Run(HaloHerdr.Install))
            HerdrStatus = "已添加，等待 Herdr 加载提醒栏";
        else
        {
            HerdrStatus = "未能添加，请检查本机 Herdr 的扩展目录和写入权限";
            _nextHerdrCheck = Environment.TickCount64 + 8000;
        }
    }

    private async Task RefreshHerdrAsync(long now)
    {
        if ((!ViewingSources && !(EditingLayout && LiveLayout && _trial?.Board.ReadsHerdr(_scene) == true) && !ClockExpanded && !IsHerdrPreview && !(IsLyricDemo && SignalMode == 1)) || _checkingHerdr || now < _nextHerdrCheck || InstallHerdrCommand.IsRunning) return;
        _nextHerdrCheck = now + (IsHerdrPreview ? 1000 : 2000);
        _checkingHerdr = true;
        var timer = _statusTimer;
        try
        {
            var result = await Task.Run(HaloHerdr.Status);
            if (timer == _statusTimer && !InstallHerdrCommand.IsRunning)
                (HerdrStatus, CanInstallHerdr, _herdrSnapshot) = result;
        }
        finally { _checkingHerdr = false; }
    }

    [ObservableProperty] public partial bool CanPreviewNext { get; set; }
    [ObservableProperty] public partial bool ClockEnabled { get; set; }
    [ObservableProperty] public partial bool CanNextPage { get; set; }
    [ObservableProperty] public partial bool CanPinPage { get; set; }
    [ObservableProperty] public partial bool CanAutoPage { get; set; }

    private HaloClockSettings Draft => new()
    {
        Enabled = ClockSource, DayStart = DayStart, NightStart = NightStart,
        Day = new(DayDate, DayComputer, DayPhrases, DayReminders)
            { Order = _orders[0], Hidden = _hidden[0], Face = DayFace, Desk = DayDesk, CenterTimeOnly = DayCenterTime, RotationSeconds = DayRotationSeconds },
        Night = new(NightDate, NightComputer, NightPhrases, NightReminders)
            { Order = _orders[1], Hidden = _hidden[1], Face = NightFace, Desk = NightDesk, CenterTimeOnly = NightCenterTime, RotationSeconds = NightRotationSeconds }
    };

    partial void OnPreviewPeriodChanged(int value)
    {
        SyncSection();
        if (IsHerdrPreview) _nextHerdrCheck = 0;
        if (_statusTimer != null && value >= 0) RefreshClockPreview();
    }

    private bool FastPreview => IsHerdrPreview && SignalMode > 0 || IsLyricDemo || IsPixelPreview || IsStripPreview || IsLab;
    private void RefreshClockPreview()
    {
        if (!LabOpen) return;
        var clock = Draft;
        var now = Environment.TickCount64;
        if (_simulator == null || _previewDraft != (clock, ClockPhrases, PreviewPeriod))
        {
            // 改另一时段的设置时直接看它的效果；手动切场景不被当前时间抢回。
            if (_previewDraft is { } last && last.Period == PreviewPeriod && last.Clock != clock)
            {
                var night = last.Clock.Night != clock.Night || last.Clock.NightStart != clock.NightStart;
                var period = night ? (int)HaloPreviewScene.Night : (int)HaloPreviewScene.Day;
                if (PreviewPeriod != period)
                {
                    PreviewPeriod = period;
                    return;
                }
            }
            var lines = HaloClockHome.Lines(ClockPhrases);
            _previewDraft = (clock, ClockPhrases, PreviewPeriod);
            _simulator?.Dispose();
            _simulator = new HaloScreenSimulator(Settings, clock, lines, (HaloPreviewScene)PreviewPeriod, now, _rehearsal);
            SelectPixels((HaloPreviewScene)PreviewPeriod);
            IsLab = PreviewPeriod == (int)HaloPreviewScene.LightLab;
            IsStripPreview = PreviewPeriod == (int)HaloPreviewScene.Strip;
            IsSpeakerPreview = PreviewPeriod == (int)HaloPreviewScene.Speaker;
            _stripTick = now;
            if (_statusTimer != null)
                _statusTimer.Interval = TimeSpan.FromMilliseconds(50);
        }
        IsLyricDemo = PreviewPeriod == (int)HaloPreviewScene.Lyrics;
        UpdateDesk(_simulator, now);
        _simulator.NoticeExample = NoticeExample;
        _simulator.PixelFace = PixelFace;
        if (IsHerdrPreview) _simulator.UpdateHerdr(_herdrSnapshot, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        RenderPreviewFrame(_simulator, now);
        RotationInfo = InRotation ? _simulator.Home.RotationSummary() : "";
        CanPreviewNext = !FastPreview && _simulator.Home.CanAdvance;
        ShowRotation = CanPreviewNext || !FastPreview && _simulator.Home.Pinned;
        CanToggleRotation = _simulator.Home.Pinned || _simulator.Home.CanPin;
        RotationLabel = _simulator.Home.Pinned ? "恢复轮播" : CanToggleRotation ? "暂停轮播" : "手柄槽位不可固定";
        PreviewHint = (HaloPreviewScene)PreviewPeriod switch
        {
            HaloPreviewScene.PixelClock when PixelFace == 2 => "山景随日夜时段切换，时段无效时使用默认时间。仅在电脑上显示。",
            HaloPreviewScene.PixelClock => "使用电脑本地时间，仅在模拟器显示。不会改变日夜轮播或音响内置时钟。",
            HaloPreviewScene.Desk when _simulator.Home.Desk.Timer != null => "计时中不轮播 · 锁屏和歌词优先",
            HaloPreviewScene.Desk => "桌面信息示例 · 在白天或夜间选择要显示的项目",
            _ when IsPixelPreview => PixelHint,
            HaloPreviewScene.LightLab when ShowBands && CurrentRun?.HasVoice == true => "前三行显示低、中、高频相对能量，第四行显示独立人声轨强度。",
            HaloPreviewScene.LightLab when ShowBands => "从上到下依次显示低、中、高频相对能量。中频包含人声和乐器。",
            HaloPreviewScene.LightLab => "上轨：平滑亮度与重拍检测点 · 下轨：模拟回读。时间仅供软件对照，不代表音响延迟。",
            HaloPreviewScene.Strip => "动画为近似效果 · 速度和颜色仅供模拟，不会写入音响",
            HaloPreviewScene.Speaker when ChooseVirtual => "仅本机模拟 · 确认后读取对应音响的音量和音效，换目标不复制参数。",
            HaloPreviewScene.Speaker when DeviceExpanded => "模拟 A106 · 场景仅示意，未读取固件，不会写入设备。",
            HaloPreviewScene.Speaker => EditingEq ? "均衡器曲线 · 从左至右为低到高频，虚线为 0 dB"
                : "仅模拟 USB 和蓝牙切换，不改变系统或音响声音。选择 DIY 可调节均衡器。",
            HaloPreviewScene.Progress => "示例进度每秒更新一次",
            HaloPreviewScene.Reminder => "模拟新等待 · " + _simulator.Home.NoticeReason,
            HaloPreviewScene.Herdr when _simulator.LiveCount == null => CanInstallHerdr
                ? "请先在「数据来源」中添加 Herdr 提醒栏" : HerdrStatus,
            HaloPreviewScene.Herdr when _simulator.LiveCount == 0 => "已连接 · 暂无待处理事项",
            HaloPreviewScene.Herdr => "本机实时数量 · " + ReminderInfo,
            HaloPreviewScene.Lyrics when _rehearsal != null && !_simulator.IsPaused => "本地副本 · 进度与真实播放相互独立",
            HaloPreviewScene.Lyrics when !_simulator.IsPaused => "无声演示 · 可拖动进度，暂停后预览自定义时钟",
            HaloPreviewScene.Lyrics when !clock.IsValid => "时段设置无效，请调整白天和夜间的开始时间",
            HaloPreviewScene.Lyrics when _simulator.ShowingHome => "已返回时钟草稿 · 拖动可调整续播位置",
            HaloPreviewScene.Lyrics => $"已暂停 · {_simulator.HoldSecondsLeft} 秒后返回时钟草稿",
            _ when !clock.IsValid => "请设置不同的白天和夜间开始时间",
            _ when _simulator.Home.Desk.Timer != null => "重置计时后恢复轮播",
            _ when _simulator.Home.NeedsDesk => $"示例读数 · 每 {_simulator.Home.RotationSeconds} 秒轮换",
            _ when PreviewFrame.Cells is 5 or 7 => PreviewFrame.Layout == Protocol.Layout.Center
                ? "仅显示时间，居中对齐" : "仅显示时间，可在下方勾选居中或添加日期",
            _ when _simulator.Home.Pinned => "轮播已暂停，可逐页查看",
            _ when CanPreviewNext && !_simulator.Home.NeedsComputer => $"每 {_simulator.Home.RotationSeconds} 秒轮换一段短句",
            _ when CanPreviewNext => $"每 {_simulator.Home.RotationSeconds} 秒轮换，CPU 和内存为示例值",
            _ => "当前只有一页"
        };
    }

    [RelayCommand]
    private void PreviewNextPage()
    {
        _simulator?.Home.Next(Environment.TickCount64);
        RefreshClockPreview();
    }

    [RelayCommand]
    private void ToggleRotation()
    {
        if (_simulator == null) return;
        if (_simulator.Home.Pinned) _simulator.Home.Auto();
        else _simulator.Home.Pin();
        RefreshClockPreview();
    }


    [RelayCommand]
    private void ChangePage(string action)
    {
        if (!Enum.TryParse<HaloClockAction>(action, out var command)) return;
        _haloPixelBarService.RunClockAction(_connection, command);
        _previewFailed = false;
        RefreshStatus();
    }

    public void StartStatusPolling()
    {
        if (_statusTimer != null) return;
        _statusTimer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _statusTimer.Interval = TimeSpan.FromMilliseconds(50);
        _statusTimer.Tick += OnStatusTick;
        StartTrial();
        RefreshClockPreview();
        RefreshStatus();
        _statusTimer.Start();
        if (LightExpanded && CanReadLight) _ = ReadLightAsync();
    }

    private void OnStatusTick(DispatcherQueueTimer sender, object args)
    {
        // 逐字动画要及时取帧，但不提高设备状态轮询频率。
        var now = Environment.TickCount64;
        if (_draftDirty) CaptureDraft();
        if (_saveDraft && now >= _saveAt && _lightRequest == null) FlushDraft();
        if (!LabOpen && _lightRequest == null) RenderTrial(now);
        if (now < _nextStatusAt && !LabOpen) return;
        if (now < _nextStatusAt && _simulator != null && FastPreview)
        {
            RenderPreviewFrame(_simulator, now);
            return;
        }
        _nextStatusAt = now + 500;
        if (!LabOpen) UpdateDesk(null, now);
        _ = RefreshHerdrAsync(now);
        // USB 请求正在持有服务锁时，不让界面计时器同步等待回包。
        if (_lightRequest == null) RefreshStatus();
        RefreshClockPreview();
    }

    private void RefreshStatus()
    {
        var connected = _haloPixelBarService.IsDeviceConnected;
        RefreshTargets(connected);
        RefreshProfile();
        var active = CanStopTakeover && !_haloPixelBarService.NeedsTargetConfirmation;
        ReminderInfo = _haloPixelBarService.ReminderStatus;
        var yielded = _haloPixelBarService.HasYielded;
        var actions = _haloPixelBarService.ClockActions;
        CanNextPage = actions.Next;
        CanPinPage = actions.Pin;
        CanAutoPage = actions.Auto;
        ClockEnabled = active && _haloPixelBarService.ConfirmedProfile.ClockHome.Enabled;
        _previewing = _haloPixelBarService.IsPreviewing;
        if (!connected) _previewFailed = false;
        var music = _haloPixelBarService.MusicLightStatus;
        var stopping = music.State == HaloMusicLightState.Stopping;
        var musicRunning = stopping || music.State is HaloMusicLightState.Starting or HaloMusicLightState.Active or HaloMusicLightState.Paused;
        if (musicRunning && _light != null) ClearLight();
        // 预览中样式已下发到设备，再改选会让界面与设备画面不一致；只跟随服务真实状态，请求失败不会锁死选择器。
        CanSelectStyle = !_previewing;
        // 预览中必须保留「结束预览」出口，掉线或被接管时也要能收尾；开始预览仍要求在线且未被接管。
        CanPreview = _previewing || (active && connected && !yielded && !musicRunning && _lightRequest == null);
        // 断开与重连可能都发生在两次轮询之间；旧草稿不能留给新连接。
        if (_light != null && (!connected || yielded || !active || !_haloPixelBarService.IsCurrentLight(_light)))
        {
            ClearLight();
            LightStatus = "连接状态已变，请重新读取";
        }
        // 跟随期间设备正被会话写入，手动读灯和改灯都等结束跟随后再做。
        CanReadLight = active && connected && !yielded && !_previewing && !musicRunning && _lightRequest == null;
        CanEditLight = CanReadLight && _light?.IsOn == true;
        PreviewButtonText = _previewing ? "结束预览" : "在音响上预览 5 秒";
        DeviceStatusText = !connected ? "未连接"
            : yielded ? "画面已变更或无法确认，已停止更新"
            : _previewFailed ? "无法确认当前画面，未开始预览" : "已连接";
    }

    [RelayCommand]
    private void TogglePreview()
    {
        if (_previewing) _haloPixelBarService.StopPreview(_connection);
        else _previewFailed = !_haloPixelBarService.PreviewSpectrum(_connection, SpectrumIndex + 1);
        RefreshStatus();
    }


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
                && result.Snapshot is { } snapshot && _haloPixelBarService.IsCurrentLight(snapshot))
            {
                _light = snapshot;
                LightIsOn = snapshot.IsOn;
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
        LightIsOn = false;
        LightStatus = "读取音响设置后可调节";
    }


    public void StopStatusPolling()
    {
        FlushDraft();
        CancelConfirm();
        StopTrial();
        FindCityCommand.Cancel();
        ImportAgendaCommand.Cancel();
        AgendaTitles = false;
        AudioInfo = AudioIdle;
        SelectPixels(HaloPreviewScene.Day);
        IsLab = false;
        SetRehearsal(null);
        RehearsalText = "";
        _clip = null;
        ClearVoice();
        _wavePath = null;
        _undo.Clear();
        _copied = null;
        _sceneSource = null;
        _shelf = new();
        OnShelfIndexChanged(ShelfIndex);
        StudioHint = Banner = "";
        WorkName = "我的作品";
        _spectrum = null;
        _art = null;
        _audioName = _imageName = null;
        // 控件可被设置页复用；解绑前清掉最后一帧歌词、图片和文件提示。
        PreviewFrame = new("", Protocol.Layout.Left);
        PreviewHint = "";
        IsLyricDemo = false;
        _simulator?.Dispose();
        _simulator = null;
        _previewDraft = null;
        _herdrSnapshot = null;
        LiveLayout = false;
        _previewDesk.Configure(new());
        ResetScore();
        IsSpeakerPreview = false;
        _virtual = new();
        ClearDeviceDraft();
        SignalColors = [];
        SignalText = "";
        _signal = -1;
        _nextHerdrCheck = 0;
        CanInstallHerdr = false;
        HerdrStatus = "正在检查本机 Herdr…";
        if (_statusTimer == null) return;
        _lightRequest?.Cancel();
        _lightRequest = null;
        ClearLight();
        CanReadLight = CanEditLight = false;
        if (_previewing) _haloPixelBarService.StopPreview(_connection);
        _statusTimer.Stop();
        _statusTimer.Tick -= OnStatusTick;
        _statusTimer = null;
    }


    public void Dispose() => StopStatusPolling();
}
