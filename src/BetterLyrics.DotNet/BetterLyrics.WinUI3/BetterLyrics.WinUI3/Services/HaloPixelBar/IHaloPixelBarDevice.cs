using System;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public interface IHaloPixelBarDevice : IDisposable
{
    bool IsConnected { get; }
    // 无法识别连接时只允许手动恢复，不能把另一台音响当作原目标。
    object? ConnectionId => null;
    bool Open();
    bool Write(byte[] packet);
    // 持有设备锁后才检查启用状态和取消标记；null 表示没有发送。
    bool? Write(byte[] packet, object connectionId, Func<bool> canWrite);
    Protocol.ScreenState? ReadScreen();
    // 回包与连接标识必须在同一设备锁内取得。
    byte[]? ReadAmbientLight(out object? connectionId);
}
