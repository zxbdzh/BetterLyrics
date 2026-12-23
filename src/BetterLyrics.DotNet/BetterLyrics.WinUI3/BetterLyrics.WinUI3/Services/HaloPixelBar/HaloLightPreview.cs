using System;
using System.IO;
using BetterLyrics.Core.Helpers;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloFrameDecision { Ignored, Stopped, Expired, Spacing, Verified }

/// <summary>
/// A106 灯光控制。独立的发送线程顺序调用，读取端提供已校验的 44 字节灯光配置。
/// 首帧传底色，之后传平滑帧或重拍和回落。暂停、断流或到时由调用方立即释放。
/// </summary>
internal sealed class HaloLightPreview : IDisposable
{
    private const int SteadyRgb = 15;
    private readonly Func<byte[]> _read;
    private readonly Func<byte[], Func<bool>, bool> _write;
    private readonly Func<long> _elapsedMs;
    private readonly byte[] _original;
    private readonly long _durationMs;
    private readonly int _maxPulses;
    private byte[] _last;
    private byte[]? _pending;
    private long _lastPulseMs = -460;
    private long? _lastBeatCapturedMs;
    private bool _liveBeat;
    private long _frameSendMs;
    private readonly byte _ceiling;
    private bool _enterBreathing;
    internal bool ManualChange { get; private set; }
    internal bool Dimming { get; private set; }
    internal byte[] Expected => (byte[])(_pending ?? _last).Clone();

    // 还原指令可能丢失。仅在保留原快照的同一连接上接受完整匹配的上一步。
    internal bool CanResumeRestore(byte[] actual) =>
        IsRestoring && _pending != null && _last.AsSpan().SequenceEqual(actual);

    // 仅供暂停更新后的只读复核。已让出的会话不会再走这里。
    internal void ConfirmExpected(byte[] actual)
    {
        var applied = (_pending ?? _last).AsSpan().SequenceEqual(actual);
        if (!applied && !CanResumeRestore(actual)) return;
        if (IsRestoring) _stopped = false;
        if (_pending == null) return;
        if (applied) _last = _pending;
        _pending = null;
        _enterBreathing = false;
    }
    internal BetterLyrics.Core.Models.Domain.AppColor? CurrentColor => _last[1] == 3 && _last != _original
        ? new(255, _last[SteadyRgb], _last[SteadyRgb + 1], _last[SteadyRgb + 2]) : null;
    private long _lastSmoothMs = -220;
    private int _pulses;
    private bool _bright;
    private bool _stopped;

    internal HaloLightPreview(
        Func<byte[]> read, Action<byte[]> write, Func<long> elapsedMs,
        long durationMs = 12000, int maxPulses = 12, int? ceiling = null, byte[]? approved = null)
        : this(read, (packet, beginWrite) =>
        {
            if (!beginWrite()) return false;
            write(packet);
            return true;
        }, elapsedMs, durationMs, maxPulses, ceiling, approved) { }

    internal HaloLightPreview(
        Func<byte[]> read, Func<byte[], Func<bool>, bool> write, Func<long> elapsedMs,
        long durationMs, int maxPulses, int? ceiling, byte[]? approved = null)
    {
        _read = read;
        _write = write;
        _elapsedMs = elapsedMs;
        _durationMs = durationMs;
        _maxPulses = maxPulses;
        _original = _last = (byte[])read().Clone();
        // 仅用户明确确认的完整快照可以从其他已开灯模式切入，仍须能恢复这份预设。
        var mode = _original.Length == 44 ? _original[1] : 0;
        _stopped = mode is < 1 or > 6 || _original[0] != 0x13 || _original[41] != 1 || _original[19] != 0xff;
        for (var i = 0; !_stopped && i < 7; i++)
            _stopped = _original[2 + i * 6] != i + 1;
        if (_stopped) return;
        if (ceiling is not null)
        {
            if (ceiling is not (0 or 20 or 40 or 60)) throw new ArgumentOutOfRangeException(nameof(ceiling));
            _ceiling = (byte)(ceiling > 0 ? ceiling.Value : _original[6 * mode] >= 40 ? 40 : 20);
        }
        if (mode == 1) return;
        if (ceiling == null || !_original.AsSpan().SequenceEqual(approved) || _original[6 * mode] is not (20 or 40 or 60))
        {
            _stopped = true;
            return;
        }
        _enterBreathing = true;
    }

    internal bool CanControl => !_stopped;
    internal long NowMs => _elapsedMs();

    // 正式模式由歌曲生命周期结束；不放宽单次试听的默认预算。
    internal static HaloLightPreview ForCurrentSong(Func<byte[]> read, Action<byte[]> write, Func<long> clock) =>
        new(read, write, clock, long.MaxValue, int.MaxValue);

    internal bool CheckOwnership() => !_stopped && StillOwned();

    internal bool IsRestoring { get; private set; }

    internal bool IsOriginalCurrent() => _read().AsSpan().SequenceEqual(_original);

    internal bool HasSameOriginalConfiguration(HaloLightPreview other) =>
        _original.AsSpan().SequenceEqual(other._original);

    // 时间与 elapsedMs 共用本次试听的单调时钟，不能用歌曲进度代替。
    public void Apply(HaloLightFrame frame, long capturedMs, bool smooth = false) => ApplyFrame(frame, capturedMs, smooth);

    // 真机和离线对照只使用这一处写前判断。一个事件只返回一个结果，不重复计数。
    internal HaloFrameDecision ApplyFrame(HaloLightFrame frame, long capturedMs, bool smooth, int beatSpacingMs = 0)
    {
        if (_stopped || _pending != null) return HaloFrameDecision.Stopped;
        var now = _elapsedMs();
        if (now >= _durationMs) { Dispose(); return HaloFrameDecision.Stopped; }
        var beats = smooth && beatSpacingMs > 0;
        if (smooth)
        {
            // 短测仍走原来的限时双档模式；日常平滑必须显式开启重拍。
            if (_maxPulses != int.MaxValue || !beats && (frame.IsPulse || _bright)) return HaloFrameDecision.Ignored;
            if (frame.IsPulse)
            {
                // 先有一帧已确认的底光；亮度档相同也必须真的提高 RGB。
                if (_bright || _last == _original || _last[1] != 3 ||
                    Peak(frame.Color.R, frame.Color.G, frame.Color.B) <= Peak(_last[15], _last[16], _last[17]))
                    return HaloFrameDecision.Ignored;
            }
            else if (frame.IsBeatReturn != _bright) return HaloFrameDecision.Ignored;
            else if (!_bright)
            {
                if (now - _lastSmoothMs < 220) return HaloFrameDecision.Spacing;
                if (_last[1] == 3 && _last[18] == Brightness(frame) && Math.Abs(frame.Color.R - _last[SteadyRgb]) < 3 &&
                    Math.Abs(frame.Color.G - _last[SteadyRgb + 1]) < 3 && Math.Abs(frame.Color.B - _last[SteadyRgb + 2]) < 3)
                    return HaloFrameDecision.Ignored;
            }
        }
        // 重拍模式下提亮与回落交替，跳过的提亮不会产生额外回落。
        else if (_last[1] == 1 ? frame.IsPulse : frame.IsPulse == _bright) return HaloFrameDecision.Ignored;
        if (!CheckFrameTime(now, capturedMs)) return HaloFrameDecision.Expired;
        // 档位密度按采样时间；真机实际写入另保留至少 300 ms 的提亮间隔。
        if (frame.IsPulse && (now - _lastPulseMs < (beats ? 300 : 460) ||
            beats && _lastBeatCapturedMs is { } lastBeat && capturedMs - lastBeat < beatSpacingMs))
            return HaloFrameDecision.Spacing;

        // 构造时只读。第一帧再次核对连接和灯态后，才执行获准的模式切换。
        if (_enterBreathing)
        {
            var breathing = (byte[])_original.Clone();
            breathing[1] = 1;
            var switched = Change(breathing, capturedMs);
            if (switched != HaloFrameDecision.Verified) return switched;
            _enterBreathing = false;
            if (!CheckFrameTime(_elapsedMs(), capturedMs)) return HaloFrameDecision.Expired;
        }
        var target = (byte[])_original.Clone();
        target[1] = 3;
        target[SteadyRgb] = frame.Color.R;
        target[SteadyRgb + 1] = frame.Color.G;
        target[SteadyRgb + 2] = frame.Color.B;
        target[SteadyRgb + 3] = Brightness(frame);
        var decision = Change(target, capturedMs, beats && frame.IsPulse);
        if (decision != HaloFrameDecision.Verified) return decision;
        now = _frameSendMs;
        if (smooth && !frame.IsPulse) _lastSmoothMs = now;
        _bright = frame.IsPulse;
        if (_bright)
        {
            _lastPulseMs = now;
            if (beats) _lastBeatCapturedMs = capturedMs;
            _pulses++;
        }
        else
        {
            _liveBeat = false;
            if (_pulses == _maxPulses) Dispose();
        }
        return HaloFrameDecision.Verified;
    }

    private byte Brightness(HaloLightFrame frame)
    {
        if (_ceiling == 0) return frame.Brightness;
        var color = frame.Color;
        var peak = Peak(color.R, color.G, color.B);
        return Math.Min(_ceiling, (byte)(peak >= 215 ? 60 : peak >= 128 ? 40 : 20));
    }

    private static byte Peak(byte r, byte g, byte b) => Math.Max(r, Math.Max(g, b));

    internal HaloFrameDecision ReturnBeat(HaloLightFrame? ambient, long dueMs, int beatSpacingMs)
    {
        var frame = ambient ?? new HaloLightFrame(DimColor(), false);
        return ApplyFrame(frame with { IsBeatReturn = true }, dueMs, true, beatSpacingMs);
    }

    internal void EndBeat()
    {
        if (!_liveBeat || _stopped) return;
        if (_pending != null) { Dispose(); return; }
        try { Dim(); }
        catch (IOException)
        {
            // 压暗没有确认时，恢复前重新核对完整灯态；手动关灯或换预设立即让控。
            Dispose();
            throw;
        }
    }

    private BetterLyrics.Core.Models.Domain.AppColor DimColor()
    {
        var peak = Math.Max(30, (int)Peak(_last[15], _last[16], _last[17]));
        return new(255, (byte)(_last[15] * 30 / peak), (byte)(_last[16] * 30 / peak), (byte)(_last[17] * 30 / peak));
    }

    internal bool IsDimmed => _pending == null && _last[18] == 20 && CurrentColor is { R: <= 30, G: <= 30, B: <= 30 };

    // 只在切歌、暂停或断流的边沿调用一次；不能把积压的节奏帧当作过渡帧。
    internal void Dim()
    {
        if (_stopped || _pending != null || _last == _original || _last[1] != 3 || IsDimmed) return;
        var color = DimColor();
        var dark = (byte[])_last.Clone();
        dark[15] = color.R;
        dark[16] = color.G;
        dark[17] = color.B;
        dark[18] = 20;
        Dimming = true;
        try { if (StillOwned() && Change(dark) == HaloFrameDecision.Verified && _liveBeat) _liveBeat = _bright = false; }
        finally { Dimming = false; }
    }

    private bool CheckFrameTime(long now, long capturedMs)
    {
        if (IsFresh(now, capturedMs)) return true;
        if (_bright) Dispose();
        return false;
    }

    internal static bool IsFresh(long now, long capturedMs) => capturedMs >= 0 && capturedMs <= now && now - capturedMs <= 60;

    private bool StillOwned()
    {
        var actual = _read();
        if (actual.AsSpan().SequenceEqual(_last)) return true;
        // 发送后若抛错，只有回读精确匹配该次目标时才能据此恢复。
        if (_pending != null && actual.AsSpan().SequenceEqual(_pending))
        {
            _last = _pending;
            return true;
        }
        ManualChange = true;
        _stopped = true;
        return false;
    }

    private HaloFrameDecision Change(byte[] target, long? capturedMs = null, bool pulse = false)
    {
        var mode = target[1];
        var presetOffset = 3 + (mode - 1) * 6;
        var packet = HaloLightReportEncoder.EncodePreset(mode, target.AsSpan(presetOffset, 5));

        // 正常帧只查一次写前状态，放在设备锁内。核对后再计时，等待和查询都可能耗尽这一拍。
        bool expired = false;
        bool BeginWrite()
        {
            if (!StillOwned()) return false;
            if (capturedMs is { } at)
            {
                _frameSendMs = _elapsedMs();
                if (_frameSendMs >= _durationMs || !IsFresh(_frameSendMs, at))
                {
                    expired = true;
                    return false;
                }
            }
            if (pulse) _liveBeat = true;
            _pending = target;
            return true;
        }

        // 底光恰好等于当前颜色时无需重复写，但仍须确认灯态并结束这一拍。
        if (_last.AsSpan().SequenceEqual(target))
        {
            if (!StillOwned()) return HaloFrameDecision.Stopped;
            _frameSendMs = _elapsedMs();
            return HaloFrameDecision.Verified;
        }
        try
        {
            if (!_write(packet, BeginWrite))
            {
                if (ManualChange) return HaloFrameDecision.Stopped;
                if (!expired) throw new IOException("灯效未确认");
                // 退出写锁后再还原；过期的回落不能补发，也不能让灯停在高亮。
                if (_frameSendMs >= _durationMs) { Dispose(); return HaloFrameDecision.Stopped; }
                if (_bright) Dispose();
                return HaloFrameDecision.Expired;
            }
        }
        catch (OperationCanceledException)
        {
            _pending = null;
            if (pulse) _liveBeat = false;
            throw;
        }
        if (!StillOwned()) return HaloFrameDecision.Stopped;
        // 仅当 44 字节仍与写前完全一致时再查一次，不重发。其他配置（含手动关灯）已在上面让控。
        if (_last != target && !StillOwned()) return HaloFrameDecision.Stopped;
        if (_last != target) throw new IOException($"花再灯效 {mode} 两次回读仍为写入前的设置。");
        _pending = null;
        return HaloFrameDecision.Verified;
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        IsRestoring = true;
        if (_last == _original && _pending == null) return;
        if (!StillOwned() || _last.AsSpan().SequenceEqual(_original)) return;
        _pending = null; // 上次写入的结果已经核实，后续写前只认刚确认的那一份。

        // 恒亮模式单独记忆颜色。先还原它，再切回接管前的模式；每步都核对控制权。
        var saved = (byte[])_original.Clone();
        saved[1] = 3;
        if (!_last.AsSpan().SequenceEqual(saved) && Change(saved) != HaloFrameDecision.Verified) return;
        if (!_last.AsSpan().SequenceEqual(_original) && StillOwned()) Change(_original);
    }
}
