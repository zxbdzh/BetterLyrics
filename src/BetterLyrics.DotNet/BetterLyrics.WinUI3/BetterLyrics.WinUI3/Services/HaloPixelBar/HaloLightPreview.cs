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
    private readonly Action<byte[]> _write;
    private readonly Func<long> _elapsedMs;
    private readonly byte[] _original;
    private readonly long _durationMs;
    private readonly int _maxPulses;
    private byte[] _last;
    private byte[]? _pending;
    private long _lastPulseMs = -460;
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
    internal HaloFrameDecision ApplyFrame(HaloLightFrame frame, long capturedMs, bool smooth)
    {
        if (_stopped || _pending != null) return HaloFrameDecision.Stopped;
        var now = _elapsedMs();
        if (now >= _durationMs) { Dispose(); return HaloFrameDecision.Stopped; }
        if (smooth)
        {
            // 限时短测不走这条路径。每 250 ms 取一次底色，允许少量调度抖动，不补写积压的帧。
            if (_maxPulses != int.MaxValue || frame.IsPulse || _bright) return HaloFrameDecision.Ignored;
            if (now - _lastSmoothMs < 220) return HaloFrameDecision.Spacing;
            if (_last[1] == 3 && _last[18] == Brightness(frame) && Math.Abs(frame.Color.R - _last[SteadyRgb]) < 3 &&
                Math.Abs(frame.Color.G - _last[SteadyRgb + 1]) < 3 && Math.Abs(frame.Color.B - _last[SteadyRgb + 2]) < 3)
                return HaloFrameDecision.Ignored;
        }
        // 重拍模式下提亮与回落交替，跳过的提亮不会产生额外回落。
        else if (_last[1] == 1 ? frame.IsPulse : frame.IsPulse == _bright) return HaloFrameDecision.Ignored;
        if (!CheckFrameTime(now, capturedMs)) return HaloFrameDecision.Expired;
        if (!StillOwned()) return HaloFrameDecision.Stopped;

        // 查询也可能耗时。写入前再次看时钟，过期重拍连同它的回落一起丢弃。
        now = _elapsedMs();
        if (now >= _durationMs) { Dispose(); return HaloFrameDecision.Stopped; }
        if (!CheckFrameTime(now, capturedMs)) return HaloFrameDecision.Expired;
        if (frame.IsPulse && now - _lastPulseMs < 460) return HaloFrameDecision.Spacing;

        // 构造时只读。第一帧再次核对连接和灯态后，才执行获准的模式切换。
        if (_enterBreathing)
        {
            var breathing = (byte[])_original.Clone();
            breathing[1] = 1;
            if (!Change(breathing)) return HaloFrameDecision.Stopped;
            _enterBreathing = false;
            if (!CheckFrameTime(_elapsedMs(), capturedMs)) return HaloFrameDecision.Expired;
        }
        var target = (byte[])_original.Clone();
        target[1] = 3;
        target[SteadyRgb] = frame.Color.R;
        target[SteadyRgb + 1] = frame.Color.G;
        target[SteadyRgb + 2] = frame.Color.B;
        target[SteadyRgb + 3] = Brightness(frame);
        if (!Change(target)) return HaloFrameDecision.Stopped;
        if (smooth) _lastSmoothMs = now;
        _bright = frame.IsPulse;
        if (_bright)
        {
            _lastPulseMs = now;
            _pulses++;
        }
        else if (_pulses == _maxPulses) Dispose();
        return HaloFrameDecision.Verified;
    }

    private byte Brightness(HaloLightFrame frame)
    {
        if (_ceiling == 0) return frame.Brightness;
        var color = frame.Color;
        var peak = Math.Max(color.R, Math.Max(color.G, color.B));
        return Math.Min(_ceiling, (byte)(peak >= 215 ? 60 : peak >= 128 ? 40 : 20));
    }

    internal bool IsDimmed => _pending == null && _last[18] == 20 && CurrentColor is { R: <= 30, G: <= 30, B: <= 30 };

    // 只在切歌、暂停或断流的边沿调用一次；不能把积压的节奏帧当作过渡帧。
    internal void Dim()
    {
        if (_stopped || _pending != null || _last == _original || _last[1] != 3 || IsDimmed) return;
        var peak = Math.Max(_last[15], Math.Max(_last[16], _last[17]));
        var dark = (byte[])_last.Clone();
        for (var i = 15; i <= 17; i++) dark[i] = (byte)(dark[i] * 30 / Math.Max(30, (int)peak));
        dark[18] = 20;
        Dimming = true;
        try { if (StillOwned()) Change(dark); }
        finally { Dimming = false; }
    }

    private bool CheckFrameTime(long now, long capturedMs)
    {
        if (capturedMs >= 0 && capturedMs <= now && now - capturedMs <= 60) return true;
        if (_bright) Dispose();
        return false;
    }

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

    private bool Change(byte[] target)
    {
        var mode = target[1];
        var presetOffset = 3 + (mode - 1) * 6;
        var packet = HaloLightReportEncoder.EncodePreset(mode, target.AsSpan(presetOffset, 5));

        if (_last.AsSpan().SequenceEqual(target)) return true;
        _pending = target;
        try { _write(packet); }
        catch (OperationCanceledException) { _pending = null; throw; }
        if (!StillOwned()) return false;
        // 仅当 44 字节仍与写前完全一致时再查一次，不重发。其他配置（含手动关灯）已在上面让控。
        if (_last != target && !StillOwned()) return false;
        if (_last != target) throw new IOException($"花再灯效 {mode} 两次回读仍为写入前的设置。");
        _pending = null;
        return true;
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        IsRestoring = true;
        if (_last == _original && _pending == null) return;
        if (!StillOwned() || _last.AsSpan().SequenceEqual(_original)) return;

        // 恒亮模式单独记忆颜色。先还原它，再切回接管前的模式；每步都核对控制权。
        var saved = (byte[])_original.Clone();
        saved[1] = 3;
        if (!_last.AsSpan().SequenceEqual(saved) && !Change(saved)) return;
        if (!_last.AsSpan().SequenceEqual(_original) && StillOwned()) Change(_original);
    }
}
