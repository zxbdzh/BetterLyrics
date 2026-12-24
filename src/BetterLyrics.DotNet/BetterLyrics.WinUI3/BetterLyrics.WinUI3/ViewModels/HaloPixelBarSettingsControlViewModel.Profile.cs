using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Xaml;
using System;

namespace BetterLyrics.WinUI3.ViewModels;

// 草稿、应用与接管状态。日常页只改草稿；只有用户点主操作，服务才写设备。
public partial class HaloPixelBarSettingsControlViewModel
{
    private enum MainKind { None, Takeover, Apply, Queue, ReplacePending }
    private enum ConfirmKind { None, Stop, Discard, Queue, Light, Original }

    // 本地草稿：预览、未应用数量都以它为准；服务里的草稿只是它的落盘副本。
    private HaloProfile _draft = HaloProfile.Default;
    private HaloProfile _baseline = HaloProfile.Default;
    private HaloProfile? _pending;
    private MainKind _mainKind;
    private ConfirmKind _profileConfirmation;
    private long _nextDiscoverAt;
    private long _noticeUntil;
    private bool _layoutErrorNotice;
    private bool _profileSuccessNotice;

    [ObservableProperty] public partial int LyricMode { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowThreshold), nameof(ShowTypewriter), nameof(ShowAlternation), nameof(ShowCompensation))]
    public partial int LyricEffect { get; set; }
    [ObservableProperty] public partial int LyricAlignment { get; set; }
    [ObservableProperty] public partial int ScrollThreshold { get; set; }
    [ObservableProperty] public partial int AlternateInterval { get; set; }
    [ObservableProperty] public partial int TypewriterSpeed { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowCompensation))]
    public partial bool TypewriterSync { get; set; }
    [ObservableProperty] public partial int CompensationMs { get; set; }
    public bool ShowThreshold => LyricEffect is 1 or 3;
    public bool ShowTypewriter => LyricEffect == 2;
    public bool ShowAlternation => LyricEffect == 3;
    public bool ShowCompensation => LyricEffect == 1 || ShowTypewriter && TypewriterSync;
    [ObservableProperty] public partial bool DuetAlignment { get; set; }
    [ObservableProperty] public partial bool ShowCountdown { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SyncOffsetText))]
    public partial int SyncOffsetMs { get; set; }
    [ObservableProperty] public partial int PauseReturnSeconds { get; set; }
    // 属于音响方案：关闭后听歌时也显示时钟，灯光和桌面歌词不受影响。
    [ObservableProperty] public partial bool ScreenFollowPlayback { get; set; } = true;
    [ObservableProperty] public partial int ClockStyle { get; set; }
    [ObservableProperty] public partial bool MusicLight { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CeilingIndex), nameof(BeatCeilingHint))]
    public partial int Brightness { get; set; }

    [ObservableProperty] public partial bool ClockSource { get; set; }
    [ObservableProperty] public partial string DeviceText { get; set; } = "未连接";
    [ObservableProperty] public partial string ScreenStatus { get; set; } = "未接管";
    [ObservableProperty] public partial string LampStatus { get; set; } = "未接管";
    [ObservableProperty] public partial string? ScreenDetail { get; set; }
    [ObservableProperty] public partial string? LightDetail { get; set; }
    [ObservableProperty] public partial string? ProfileError { get; set; }
    [ObservableProperty] public partial string? ScreenActionText { get; set; }
    [ObservableProperty] public partial string? LightActionText { get; set; }
    [ObservableProperty] public partial string MainActionText { get; set; } = "";
    [ObservableProperty] public partial bool CanStopTakeover { get; set; }
    [ObservableProperty] public partial bool DiscoverHint { get; set; }
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowOriginal))] public partial bool CanConfirmOriginal { get; set; }
    [ObservableProperty] public partial string ChangesLabel { get; set; } = "";
    [ObservableProperty] public partial string ChangeText { get; set; } = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(ShowPending))] public partial string PendingText { get; set; } = "";
    [ObservableProperty] public partial string Notice { get; set; } = "";
    [ObservableProperty] public partial string ConfirmText { get; set; } = "";
    [ObservableProperty] public partial string DraftHint { get; set; } = "";
    [ObservableProperty] public partial string CompareLabel { get; set; } = "按住看原方案";
    [ObservableProperty] public partial bool ChangesOpen { get; set; }
    [ObservableProperty] public partial bool LabOpen { get; set; }
    [ObservableProperty] public partial bool MoreOpen { get; set; }
    private object? _connection, _askedConnection;
    private HaloProfile? _askedDraft, _askedBaseline, _askedPending;
    private bool _loading;
    private bool _draftDirty;
    private bool _saveDraft;
    private bool _draftSaveFailed;
    private long _saveAt;
    private string[] _changes = [];

    private bool HasProfileError => _draftSaveFailed || !string.IsNullOrEmpty(ProfileError);
    public string ProfileWarning => _draftSaveFailed ? "草稿未保存。" + ProfileError : ProfileError ?? "";
    public bool CanReviewChanges => !_draftDirty && !HasProfileError && DraftHint.Length == 0 && _changes.Length > 0;
    public bool ShowDraftHint => DraftHint.Length != 0 && !(EditingLayout && Editor != null &&
        HaloLayout.Error(Editor.Row, _scene) is { } error && DraftHint == LayoutScenes[LayoutIndex] + " · " + error);
    public string DraftStatus
    {
        get
        {
            if (HasProfileError) return "";
            if (_draftDirty) return "正在修改草稿…";
            if (DraftHint.Length != 0) return ShowDraftHint ? "草稿未保存 · 请检查设置" : "草稿未保存";
            if (_saveDraft) return "草稿待保存…";
            if (_changes.Length == 0) return "音响设置需在控制台手动应用";
            // 日程不写入配置文件，不能把本次会话的变更说成持久保存。
            return !_draft.Agenda.AsSpan().SequenceEqual(_baseline.Agenda)
                ? $"日程仅本次会话 · {ChangesLabel}" : $"草稿已保存 · {ChangesLabel}";
        }
    }

    private void NotifyDraftStatus()
    {
        OnPropertyChanged(nameof(DraftStatus));
        OnPropertyChanged(nameof(CanReviewChanges));
        OnPropertyChanged(nameof(ProfileWarning));
        OnPropertyChanged(nameof(ShowMain));
        OnPropertyChanged(nameof(ShowOriginal));
    }

    partial void OnProfileErrorChanged(string? value)
    {
        if (HasProfileError)
        {
            ClearProfileSuccessNotice();
            if (_profileConfirmation is ConfirmKind.Queue or ConfirmKind.Original) CancelConfirm();
        }
        NotifyDraftStatus();
    }

    // 按钮可能早于 400 毫秒的自动保存；核对和应用都不能越过尚未落盘的失败版本。
    private bool PrepareDraft()
    {
        if (HasProfileError || !CaptureDraft()) return false;
        FlushDraft();
        return !HasProfileError;
    }

    [RelayCommand]
    private void ReviewChanges()
    {
        if (!ShowDraftTools || !PrepareDraft() || !CanReviewChanges) return;
        WorkspaceIndex = 0;
        ChangesOpen = true;
    }

    public Visibility Changed(string changeText, string key) => Array.Exists(_changes, line => line.StartsWith(key, StringComparison.Ordinal))
        ? Visibility.Visible : Visibility.Collapsed;
    public int ClockIndex
    {
        get => ClockSource ? 0 : 1;
        set { if (value >= 0) ClockSource = value == 0; }
    }
    partial void OnClockSourceChanged(bool value)
    {
        OnPropertyChanged(nameof(ClockIndex));
        OnPropertyChanged(nameof(OldClock));
        OnPropertyChanged(nameof(CustomClock));
        OnPropertyChanged(nameof(ShowAddInfo));
    }
    public string SyncOffsetText => (SyncOffsetMs > 0 ? "+" : "") + SyncOffsetMs + " 毫秒";
    public int CeilingIndex
    {
        get => Brightness switch { 20 => 1, 40 => 2, 60 => 3, _ => 0 };
        set { if (value >= 0) Brightness = value * 20; }
    }

    public string[] ColorSources => HaloProfile.ColorSources;
    public int ColorSourceIndex
    {
        get => Rhythm.UseAccent ? 1 : Rhythm.WindowColor == HaloWindowColor.None ? 0 : (int)Rhythm.WindowColor + 1;
        set
        {
            if (value < 0 || value >= ColorSources.Length) return;
            ApplyRhythm(Rhythm with
            {
                UseAccent = value == 1,
                WindowColor = value < 2 ? HaloWindowColor.None : (HaloWindowColor)(value - 1)
            });
        }
    }

    private void LoadDraft(HaloProfile profile)
    {
        _loading = true;
        _draft = profile;
        Settings = profile.ToSettings();
        (LyricMode, DuetAlignment, ShowCountdown, SyncOffsetMs, PauseReturnSeconds, ClockStyle) =
            (profile.LyricMode, profile.DuetAlignment, profile.ShowCountdown, profile.SyncOffsetMs,
                profile.PauseReturnSeconds, profile.ClockStyle);
        ScreenFollowPlayback = profile.ScreenFollowPlayback;
        var lyrics = profile.Lyrics;
        (LyricEffect, LyricAlignment, ScrollThreshold, AlternateInterval) =
            (lyrics.Mode, lyrics.Alignment, lyrics.Threshold, lyrics.IntervalMs);
        (TypewriterSpeed, TypewriterSync, CompensationMs) = (lyrics.SpeedMs, lyrics.Sync, lyrics.CompensationMs);
        (MusicLight, Brightness) = (profile.MusicLight, profile.Brightness);
        LoadClockDraft(profile.ClockHome, profile.Phrases);
        LoadDesk(profile.Desk);
        LoadLayouts(profile);
        NotifyRhythm();
        RefreshPages();
        DraftHint = "";
        _draftSaveFailed = _saveDraft = _draftDirty = _loading = false;
    }

    // 仅对界面输入作出响应，预览帧、进度和状态轮询都不触发磁盘写入。
    private void WatchDraft(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (_loading || e.PropertyName is not (nameof(LyricMode) or nameof(DuetAlignment) or nameof(ShowCountdown) or
            nameof(LyricEffect) or nameof(LyricAlignment) or nameof(ScrollThreshold) or nameof(AlternateInterval) or
            nameof(TypewriterSpeed) or nameof(TypewriterSync) or nameof(CompensationMs) or
            nameof(ScreenFollowPlayback) or nameof(SyncOffsetMs) or nameof(PauseReturnSeconds) or nameof(ClockStyle) or nameof(ClockSource) or
            nameof(DayStart) or nameof(NightStart) or nameof(DayDate) or nameof(NightDate) or nameof(DayFace) or nameof(NightFace) or
            nameof(DayComputer) or nameof(NightComputer) or nameof(DayPhrases) or nameof(NightPhrases) or
            nameof(DayReminders) or nameof(NightReminders) or nameof(DayCenterTime) or nameof(NightCenterTime) or
            nameof(DayDesk) or nameof(NightDesk) or nameof(DayRotationSeconds) or nameof(NightRotationSeconds) or
            nameof(ClockPhrases) or nameof(SharePhase) or nameof(MusicLight) or nameof(Brightness) or
            nameof(CityIndex) or nameof(EventDate) or nameof(EventName) or nameof(AnnualEvent) or nameof(ShowUptime) or
            nameof(ShowBattery) or nameof(ShowHardware) or nameof(ShowPeripherals) or nameof(ShowGame) or nameof(ShowRain) or
            nameof(ShowTemperatureRange))) return;
        MarkDraft();
    }

    private void MarkDraft()
    {
        if (_loading) return;
        ClearProfileSuccessNotice();
        _draftDirty = true;
        NotifyDraftStatus();
        if (ViewingSources) RefreshSources();
        _saveAt = Environment.TickCount64 + 400;
    }

    private bool CaptureDraft()
    {
        if (_loading) return false;
        _draftDirty = false;
        var next = _draft with
        {
            Lyrics = new()
            {
                Mode = LyricEffect, Alignment = LyricAlignment, Threshold = ScrollThreshold, IntervalMs = AlternateInterval,
                SpeedMs = TypewriterSpeed, Sync = TypewriterSync, CompensationMs = CompensationMs
            },
            ScreenFollowPlayback = ScreenFollowPlayback,
            LyricMode = LyricMode, DuetAlignment = DuetAlignment, ShowCountdown = ShowCountdown,
            SyncOffsetMs = SyncOffsetMs, PauseReturnSeconds = PauseReturnSeconds, ClockStyle = ClockStyle,
            Layouts = _layouts, SharePhase = SharePhase,
            ClockHome = Draft, Phrases = ClockPhrases, Desk = DeskDraft, Agenda = _agenda,
            MusicLight = MusicLight, FollowCover = !Rhythm.UseAccent, Brightness = Brightness, Rhythm = Rhythm
        };
        DraftHint = !next.ClockHome.IsValid ? "白天和夜间的开始时间不能相同。"
            : !next.Desk.Valid() ? "请检查城市和纪念日，名称最多 3 个汉字或 6 个半角字符。"
            : LayoutError is { } issue ? issue
            : !next.Valid() ? "请检查短句长度、时钟和歌词设置。" : "";
        if (DraftHint.Length != 0)
        {
            NotifyDraftStatus();
            return false;
        }
        if (next != _draft)
        {
            _draft = next;
            _saveDraft = true;
            var smooth = Settings.SmoothMusicLight;
            next.Configure(Settings);
            Settings.SmoothMusicLight = smooth;
            RefreshPages();
            UpdateChanges();
        }
        else NotifyDraftStatus();
        return true;
    }

    private void FlushDraft()
    {
        if (_draftDirty) CaptureDraft();
        if (!_saveDraft) return;
        _saveDraft = !_haloPixelBarService.SaveDraft(_draft);
        _draftSaveFailed = _saveDraft;
        _saveAt = Environment.TickCount64 + 5000;
        ProfileError = _haloPixelBarService.ProfileError;
        NotifyDraftStatus();
    }

    private void UpdateChanges()
    {
        _changes = _draft.ChangesFrom(_baseline);
        ChangeText = string.Join("\n", _changes);
        ChangesLabel = _changes.Length == 0 ? "" : $"{_changes.Length} 项未应用";
        OnPropertyChanged(nameof(ReviewTitle));
        NotifyDraftStatus();
        if (_changes.Length == 0) ChangesOpen = false;
        UpdateMainAction(_connection != null, CanStopTakeover);
    }

    private void RefreshProfile()
    {
        var service = _haloPixelBarService;
        var now = Environment.TickCount64;
        if (now >= _nextDiscoverAt)
        {
            _nextDiscoverAt = now + 2500;
            service.Discover();
        }
        var connected = service.IsDeviceConnected;
        var connection = service.ConnectionId;
        // 先清旧连接的成功提示，再显示本次重连自动应用的结果。
        if (!ReferenceEquals(_connection, connection)) ClearProfileSuccessNotice();
        _connection = connection;
        CanStopTakeover = service.TakeoverEnabled;
        CanConfirmOriginal = service.CanConfirmOriginal;
        var baseline = service.ComparisonProfile;
        var pending = service.PendingProfile;
        if (_pending != null && pending == null && service.ConfirmedProfile == _pending)
            ShowNotice("原音响已应用待连接方案", profileSuccess: true);
        if (baseline != _baseline || _pending != pending)
        {
            _baseline = baseline;
            _pending = pending;
            var queued = pending?.ChangesFrom(service.ConfirmedProfile);
            PendingText = queued == null ? "" : queued.Length == 0 ? "原音响连接后应用 · 与已确认方案相同"
                : $"原音响连接后应用 · {queued.Length} 项\n" + string.Join("\n", queued);
            CompareLabel = pending == null ? "按住看原方案" : "按住看待应用";
            UpdateChanges();
        }
        ProfileError = service.ProfileError;
        DeviceText = connected ? "A106 已连接" : service.TargetStatus;
        DiscoverHint = !connected && !CanStopTakeover && !NeedsTarget;
        ScreenStatus = service.ScreenStatus;
        LampStatus = service.LightStatus;
        ScreenDetail = service.ScreenDetail;
        LightDetail = service.LightDetail;
        ScreenActionText = service.ScreenAction;
        LightActionText = service.LightAction;
        if (now >= _noticeUntil) Notice = "";
        UpdateMainAction(connected, CanStopTakeover);
    }

    private void UpdateMainAction(bool connected, bool enabled)
    {
        _mainKind = NeedsTarget || _haloPixelBarService.NeedsTargetConfirmation ? MainKind.None
            : connected && !enabled ? MainKind.Takeover
            : connected && _changes.Length > 0 ? MainKind.Apply
            : !connected && enabled && _changes.Length > 0
                ? (_pending == null ? MainKind.Queue : MainKind.ReplacePending)
                : MainKind.None;
        MainActionText = _mainKind switch
        {
            MainKind.Takeover when _changes.Length > 0 => $"接管并应用 {_changes.Length} 项更改",
            MainKind.Takeover => "一键接管",
            MainKind.Apply => $"应用 {_changes.Length} 项更改",
            MainKind.Queue => "连接后应用",
            MainKind.ReplacePending => "替换待应用方案",
            _ => ""
        };
    }

    private void ClearProfileSuccessNotice()
    {
        if (!_profileSuccessNotice) return;
        _profileSuccessNotice = false;
        Notice = "";
    }

    private void ShowNotice(string text, bool layoutError = false, bool profileSuccess = false)
    {
        _layoutErrorNotice = layoutError;
        _profileSuccessNotice = profileSuccess;
        Notice = text;
        _noticeUntil = Environment.TickCount64 + 3600;
    }

    private void Ask(ConfirmKind kind, string text)
    {
        ClearProfileSuccessNotice();
        _profileConfirmation = kind;
        _askedConnection = _connection;
        _askedDraft = _draft;
        _askedBaseline = _baseline;
        _askedPending = _pending;
        ConfirmText = text;
    }

    [RelayCommand]
    private void RequestMain()
    {
        if (!ShowMain || !PrepareDraft()) return;
        var kind = _mainKind;
        switch (kind)
        {
            case MainKind.Takeover:
            case MainKind.Apply:
                var error = _haloPixelBarService.ApplyProfile(_connection, _draft);
                if (error == null) _saveDraft = false;
                if (error == null || error != _haloPixelBarService.ProfileError)
                    ShowNotice(error ?? "已应用到音响", profileSuccess: error == null);
                break;
            case MainKind.Queue:
            case MainKind.ReplacePending:
                if (_changes.Length > 0) Ask(ConfirmKind.Queue, (kind == MainKind.Queue
                    ? "原音响连接后应用" : "替换待应用方案，只保留新版") + $" · {_changes.Length} 项更改\n" + ChangeText);
                break;
        }
        RefreshStatus();
    }

    [RelayCommand]
    private void RequestStop() => Ask(ConfirmKind.Stop, "停止后取消待应用和启动自动接管，保留已确认方案和草稿。");

    [RelayCommand]
    private void RequestDiscard()
    {
        if (!ShowChanges) return;
        CaptureDraft();
        Ask(ConfirmKind.Discard, _pending == null ? "放弃修改，恢复已确认方案？" : "放弃新修改，保留待应用方案？");
    }

    [RelayCommand]
    private void CancelPending()
    {
        CancelConfirm();
        _haloPixelBarService.CancelPendingProfile();
        RefreshStatus();
    }

    [RelayCommand]
    private void RetrySave()
    {
        // 重试可能早于首次轮询，先采集最新输入，再决定是否有草稿要写。
        if (_draftDirty) CaptureDraft();
        if (_saveDraft) FlushDraft();
        // 输入无效时仍可单独保存停止接管、取消待应用的控制状态。
        else if (DraftHint.Length != 0) _haloPixelBarService.RetryProfileSave();
        // 服务会连同控制状态一起保存，不重复写盘或重放接管、应用和安排。
        else if (_haloPixelBarService.ProfileError != null) _haloPixelBarService.SaveDraft(_haloPixelBarService.DraftProfile);
        RefreshStatus();
    }

    [RelayCommand]
    private void RunScreen()
    {
        _haloPixelBarService.RunScreenAction(_connection, ScreenActionText);
        RefreshStatus();
    }

    [RelayCommand]
    private void RequestLight()
    {
        if (LightActionText == "切换到呼吸并跟随")
        {
            Ask(ConfirmKind.Light, "仅将已开启的灯切换到呼吸模式，跟随结束后尝试恢复原灯效。");
            return;
        }
        _haloPixelBarService.RunLightAction(_connection, LightActionText);
        RefreshStatus();
    }

    [RelayCommand]
    private void RequestOriginal()
    {
        if (ShowOriginal) Ask(ConfirmKind.Original, "确认连接的是原音响，恢复之前的接管？\n" + PendingText);
    }

    [RelayCommand]
    private void Confirm()
    {
        var service = _haloPixelBarService;
        var kind = _profileConfirmation;
        CancelConfirm();
        if (kind is ConfirmKind.Discard or ConfirmKind.Queue or ConfirmKind.Original &&
            (_askedBaseline != service.ComparisonProfile || _askedPending != service.PendingProfile ||
             (kind == ConfirmKind.Discard ? _draftDirty : !PrepareDraft()) || _askedDraft != _draft))
        {
            ShowNotice("方案已变化，请重新核对。");
            return;
        }
        switch (kind)
        {
            case ConfirmKind.Stop:
                FlushDraft();
                service.StopTakeover();
                break;
            case ConfirmKind.Discard:
                service.DiscardDraft();
                if (service.ProfileError == null) LoadDraft(service.DraftProfile);
                UpdateChanges();
                break;
            case ConfirmKind.Queue:
                var error = service.QueueProfile(_askedDraft, _askedBaseline);
                if (error == null) _saveDraft = false;
                if (error == null || error != service.ProfileError)
                    ShowNotice(error ?? "已安排原音响连接后应用", profileSuccess: error == null);
                break;
            case ConfirmKind.Light:
                service.RunLightAction(_askedConnection, "切换到呼吸并跟随");
                break;
            case ConfirmKind.Original:
                service.ConfirmOriginal(_askedConnection);
                break;
        }
        RefreshStatus();
    }

    [RelayCommand]
    private void CancelConfirm()
    {
        ClearProfileSuccessNotice();
        _profileConfirmation = ConfirmKind.None;
        ConfirmText = "";
    }

    [RelayCommand]
    private void AdjustSyncOffset(string delta)
    {
        if (delta == "Reset") SyncOffsetMs = 0;
        else if (int.TryParse(delta, out var amount)) SyncOffsetMs = Math.Clamp(SyncOffsetMs + amount, -3000, 3000);
    }
}
