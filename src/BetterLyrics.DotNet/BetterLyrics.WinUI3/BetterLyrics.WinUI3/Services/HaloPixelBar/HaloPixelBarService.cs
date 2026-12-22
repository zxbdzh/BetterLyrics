using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Implementations.Services.GsmtcService;
using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Messages.Playback;
using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed class HaloPixelBarService : ObservableRecipient, IDisposable,
    IRecipient<CurrentPositionChangedMessage>,
    IRecipient<CurrentLyricsDataChangedMessage>,
    IRecipient<CurrentSongInfoChangedMessage>,
    IRecipient<CurrentIsPlayingChangedMessage>,
    IRecipient<CurrentMediaSourceProviderChangedMessage>
{
    private readonly object _sync = new();
    private readonly IGsmtcService _gsmtcService;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<HaloPixelBarService> _logger;
    private HaloPixelBarDevice? _device;
    private long _deviceGeneration;
    private DisplayEngine? _engine;
    private Timer? _syncTimer;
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

    internal bool SaveDesk(HaloDeskOptions options)
    {
        if (!options.Valid()) return false;
        try { Windows.Storage.ApplicationData.Current.LocalSettings.Values["HaloDesk"] = options.Encode(); }
        catch (Exception) { return false; }
        Desk.Configure(options);
        return true;
    }
    private const string PhrasesKey = "HaloClockPhrases";
    private double _localPositionMs;
    // 记录上一次上报的播放位置，用来区分真正的回拖和本地插值超前后的普通校时。
    private double _lastReportedPositionMs = -1;
    private long _lastTickCount;
    private bool _isPlaying;
    private bool _started;
    private bool _updatingSettings;
    private readonly IHaloAudioCaptureFactory _musicLightCaptureFactory = new WasapiProcessAudioCaptureFactory();
    private HaloMusicLightSession? _musicLightSession;
    private SongInfo? _musicLightSong;
    private long _musicLightGeneration;
    private HaloMusicLightStatus _musicLightStatus = new(HaloMusicLightState.Off, HaloMusicLightStopReason.None);

    private HaloPixelBarSettings Settings => _settingsService.AppSettings.HaloPixelBarSettings;

    public HaloPixelBarService(IGsmtcService gsmtcService, ISettingsService settingsService,
        ILogger<HaloPixelBarService> logger)
    {
        _gsmtcService = gsmtcService;
        _settingsService = settingsService;
        _logger = logger;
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

    /// <summary>启动当前正在播放的 Oh MyGo Music 单曲灯光跟随会话。</summary>
    /// <returns>通过输入、唯一播放器进程、播放状态和设备状态检查后返回 true，并将状态设为 Starting。</returns>
    /// <remarks>准入失败返回 false，并通过 <see cref="MusicLightStatus"/> 报告原因。已有会话时返回 false 并保留其状态。采集限制为播放器进程树，异步检查格式或灯状态不支持时结束会话。</remarks>
    public bool StartCurrentSongMusicLight()
    {
        HaloMusicLightSession session;
        Process? process;
        SongInfo song;
        long generation;

        lock (_sync)
        {
            if (!_started || !Settings.Enable)
            {
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.SettingsDisabled);
                return false;
            }

            if (_musicLightSession is not null) return false;
            if (_engine?.IsPreviewing == true || _engine?.HasYielded == true)
            {
                var reason = _engine.HasYielded ? HaloMusicLightStopReason.ControlYielded : HaloMusicLightStopReason.PreviewActive;
                SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, reason);
                return false;
            }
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
            if (!_gsmtcService.CurrentIsPlaying || _gsmtcService.CurrentPlaybackStatus == SessionPlaybackStatus.Stopped)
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
                _gsmtcService.CurrentPlaybackStatus != SessionPlaybackStatus.Stopped &&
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
            generation = ++_musicLightGeneration;
            session = new HaloMusicLightSession(
                process.Id,
                () => CreateMusicLightPreview(device, generation, connectionId, IsCurrentTrack),
                _musicLightCaptureFactory,
                async token => await _gsmtcService.GetAlbumArtAccentColorsAsync(PaletteGeneratorType.CelebiQuantizer, true, token).ConfigureAwait(false),
                () => IsMusicLightProcessAlive(process),
                () => device.IsConnected && ReferenceEquals(device.ConnectionId, connectionId),
                IsCurrentTrack, Settings.SmoothMusicLight, Settings.Rhythm);
            _musicLightSession = session;
            _musicLightSong = song;
            SetMusicLightStatusLocked(HaloMusicLightState.Starting, HaloMusicLightStopReason.None);
        }

        session.Start();
        _ = ObserveMusicLightAsync(session, process);
        return true;
    }

    /// <summary>暂停灯光跟随并恢复进入会话前的呼吸灯设置，保留当前单曲会话供恢复。</summary>
    private void PauseCurrentSongMusicLight()
    {
        lock (_sync)
        {
            if (_musicLightSession is null || _musicLightSession.IsStopping) return;
            _musicLightSession.Pause();
            SetMusicLightStatusLocked(HaloMusicLightState.Paused, HaloMusicLightStopReason.None);
        }
    }

    /// <summary>在同一单曲仍播放时恢复灯光跟随。</summary>
    private void ResumeCurrentSongMusicLight()
    {
        lock (_sync)
        {
            if (_musicLightSession is null || _musicLightSession.IsStopping) return;
            if (!_gsmtcService.CurrentIsPlaying || _gsmtcService.IsCurrentSongPending ||
                !ReferenceEquals(_musicLightSong, _gsmtcService.CurrentSongInfo)) return;
            _musicLightSession.Resume();
            SetMusicLightStatusLocked(HaloMusicLightState.Active, HaloMusicLightStopReason.None);
        }
    }

    /// <summary>结束当前单曲会话并恢复进入会话前的灯光配置。</summary>
    public void StopCurrentSongMusicLight() => StopCurrentSongMusicLight(HaloMusicLightStopReason.UserStopped);

    private HaloLightPreview? CreateMusicLightPreview(
        HaloPixelBarDevice device, long generation, object connectionId, Func<bool> isCurrentTrack)
    {
        lock (_sync)
        {
            if (!_started || !Settings.Enable || !ReferenceEquals(_device, device) ||
                generation != _musicLightGeneration || !ReferenceEquals(device.ConnectionId, connectionId))
                return null;

            HaloLightPreview? preview = null;
            bool CanUseConnection() => ReferenceEquals(_device, device) && generation == _musicLightGeneration &&
                ReferenceEquals(device.ConnectionId, connectionId);
            bool CanWrite() => CanUseConnection() && (preview?.IsRestoring == true ||
                (_started && Settings.Enable && _gsmtcService.CurrentIsPlaying && isCurrentTrack() &&
                 _musicLightSession is { IsStopping: false, IsPaused: false }));

            byte[] Read()
            {
                lock (_sync)
                {
                    if (!CanUseConnection() || (!(_started && Settings.Enable) && preview?.IsRestoring != true))
                        throw new IOException("花再设备已断开或灯光控制权已失效。");
                    var report = device.ReadAmbientLight(out var actualConnectionId);
                    if (actualConnectionId is null || !ReferenceEquals(actualConnectionId, connectionId))
                        throw new IOException("花再设备连接已更换，灯光状态无法确认。");
                    if (report is null) throw new IOException("未收到匹配的花再灯光回复。");
                    return HaloAmbientLightProtocol.ParseReport(report, actualConnectionId)?.CopyConfiguration()
                        ?? throw new IOException("花再灯光回包无效。");
                }
            }

            void Write(byte[] packet)
            {
                lock (_sync)
                {
                    // 暂停或停止只放行原配置恢复，积压的动态帧在设备锁内再次拦截。
                    if (!CanWrite()) throw new OperationCanceledException();
                    if (device.Write(packet, connectionId, CanWrite) != true)
                        throw new IOException($"花再灯效 {packet[7]} 写入失败或设备连接失效。");
                }
            }

            preview = HaloLightPreview.ForCurrentSong(Read, Write, static () => Environment.TickCount64);
            return preview;
        }
    }

    private async Task ObserveMusicLightAsync(HaloMusicLightSession session, Process process)
    {
        var started = await session.Ready.ConfigureAwait(false);
        if (started)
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
            _musicLightSession = null;
            _musicLightSong = null;
            _musicLightGeneration++;
            SetMusicLightStatusLocked(started || reason == HaloMusicLightStopReason.UserStopped
                ? HaloMusicLightState.Off : HaloMusicLightState.Unavailable, reason);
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

    private async Task StopDeviceAfterMusicLightAsync(HaloMusicLightSession session, HaloPixelBarDevice? device)
    {
        await session.Completion.ConfigureAwait(false);
        lock (_sync)
        {
            if (!_started || !Settings.Enable)
            {
                if (device is null || ReferenceEquals(_device, device)) StopDevice();
            }
        }
    }

    private void SetMusicLightStatusLocked(HaloMusicLightState state, HaloMusicLightStopReason reason)
    {
        var status = new HaloMusicLightStatus(state, reason);
        if (_musicLightStatus == status) return;
        _musicLightStatus = status;
        OnPropertyChanged(nameof(MusicLightStatus));
    }

    private static bool IsMusicLightProcessAlive(Process process)
    {
        try { return !process.HasExited; }
        catch { return false; }
    }

    internal string? SongKey => _gsmtcService.IsCurrentSongPending || _gsmtcService.CurrentSongInfo == SongInfoExtensions.Placeholder
        ? null : HaloScore.Key(_gsmtcService.CurrentSongInfo);
    internal object? SongIdentity => _gsmtcService.IsCurrentSongPending ? null : _gsmtcService.CurrentSongInfo;
    internal object? Cover => _gsmtcService.AlbumArtBytes;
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
            var snapshot = HaloRehearsal.Capture(song, lyrics);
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
                : HasYielded || IsPreviewing ? "屏幕已让出或正在预览" : Settings.ClockHome is not { Enabled: true, IsValid: true } ? "自定义时钟未启用"
                : _display?.Home.NoticeReason ?? "等待时钟启动";
        }
    }
    internal string TargetStatus { get { lock (_sync) return _device?.Status ?? "离线 · 仅本机预览"; } }
    internal string[] Targets { get { lock (_sync) return _device?.Choices ?? []; } }
    internal void ChooseTarget(string path)
    {
        lock (_sync)
            if (_started && Settings.Enable && _musicLightSession == null) _device?.Choose(path);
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
                if (_engine?.HasYielded == true)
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

    // 本机设置在应用导出的 LocalFolder 之外，短句不进入 JSON、备份包或日志。
    internal static string? ReadClockPhrases()
    {
        try
        {
            var values = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
            return values.TryGetValue(PhrasesKey, out var value) ? value as string : "";
        }
        catch (Exception) { return null; }
    }

    internal bool SaveClock(HaloClockSettings clock, string phrases)
    {
        if (!clock.IsValid || phrases.Length > HaloClockHome.MaxPhraseLength) return false;
        var lines = HaloClockHome.Lines(phrases);
        if (Array.Exists(lines, line => !HaloClockHome.Fits(line))) return false;
        try { Windows.Storage.ApplicationData.Current.LocalSettings.Values[PhrasesKey] = phrases; }
        catch (Exception) { return false; }
        lock (_sync)
        {
            _display?.Home.SetPhrases(lines);
            Settings.ClockHome = clock;
            return true;
        }
    }

    internal (bool Visible, bool Next, bool Pin, bool Auto, bool Resume) ClockActions
    {
        get
        {
            lock (_sync)
            {
                var visible = Settings.Enable && (Settings.ClockHome is { Enabled: true, IsValid: true } || HasYielded);
                if (!visible || _locked || _display == null || !IsDeviceConnected)
                    return (visible, false, false, false, false);
                return (true, _display.CanRun(HaloClockAction.Next), _display.CanRun(HaloClockAction.Pin),
                    _display.CanRun(HaloClockAction.Auto), _display.CanRun(HaloClockAction.Resume));
            }
        }
    }

    internal void RunClockAction(HaloClockAction action) => Execute(() =>
    {
        if (!Settings.Enable || _display == null || !IsDeviceConnected || HaloDesktopStatus.IsLocked()) return;
        _display.Run(action, Environment.TickCount64);
        SendCurrentLine(false);
    });

    public bool PreviewSpectrum(int style)
    {
        lock (_sync)
        {
            if (!_started || !Settings.Enable || _display == null || _musicLightSession is not null ||
                HaloDesktopStatus.IsLocked()) return false;
            return _display.PreviewSpectrum(style, Environment.TickCount64);
        }
    }

    public void StopPreview() => Execute(() =>
    {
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
            Settings.PropertyChanged += OnSettingsChanged;
            ApplySettings(null);
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        // 显示定时器直接读取新秒数；重置播放状态会丢失暂停起点，或让当前歌词重新打字。
        // 律动模式由每次手动开始时读取，不重新启动当前歌曲或灯光会话。
        if (args.PropertyName is nameof(HaloPixelBarSettings.PauseReturnSeconds) or
            nameof(HaloPixelBarSettings.SmoothMusicLight) or nameof(HaloPixelBarSettings.Rhythm)) return;
        lock (_sync)
        {
            if (!_started || _updatingSettings) return;
            ApplySettings(args.PropertyName);
        }
    }

    private void ApplySettings(string? propertyName)
    {
        _updatingSettings = true;
        try
        {
            // 款式变更只允许更新当前时钟，不能重置歌词、倒数或暂停保留状态。
            if (propertyName == nameof(HaloPixelBarSettings.ClockStyle))
            {
                var device = _device;
                var engine = _engine;
                var generation = _deviceGeneration;
                engine?.UpdateSettings(Settings);
                if (device is not null && engine is not null)
                    _ = Task.Run(() => Execute(() =>
                    {
                        if (ReferenceEquals(_device, device) && _deviceGeneration == generation)
                            engine.ApplyClockStyle();
                    }));
                return;
            }

            if (Settings.AutoScroll && Settings.AlternateSplit)
            {
                if (propertyName == nameof(HaloPixelBarSettings.AutoScroll))
                    Settings.AlternateSplit = false;
                else
                    Settings.AutoScroll = false;
            }

            if (!Settings.Enable)
            {
                if (_musicLightSession is { } session)
                {
                    StopCurrentSongMusicLight(HaloMusicLightStopReason.SettingsDisabled);
                    _ = StopDeviceAfterMusicLightAsync(session, _device);
                }
                else
                {
                    StopDevice();
                }
                return;
            }
            if (_device == null)
            {
                StartDevice();
                return;
            }
            _engine?.UpdateSettings(Settings);
            // 改首页不打断歌词和暂停留词，下一次时钟刷新再应用草稿。
            if (propertyName == nameof(HaloPixelBarSettings.ClockHome))
            {
                _display?.Home.Auto();
                return;
            }
            _display?.Reset();
            SendCurrentLine(true);
        }
        finally
        {
            _updatingSettings = false;
        }
    }

    private void StartDevice()
    {
        _deviceGeneration++;
        _device = new HaloPixelBarDevice();
        _engine = new DisplayEngine(_device, Settings);
        _display = new HaloPlaybackDisplay(_engine, Settings);
        _display.Home.SetPhrases(HaloClockHome.Lines(ReadClockPhrases() ?? ""));
        _checkLockAt = 0;
        _device.Open();
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        _isPlaying = _gsmtcService.CurrentIsPlaying;
        _display.SetSong(_gsmtcService.CurrentSongInfo);
        _display.SetLyrics(_gsmtcService.CurrentLyricsData);
        SendCurrentLine(true);

        _syncTimer = new Timer(_ => Execute(() =>
        {
            if (_device == null) return;
            var now = Environment.TickCount64;
            if (_isPlaying) _localPositionMs += now - _lastTickCount;
            _lastTickCount = now;
            SendCurrentLine(false);
        }), null, 100, 100);

        _reconnectTimer = new Timer(_ => Execute(() =>
        {
            if (_musicLightSession != null || _device is not { IsConnected: false }) return;
            _engine?.BeforeReconnect();
            if (!_device.Open()) return;
            _deviceGeneration++;
            _display?.Home.ResetWaiting();
            _display?.Reset();
            _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
            _lastReportedPositionMs = _localPositionMs;
            _lastTickCount = Environment.TickCount64;
            SendCurrentLine(true);
        }), null, 3000, 3000);
    }

    public void Receive(CurrentLyricsDataChangedMessage message) => Execute(() =>
    {
        _display?.SetLyrics(message.Value);
        SendCurrentLine(true);
    });

    public void Receive(CurrentSongInfoChangedMessage message) => Execute(() =>
    {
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
        if (_musicLightSession is not null)
        {
            if (message.Value)
            {
                ResumeCurrentSongMusicLight();
            }
            else if (_gsmtcService.CurrentPlaybackStatus == SessionPlaybackStatus.Stopped ||
                     _gsmtcService.CurrentSongInfo == SongInfoExtensions.Placeholder ||
                     _musicLightSong is { DurationMs: > 0 } song &&
                     _gsmtcService.CurrentPosition.TotalMilliseconds >= song.DurationMs - 500)
            {
                StopCurrentSongMusicLight(HaloMusicLightStopReason.PlaybackEnded);
            }
            else
            {
                PauseCurrentSongMusicLight();
            }
        }
        if (_isPlaying != message.Value) _engine?.EndPreview();
        _isPlaying = message.Value;
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastTickCount = Environment.TickCount64;
        _lastReportedPositionMs = _localPositionMs;
        if (_isPlaying) _display?.Reset();
        SendCurrentLine(true);
    });

    public void Receive(CurrentMediaSourceProviderChangedMessage message) => Execute(() =>
    {
        StopCurrentSongMusicLight(HaloMusicLightStopReason.SourceChanged);
        // 播放源或时间偏移换了，之前的行选择不再可信，按当前位置重新选行。
        _display?.Home.ResetWaiting();
        _display?.Reset();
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
        if (rewound && _musicLightSong is { } song &&
            HaloSyncPolicy.IsEndToStart(_lastReportedPositionMs, positionMs, song.DurationMs))
            StopCurrentSongMusicLight(HaloMusicLightStopReason.PlaybackEnded);
        _lastReportedPositionMs = positionMs;
        if (!HaloSyncPolicy.NeedsClockCorrection(_isPlaying, rewound, _localPositionMs, positionMs)) return;
        _localPositionMs = positionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true, rewound);
    });

    private void SendCurrentLine(bool force, bool rewind = false)
    {
        if (!Settings.Enable || _display == null) return;
        var positionMs = _localPositionMs + (_gsmtcService.CurrentMediaSourceProviderInfo?.PositionOffset ?? 0);
        var now = Environment.TickCount64;
        if (now >= _checkLockAt)
        {
            _locked = HaloDesktopStatus.IsLocked();
            _checkLockAt = now + 500;
        }
        var local = DateTime.Now;
        var home = _display.Home;
        var needComputer = !_locked && !_isPlaying && !HasYielded && IsDeviceConnected &&
            Settings.ClockHome is { Enabled: true, IsValid: true } clock &&
            (home.Pinned ? home.NeedsComputer : clock.At(local.TimeOfDay).Computer);
        home.Computer = needComputer ? _desktop.Sample(now) : null;
        if (!_locked && !_isPlaying && !HasYielded && IsDeviceConnected &&
            Settings.ClockHome is { Enabled: true, IsValid: true } selected)
        {
            var info = home.Pinned ? home.NeedsDesk : selected.At(local.TimeOfDay).Desk;
            if (info) _ = Desk.RefreshAsync(now);
            home.Desk = Desk.Snapshot(local, now, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), info, HaloDesktopStatus.Battery);
        }
        else home.Desk = default;
        var reminders = !_locked && !HasYielded && IsDeviceConnected &&
            Settings.ClockHome is { Enabled: true, IsValid: true } current && current.At(local.TimeOfDay).Reminders;
        if (reminders) _herdr ??= new HaloHerdrFeed();
        else _herdr = null;
        home.UpdateWaiting(_herdr?.Poll(now), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), now, reminders);
        _display.Update(positionMs, now, _isPlaying, force, rewind, local, _locked);
    }

    private void Execute(Action action)
    {
        lock (_sync)
        {
            if (!_started) return;
            try { action(); }
            catch (Exception exception) { _logger.LogError(exception, "Halo PixelBar operation failed."); }
        }
    }

    private void StopDevice()
    {
        _deviceGeneration++;
        _syncTimer?.Dispose();
        _syncTimer = null;
        _reconnectTimer?.Dispose();
        _reconnectTimer = null;
        _herdr = null;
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
            Settings.PropertyChanged -= OnSettingsChanged;
            IsActive = false;
            if (_musicLightSession is { } session)
            {
                var device = _device;
                StopCurrentSongMusicLight(HaloMusicLightStopReason.ServiceStopped);
                // 退出只等灯光会话，不能把回钟留给进程结束前未必能运行的续体。USB 仍留给灯光恢复。
                _engine?.Dispose();
                _ = StopDeviceAfterMusicLightAsync(session, device);
            }
            else
            {
                StopDevice();
            }
        }
    }

    public void Dispose()
    {
        HaloMusicLightSession? session;
        lock (_sync) session = _musicLightSession;
        Stop();
        // 退出入口随后立即结束进程，锁外有界等待灯光恢复，后台续体不捕获 UI 上下文。
        if (session is not null && !session.Completion.Wait(TimeSpan.FromSeconds(5)))
            _logger.LogWarning("Halo PixelBar music light restoration did not finish before exit timeout.");
    }
}
