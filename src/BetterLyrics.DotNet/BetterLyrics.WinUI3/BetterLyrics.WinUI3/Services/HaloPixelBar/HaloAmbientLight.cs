using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

/// <summary>氛围灯操作结果状态。</summary>
public enum HaloAmbientLightStatus
{
    /// <summary>目标状态已由设备回读确认，结果包含最新快照。</summary>
    Confirmed,
    /// <summary>设备状态在操作前发生变化，需重新读取并由用户重新确认。</summary>
    NeedsReread,
    /// <summary>设备已手动关灯，预设更改未发送。</summary>
    ManualOff,
    /// <summary>设备未连接或 Halo PixelBar 功能已关闭。</summary>
    Offline,
    /// <summary>频谱预览期间暂不操作设备。</summary>
    PreviewActive,
    /// <summary>设备控制权已让出，暂不操作设备。</summary>
    ControlYielded,
    /// <summary>读写异常或回读无法确认，结果未知且不会自动重试。</summary>
    WriteFailedOrUnknown,
    /// <summary>输入模式、颜色或亮度无效，未发送写入。</summary>
    InvalidRequest
}

/// <summary>设备上的预设编号，Off 表示设备报告了关闭状态。</summary>
public enum HaloAmbientLightMode
{
    /// <summary>氛围呼吸，编号 1。</summary>
    Breathing = 1,
    /// <summary>彩虹潮汐，编号 2。</summary>
    RainbowTide = 2,
    /// <summary>固定颜色，编号 3。</summary>
    SolidColor = 3,
    /// <summary>色彩涟漪，编号 4。</summary>
    ColorRipple = 4,
    /// <summary>流光逐影，编号 5。</summary>
    FlowingTrail = 5,
    /// <summary>动感光效，编号 6。</summary>
    DynamicLight = 6,
    /// <summary>关闭状态，编号 7。</summary>
    Off = 7
}

public readonly record struct HaloAmbientLightPreset(
    HaloAmbientLightMode Mode, byte Red, byte Green, byte Blue, byte Brightness, byte Speed);

public sealed class HaloAmbientLightSnapshot
{
    private readonly byte[] _configuration;
    private readonly IReadOnlyList<HaloAmbientLightPreset> _presets;

    public HaloAmbientLightMode ActiveMode { get; }
    public bool IsOn { get; }
    public IReadOnlyList<HaloAmbientLightPreset> Presets => _presets;
    internal object ConnectionId { get; }

    private HaloAmbientLightSnapshot(byte[] configuration, object connectionId)
    {
        ConnectionId = connectionId;
        _configuration = configuration;
        ActiveMode = (HaloAmbientLightMode)configuration[1];
        IsOn = configuration[41] == 1;

        var presets = new HaloAmbientLightPreset[6];
        for (var index = 0; index < presets.Length; index++)
        {
            var offset = 2 + index * 6;
            presets[index] = new((HaloAmbientLightMode)(index + 1), configuration[offset + 1], configuration[offset + 2],
                configuration[offset + 3], configuration[offset + 4], configuration[offset + 5]);
        }
        _presets = Array.AsReadOnly(presets);
    }

    public HaloAmbientLightPreset GetPreset(HaloAmbientLightMode mode)
    {
        var index = (int)mode - 1;
        if (index is < 0 or > 5) throw new ArgumentOutOfRangeException(nameof(mode));
        return _presets[index];
    }

    internal static HaloAmbientLightSnapshot? Create(ReadOnlySpan<byte> configuration, object connectionId)
    {
        if (configuration.Length != 44 || configuration[0] != 0x13 ||
            configuration[1] is < 1 or > 7 || configuration[41] is not (0 or 1))
            return null;

        for (var index = 0; index < 6; index++)
            if (configuration[2 + index * 6] != index + 1) return null;

        if (configuration[38] != 7 ||
            (configuration[41] == 1 ? configuration[1] == 7 : configuration[1] != 7))
            return null;

        return new(configuration.ToArray(), connectionId);
    }

    internal byte[] CopyConfiguration() => (byte[])_configuration.Clone();

    internal bool SameConfiguration(HaloAmbientLightSnapshot other) =>
        _configuration.AsSpan().SequenceEqual(other._configuration);

    internal bool SamePresetsAndReservedData(HaloAmbientLightSnapshot other)
    {
        for (var index = 0; index < _configuration.Length; index++)
            if (index is not (1 or 41) && _configuration[index] != other._configuration[index]) return false;
        return true;
    }

    internal HaloAmbientLightSnapshot WithPreset(HaloAmbientLightMode mode, uint rgb24, byte brightness)
    {
        var updated = CopyConfiguration();
        var offset = 2 + ((int)mode - 1) * 6;
        updated[1] = (byte)mode;
        updated[offset + 1] = (byte)(rgb24 >> 16);
        updated[offset + 2] = (byte)(rgb24 >> 8);
        updated[offset + 3] = (byte)rgb24;
        updated[offset + 4] = brightness;
        return new(updated, ConnectionId);
    }
}

public sealed record HaloAmbientLightResult(
    HaloAmbientLightStatus Status, HaloAmbientLightSnapshot? Snapshot);

internal static class HaloAmbientLightProtocol
{
    private static ReadOnlySpan<byte> Query => [0x2E, 0xAA, 0xED, 0x6A, 0x00, 0x00, 0x01];
    private static ReadOnlySpan<byte> ReplyHeader => [0x2F, 0xBB, 0xEC, 0x6A, 0x00, 0x2C];

    internal static byte[] BuildQuery()
    {
        var packet = new byte[Protocol.PacketLen];
        Query.CopyTo(packet);
        return packet;
    }

    internal static HaloAmbientLightSnapshot? ParseReport(ReadOnlySpan<byte> report, object connectionId)
    {
        if (report.Length != Protocol.PacketLen || !report[..6].SequenceEqual(ReplyHeader)) return null;

        var checksum = 0;
        for (var index = 1; index < 50; index++) checksum += report[index];
        if (report[50] != (byte)checksum) return null;

        return HaloAmbientLightSnapshot.Create(report.Slice(6, 44), connectionId);
    }
}

internal static class HaloLightReportEncoder
{
    internal static byte[] EncodePreset(byte mode, ReadOnlySpan<byte> preset)
    {
        if (mode is < 1 or > 6) throw new ArgumentOutOfRangeException(nameof(mode));
        if (preset.Length != 5) throw new ArgumentException("A106 灯效预设必须包含 5 字节。", nameof(preset));

        var packet = CreateHeader();
        packet[6] = 0x13;
        packet[7] = mode;
        preset.CopyTo(packet.AsSpan(8, 5));
        SetChecksum(packet);
        return packet;
    }

    internal static byte[] EncodePower(bool isOn)
    {
        var packet = CreateHeader();
        packet[10] = isOn ? (byte)1 : (byte)0;
        packet[11] = 0xFF;
        packet[12] = 0xFF;
        SetChecksum(packet);
        return packet;
    }

    private static byte[] CreateHeader() => [0x2E, 0xAA, 0xED, 0x6B, 0x00, 0x07, .. new byte[58]];

    private static void SetChecksum(byte[] packet)
    {
        var checksum = 0;
        for (var index = 1; index < 13; index++) checksum += packet[index];
        packet[13] = (byte)checksum;
    }
}

internal sealed class HaloAmbientLightController(IHaloPixelBarDevice device, HaloPixelBarSettings settings,
    CancellationToken cancellationToken = default)
{
    internal HaloAmbientLightResult Read()
    {
        if (!device.IsConnected) return Result(HaloAmbientLightStatus.Offline);
        var snapshot = ReadSnapshot();
        if (snapshot is null) return Result(HaloAmbientLightStatus.WriteFailedOrUnknown);
        return Result(snapshot.IsOn ? HaloAmbientLightStatus.Confirmed : HaloAmbientLightStatus.ManualOff, snapshot);
    }

    internal HaloAmbientLightResult Apply(
        HaloAmbientLightSnapshot? expected, HaloAmbientLightMode mode, uint rgb24, int brightness)
    {
        if (expected is null || (int)mode is < 1 or > 6 || rgb24 > 0xFFFFFF || brightness is not (20 or 40 or 60))
            return Result(HaloAmbientLightStatus.InvalidRequest);
        if (!device.IsConnected) return Result(HaloAmbientLightStatus.Offline);

        var current = ReadSnapshot();
        if (current is null) return Result(HaloAmbientLightStatus.WriteFailedOrUnknown);
        if (!ReferenceEquals(current.ConnectionId, expected.ConnectionId))
            return Result(HaloAmbientLightStatus.NeedsReread, current);
        if (!current.IsOn) return Result(HaloAmbientLightStatus.ManualOff, current);
        if (!current.SameConfiguration(expected)) return Result(HaloAmbientLightStatus.NeedsReread, current);

        var target = current.WithPreset(mode, rgb24, (byte)brightness);
        if (target.SameConfiguration(current)) return Result(HaloAmbientLightStatus.Confirmed, current);

        var configuration = target.CopyConfiguration();
        var presetOffset = 3 + ((int)mode - 1) * 6;
        var packet = HaloLightReportEncoder.EncodePreset((byte)mode, configuration.AsSpan(presetOffset, 5));
        if (!TryWrite(packet, current.ConnectionId)) return Result(HaloAmbientLightStatus.NeedsReread);

        var verified = ReadSnapshot(current.ConnectionId);
        if (verified is not null && target.SameConfiguration(verified))
            return Result(HaloAmbientLightStatus.Confirmed, verified);
        if (verified is not null && !verified.IsOn)
            return Result(HaloAmbientLightStatus.ManualOff, verified);
        return Result(HaloAmbientLightStatus.WriteFailedOrUnknown, verified);
    }

    internal HaloAmbientLightResult SetPower(HaloAmbientLightSnapshot? expected, bool isOn)
    {
        if (expected is null) return Result(HaloAmbientLightStatus.InvalidRequest);
        if (!device.IsConnected) return Result(HaloAmbientLightStatus.Offline);

        var current = ReadSnapshot();
        if (current is null) return Result(HaloAmbientLightStatus.WriteFailedOrUnknown);
        if (!ReferenceEquals(current.ConnectionId, expected.ConnectionId))
            return Result(HaloAmbientLightStatus.NeedsReread, current);
        if (!current.SameConfiguration(expected))
            return Result(current.IsOn ? HaloAmbientLightStatus.NeedsReread : HaloAmbientLightStatus.ManualOff, current);
        if (current.IsOn == isOn) return Result(HaloAmbientLightStatus.Confirmed, current);

        if (!TryWrite(HaloLightReportEncoder.EncodePower(isOn), current.ConnectionId))
            return Result(HaloAmbientLightStatus.NeedsReread);

        var verified = ReadSnapshot(current.ConnectionId);
        if (verified is not null && verified.IsOn == isOn && current.SamePresetsAndReservedData(verified))
            return Result(HaloAmbientLightStatus.Confirmed, verified);
        return Result(HaloAmbientLightStatus.WriteFailedOrUnknown, verified);
    }

    private HaloAmbientLightSnapshot? ReadSnapshot(object? expectedConnectionId = null)
    {
        try
        {
            var report = device.ReadAmbientLight(out var connectionId);
            if (report is null || connectionId is null ||
                (expectedConnectionId is not null && !ReferenceEquals(connectionId, expectedConnectionId)))
                return null;
            return HaloAmbientLightProtocol.ParseReport(report, connectionId);
        }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException
                                      or UnauthorizedAccessException or ObjectDisposedException)
        {
            return null;
        }
    }

    private bool CanWrite()
    {
        // 停用回调可能正等待服务锁。预读结束后，在实际发送的设备锁内复核开关。
        cancellationToken.ThrowIfCancellationRequested();
        return settings.Enable;
    }

    private bool TryWrite(byte[] packet, object connectionId)
    {
        try { return device.Write(packet, connectionId, CanWrite).HasValue; }
        catch (Exception error) when (error is IOException or TimeoutException or InvalidOperationException
                                      or UnauthorizedAccessException or ObjectDisposedException)
        {
            // 已尝试发送则仍回读一次，区分已生效和结果不明，不重发指令。
            return true;
        }
    }

    private static HaloAmbientLightResult Result(
        HaloAmbientLightStatus status, HaloAmbientLightSnapshot? snapshot = null) => new(status, snapshot);
}
