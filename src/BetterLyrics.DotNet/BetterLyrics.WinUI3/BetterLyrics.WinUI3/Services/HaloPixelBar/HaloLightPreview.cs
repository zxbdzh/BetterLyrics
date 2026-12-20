using System;
using System.IO;
using BetterLyrics.Core.Helpers;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

/// <summary>
/// A106 单次试听。独立的发送线程顺序调用，读取端提供已校验的 44 字节灯光配置。
/// 首帧传底色，之后只传提亮和回落。暂停、断流或到时由调用方立即释放，不等下一帧。
/// </summary>
internal sealed class HaloLightPreview : IDisposable
{
    private const int SteadyRgb = 15;
    private readonly Func<byte[]> _read;
    private readonly Action<byte[]> _write;
    private readonly Func<long> _elapsedMs;
    private readonly byte[] _original;
    private byte[] _last;
    private byte[]? _pending;
    private long _lastPulseMs = -460;
    private int _pulses;
    private bool _bright;
    private bool _stopped;

    public HaloLightPreview(Func<byte[]> read, Action<byte[]> write, Func<long> elapsedMs)
    {
        _read = read;
        _write = write;
        _elapsedMs = elapsedMs;
        _original = _last = (byte[])read().Clone();
        // 只从已验证的呼吸模式进入恒亮。熄灯、未知布局或其他模式一律不接管。
        _stopped = _original.Length != 44 || _original[0] != 0x13 || _original[1] != 1
            || _original[41] != 1 || _original[19] != 0xff;
        for (var i = 0; !_stopped && i < 7; i++)
            _stopped = _original[2 + i * 6] != i + 1;
    }

    // 时间与 elapsedMs 共用本次试听的单调时钟，不能用歌曲进度代替。
    public void Apply(HaloLightFrame frame, long capturedMs)
    {
        if (_stopped || _pending != null) return;
        if (_elapsedMs() >= 12000) { Dispose(); return; }
        // 首帧必须是底色，之后提亮与回落交替，跳过的提亮不会产生额外回落。
        if (_last[1] == 1 ? frame.IsPulse : frame.IsPulse == _bright) return;
        if (!StillOwned()) return;

        // 查询也可能耗时。写入前再次看时钟，过期重拍连同它的回落一起丢弃。
        var now = _elapsedMs();
        if (now >= 12000) { Dispose(); return; }
        if (capturedMs < 0 || capturedMs > now || now - capturedMs > 60)
        {
            if (_bright) Dispose();
            return;
        }
        if (frame.IsPulse && now - _lastPulseMs < 460) return;

        var target = (byte[])_original.Clone();
        target[1] = 3;
        target[SteadyRgb] = frame.Color.R;
        target[SteadyRgb + 1] = frame.Color.G;
        target[SteadyRgb + 2] = frame.Color.B;
        target[SteadyRgb + 3] = frame.Brightness;
        if (!Change(target)) return;
        _bright = frame.IsPulse;
        if (_bright)
        {
            _lastPulseMs = now;
            _pulses++;
        }
        else if (_pulses == 12) Dispose();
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
        var packet = new byte[Protocol.PacketLen];
        // 0x6B 每次只写一个预设，禁止写总开关或将整份回读原样发回。
        ReadOnlySpan<byte> header = [0x2e, 0xaa, 0xed, 0x6b, 0, 7, 0x13, target[1]];
        header.CopyTo(packet);
        Array.Copy(target, target[1] == 3 ? SteadyRgb : 3, packet, 8, 5);
        for (var i = 1; i < 13; i++) packet[13] = unchecked((byte)(packet[13] + packet[i]));

        _pending = target;
        _write(packet);
        if (!StillOwned()) return false;
        if (_last != target) throw new IOException("花再灯光设置未生效。");
        _pending = null;
        return true;
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        if (_last == _original && _pending == null) return;
        if (!StillOwned() || _last.AsSpan().SequenceEqual(_original)) return;

        // 动态颜色没有固定白名单。先还原独立的恒亮预设，再切回呼吸，每一步都核对控制权。
        var saved = (byte[])_original.Clone();
        saved[1] = 3;
        if (!_last.AsSpan().SequenceEqual(saved) && !Change(saved)) return;
        if (StillOwned()) Change(_original);
    }
}
