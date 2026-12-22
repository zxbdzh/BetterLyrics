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
    private long _lastSmoothMs = -220;
    private int _pulses;
    private bool _bright;
    private bool _stopped;

    internal HaloLightPreview(
        Func<byte[]> read, Action<byte[]> write, Func<long> elapsedMs,
        long durationMs = 12000, int maxPulses = 12)
    {
        _read = read;
        _write = write;
        _elapsedMs = elapsedMs;
        _durationMs = durationMs;
        _maxPulses = maxPulses;
        _original = _last = (byte[])read().Clone();
        // 只从已验证的呼吸模式进入恒亮。熄灯、未知布局或其他模式一律不接管。
        _stopped = _original.Length != 44 || _original[0] != 0x13 || _original[1] != 1
            || _original[41] != 1 || _original[19] != 0xff;
        for (var i = 0; !_stopped && i < 7; i++)
            _stopped = _original[2 + i * 6] != i + 1;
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
            if (_last[1] == 3 && Math.Abs(frame.Color.R - _last[SteadyRgb]) < 3 &&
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

        var target = (byte[])_original.Clone();
        target[1] = 3;
        target[SteadyRgb] = frame.Color.R;
        target[SteadyRgb + 1] = frame.Color.G;
        target[SteadyRgb + 2] = frame.Color.B;
        target[SteadyRgb + 3] = frame.Brightness;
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
        _stopped = true;
        return false;
    }

    private bool Change(byte[] target)
    {
        var mode = target[1];
        var presetOffset = 3 + (mode - 1) * 6;
        var packet = HaloLightReportEncoder.EncodePreset(mode, target.AsSpan(presetOffset, 5));

        _pending = target;
        _write(packet);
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

        // 动态颜色没有固定白名单。先还原独立的恒亮预设，再切回呼吸，每一步都核对控制权。
        var saved = (byte[])_original.Clone();
        saved[1] = 3;
        if (!_last.AsSpan().SequenceEqual(saved) && !Change(saved)) return;
        if (StillOwned()) Change(_original);
    }
}
