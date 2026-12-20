using System;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public interface IHaloPixelBarDevice : IDisposable
{
    bool IsConnected { get; }
    bool Open();
    bool Write(byte[] packet);
    // 持有设备锁后才检查启用状态和取消标记；null 表示没有发送。
    bool? Write(byte[] packet, object connectionId, Func<bool> canWrite);
    Protocol.ScreenState? ReadScreen();
    // 回包与连接标识必须在同一设备锁内取得。
    byte[]? ReadAmbientLight(out object? connectionId);
}
