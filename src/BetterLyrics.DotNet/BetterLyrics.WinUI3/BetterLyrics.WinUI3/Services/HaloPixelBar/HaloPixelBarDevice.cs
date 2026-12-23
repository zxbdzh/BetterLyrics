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

    object? IHaloPixelBarDevice.ConnectionId => ConnectionId;
    internal object? ConnectionId
    {
        get { lock (_sync) return _connectionId; }
    }

    private readonly HaloTargets _targets = new();
    internal string[] Choices { get { lock (_sync) return _stream == null ? _targets.Paths : []; } }
    internal string Status { get { lock (_sync) return _stream == null ? _targets.Status : HaloCapabilities.Summary; } }
    internal bool Choose(string path)
    {
        lock (_sync) return !_disposed && _stream == null && _targets.Choose(path);
    }

    private HidDevice? FindDevice()
    {
        var candidates = DeviceList.Local.GetHidDevices(0x2D99)
            .Where(d => d.ProductID is 0xA106 or 0xA160).ToArray();
        var endpoints = candidates.Select(device => device.ProductID == 0xA160
            ? new HaloEndpoint(device.DevicePath, device.VendorID, device.ProductID, 0, 0, 0)
            : new HaloEndpoint(device.DevicePath, device.VendorID,
            device.ProductID, device.GetReportDescriptor().DeviceItems.SelectMany(item => item.Usages.GetAllValues())
                .FirstOrDefault(usage => usage == 0xFF140001), device.GetMaxInputReportLength(), device.GetMaxOutputReportLength())).ToArray();
        var path = _targets.Resolve(endpoints);
        return path == null ? null : candidates.Single(d => d.DevicePath == path);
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
                if (device == null) return false;
                if (!device.TryOpen(out var stream))
                {
                    _targets.Disconnected();
                    return false;
                }
                _stream = stream;
                stream.WriteTimeout = 500;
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
            if (_stream == null || !HaloCapabilities.AllowsOutput(packet)) return false;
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
            _targets.Disconnected();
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
