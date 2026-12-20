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
    private bool _disposed;

    public DisplayEngine(IHaloPixelBarDevice device, HaloPixelBarSettings settings)
    {
        _device = device;
        _settings = settings;
    }

    public void UpdateSettings(HaloPixelBarSettings settings)
    {
        lock (_sync) _settings = settings;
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
                    if (_disposed || generation != _generation) return;
                    Flush(text, anchorMs, lineDurationMs, charTimings, playbackRate, lineStartMs, rewind, layout);
                }
            }, null, 30, Timeout.Infinite);
        }
    }

    public void ShowText(string text, Protocol.Layout? layout = null)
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
            _lastText = text.Trim();
            _lastLineStartMs = double.NaN;
            if (Protocol.DisplayWidth(_lastText) > _settings.ScrollThreshold ||
                !Protocol.FitsSinglePacket(_lastText))
                StartMarquee(_lastText, 0, 0, null);
            else
            {
                WriteLayout(layout ?? GetStaticLayout());
                WriteText(_lastText);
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
            if (_device.ReadScreen() is not { Mode: 1 or 2, Category: 0 }) return false;

            var packet = SceneReportEncoder.EncodeSpectrum(style);
            if (!_device.Write(packet)) return false;
            Reset();
            _preview = new Protocol.ScreenState(packet[11], packet[12], packet[13]);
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
                // 接管或读回失败后禁止重发，直至用户主动重新启用。
                HasYielded = _device.ReadScreen() != expected;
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
        if (!_device.Write(BuildClockPacket(style))) return false;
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
            if (EnsureOpen() && _device.Write(BuildClockPacket(style)))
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
                WriteLayout(GetStaticLayout());
                WriteText(text);
            }
        }
        else if (_settings.TypewriterSync && timings is { Count: > 0 })
            StartTypewriterSync(text, timings, layout);
        else if (_settings.Typewriter)
            StartTypewriter(text, CalculateTypewriterSpeed(text, durationMs), layout: layout);
        else
        {
            WriteLayout(layout ?? GetStaticLayout());
            WriteText(text);
        }
    }

    private void StartTypewriter(string text, int speedMs, Action? onComplete = null, Protocol.Layout? layout = null)
    {
        WriteLayout(layout ?? GetStaticLayout());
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
        WriteLayout(layout ?? GetStaticLayout());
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
        WriteLayout(GetStaticLayout());
        var runes = text.EnumerateRunes().ToArray();
        var threshold = Math.Max(4, _settings.ScrollThreshold);
        var lastStart = runes.Length;
        var tailWidth = 0;
        var tailBytes = 0;
        while (lastStart > 0)
        {
            var rune = runes[lastStart - 1];
            var width = rune.Value > 0x2E80 ? 2 : 1;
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
            var runeWidth = rune.Value > 0x2E80 ? 2 : 1;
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
            var runeWidth = rune.Value > 0x2E80 ? 2 : 1;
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
            var runeWidth = rune.Value > 0x2E80 ? 2 : 1;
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
                WriteLayout(GetStaticLayout());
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
                if (_disposed || generation != _effectGeneration) return;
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

    private void WriteText(string text)
    {
        // 排队中的歌词可能还没发送首字，暂停时不能把前奏倒数当成已显示的歌词。
        if (EnsureOpen() && _device.Write(Protocol.BuildTextPacket(text)))
            _hasLyricText = !double.IsNaN(_lastLineStartMs);
    }

    private bool WriteLayout(Protocol.Layout layout) => EnsureOpen() && _device.Write(Protocol.BuildLayoutPacket(layout));
    private bool EnsureOpen() => _device.IsConnected || _device.Open();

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
            if (EndPreview()) ShowClock();
            _disposed = true;
            CancelPending();
            StopEffect();
        }
    }
}

public sealed record CharTiming(string Text, int StartMs, int DurationMs);
