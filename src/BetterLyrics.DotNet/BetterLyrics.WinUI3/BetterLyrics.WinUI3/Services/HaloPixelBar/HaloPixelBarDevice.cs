using HidSharp;
using System;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed class HaloPixelBarDevice : IHaloPixelBarDevice
{
    private readonly object _sync = new();
    private HidStream? _stream;
    private object? _connectionId;
    private bool _disposed;

    public bool IsConnected
    {
        get { lock (_sync) return _stream != null; }
    }

    internal object? ConnectionId
    {
        get { lock (_sync) return _connectionId; }
    }

    public static HidDevice? FindDevice()
    {
        try
        {
            return DeviceList.Local.GetHidDevices().FirstOrDefault(device =>
                (device.GetProductName() ?? "").Contains(Protocol.DeviceName) &&
                device.GetMaxOutputReportLength() > 0 &&
                device.GetReportDescriptor().DeviceItems.Any(item =>
                    item.Usages.GetAllValues().Any(Protocol.MatchesDeviceUsagePage)));
        }
        catch
        {
            return null;
        }
    }

    public bool Open()
    {
        lock (_sync)
        {
            if (_disposed) return false;
            if (_stream != null) return true;
            try
            {
                var device = FindDevice();
                if (device == null || !device.TryOpen(out var stream)) return false;
                stream.WriteTimeout = 500;
                _stream = stream;
                // 同一设备实例重开底层流时，旧快照也必须失效。
                _connectionId = new object();
                return true;
            }
            catch
            {
                Close();
                return false;
            }
        }
    }

    public bool Write(byte[] packet)
    {
        lock (_sync)
        {
            if (_stream == null) return false;
            try
            {
                _stream.Write(packet);
                return true;
            }
            catch
            {
                Close();
                return false;
            }
        }
    }

    public Protocol.ScreenState? ReadScreen()
    {
        lock (_sync)
        {
            var report = ReadReport(Protocol.BuildScreenQuery());
            if (report != null) return Protocol.ParseScreen(report);
            // 断开后主流仍可能非空。让重连计时器换新连接，屏幕控制仍需用户恢复。
            Close();
            return null;
        }
    }

    internal HaloAudioState? ReadAudio(object connection, System.Threading.CancellationToken token)
    {
        lock (_sync)
        {
            if (_stream == null || !ReferenceEquals(_connectionId, connection)) return null;
            return HaloAudioState.Read(packet => token.IsCancellationRequested ? null : ReadReport(packet));
        }
    }
    public byte[]? ReadAmbientLight(out object? connectionId)
    {
        lock (_sync)
        {
            connectionId = _connectionId;
            return ReadReport(HaloAmbientLightProtocol.BuildQuery());
        }
    }

    public bool? Write(byte[] packet, object connectionId, Func<bool> canWrite)
    {
        lock (_sync)
        {
            if (_stream == null || !ReferenceEquals(_connectionId, connectionId) || !canWrite()) return null;
            return Write(packet);
        }
    }

    private byte[]? ReadReport(byte[] request)
    {
        lock (_sync)
        {
            // 原连接可能积压之前的回复，临时打开同一个接口读本次查询，不能换到另一台设备。
            try
            {
                if (_stream == null || !_stream.Device.TryOpen(out var query)) return null;
                using (query)
                {
                    query.WriteTimeout = 120;
                    query.Write(request);
                    return Protocol.ReadReply(request[3], timeout =>
                    {
                        query.ReadTimeout = timeout;
                        return query.Read();
                    });
                }
            }
            catch (Exception error) when (error is System.IO.IOException or TimeoutException
                                          or InvalidOperationException or UnauthorizedAccessException)
            {
                return null;
            }
        }
    }
    public void Close()
    {
        lock (_sync)
        {
            try { _stream?.Dispose(); }
            catch { }
            _stream = null;
            _connectionId = null;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            Close();
        }
    }
}
