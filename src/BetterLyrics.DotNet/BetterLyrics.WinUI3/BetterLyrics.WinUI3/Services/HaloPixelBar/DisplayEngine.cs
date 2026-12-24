using BetterLyrics.Core.Models.Settings;
using PixelBar.Sdk.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed class DisplayEngine : IDisposable
{
    private readonly object _sync = new();
    private readonly IHaloPixelBarDevice _device;
    private HaloPixelBarSettings _settings;
    private Timer? _debounceTimer;
    private Timer? _effectTimer;
    private long _generation;
    private long _effectGeneration;
    private string? _lastText;
    // 行首时间既用于计算行内进度，也是区分“同一行重发”和“新行同文本”的身份。
    private double _lastLineStartMs = double.NaN;
    private double _anchorPlaybackMs;
    private long _anchorWallTicks;
    private double _playbackRate = 1;
    private bool _showingClock;
    private int _displayedClockStyle = -1;
    private bool _hasLyricText;
    private Protocol.ScreenState? _preview;
    private long _previewUntil;
    public bool IsPreviewing => _preview.HasValue;
    public bool HasYielded { get; private set; }
    internal bool Uncertain { get; private set; }
    internal Protocol.ScreenState? Expected { get { lock (_sync) return _expected; } }
    private readonly bool _takeover;
    private bool _disposed;
    private Protocol.ScreenState? _expected;
    private bool _watchScreen;
    private long _checkAt;
    private (Protocol.ScreenState Layout, long Until)? _previousLayout;
    private (object Connection, long Due)? _screenRecheck;
    internal Func<long> ScreenTicks { get; init; } = static () => Environment.TickCount64;

    public DisplayEngine(IHaloPixelBarDevice device, HaloPixelBarSettings settings, bool takeover = false)
    {
        _device = device;
        _settings = settings;
        _takeover = takeover;
        _watchScreen = takeover || settings.ClockHome is { Enabled: true, IsValid: true };
    }

    public void UpdateSettings(HaloPixelBarSettings settings)
    {
        lock (_sync)
        {
            _settings = settings;
            // 关闭首页时也要最后核对一次，不能覆盖用户刚换上的画面。
            _watchScreen |= settings.ClockHome is { Enabled: true, IsValid: true };
        }
    }

    public void SendLyric(string text, double anchorMs, double lineDurationMs,
        List<CharTiming>? charTimings = null, double playbackRate = 1,
        double lineStartMs = 0, bool rewind = false, Protocol.Layout? layout = null)
    {
        lock (_sync)
        {
            if (_disposed) return;
            CancelPending();
            var generation = _generation;
            _debounceTimer = new Timer(_ =>
            {
                lock (_sync)
                {
                    // 暂停、切歌和退出后，旧回调不能重新覆盖设备上的时钟。
                    if (_disposed || HasYielded || generation != _generation) return;
                    Flush(text, anchorMs, lineDurationMs, charTimings, playbackRate, lineStartMs, rewind, layout);
                }
            }, null, 30, Timeout.Infinite);
        }
    }

    public void ShowText(string text, Protocol.Layout? layout = null, bool fixedLine = false, bool holdPlayback = false)
    {
        lock (_sync)
        {
            if (_disposed) return;
            CancelPending();
            StopEffect();
            if (string.IsNullOrWhiteSpace(text))
            {
                ShowClock();
                return;
            }

            _showingClock = false;
            // 左对齐的整行可能含空列或对齐留白，去掉前导空格会让后面的读数跳位。
            _lastText = fixedLine && layout == Protocol.Layout.Left ? text.TrimEnd() : text.Trim();
            _lastLineStartMs = double.NaN;
            if (Protocol.DisplayWidth(_lastText) > (fixedLine ? Protocol.LineCells : _settings.ScrollThreshold) ||
                !Protocol.FitsSinglePacket(_lastText))
                StartMarquee(_lastText, 0, 0, null);
            else
            {
                if (!WriteLayout(layout ?? GetStaticLayout())) return;
                WriteText(_lastText, holdPlayback);
            }
        }
    }

    internal bool PreviewSpectrum(int style, long now)
    {
        lock (_sync)
        {
            if (_disposed || IsPreviewing || HasYielded || !_device.IsConnected ||
                style is < SceneReportEncoder.MinSpectrumStyle or > SceneReportEncoder.MaxSpectrumStyle)
                return false;
            if (_watchScreen ? !CheckScreen(force: true) : _device.ReadScreen() is not { Mode: 1 or 2, Category: 0 }) return false;

            var packet = SceneReportEncoder.EncodeSpectrum(style);
            if (!WritePacket(packet)) return false;
            Reset();
            _preview = new Protocol.ScreenState(packet[11], packet[12], packet[13]);
            _expected = _preview;
            _previewUntil = now + 5000;
            return true;
        }
    }

    internal bool EndPreview(long? now = null)
    {
        lock (_sync)
        {
            if (_preview is { } expected)
            {
                if (now.HasValue && now.Value < _previewUntil) return false;
                // 接管或读回失败后禁止重发，直至用户主动恢复控制。
                var actual = _device.ReadScreen();
                HasYielded = actual != expected;
                Uncertain = actual == null;
                _checkAt = ScreenTicks() + 1000;
                _preview = null;
            }

            return !_disposed && !HasYielded;
        }
    }

    internal bool ApplyClockStyle()
    {
        lock (_sync) return ApplyClockStyleCore();
    }

    private bool ApplyClockStyleCore()
    {
        if (_disposed || !_showingClock || IsPreviewing || HasYielded || !_device.IsConnected) return false;
        var style = CurrentClockStyle;
        if (style == _displayedClockStyle) return false;
        if (!WriteScreen(BuildClockPacket(style))) return false;
        _displayedClockStyle = style;
        return true;
    }

    private int CurrentClockStyle => _settings.ClockStyle is >= 0 and <= PatternReportEncoder.MaxPattern
        ? _settings.ClockStyle : 0;

    private static byte[] BuildClockPacket(int style) => style == 0
        ? Protocol.BuildUIModelPacket(Protocol.UIModel.Clock)
        : PatternReportEncoder.Encode(style);

    public bool HoldLyric()
    {
        lock (_sync)
        {
            // 停在最后一次实际写出的画面，恢复时按播放位置重建逐字和滚动。
            CancelPending();
            StopEffect();
            _lastLineStartMs = double.NaN;
            return _hasLyricText;
        }
    }

    public void ShowClock()
    {
        lock (_sync)
        {
            if (_disposed) return;
            CancelPending();
            StopEffect();
            if (_showingClock)
            {
                ApplyClockStyleCore();
                return;
            }

            var style = CurrentClockStyle;
            if (WriteScreen(BuildClockPacket(style)))
            {
                _showingClock = true;
                _displayedClockStyle = style;
                _hasLyricText = false;
                _lastText = null;
                _lastLineStartMs = double.NaN;
            }
        }
    }

    public void Reset()
    {
        lock (_sync)
        {
            CancelPending();
            StopEffect();
            _lastText = null;
            _lastLineStartMs = double.NaN;
            _showingClock = false;
            _hasLyricText = false;
        }
    }

    private void Flush(string text, double anchorMs, double durationMs,
        List<CharTiming>? timings, double playbackRate, double lineStartMs, bool rewind, Protocol.Layout? layout)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            ShowClock();
            return;
        }
        text = text.Trim();

        var sameLine = !_showingClock && lineStartMs == _lastLineStartMs && text == _lastText;
        if (sameLine)
        {
            // 同一行的普通校时只把时钟对齐到上报位置，动画和已显示内容保持不动，避免整行重播。
            _anchorPlaybackMs = anchorMs;
            _anchorWallTicks = Environment.TickCount64;
            _playbackRate = playbackRate;
            // 只有显式回拖（上报位置真正倒退）才重建动画并重新定位。
            if (!rewind) return;
        }

        StopEffect();
        _showingClock = false;
        _lastText = text;
        _lastLineStartMs = lineStartMs;
        _anchorPlaybackMs = anchorMs;
        _anchorWallTicks = Environment.TickCount64;
        _playbackRate = playbackRate;
        if (!EnsureOpen()) return;

        var isLong = Protocol.DisplayWidth(text) > Math.Max(4, _settings.ScrollThreshold) ||
                     !Protocol.FitsSinglePacket(text);
        if (isLong)
        {
            if (_settings.AlternateSplit) StartAlternation(text, durationMs);
            else if (_settings.AutoScroll) StartMarquee(text, lineStartMs, durationMs, timings);
            else
            {
                if (!WriteLayout(GetStaticLayout())) return;
                WriteText(text);
            }
        }
        else if (_settings.TypewriterSync && timings is { Count: > 0 })
            StartTypewriterSync(text, timings, layout);
        else if (_settings.Typewriter)
            StartTypewriter(text, CalculateTypewriterSpeed(text, durationMs), layout: layout);
        else
        {
            if (!WriteLayout(layout ?? GetStaticLayout())) return;
            WriteText(text);
        }
    }

    private void StartTypewriter(string text, int speedMs, Action? onComplete = null, Protocol.Layout? layout = null)
    {
        if (!WriteLayout(layout ?? GetStaticLayout())) return;
        var runes = text.EnumerateRunes().ToArray();
        var index = 0;
        var charEnd = 0;
        if (runes.Length == 0)
        {
            onComplete?.Invoke();
            return;
        }

        StartEffect(() =>
        {
            charEnd += runes[index++].Utf16SequenceLength;
            WriteText(text[..charEnd]);
            if (index < runes.Length) return speedMs;
            onComplete?.Invoke();
            return null;
        });
    }

    private void StartTypewriterSync(string text, List<CharTiming> timings, Protocol.Layout? layout)
    {
        if (!WriteLayout(layout ?? GetStaticLayout())) return;
        var lastVisibleCount = 0;
        StartEffect(() =>
        {
            var positionMs = _anchorPlaybackMs +
                             (Environment.TickCount64 - _anchorWallTicks) * _playbackRate +
                             _settings.LatencyCompMs;
            var visibleCount = timings.TakeWhile(timing => timing.StartMs <= positionMs)
                .Sum(timing => timing.Text.Length);
            visibleCount = Math.Min(visibleCount, text.Length);
            if (visibleCount > lastVisibleCount)
            {
                WriteText(text[..visibleCount]);
                lastVisibleCount = visibleCount;
            }
            return visibleCount >= text.Length ? null : 50;
        });
    }

    private double CurrentPositionMs() =>
        _anchorPlaybackMs + (Environment.TickCount64 - _anchorWallTicks) * _playbackRate +
        _settings.LatencyCompMs;

    private void StartMarquee(string text, double lineStartMs, double durationMs,
        List<CharTiming>? timings)
    {
        if (!WriteLayout(GetStaticLayout())) return;
        var runes = text.EnumerateRunes().ToArray();
        var threshold = Math.Max(4, _settings.ScrollThreshold);
        var lastStart = runes.Length;
        var tailWidth = 0;
        var tailBytes = 0;
        while (lastStart > 0)
        {
            var rune = runes[lastStart - 1];
            var width = Protocol.RuneWidth(rune);
            if (tailWidth + width > threshold || tailBytes + rune.Utf8SequenceLength > Protocol.TextByteBudget)
                break;
            tailWidth += width;
            tailBytes += rune.Utf8SequenceLength;
            lastStart--;
        }
        if (lastStart == 0)
        {
            WriteText(text);
            return;
        }

        // 时间基准可用时窗口跟着当前应唱的字走；歌名等没有行时间的数据按固定步进滚一遍。
        var hasTimeline = timings is { Count: > 0 } || durationMs > 0;
        var windowStart = -1;
        var stepStart = 0;
        StartEffect(() =>
        {
            if (!hasTimeline)
            {
                // 歌名等没有行时间的数据：固定步进滚到末尾后停住。
                var stepTarget = stepStart;
                stepStart = Math.Min(stepStart + 1, lastStart);
                WriteText(BuildWindow(runes, stepTarget, threshold));
                return stepTarget >= lastStart ? null : 300;
            }

            var positionMs = CurrentPositionMs();
            var sungRunes = timings is { Count: > 0 }
                ? RuneCountBefore(text, timings.TakeWhile(timing => timing.StartMs <= positionMs)
                    .Sum(timing => timing.Text.Length))
                : (int)Math.Min(runes.Length,
                    Math.Max(0, (positionMs - lineStartMs) / durationMs * runes.Length));
            // 正在唱的字（至少第 1 个）是右端基准，按候选窗口的实际字宽和字节预算向前找起点，
            // 不能用首屏容量估算，否则中英混排时窗口可能装不下当前字。
            var currentIndex = Math.Clamp(sungRunes - 1, 0, runes.Length - 1);
            var target = FindWindowStart(runes, currentIndex, lastStart, threshold, windowStart);
            if (target == windowStart) return 100;
            windowStart = target;
            WriteText(BuildWindow(runes, target, threshold));
            return 100;
        });
    }

    // 从上一窗口起点开始向后找第一个能覆盖当前字符的起点；
    // 窗口末端随起点单调不减，因此同一行内窗口只前进、不倒退。
    private static int FindWindowStart(Rune[] runes, int currentIndex, int lastStart, int threshold,
        int previousStart)
    {
        var start = Math.Clamp(previousStart, 0, lastStart);
        while (start < lastStart &&
               start + CountFittingRunes(runes, start, threshold) - 1 < currentIndex)
            start++;
        return start;
    }

    private static int CountFittingRunes(Rune[] runes, int start, int threshold)
    {
        var width = 0;
        var bytes = 0;
        var count = 0;
        for (var index = start; index < runes.Length; index++)
        {
            var rune = runes[index];
            var runeWidth = Protocol.RuneWidth(rune);
            if (width + runeWidth > threshold || bytes + rune.Utf8SequenceLength > Protocol.TextByteBudget)
                break;
            width += runeWidth;
            bytes += rune.Utf8SequenceLength;
            count++;
        }
        return count;
    }

    private static string BuildWindow(Rune[] runes, int start, int threshold)
    {
        var builder = new StringBuilder();
        var width = 0;
        var bytes = 0;
        for (var index = start; index < runes.Length; index++)
        {
            var rune = runes[index];
            var runeWidth = Protocol.RuneWidth(rune);
            if (width + runeWidth > threshold || bytes + rune.Utf8SequenceLength > Protocol.TextByteBudget)
                break;
            width += runeWidth;
            bytes += rune.Utf8SequenceLength;
            builder.Append(rune.ToString());
        }
        return builder.ToString();
    }

    private static int RuneCountBefore(string text, int utf16Length)
    {
        var consumed = 0;
        var count = 0;
        foreach (var rune in text.EnumerateRunes())
        {
            if (consumed + rune.Utf16SequenceLength > utf16Length) break;
            consumed += rune.Utf16SequenceLength;
            count++;
        }
        return count;
    }

    private void StartAlternation(string text, double durationMs)
    {
        var runes = text.EnumerateRunes().ToArray();
        var halfWidth = Protocol.DisplayWidth(text) / 2;
        var width = 0;
        var charSplit = 0;
        foreach (var rune in runes)
        {
            var runeWidth = Protocol.RuneWidth(rune);
            if (width + runeWidth > halfWidth) break;
            width += runeWidth;
            charSplit += rune.Utf16SequenceLength;
        }
        var first = text[..charSplit].TrimEnd();
        var second = text[charSplit..].TrimStart();
        var interval = Math.Max(1000, _settings.AlternateInterval);
        var showingFirst = true;
        var segmentBudget = durationMs > 0 ? Math.Max(0, (durationMs - 800) / 2) : interval;

        void ShowSegment()
        {
            var segment = showingFirst ? first : second;
            if (_settings.Typewriter)
                StartTypewriter(segment, CalculateTypewriterSpeed(segment, segmentBudget), () =>
                    StartEffect(() =>
                    {
                        showingFirst = !showingFirst;
                        ShowSegment();
                        return null;
                    }, interval));
            else
            {
                if (!WriteLayout(GetStaticLayout())) return;
                WriteText(segment);
            }
        }

        ShowSegment();
        if (!_settings.Typewriter)
            StartEffect(() =>
            {
                showingFirst = !showingFirst;
                ShowSegment();
                return interval;
            }, interval);
    }

    private void StartEffect(Func<int?> tick, int delayMs = 0)
    {
        StopEffect();
        var generation = _effectGeneration;
        _effectTimer = new Timer(_ =>
        {
            lock (_sync)
            {
                if (_disposed || HasYielded || generation != _effectGeneration) return;
                var nextDelay = tick();
                if (nextDelay.HasValue && generation == _effectGeneration)
                    _effectTimer?.Change(nextDelay.Value, Timeout.Infinite);
            }
        }, null, delayMs, Timeout.Infinite);
    }

    private int CalculateTypewriterSpeed(string text, double durationMs)
    {
        var count = text.EnumerateRunes().Count();
        var durationSpeed = durationMs > 0 && count > 0
            ? (int)(durationMs / count)
            : _settings.TypewriterSpeed;
        return Math.Clamp(Math.Min(_settings.TypewriterSpeed, durationSpeed), 30, 500);
    }

    private Protocol.Layout GetStaticLayout() => _settings.TextAlignment switch
    {
        1 => Protocol.Layout.Left,
        2 => Protocol.Layout.Right,
        _ => Protocol.Layout.Center
    };

    private void WriteText(string text, bool holdPlayback = false)
    {
        // 排队中的歌词可能还没发送首字，暂停时不能把前奏倒数当成已显示的歌词。
        if (EnsureOpen() && CheckScreen() && WritePacket(Protocol.BuildTextPacket(text)))
            _hasLyricText = holdPlayback || !double.IsNaN(_lastLineStartMs);
    }

    private bool WriteLayout(Protocol.Layout layout) => WriteScreen(Protocol.BuildLayoutPacket(layout));
    // 只有服务能建立连接。旧的滚动或逐字回调不能自行打开另一个目标。
    private bool EnsureOpen() => !_disposed && !HasYielded && _device.IsConnected;

    internal void BeforeReconnect()
    {
        lock (_sync)
        {
            Reset();
            _preview = _expected = null;
            if (_screenRecheck.HasValue) HasYielded = true;
            _screenRecheck = null;
            _previousLayout = null;
            _checkAt = 0;
            // 已让出的画面仍要用户主动恢复；未让出时重新核对新设备的画面。
        }
    }

    // 一个布局包和紧随其后的文字共用一次核对；逐字动画不逐字查询 USB。
    private bool WriteScreen(byte[] packet)
    {
        if (!EnsureOpen() || !CheckScreen(force: true)) return false;
        var target = new Protocol.ScreenState(packet[11], packet[12], packet[13]);
        // 固定布局下只更新内容，避免每次刷新进度都重新切换画面。
        if (_watchScreen && target.Mode == 2 && _expected == target) return true;
        if (!WritePacket(packet)) return false;
        // A106 刚切换文字布局时可能仍返回旧值。只认上一次布局，首次确认新值后立即作废。
        var now = ScreenTicks();
        _previousLayout = target.Mode == 2 && _expected is { Category: 0 } old
            ? (old, now + 250) : null;
        _expected = target;
        if (_takeover && target is { Mode: 1, Category: 0, Style: 0xff })
        {
            // FF 只表示沿用音响钟面，不能当成跨重启匹配任意钟面的凭据。
            var actual = _device.ReadScreen();
            if (actual is not { Mode: 1, Category: 0, Style: <= 10 })
            {
                HasYielded = true;
                Uncertain = actual == null || actual is { Mode: 2 };
                return false;
            }
            _expected = actual;
        }
        if (!_takeover && target.Mode == 1 && _settings.ClockHome is not { Enabled: true, IsValid: true }) _watchScreen = false;
        _checkAt = now + 1000;
        return true;
    }

    private bool WritePacket(byte[] packet)
    {
        if (_device.Write(packet)) return true;
        if (_watchScreen)
        {
            HasYielded = true;
            Uncertain = true;
            Reset();
        }
        return false;
    }

    // 由播放轮询复查一次。等待期间不持锁、不写屏，错过短窗口后也不能自行取回控制。
    internal bool TryRecoverScreen()
    {
        lock (_sync)
        {
            if (_disposed || HasYielded || _screenRecheck is not { } pending) return false;
            var now = ScreenTicks();
            if (now < pending.Due) return false;
            _screenRecheck = null;
            var same = now - pending.Due <= 500 && ReferenceEquals(pending.Connection, _device.ConnectionId);
            var actual = same ? _device.ReadScreen() : null;
            if (actual != _expected || !ReferenceEquals(pending.Connection, _device.ConnectionId))
            {
                HasYielded = true;
                Uncertain = actual == null || !ReferenceEquals(pending.Connection, _device.ConnectionId);
                return false;
            }
            _checkAt = now + 2000;
            return true;
        }
    }

    internal bool CheckScreen(bool force = false)
    {
        lock (_sync)
        {
            if (_disposed || HasYielded || _screenRecheck.HasValue) return false;
            if (!_watchScreen || IsPreviewing || !force && ScreenTicks() < _checkAt) return true;
            // 尚未连接过设备时等待首次接入，不把离线启动误报成手动接管。
            if (!_device.IsConnected && _expected == null) return false;
            var actual = _device.ReadScreen();
            // 旧存档里若只有 FF，必须由用户明确恢复接管。
            var valid = _expected switch
            {
                null => actual is { Mode: 1, Category: 0, Style: <= 10 },
                { Mode: 1, Category: 0, Style: 0xff } => !_takeover && actual is { Mode: 1, Category: 0, Style: <= 10 },
                _ => actual == _expected
            };
            var now = ScreenTicks();
            var previous = _previousLayout;
            _previousLayout = null;
            if (!valid)
            {
                // 只复查已接管的文字屏。换到其他画面、连接失效或首次读取失败都直接让出。
                var stale = previous is { } old && actual == old.Layout && now <= old.Until;
                if (_expected is { Mode: 2, Category: 0 } && (actual == null || stale) &&
                    _device.ConnectionId is { } connection)
                    _screenRecheck = (connection, now + 100);
                else
                {
                    HasYielded = true;
                    Uncertain = actual == null;
                }
                Reset();
                return false;
            }
            _expected = actual;
            _checkAt = now + 2000;
            return true;
        }
    }

    // 仅在已核对目标的连接上恢复。即使沿用内置钟也要尊重实体键换屏。
    internal void RestoreOwnership(bool yielded, bool uncertain, Protocol.ScreenState? expected)
    {
        lock (_sync)
        {
            Reset();
            _expected = expected;
            _previousLayout = null;
            _screenRecheck = null;
            _checkAt = 0;
            HasYielded = yielded || uncertain;
            Uncertain = uncertain;
        }
    }

    internal bool RecheckScreen()
    {
        lock (_sync)
        {
            if (_disposed || !Uncertain || !_device.IsConnected) return false;
            HasYielded = Uncertain = false;
            return CheckScreen(force: true);
        }
    }

    internal bool ResumeControl()
    {
        lock (_sync)
        {
            if (_disposed || !HasYielded || !_device.IsConnected || _device.ReadScreen() is not { } actual) return false;
            Reset();
            _expected = actual;
            HasYielded = false;
            Uncertain = false;
            _checkAt = 0;
            return true;
        }
    }

    private void CancelPending()
    {
        _generation++;
        _debounceTimer?.Dispose();
        _debounceTimer = null;
    }

    private void StopEffect()
    {
        _effectGeneration++;
        _effectTimer?.Dispose();
        _effectTimer = null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            if ((!_takeover || _expected.HasValue) && EndPreview()) ShowClock();
            _disposed = true;
            CancelPending();
            StopEffect();
        }
    }
}

public sealed record CharTiming(string Text, int StartMs, int DurationMs);
