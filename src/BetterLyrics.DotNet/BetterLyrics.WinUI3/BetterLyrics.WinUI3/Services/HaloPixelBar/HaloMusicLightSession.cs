using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Domain;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public enum HaloMusicLightState
{
    Off,
    Starting,
    Active,
    Paused,
    Stopping,
    Unavailable
}

public enum HaloMusicLightStopReason
{
    None,
    UserStopped,
    PlaybackEnded,
    PlaybackNotPlaying,
    SongPending,
    SongChanged,
    SourceChanged,
    PlayerExited,
    DeviceUnavailable,
    UnsupportedPlayer,
    PlayerProcessNotFound,
    MultiplePlayerProcesses,
    UnsupportedAudioFormat,
    UnsupportedLightState,
    LightNotConfirmed,
    ManualLightChanged,
    CaptureFailed,
    RestoreFailed,
    SettingsDisabled,
    ServiceStopped,
    PreviewActive,
    ControlYielded
}

public readonly record struct HaloMusicLightStatus(
    HaloMusicLightState State,
    HaloMusicLightStopReason Reason);

internal interface IHaloAudioCapture : IDisposable
{
    int SampleRate { get; }
    event Action<ReadOnlyMemory<float>, long>? SamplesAvailable;
    event Action<Exception?>? Stopped;
    void Start();
    void Stop();
}

internal interface IHaloAudioCaptureFactory
{
    Task<IHaloAudioCapture> CreateAsync(int processId, CancellationToken token);
}

internal sealed class HaloMusicLightCaptureException(HaloMusicLightStopReason reason) : Exception
{
    internal HaloMusicLightStopReason Reason { get; } = reason;
}

internal sealed record HaloWindowPalette(BetterLyrics.Core.Models.NowPlayingPalette Palette)
{
    internal static HaloWindowPalette? Select(IEnumerable<LyricsWindowStatus>? windows)
    {
        if (windows == null) return null;
        LyricsWindowStatus? selected = null;
        var best = -1;
        foreach (var window in windows)
        {
            if (window.WindowState == BetterLyrics.Core.Enums.LyricsWindowState.Closed) continue;
            // 先可见、再默认，同优先级按设置列表顺序，避免多窗口轮流抢色。
            var visible = window.WindowState == BetterLyrics.Core.Enums.LyricsWindowState.Opened && !window.IsMinimized;
            var priority = (visible ? 2 : 0) + (window.IsDefault ? 1 : 0);
            if (priority <= best) continue;
            selected = window;
            best = priority;
        }
        return selected == null ? null : new(selected.WindowPalette);
    }

    internal AppColor? Read(HaloWindowColor source, object? song)
    {
        if (song == null || !ReferenceEquals(song, Palette.SourceSong)) return null;
        var color = source switch
        {
            HaloWindowColor.Theme => Palette.AccentColor1,
            HaloWindowColor.PlayedLyrics => Palette.PlayedCurrentLineFillColor,
            HaloWindowColor.Spectrum => Palette.SpectrumColor,
            _ => default
        };
        // 白色和灰色是合法字色；透明和纯黑无法作为律动底色。
        return color.A == 0 || (color.R | color.G | color.B) == 0 ? null : color;
    }
}

// 由分析线程按取音时间选色，封面任务不能阻塞起音，也不能把上一首迟到的结果交给新会话。
internal sealed class HaloCoverTransition(AppColor fallback, AppColor? previous, bool follow,
    Func<AppColor?>? windowColor = null)
{
    private long? _started;
    private long _fadeAt;
    private AppColor _from = follow ? previous ?? fallback : fallback;
    private AppColor _to = follow ? previous ?? fallback : fallback;
    private AppColor? _cover;
    public bool Waiting => follow && windowColor == null && _cover == null;

    public void Supply(IReadOnlyList<AppColor>? palette)
    {
        if (!Waiting || palette == null) return;
        foreach (var c in palette)
        {
            var peak = Math.Max(c.R, Math.Max(c.G, c.B));
            if (c.A == 0 || peak < 32 || peak - Math.Min(c.R, Math.Min(c.G, c.B)) < 16) continue;
            _cover = c;
            break;
        }
    }

    public AppColor At(long now)
    {
        _started ??= now;
        var target = windowColor?.Invoke() ?? _cover ?? (now - _started >= 2000 ? fallback : _to);
        var current = HaloScore.Blend(_from, _to, (now - _fadeAt) / 2000d);
        if (target != _to)
        {
            _from = current;
            _to = target;
            _fadeAt = now;
        }
        return current;
    }
}

internal sealed class HaloMusicLightSession : IDisposable
{
    private const int SampleRate = 44100;
    private const int ChannelCount = 2;
    private readonly int _processId;
    private readonly bool _smooth;
    private readonly int _beatSpacingMs;
    private readonly HaloCoverTransition? _colors;
    private readonly HaloRhythmSettings? _rhythm;
    private readonly Func<HaloLightPreview?> _createPreview;
    private readonly IHaloAudioCaptureFactory _captureFactory;
    private readonly Func<CancellationToken, Task<IReadOnlyList<AppColor>?>> _getAlbumColors;
    private readonly Func<bool> _isSourceAlive;
    private readonly Func<bool> _isDeviceAlive;
    private readonly Func<bool> _isTrackCurrent;
    private readonly Channel<HaloAudioChunk> _audio =
        Channel.CreateBounded<HaloAudioChunk>(new BoundedChannelOptions(32)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    // 容纳底色、一次提亮和回落、一次核对及暂停/恢复。满时宁可结束，也不能挤掉回落或暂停。
    private readonly Channel<HaloLightCommand> _commands =
        Channel.CreateBounded<HaloLightCommand>(new BoundedChannelOptions(6)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });
    // 重拍的音频侧只保留最新底光和最新拍点。控制命令仍严格按序。
    private readonly object _beatFrames = new();
    private HaloLightCommand? _beatBase, _beatPulse, _latestAmbient;
    private bool _beatWakeQueued;
    private readonly CancellationTokenSource _stop = new();
    private readonly TaskCompletionSource<bool> _previewReady =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<HaloMusicLightStopReason> _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _firstFrame =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource<bool> _ready =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _lifecycle = new();
    private Task? _runTask;
    private int _stopReason;
    private int _paused;
    private int _previewReadyFlag;
    private int _verifyPending;
    private long _epoch;
    private long _lastAudioAt;
    private int _coverChanged = 1;
    private int _disposed;

    internal HaloMusicLightSession(
        int processId,
        Func<HaloLightPreview?> createPreview,
        IHaloAudioCaptureFactory captureFactory,
        Func<CancellationToken, Task<IReadOnlyList<AppColor>?>> getAlbumColors,
        Func<bool> isSourceAlive,
        Func<bool> isDeviceAlive,
        Func<bool> isTrackCurrent,
        bool smooth = false, HaloRhythmSettings? rhythm = null, HaloCoverTransition? colors = null)
    {
        _processId = processId;
        _smooth = smooth;
        _beatSpacingMs = smooth && rhythm is { BeatEnabled: true } ? HaloMusicLight.GetBeatSpacingMs(rhythm.BeatDensity) : 0;
        _colors = colors;
        _rhythm = rhythm;
        _createPreview = createPreview;
        _captureFactory = captureFactory;
        _getAlbumColors = getAlbumColors;
        _isSourceAlive = isSourceAlive;
        _isDeviceAlive = isDeviceAlive;
        _isTrackCurrent = isTrackCurrent;
    }

    internal Task<HaloMusicLightStopReason> Completion => _completion.Task;
    internal (HaloMusicLightStopReason Trigger, string Detail)? RestoreFailure { get; private set; }
    internal Task<bool> Ready => _ready.Task;
    internal Task<bool> FirstVerifiedFrame => _firstFrame.Task;
    internal bool IsStopping => Volatile.Read(ref _stopReason) != 0;
    internal bool IsPaused => Volatile.Read(ref _paused) != 0;
    internal bool AcceptsAudio => !IsStopping && !IsPaused && Volatile.Read(ref _previewReadyFlag) != 0;

    internal void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            _runTask ??= Task.Run(RunAsync);
        }
    }

    internal void Pause()
    {
        lock (_lifecycle)
        {
            if (IsStopping || Interlocked.Exchange(ref _paused, 1) != 0) return;
            Volatile.Write(ref _previewReadyFlag, 0);
            Interlocked.Increment(ref _epoch);
            QueueCommand(new(HaloLightCommandKind.Pause));
        }
    }

    internal void Resume()
    {
        lock (_lifecycle)
        {
            if (IsStopping || Interlocked.Exchange(ref _paused, 0) == 0) return;
            QueueCommand(new(HaloLightCommandKind.Resume));
        }
    }

    // 写前查询可能跨过一次拖动；服务在与 Seek 相同的锁内、真正下发前再验一次。
    private long _writingEpoch;
    internal bool CanWriteFrame => !IsStopping && !IsPaused && Interlocked.Read(ref _epoch) == Interlocked.Read(ref _writingEpoch);
    internal void Seek() => Interlocked.Increment(ref _epoch);
    internal void CoverChanged() => Interlocked.Exchange(ref _coverChanged, 1);
    internal void Stop(HaloMusicLightStopReason reason) => RequestStop(reason);

    public void Dispose()
    {
        lock (_lifecycle)
        {
            if (_disposed != 0) return;
            _disposed = 1;
            RequestStop(HaloMusicLightStopReason.ServiceStopped);
            // 运行中的会话由 RunAsync 在所有读写任务退出后释放取消源。
            if (_runTask is null) _stop.Dispose();
        }
    }

    private async Task RunAsync()
    {
        IHaloAudioCapture? capture = null;
        Task? writer = null;
        Task? processor = null;
        Task? monitor = null;
        try
        {
            monitor = Task.Run(MonitorSourceAsync);
            writer = Task.Run(WriteLightAsync);
            if (!await _previewReady.Task.WaitAsync(_stop.Token).ConfigureAwait(false)) return;
            _stop.Token.ThrowIfCancellationRequested();

            IReadOnlyList<AppColor>? albumColors = null;
            try
            {
                if (_colors == null)
                    albumColors = await _getAlbumColors(_stop.Token).WaitAsync(_stop.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return; }
            catch
            {
                // 封面读取失败时沿用分析器的安全回退色。
            }

            if (!_isTrackCurrent())
            {
                RequestStop(HaloMusicLightStopReason.SongChanged);
                return;
            }

            if (!_isSourceAlive())
            {
                RequestStop(HaloMusicLightStopReason.PlayerExited);
                return;
            }
            capture = await _captureFactory.CreateAsync(_processId, _stop.Token).ConfigureAwait(false);
            _stop.Token.ThrowIfCancellationRequested();
            if (capture.SampleRate != SampleRate)
                throw new HaloMusicLightCaptureException(HaloMusicLightStopReason.UnsupportedAudioFormat);
            capture.SamplesAvailable += OnSamplesAvailable;
            capture.Stopped += OnCaptureStopped;
            var light = new HaloMusicLight(SampleRate, _smooth, _rhythm, _colors != null);
            processor = Task.Run(() => ProcessAudioAsync(light, albumColors, _stop.Token));
            Interlocked.Exchange(ref _lastAudioAt, Environment.TickCount64);
            capture.Start();
            _ready.TrySetResult(true);
            await Task.WhenAny(processor, writer, monitor).ConfigureAwait(false);
            RequestStop(HaloMusicLightStopReason.CaptureFailed);
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (HaloMusicLightCaptureException error) { RequestStop(error.Reason); }
        catch { RequestStop(HaloMusicLightStopReason.CaptureFailed); }
        finally
        {
            RequestStop(HaloMusicLightStopReason.ServiceStopped);
            if (capture is not null)
            {
                capture.SamplesAvailable -= OnSamplesAvailable;
                capture.Stopped -= OnCaptureStopped;
                try { capture.Stop(); } catch { }
                try { capture.Dispose(); } catch { }
            }
            await AwaitQuietlyAsync(processor).ConfigureAwait(false);
            await AwaitQuietlyAsync(monitor).ConfigureAwait(false);
            await AwaitQuietlyAsync(writer).ConfigureAwait(false);
            _ready.TrySetResult(false);
            _firstFrame.TrySetResult(false);

            _stop.Dispose();
            _completion.TrySetResult((HaloMusicLightStopReason)Volatile.Read(ref _stopReason));
        }
    }

    private async Task ProcessAudioAsync(HaloMusicLight light, IReadOnlyList<AppColor>? albumColors,
        CancellationToken token)
    {
        var processedEpoch = -1L;
        var processedFrames = 0L;
        long track = 0, sampleColorAt = 0, previousChunkEnd = 0;
        Task<IReadOnlyList<AppColor>?>? cover = null;
        async Task<IReadOnlyList<AppColor>?> PaletteAsync()
        {
            try { return await _getAlbumColors(token).ConfigureAwait(false); }
            catch { return null; } // 封面缺失不影响当前曲目的节奏和备用色。
        }
        await foreach (var chunk in _audio.Reader.ReadAllAsync(token).ConfigureAwait(false))
        {
            var epoch = Interlocked.Read(ref _epoch);
            if (IsPaused || chunk.Epoch != epoch) continue;
            if (!_isTrackCurrent())
            {
                RequestStop(HaloMusicLightStopReason.SongChanged);
                return;
            }
            if (Volatile.Read(ref _previewReadyFlag) == 0) continue;
            if (_colors?.Waiting == true)
            {
                // 切歌时第一轮取色可能返回空。等到新封面通知再取，不在每块音频上重复解码。
                if (Interlocked.Exchange(ref _coverChanged, 0) != 0) cover = PaletteAsync();
                if (cover?.IsCompleted == true)
                {
                    _colors.Supply(await cover.ConfigureAwait(false));
                    cover = null;
                }
            }
            var chunkFrames = chunk.Samples.Length / ChannelCount;
            // 取音中断不是静音，禁止让旧检测窗口跨越没有采到的声音。
            if (epoch != processedEpoch || _beatSpacingMs > 0 &&
                chunk.CapturedAtMs - previousChunkEnd - chunkFrames * 1000L / SampleRate >= HaloMusicLight.PulseHoldMs)
            {
                processedFrames = 0;
                track = light.Reset();
                light.TrySetAlbumColors(track, _colors == null ? albumColors : [_colors.At(chunk.CapturedAtMs)]);
                if (epoch != processedEpoch && (_colors == null || processedEpoch < 0))
                    QueueCommand(new(HaloLightCommandKind.Frame, light.AlbumBase, chunk.CapturedAtMs, epoch));
                processedEpoch = epoch;
            }

            previousChunkEnd = chunk.CapturedAtMs;
            processedFrames += chunkFrames;
            if (_colors != null && chunk.CapturedAtMs >= sampleColorAt)
            {
                light.TrySetAlbumColors(track, [_colors.At(chunk.CapturedAtMs)]);
                sampleColorAt = chunk.CapturedAtMs + 50;
            }
            light.Process(chunk.Samples.Span, (at, frame) =>
            {
                if (!AcceptsAudio) return;
                // 分析器返回本段累计帧数，以块尾时间倒推，跨块时也不能生成未来事件。
                var capturedAt = GetFrameCapturedAtMs(chunk.CapturedAtMs, processedFrames, at);
                var command = new HaloLightCommand(HaloLightCommandKind.Frame, frame, capturedAt, epoch);
                if (_beatSpacingMs == 0) QueueCommand(command);
                else if (!frame.IsBeatReturn) QueueBeatFrame(command);
            });
            if (_beatSpacingMs > 0)
            {
                lock (_beatFrames)
                    _latestAmbient = new(HaloLightCommandKind.Frame, light.Ambient, chunk.CapturedAtMs, epoch);
            }
        }
    }

    internal static long GetFrameCapturedAtMs(long chunkEndMs, long framesAtEnd, long eventFrame) =>
        chunkEndMs - (framesAtEnd - eventFrame) * 1000L / SampleRate;

    private async Task WriteLightAsync()
    {
        HaloLightPreview? preview = null;
        var paused = false;
        try
        {
            preview = CreateControlledPreview();
            if (preview is null) return;
            if (!IsPaused) Volatile.Write(ref _previewReadyFlag, 1);
            _previewReady.TrySetResult(true);
            await foreach (var queued in _commands.Reader.ReadAllAsync(_stop.Token).ConfigureAwait(false))
            {
                _stop.Token.ThrowIfCancellationRequested();
                var command = queued;
                if (queued.Kind == HaloLightCommandKind.BeatWake)
                {
                    if (TakeBeatFrame() is not { } frame) continue;
                    command = frame;
                }
                if (command.Kind == HaloLightCommandKind.Pause)
                {
                    Volatile.Write(ref _previewReadyFlag, 0);
                    if (!preview.CheckOwnership())
                    {
                        RequestStop(HaloMusicLightStopReason.ManualLightChanged);
                        return;
                    }
                    if (!Restore(preview)) return;
                    paused = true;
                    if (!preview.IsOriginalCurrent())
                    {
                        RequestStop(HaloMusicLightStopReason.ManualLightChanged);
                        return;
                    }
                    continue;
                }
                if (command.Kind == HaloLightCommandKind.Resume)
                {
                    if (!paused) continue;
                    if (!preview.IsOriginalCurrent())
                    {
                        RequestStop(HaloMusicLightStopReason.ManualLightChanged);
                        return;
                    }
                    var resumed = CreateControlledPreview();
                    if (resumed is null) return;
                    if (!preview.HasSameOriginalConfiguration(resumed))
                    {
                        resumed.Dispose();
                        RequestStop(HaloMusicLightStopReason.ManualLightChanged);
                        return;
                    }
                    preview = resumed;
                    paused = false;
                    // 重新读取呼吸灯配置期间主动丢弃音频，不能把设备等待时间算成断流。
                    Interlocked.Exchange(ref _lastAudioAt, Environment.TickCount64);
                    Volatile.Write(ref _previewReadyFlag, 1);
                    continue;
                }
                if (command.Kind == HaloLightCommandKind.Verify)
                {
                    if (paused ? !preview.IsOriginalCurrent() : !preview.CheckOwnership())
                    {
                        RequestStop(HaloMusicLightStopReason.ManualLightChanged);
                        return;
                    }
                    if (_colors != null && AcceptsAudio && Interlocked.Read(ref _lastAudioAt) is > 0 and var last && Environment.TickCount64 - last >= 500)
                        preview.Dim();
                    Volatile.Write(ref _verifyPending, 0);
                    continue;
                }
                if (paused || IsPaused || command.Epoch != Interlocked.Read(ref _epoch)) continue;
                if (!_isTrackCurrent())
                {
                    RequestStop(HaloMusicLightStopReason.SongChanged);
                    return;
                }
                Interlocked.Exchange(ref _writingEpoch, command.Epoch);
                try
                {
                    // 采音就绪不等于已点亮。丢弃的旧帧、未确认的写入都不能更新接管状态。
                    if (preview.ApplyFrame(command.Frame, command.CapturedAtMs, _smooth, _beatSpacingMs) == HaloFrameDecision.Verified)
                    {
                        _firstFrame.TrySetResult(true);
                        if (_beatSpacingMs > 0 && command.Frame.IsPulse)
                            await ReturnBeatAsync(preview, command).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (IsStopping || IsPaused || command.Epoch != Interlocked.Read(ref _epoch))
                {
                    if (_beatSpacingMs > 0 && !IsStopping && !IsPaused) preview.EndBeat();
                    continue;
                }
                if (!preview.CanControl)
                {
                    // 迟到的回落会主动还原，不能把这类退出误报成用户改灯。
                    RequestStop(preview.IsRestoring ? HaloMusicLightStopReason.LightNotConfirmed : HaloMusicLightStopReason.ManualLightChanged);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (OperationCanceledException) when (!_isTrackCurrent()) { RequestStop(HaloMusicLightStopReason.SongChanged); }
        catch (HaloMusicLightCaptureException error) { RequestStop(error.Reason); }
        catch (System.IO.IOException) when (preview is not null) { RequestStop(HaloMusicLightStopReason.LightNotConfirmed); }
        catch { RequestStop(HaloMusicLightStopReason.DeviceUnavailable); }
        finally
        {
            _previewReady.TrySetResult(false);
            Volatile.Write(ref _previewReadyFlag, 0);
            // 连续跟随由服务跨曲保管原灯效，停止采音不等于立刻切回呼吸灯。
            if (preview is not null && _colors == null)
            {
                Restore(preview);
            }
            else if (preview is not null && _beatSpacingMs > 0)
            {
                try { preview.EndBeat(); }
                catch (OperationCanceledException) { } // 方案或连接已不允许写，交回服务原有的恢复流程。
                catch (System.IO.IOException error)
                {
                    RestoreFailure = ((HaloMusicLightStopReason)Volatile.Read(ref _stopReason), error.Message);
                    Interlocked.Exchange(ref _stopReason, (int)HaloMusicLightStopReason.LightNotConfirmed);
                }
            }
        }
    }

    private async Task ReturnBeatAsync(HaloLightPreview preview, HaloLightCommand pulse)
    {
        // 唯一写线程保证一拍一落。断流时也要按时回落，不等下一块 PCM 或 500 ms 的核对。
        var due = pulse.CapturedAtMs + HaloMusicLight.PulseHoldMs;
        while (due - preview.NowMs is > 0 and var delay)
            await Task.Delay((int)delay, _stop.Token).ConfigureAwait(false);
        if (IsStopping || IsPaused) return;
        if (!_isTrackCurrent()) { RequestStop(HaloMusicLightStopReason.SongChanged); return; }
        if (!CanWriteFrame) { preview.EndBeat(); return; }

        HaloLightFrame? ambient = null;
        lock (_beatFrames)
        {
            if (_latestAmbient is { } latest && latest.Epoch == pulse.Epoch &&
                HaloLightPreview.IsFresh(preview.NowMs, latest.CapturedAtMs)) ambient = latest.Frame;
        }
        preview.ReturnBeat(ambient, due, _beatSpacingMs);
    }

    private void QueueBeatFrame(HaloLightCommand command)
    {
        lock (_beatFrames)
        {
            if (command.Frame.IsPulse) _beatPulse = command;
            else _beatBase = command;
            WakeBeatWriter();
        }
    }

    private HaloLightCommand? TakeBeatFrame()
    {
        lock (_beatFrames)
        {
            _beatWakeQueued = false;
            var command = _beatPulse ?? _beatBase;
            if (_beatPulse != null) _beatPulse = null;
            else _beatBase = null;
            if (_beatBase != null) WakeBeatWriter();
            return command;
        }
    }

    private void WakeBeatWriter()
    {
        if (_beatWakeQueued) return;
        _beatWakeQueued = true;
        QueueCommand(new(HaloLightCommandKind.BeatWake));
    }

    private bool Restore(HaloLightPreview preview)
    {
        try { preview.Dispose(); return true; }
        catch (Exception error)
        {
            // 给面板报告恢复失败，但保留最初的停止原因和读写阶段，不重发设置。
            RestoreFailure = ((HaloMusicLightStopReason)Volatile.Read(ref _stopReason),
                error is System.IO.IOException ? error.Message : error.GetType().Name);
            RequestStop(HaloMusicLightStopReason.RestoreFailed);
            Interlocked.Exchange(ref _stopReason, (int)HaloMusicLightStopReason.RestoreFailed);
            return false;
        }
    }

    private HaloLightPreview? CreateControlledPreview()
    {
        var preview = _createPreview();
        if (preview is null)
        {
            RequestStop(HaloMusicLightStopReason.DeviceUnavailable);
            return null;
        }
        if (!preview.CanControl)
        {
            preview.Dispose();
            RequestStop(HaloMusicLightStopReason.UnsupportedLightState);
            return null;
        }
        return preview;
    }

    private async Task MonitorSourceAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            if (!_isDeviceAlive())
            {
                RequestStop(HaloMusicLightStopReason.DeviceUnavailable);
                return;
            }
            if (!_isSourceAlive())
            {
                RequestStop(HaloMusicLightStopReason.PlayerExited);
                return;
            }
            if (!_isTrackCurrent())
            {
                RequestStop(HaloMusicLightStopReason.SongChanged);
                return;
            }
            if (IsAudioStalled(Environment.TickCount64))
            {
                RequestStop(HaloMusicLightStopReason.CaptureFailed);
                return;
            }
            // 慢回读期间只留一次核对，避免旧查询挡住暂停和回落。
            if (Interlocked.Exchange(ref _verifyPending, 1) == 0)
                QueueCommand(new(HaloLightCommandKind.Verify));
            await Task.Delay(500, _stop.Token).ConfigureAwait(false);
        }
    }

    internal bool IsAudioStalled(long nowMs) =>
        _ready.Task.IsCompletedSuccessfully && AcceptsAudio &&
        nowMs - Interlocked.Read(ref _lastAudioAt) >= (_colors == null ? 1501 : 3000);

    private void OnSamplesAvailable(ReadOnlyMemory<float> samples, long capturedAtMs)
    {
        var epoch = Interlocked.Read(ref _epoch);
        if (!AcceptsAudio) return;
        Interlocked.Exchange(ref _lastAudioAt, Environment.TickCount64);
        if (!samples.IsEmpty && samples.Length % ChannelCount == 0 &&
            _audio.Writer.TryWrite(new(samples, capturedAtMs, epoch))) return;
        RequestStop(HaloMusicLightStopReason.CaptureFailed);
    }

    private void OnCaptureStopped(Exception? error) => RequestStop(error is HaloMusicLightCaptureException captureError
        ? captureError.Reason : HaloMusicLightStopReason.CaptureFailed);

    private void QueueCommand(HaloLightCommand command)
    {
        if (!_commands.Writer.TryWrite(command))
            RequestStop(HaloMusicLightStopReason.LightNotConfirmed);
    }

    private void RequestStop(HaloMusicLightStopReason reason)
    {
        if (reason == HaloMusicLightStopReason.None) reason = HaloMusicLightStopReason.ServiceStopped;
        if (Interlocked.CompareExchange(ref _stopReason, (int)reason, 0) != 0) return;
        _stop.Cancel();
        _audio.Writer.TryComplete();
        _commands.Writer.TryComplete();
    }

    private static async Task AwaitQuietlyAsync(Task? task)
    {
        if (task is null) return;
        try { await task.ConfigureAwait(false); } catch { }
    }

    private readonly record struct HaloAudioChunk(ReadOnlyMemory<float> Samples, long CapturedAtMs, long Epoch);
    private enum HaloLightCommandKind { Frame, Pause, Resume, Verify, BeatWake }
    private readonly record struct HaloLightCommand(
        HaloLightCommandKind Kind, HaloLightFrame Frame = default, long CapturedAtMs = 0, long Epoch = 0);
}
