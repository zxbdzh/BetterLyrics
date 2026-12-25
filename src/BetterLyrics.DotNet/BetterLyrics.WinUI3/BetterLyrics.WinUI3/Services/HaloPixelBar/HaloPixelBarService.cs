using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Implementations.Services.GsmtcService;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Messages.LyricsWindow;
using BetterLyrics.Core.Messages.Playback;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed partial class HaloPixelBarService : ObservableRecipient, IDisposable,
    IRecipient<LyricsWindowPaletteChangedMessage>,
    IRecipient<LyricsWindowStateChangedMessage>,
    IRecipient<LyricsWindowDisplayStateChangedMessage>,
    IRecipient<AlbumArtBytesChangedMessage>,
    IRecipient<CurrentPositionChangedMessage>,
    IRecipient<CurrentLyricsDataChangedMessage>,
    IRecipient<CurrentSongInfoChangedMessage>,
    IRecipient<CurrentIsPlayingChangedMessage>,
    IRecipient<CurrentMediaSourceProviderChangedMessage>
{
    private readonly object _sync = new();
    private readonly IGsmtcService _gsmtcService;
    private readonly ISettingsService _settingsService;
    private volatile HaloWindowPalette? _windowPalette;
    private readonly ILogger<HaloPixelBarService> _logger;
    private HaloPixelBarDevice? _device;
    private long _deviceGeneration;
    private DisplayEngine? _engine;
    private Timer? _syncTimer;
    private int _refreshInterval = Timeout.Infinite;
    internal event Action<string>? AttentionNeeded;
    private bool _captureReported;
    private Timer? _reconnectTimer;
    private HaloPlaybackDisplay? _display;
    private readonly HaloDesktopStatus _desktop = new();
    private HaloHerdrFeed? _herdr;
    private long _checkLockAt;
    private bool _locked = true;
    internal HaloDesk Desk { get; } = new(ReadDesk());

    private static HaloDeskOptions ReadDesk()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            return values.TryGetValue("HaloDesk", out var raw) ? HaloDeskOptions.Decode(raw as string) : new();
        }
        catch (Exception) { return new(); }
    }

    private const string PhrasesKey = "HaloClockPhrases";
    private double _localPositionMs;
    // 记录上一次上报的播放位置，用来区分真正的回拖和本地插值超前后的普通校时。
    private double _lastReportedPositionMs = -1;
    private long _lastTickCount;
    private bool _isPlaying;
    private bool _started;
    private readonly IHaloAudioCaptureFactory _musicLightCaptureFactory = new WasapiProcessAudioCaptureFactory();
    private HaloMusicLightSession? _musicLightSession;
    private SongInfo? _musicLightSong;
    private Task? _lightCleanup;
    private HaloMusicLightStatus _musicLightStatus = new(HaloMusicLightState.Off, HaloMusicLightStopReason.None);

    private readonly HaloPixelBarSettings Settings = new() { AutoScroll = false, TypewriterSync = false };

    public HaloPixelBarService(IGsmtcService gsmtcService, ISettingsService settingsService,
        ILogger<HaloPixelBarService> logger)
    {
        _gsmtcService = gsmtcService;
        _settingsService = settingsService;
        _logger = logger;
        _profiles = LoadProfiles(settingsService.AppSettings.HaloPixelBarSettings);
    }

    public bool IsDeviceConnected
    {
        get { lock (_sync) return _device?.IsConnected ?? false; }
    }

    /// <summary>最近一次单曲跟随灯的状态和停止原因。</summary>
    public HaloMusicLightStatus MusicLightStatus
    {
        get { lock (_sync) return _musicLightStatus; }
    }

    private bool StartCurrentSongMusicLight()
    {
        HaloMusicLightSession session;
        Process? process;
        SongInfo song;

        lock (_sync)
        {
            if (!_started || !Settings.Enable)
            {
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.SettingsDisabled);
                return false;
            }

            if (_musicLightSession is not null) return false;
            if (!_profiles.Confirmed.MusicLight || _profiles.Light != HaloControl.Ready || _lightPreview == null) return false;
            song = _gsmtcService.CurrentSongInfo;
            if (song == SongInfoExtensions.Placeholder || !PlayerIdHelper.IsOhMyGoMusic(song.PlayerId))
            {
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.UnsupportedPlayer);
                return false;
            }

            if (_gsmtcService.IsCurrentSongPending)
            {
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.SongPending);
                return false;
            }
            if (!_gsmtcService.CurrentIsPlaying || _gsmtcService.CurrentPlaybackStatus is SessionPlaybackStatus.Stopped or SessionPlaybackStatus.Changing)
            {
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.PlaybackNotPlaying);
                return false;
            }

            var processReason = HaloMusicLightProcessMatcher.Find(song.PlayerId, out process);
            if (processReason != HaloMusicLightStopReason.None || process is null)
            {
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, processReason);
                return false;
            }

            if (_device is null || !_device.IsConnected)
            {
                process.Dispose();
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.DeviceUnavailable);
                return false;
            }

            // 元数据可能相同；播放器提供曲目编号时还要核对它，不能跟到下一次播放。
            var snapshot = _gsmtcService.CurrentOhMyGoMusicStatus;
            if (snapshot != null && !OhMyGoMusicClient.MatchesSong(snapshot, song)) snapshot = null;
            bool IsCurrentTrack() => !_gsmtcService.IsCurrentSongPending &&
                ReferenceEquals(song, _gsmtcService.CurrentSongInfo) &&
                _gsmtcService.CurrentPlaybackStatus is not (SessionPlaybackStatus.Stopped or SessionPlaybackStatus.Changing) &&
                (snapshot is null || (_gsmtcService.CurrentOhMyGoMusicStatus is { } current &&
                    current.TrackId == snapshot.TrackId && current.InstanceId == snapshot.InstanceId));
            var device = _device;
            var connectionId = device.ConnectionId;
            if (connectionId is null)
            {
                process.Dispose();
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.DeviceUnavailable);
                return false;
            }
            var preview = _lightPreview;
            _currentTrack = IsCurrentTrack;
            var source = Settings.Rhythm.WindowColor;
            var colors = new HaloCoverTransition(Settings.Rhythm.Accent, preview.CurrentColor, _profiles.Confirmed.FollowCover,
                source == HaloWindowColor.None ? null : () => _windowPalette?.Read(source, song));
            session = new HaloMusicLightSession(
                process.Id,
                () => preview,
                _musicLightCaptureFactory,
                async token => await _gsmtcService.GetAlbumArtAccentColorsAsync(PaletteGeneratorType.CelebiQuantizer, true, token).ConfigureAwait(false),
                () => IsMusicLightProcessAlive(process),
                () => device.IsConnected && ReferenceEquals(device.ConnectionId, connectionId),
                IsCurrentTrack, true, _beatMuted ? Settings.Rhythm with { BeatEnabled = false } : Settings.Rhythm, colors);
            _musicLightSession = session;
            _musicLightSong = song;
            SetMusicLightStatusLocked(HaloMusicLightState.Starting, HaloMusicLightStopReason.None);
        }

        session.Start();
        _lightCleanup = ObserveMusicLightAsync(session, process);
        return true;
    }

    private async Task ObserveMusicLightAsync(HaloMusicLightSession session, Process process)
    {
        if (await session.FirstVerifiedFrame.ConfigureAwait(false))
        {
            lock (_sync)
            {
                if (ReferenceEquals(_musicLightSession, session) && !session.IsStopping && _musicLightStatus.State == HaloMusicLightState.Starting)
                    SetMusicLightStatusLocked(HaloMusicLightState.Active, HaloMusicLightStopReason.None);
            }
        }

        var reason = await session.Completion.ConfigureAwait(false);
        if (session.RestoreFailure is { } failure)
            _logger.LogWarning("花再律动恢复未确认，结束原因 {Reason}，恢复错误 {Detail}", failure.Trigger, failure.Detail);
        process.Dispose();
        session.Dispose();

        lock (_sync)
        {
            if (!ReferenceEquals(_musicLightSession, session)) return;
            var song = _musicLightSong;
            _musicLightSession = null;
            _musicLightSong = null;
            _currentTrack = null;
            FinishLight(song, reason);
        }
    }

    private void StopCurrentSongMusicLight(HaloMusicLightStopReason reason)
    {
        lock (_sync)
        {
            if (_musicLightSession is null || _musicLightSession.IsStopping) return;
            _musicLightSession.Stop(reason);
            // 恢复需要多条指令，完成前不开放面板读取和新会话。
            SetMusicLightStatusLocked(HaloMusicLightState.Stopping, reason);
        }
    }

    private void SetMusicLightStatusLocked(HaloMusicLightState state, HaloMusicLightStopReason reason)
    {
        var status = new HaloMusicLightStatus(state, reason);
        if (_musicLightStatus == status) return;
        _musicLightStatus = status;
        if (state == HaloMusicLightState.Active) _captureReported = false;
        if (state == HaloMusicLightState.Unavailable && !_captureReported && _started && Settings.Enable && !_locked &&
            reason is HaloMusicLightStopReason.CaptureFailed or HaloMusicLightStopReason.UnsupportedAudioFormat or
                HaloMusicLightStopReason.PlayerProcessNotFound or HaloMusicLightStopReason.MultiplePlayerProcesses)
        {
            _captureReported = true; // 成功取音前，切到下一首也不重复打扰。
            AttentionNeeded?.Invoke("未能获取播放器音频，灯光律动已暂停。请检查 Oh MyGo Music 或重试灯光。");
        }
        OnPropertyChanged(nameof(MusicLightStatus));
    }

    private static bool IsMusicLightProcessAlive(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }
    }

    internal string? SongKey => _gsmtcService.IsCurrentSongPending || _gsmtcService.CurrentSongInfo == SongInfoExtensions.Placeholder
        ? null : HaloScore.Key(_gsmtcService.CurrentSongInfo);
    internal object? SongIdentity => _gsmtcService.IsCurrentSongPending || _gsmtcService.CurrentSongInfo == SongInfoExtensions.Placeholder
        ? null : _gsmtcService.CurrentSongInfo;
    internal object? Cover => _gsmtcService.AlbumArtBytes;
    internal AppColor? ReadWindowColor(HaloWindowColor source) => _windowPalette?.Read(source, SongIdentity);
    internal async Task<AppColor?> ReadCoverAsync(CancellationToken token)
    {
        var colors = await _gsmtcService.GetAlbumArtAccentColorsAsync(PaletteGeneratorType.CelebiQuantizer, true, token);
        foreach (var color in colors) if (HaloScore.Usable(color)) return color;
        return null;
    }

    internal HaloScore? ReadScore(string key)
    {
        var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
        return values.TryGetValue(key, out var raw) ? HaloScore.Decode(raw as string) : null;
    }

    internal void StoreScore(string key, HaloScore? score)
    {
        if (key != SongKey) throw new InvalidOperationException();
        var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
        if (score == null) values.Remove(key);
        else values[key] = score.Encode();
    }

    internal HaloRehearsal? ReadRehearsal()
    {
        var song = _gsmtcService.CurrentSongInfo;
        var lyrics = _gsmtcService.CurrentLyricsData;
        if (song == SongInfoExtensions.Placeholder) return null;
        try
        {
            if (_gsmtcService.IsCurrentSongPending) return null;
            var duration = double.IsFinite(song.DurationMs) && song.DurationMs is > 0 and <= 86_400_000 ? (int)song.DurationMs : 0;
            var snapshot = HaloRehearsal.Capture(song, lyrics) ?? new HaloRehearsal(
                new() { Title = song.Title, Artist = song.Artist, DurationMs = duration }, new(), duration > 0 ? duration : 86_400_000, [], []);
            return ReferenceEquals(song, _gsmtcService.CurrentSongInfo) && ReferenceEquals(lyrics, _gsmtcService.CurrentLyricsData)
                ? snapshot : null;
        }
        catch (InvalidOperationException) { return null; } // 歌词正在更新，稍后重试。
    }

    internal object? ConnectionId { get { lock (_sync) return _device?.ConnectionId; } }
    internal string ReminderStatus
    {
        get
        {
            lock (_sync) return !IsDeviceConnected ? "未连接音响 · 实时读数仅供预览" : _locked ? "锁屏期间暂停提醒"
                : HasYielded || IsPreviewing ? "屏幕已让出或正在预览"
                : _display?.Home.NoticeReason ?? "等待时钟启动";
        }
    }
    internal string TargetStatus { get { lock (_sync) return _device?.Status ?? "离线 · 仅本机预览"; } }
    internal string[] Targets { get { lock (_sync) return _device?.Choices ?? []; } }
    internal void ChooseTarget(string path)
    {
        lock (_sync)
            if (_started && _musicLightSession == null && _device?.Choose(path) == true)
                _reconnectTimer?.Change(0, 3000);
    }

    internal bool IsCurrentLight(HaloAmbientLightSnapshot snapshot)
    {
        lock (_sync) return ReferenceEquals(snapshot.ConnectionId, _device?.ConnectionId);
    }

    public bool IsPreviewing
    {
        get { lock (_sync) return _engine?.IsPreviewing == true; }
    }

    public bool HasYielded
    {
        get { lock (_sync) return _engine?.HasYielded == true; }
    }

    internal Task<HaloAudioState?> ReadAudioAsync(CancellationToken token)
    {
        lock (_sync)
        {
            if (!_started || !Settings.Enable || _device is not { ConnectionId: { } connection } device ||
                _musicLightSession != null || _engine?.IsPreviewing == true || HasYielded)
                return Task.FromResult<HaloAudioState?>(null);
            return Task.Run(() =>
            {
                lock (_sync)
                {
                    if (!_started || !Settings.Enable || device != _device || _musicLightSession != null ||
                        _engine?.IsPreviewing == true || HasYielded || token.IsCancellationRequested) return null;
                    return device.ReadAudio(connection, token);
                }
            }, token);
        }
    }
    /// <summary>异步查询当前灯光状态。</summary>
    /// <returns>返回快照及确认、手动关灯、离线、预览、让控或读取失败状态。</returns>
    /// <exception cref="OperationCanceledException">操作在进入设备临界区前被取消。</exception>
    public Task<HaloAmbientLightResult> ReadAmbientLightAsync(CancellationToken cancellationToken = default) =>
        RunAmbientLightOperationAsync(controller => controller.Read(), cancellationToken);

    /// <summary>按已读取的快照修改一个氛围灯预设。</summary>
    /// <param name="expected">当前设备连接上最近一次查询返回的完整状态快照。</param>
    /// <param name="mode">六种效果之一，模式定义见 <see cref="HaloAmbientLightMode"/>。</param>
    /// <param name="rgb24">RGB 颜色，格式为 0xRRGGBB。</param>
    /// <param name="brightness">亮度，仅接受 20、40 或 60。</param>
    /// <returns>只有完整回读匹配目标时返回 Confirmed；状态过期、手动关灯、离线、让控和写入不确定均返回对应状态。</returns>
    /// <exception cref="OperationCanceledException">设备尚未写入，操作已取消。</exception>
    public Task<HaloAmbientLightResult> ApplyAmbientLightAsync(HaloAmbientLightSnapshot expected,
        HaloAmbientLightMode mode, uint rgb24, int brightness, CancellationToken cancellationToken = default) =>
        RunAmbientLightOperationAsync(controller => controller.Apply(expected, mode, rgb24, brightness), cancellationToken);

    // 保留调用兼容性，但 A106 独立电源未通过实测。拒绝而非排队或尝试预设替代。
    public Task<HaloAmbientLightResult> SetAmbientLightPowerAsync(HaloAmbientLightSnapshot expected,
        bool isOn, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new HaloAmbientLightResult(HaloAmbientLightStatus.InvalidRequest, null));
    }

    private Task<HaloAmbientLightResult> RunAmbientLightOperationAsync(
        Func<HaloAmbientLightController, HaloAmbientLightResult> operation, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        HaloPixelBarDevice? device;
        long generation;
        lock (_sync)
        {
            // 律动与手动面板互斥，不把旧草稿排队到恢复之后再写入。
            if (_musicLightSession is not null)
                return Task.FromResult(new HaloAmbientLightResult(HaloAmbientLightStatus.NeedsReread, null));
            if (!_started || !Settings.Enable || _device is null)
                return Task.FromResult(new HaloAmbientLightResult(HaloAmbientLightStatus.Offline, null));
            device = _device;
            generation = _deviceGeneration;
        }

        // 先固定设备代次，异步排队期间若重连或切换则丢弃请求。
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();
            lock (_sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!_started || !Settings.Enable || !ReferenceEquals(_device, device))
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.Offline, null);
                if (_deviceGeneration != generation)
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.NeedsReread, null);
                if (!device.IsConnected)
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.Offline, null);
                if (_musicLightSession is not null)
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.NeedsReread, null);
                if (_engine?.IsPreviewing == true)
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.PreviewActive, null);
                if (_profiles.Light != HaloControl.Ready || _profiles.Confirmed.MusicLight)
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.ControlYielded, null);

                try { return operation(new HaloAmbientLightController(device, Settings, cancellationToken)); }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Halo PixelBar ambient light operation failed.");
                    return new HaloAmbientLightResult(HaloAmbientLightStatus.WriteFailedOrUnknown, null);
                }
            }
        });
    }

    // 旧版短句仅在首次迁移时读取。
    internal static string? ReadClockPhrases()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            return values.TryGetValue(PhrasesKey, out var value) ? value as string : "";
        }
        catch (Exception) { return null; }
    }

    internal readonly record struct ClockMenuState(bool Visible, bool Next, bool Pin, bool Auto, bool Resume,
        object? Key, HaloRow? Row, int Target);

    internal ClockMenuState ClockActions
    {
        get
        {
            lock (_sync)
            {
                var board = _display?.Board;
                var visible = Settings.Enable && (Settings.ClockHome is { Enabled: true, IsValid: true } || board?.Row != null || HasYielded);
                if (!visible || _locked || _display == null || !IsDeviceConnected || IsPreviewing)
                    return new(visible, false, false, false, false, null, null, -1);
                return new(true, _display.CanRun(HaloClockAction.Next), _display.CanRun(HaloClockAction.Pin),
                    _display.CanRun(HaloClockAction.Auto), _display.CanRun(HaloClockAction.Resume),
                    board!.MenuKey, HasYielded ? null : board.Row, board.Target);
            }
        }
    }

    internal void RunClockAction(object? connection, HaloClockAction action, object? key = null, int? target = null) => Execute(() =>
    {
        if (connection == null || !ReferenceEquals(connection, ConnectionId)) return;
        if (!Settings.Enable || _display == null || !IsDeviceConnected || HaloDesktopStatus.IsLocked()) return;
        if (HasYielded || IsPreviewing || key != null && !ReferenceEquals(key, _display.Board.MenuKey)) return;
        if (target is int column)
        {
            _display.Board.Select(column);
            return;
        }
        if (action == HaloClockAction.Resume) return; // 恢复必须走带连接和动作校验的 RunScreenAction。
        _display.Run(action, Environment.TickCount64);
        SendCurrentLine(false);
    });

    internal bool PreviewSpectrum(object? connection, int style)
    {
        lock (_sync)
        {
            if (connection == null || !ReferenceEquals(connection, ConnectionId)) return false;
            if (!_started || !Settings.Enable || _display == null || _musicLightSession is not null ||
                HaloDesktopStatus.IsLocked()) return false;
            return _display.PreviewSpectrum(style, Environment.TickCount64);
        }
    }

    internal void StopPreview(object? connection) => Execute(() =>
    {
        if (connection == null || !ReferenceEquals(connection, ConnectionId)) return;
        if (_engine?.IsPreviewing == true && _engine.EndPreview()) SendCurrentLine(true);
    });

    public void Start()
    {
        lock (_sync)
        {
            if (_started) return;
            _started = true;
            // 默认通道跟随当前播放源，不能同时接收内置播放器的独立通道。
            IsActive = true;
            RefreshWindowPalette();
            _device = new HaloPixelBarDevice();
            _checkLockAt = 0;
            SyncPosition();
            _syncTimer = new Timer(_ => Execute(() =>
            {
                var now = Environment.TickCount64;
                if (_isPlaying) _localPositionMs += now - _lastTickCount;
                _lastTickCount = now;
                SendCurrentLine(false);
            }), null, Timeout.Infinite, Timeout.Infinite);
            _refreshInterval = Timeout.Infinite;
            _reconnectTimer = new Timer(_ => Execute(ConnectTarget), null,
                _profiles.Enabled || _unsavedControl != null ? 0 : Timeout.Infinite, 3000);
        }
    }

    private void SyncPosition()
    {
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        _isPlaying = _gsmtcService.CurrentIsPlaying;
    }

    // 在窗口通知线程选定来源，取音线程只读完整快照，不枚举 UI 集合或重新取色。
    private void RefreshWindowPalette() =>
        _windowPalette = HaloWindowPalette.Select(_settingsService.AppSettings.WindowBoundsRecords);

    public void Receive(LyricsWindowPaletteChangedMessage message) => RefreshWindowPalette();
    public void Receive(LyricsWindowStateChangedMessage message) => RefreshWindowPalette();
    public void Receive(LyricsWindowDisplayStateChangedMessage message) => RefreshWindowPalette();
    public void Receive(AlbumArtBytesChangedMessage message) => Execute(() => _musicLightSession?.CoverChanged());
    public void Receive(CurrentLyricsDataChangedMessage message) => Execute(() =>
    {
        _display?.SetLyrics(message.Value);
        SendCurrentLine(true);
    });

    public void Receive(CurrentSongInfoChangedMessage message) => Execute(() =>
    {
        _lightRetrySong = null;
        StopCurrentSongMusicLight(HaloMusicLightStopReason.SongChanged);
        _engine?.EndPreview();
        _display?.SetSong(message.Value);
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true);
    });

    public void Receive(CurrentIsPlayingChangedMessage message) => Execute(() =>
    {
        if (_isPlaying != message.Value) _engine?.EndPreview();
        _isPlaying = message.Value;
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastTickCount = Environment.TickCount64;
        _lastReportedPositionMs = _localPositionMs;
        if (_isPlaying && Settings.ScreenFollowPlayback) _display?.Reset();
        SendCurrentLine(true);
    });

    public void Receive(CurrentMediaSourceProviderChangedMessage message) => Execute(() =>
    {
        _lightRetrySong = null;
        StopCurrentSongMusicLight(HaloMusicLightStopReason.SourceChanged);
        // 播放源或时间偏移换了，之前的行选择不再可信，按当前位置重新选行。
        if (Settings.ScreenFollowPlayback)
        {
            _display?.Home.ResetWaiting();
            _display?.Reset();
        }
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true);
    });

    public void Receive(CurrentPositionChangedMessage message) => Execute(() =>
    {
        var positionMs = message.Value.TotalMilliseconds;
        // 外部播放器只上报进度：只有相对上一次上报明显后退才算可信回拖；
        // 其余差异只是本地插值超前/落后，对齐时钟即可，不能触发整行动画重播。
        var rewound = HaloSyncPolicy.IsCredibleRewind(_isPlaying, _lastReportedPositionMs, positionMs);
        if (rewound || Math.Abs(positionMs - _localPositionMs) > 1500)
        {
            _musicLightSession?.Seek();
            if (Settings.ScreenFollowPlayback)
            {
                _display?.Board.Seek();
                _display?.Home.InterruptNotice();
            }
        }
        _lastReportedPositionMs = positionMs;
        if (!HaloSyncPolicy.NeedsClockCorrection(_isPlaying, rewound, _localPositionMs, positionMs)) return;
        _localPositionMs = positionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true, rewound);
    });

    private void RefreshCadence()
    {
        var interval = HaloSyncPolicy.RefreshInterval(_started && Settings.Enable && _display != null && IsDeviceConnected,
            Settings.ScreenFollowPlayback && !_locked && !HasYielded, _isPlaying, IsPreviewing);
        if (interval == _refreshInterval) return;
        _refreshInterval = interval;
        _syncTimer?.Change(interval, interval);
    }
    private void SendCurrentLine(bool force, bool rewind = false)
    {
        if (!Settings.Enable || _display == null || !IsDeviceConnected) return;
        var positionMs = _localPositionMs + (_gsmtcService.CurrentMediaSourceProviderInfo?.PositionOffset ?? 0);
        var now = Environment.TickCount64;
        if (now >= _checkLockAt)
        {
            _locked = HaloDesktopStatus.IsLocked();
            _checkLockAt = now + 500;
        }
        var local = DateTime.Now;
        var home = _display.Home;
        var clock = Settings.ClockHome;
        bool allowed = !_locked && !HasYielded && !IsPreviewing && clock.IsValid;
        var period = clock.At(local.TimeOfDay);
        var scene = allowed ? _display.SamplingScene(local, positionMs, _isPlaying, rewind) : null;
        var board = _display.Board;
        var theme = scene is { } source ? board.Sources(source) : null;
        if (scene is HaloScene.Day or HaloScene.Night) theme ??= period;
        home.Computer = theme?.Computer == true && (theme.Selected(1) || theme.Selected(2)) ? _desktop.Sample(now) : null;
        if (theme != null)
        {
            if (theme.Selected(3) || theme.Selected(9) || theme.Selected(10)) _ = Desk.RefreshAsync(now);
            home.Desk = Desk.Snapshot(local, now, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), theme.Desk,
                HaloDesktopStatus.Battery, theme);
        }
        else home.Desk = default;

        // 唱词期间新事件可以等到下个空档。常驻组件不依赖提醒开关，内置钟本身不叠字。
        bool reminders = allowed && period.Reminders && (clock.Enabled || _isPlaying && Settings.ScreenFollowPlayback);
        if (reminders || scene is { } visible && board.ReadsHerdr(visible)) _herdr ??= new HaloHerdrFeed();
        else StopHerdr();
        home.UpdateWaiting(_herdr?.Poll(now), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), now, reminders);
        _display.Update(positionMs, now, _isPlaying, force, rewind, local, _locked);
        TrackScreen();
        UpdateContinuousLight(now);
    }

    private void StopHerdr()
    {
        _herdr?.Dispose();
        _herdr = null;
    }
    private void Execute(Action action)
    {
        lock (_sync)
        {
            if (!_started) return;
            try { action(); }
            catch (Exception exception) { _logger.LogError(exception, "Halo PixelBar operation failed."); }
            finally { RefreshCadence(); }
        }
    }

    private void StopDevice()
    {
        _deviceGeneration++;
        _syncTimer?.Dispose();
        _syncTimer = null;
        _reconnectTimer?.Dispose();
        _reconnectTimer = null;
        StopHerdr();
        _display = null;
        _engine?.Dispose();
        _engine = null;
        _device?.Dispose();
        _device = null;
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (!_started) return;
            _started = false;
            if (_device?.IsConnected == true) TrackDuplicateKeys();
            ReleaseScreen();
            IsActive = false;
            if (_musicLightSession != null)
            {
                StopCurrentSongMusicLight(HaloMusicLightStopReason.ServiceStopped);
                // 最后一帧退出后由 ObserveMusicLightAsync 在同一连接上恢复原灯效，再关闭设备。
            }
            else
            {
                ReleaseLight();
                StopDevice();
            }
        }
    }

    public void Dispose()
    {
        Stop();
        Task? cleanup;
        lock (_sync) cleanup = _lightCleanup;
        // 退出入口随后立即结束进程，等待整段恢复而不只是采音结束。
        if (cleanup != null && !cleanup.Wait(TimeSpan.FromSeconds(5)))
            _logger.LogWarning("Halo PixelBar music light restoration did not finish before exit timeout.");
    }
}
