using System;
using System.Runtime.InteropServices;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal sealed class HaloDesktopStatus
{
    private long _idle, _total;
    private long _sampleAt;
    private (int Cpu, int Memory)? _load;

    public static int? Battery()
    {
        return GetSystemPowerStatus(out var status) && status.Flags != 255 && (status.Flags & 128) == 0 &&
            status.Percent <= 100 ? status.Percent : null;
    }

    [StructLayout(LayoutKind.Sequential, Size = 12)]
    private struct PowerStatus { public byte Ac, Flags, Percent; }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out PowerStatus status);
    public static bool IsLocked()
    {
        // 当前会话的 WTSInfoEx。只读状态和锁定位；断开或无法判断时不显示私人内容。
        const int sessionInfoEx = 25;
        if (!WTSQuerySessionInformationW(0, -1, sessionInfoEx, out var data, out var bytes)) return true;
        try
        {
            // WTSINFOEXW 的 Level1 联合体按 8 字节对齐，状态、标志分别在其 +4 和 +8。
            return data == 0 || bytes < 20 || Marshal.ReadInt32(data) != 1 ||
                Marshal.ReadInt32(data, 12) != 0 || Marshal.ReadInt32(data, 16) != 1;
        }
        finally { WTSFreeMemory(data); }
    }

    public (int Cpu, int Memory)? Sample(long now)
    {
        if (now < _sampleAt) return _load;
        var stale = _total == 0 || now - _sampleAt > 5000;
        _sampleAt = now + 5000;
        _load = null;
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
        {
            _total = 0;
            return null;
        }
        // 内核时间包含空闲时间，首个样本或睡眠后的旧基线不能当作当前负载。
        var elapsed = kernel + user - _total;
        var idleDelta = idle - _idle;
        _total = kernel + user;
        _idle = idle;
        if (stale || elapsed <= 0 || idleDelta < 0 || idleDelta > elapsed) return null;
        var memory = new MemoryStatus { Length = Marshal.SizeOf<MemoryStatus>() };
        if (!GlobalMemoryStatusEx(ref memory) || memory.Load is < 0 or > 100) return null;
        return _load = ((int)Math.Round(100.0 * (elapsed - idleDelta) / elapsed), memory.Load);
    }

    // MEMORYSTATUSEX 的其余 7 个 UInt64 由系统填写，无需保存。
    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct MemoryStatus { public int Length, Load; }

    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(nint server, int session, int info, out nint data, out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(nint data);
    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out long idle, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatus memory);
}
