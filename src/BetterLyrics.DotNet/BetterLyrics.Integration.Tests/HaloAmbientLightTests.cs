using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloAmbientLightTests
{
    // A106 的独立 0x6A 回包样本，含固定校验和及六组预设。
    private static readonly byte[] FixedOnReport = CreateFixedOnReport();
    private readonly HaloPixelBarSettings _settings = new() { Enable = true };

    [Fact]
    public void ParsesFixedReplyAndBuildsTheExactQuery()
    {
        var snapshot = Assert.IsType<HaloAmbientLightSnapshot>(
            HaloAmbientLightProtocol.ParseReport(FixedOnReport, new object()));

        Assert.True(snapshot.IsOn);
        Assert.Equal(HaloAmbientLightMode.Breathing, snapshot.ActiveMode);
        Assert.Equal(6, snapshot.Presets.Count);
        Assert.Equal(new HaloAmbientLightPreset(HaloAmbientLightMode.Breathing, 0x66, 0xCC, 0xFF, 60, 8), snapshot.GetPreset(HaloAmbientLightMode.Breathing));
        Assert.Equal(new HaloAmbientLightPreset(HaloAmbientLightMode.SolidColor, 0xC3, 0xB9, 0xFF, 60, 0xFF), snapshot.GetPreset(HaloAmbientLightMode.SolidColor));
        Assert.Equal((byte[])[0x2E, 0xAA, 0xED, 0x6A, 0, 0, 0x01, .. new byte[57]],
            HaloAmbientLightProtocol.BuildQuery());
    }

    [Fact]
    public void RejectsShortBadChecksumAndMalformedPresetReports()
    {
        var connectionId = new object();
        Assert.Null(HaloAmbientLightProtocol.ParseReport(FixedOnReport[..63], connectionId));

        var badChecksum = FixedOnReport.ToArray();
        badChecksum[50] ^= 1;
        Assert.Null(HaloAmbientLightProtocol.ParseReport(badChecksum, connectionId));

        var malformedPreset = FixedOnReport.ToArray();
        malformedPreset[6 + 2] = 9;
        RecalculateChecksum(malformedPreset);
        Assert.Null(HaloAmbientLightProtocol.ParseReport(malformedPreset, connectionId));
    }

    [Fact]
    public void ApplyWritesOneSelectedPresetAndPreservesEveryOtherPresetAndSpeed()
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var before = device.Configuration.ToArray();
        var expected = controller.Read().Snapshot!;

        var result = controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);

        Assert.Equal(HaloAmbientLightStatus.Confirmed, result.Status);
        Assert.Single(device.Writes);
        Assert.Equal(HaloAmbientLightMode.SolidColor, result.Snapshot!.ActiveMode);
        Assert.Equal(new HaloAmbientLightPreset(HaloAmbientLightMode.SolidColor, 0xFF, 0x66, 0, 20, 0xFF), result.Snapshot.GetPreset(HaloAmbientLightMode.SolidColor));
        Assert.Equal(before[2..14], device.Configuration[2..14]);
        Assert.Equal(before[14 + 5], device.Configuration[14 + 5]);
        Assert.Equal(before[20..], device.Configuration[20..]);
        AssertValidWrite(device.Writes[0]);
    }

    [Theory]
    [InlineData((HaloAmbientLightMode)0, 0x66CCFF, 60)]
    [InlineData(HaloAmbientLightMode.Breathing, 0x1000000, 20)]
    [InlineData(HaloAmbientLightMode.Breathing, 0x66CCFF, 30)]
    public void RejectsInvalidPresetInputWithoutWriting(HaloAmbientLightMode mode, uint rgb24, int brightness)
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;

        var result = controller.Apply(expected, mode, rgb24, brightness);

        Assert.Equal(HaloAmbientLightStatus.InvalidRequest, result.Status);
        Assert.Empty(device.Writes);
    }

    [Fact]
    public void ManualOffOrAnyChangedSnapshotBlocksPresetWrite()
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;
        device.SetOff();

        var offResult = controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);
        Assert.Equal(HaloAmbientLightStatus.ManualOff, offResult.Status);
        Assert.Empty(device.Writes);

        device.SetOnBaseline();
        expected = controller.Read().Snapshot!;
        device.Configuration[15] ^= 1;
        var changedResult = controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);
        Assert.Equal(HaloAmbientLightStatus.NeedsReread, changedResult.Status);
        Assert.Empty(device.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SameConfigurationAfterReconnectRequiresFreshSnapshot(bool power)
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;
        device.Reconnect();

        var result = power ? controller.SetPower(expected, false)
            : controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);

        Assert.Equal(HaloAmbientLightStatus.NeedsReread, result.Status);
        var fresh = Assert.IsType<HaloAmbientLightSnapshot>(result.Snapshot);
        Assert.Equal(expected.CopyConfiguration(), fresh.CopyConfiguration());
        Assert.Empty(device.Writes);

        var confirmed = power ? controller.SetPower(fresh, false)
            : controller.Apply(fresh, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);
        Assert.Equal(HaloAmbientLightStatus.Confirmed, confirmed.Status);
        Assert.Single(device.Writes);
    }

    [Fact]
    public void ReconnectBetweenRereadAndSendDoesNotWrite()
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;
        device.BeforeGuardedWrite = device.Reconnect;

        var result = controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);

        Assert.Equal(HaloAmbientLightStatus.NeedsReread, result.Status);
        Assert.Empty(device.Writes);
        Assert.Equal(2, device.Reads);
    }

    [Fact]
    public void ReadbackAfterReconnectDoesNotConfirmTheWrite()
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;
        device.AfterWrite = device.Reconnect;

        var result = controller.SetPower(expected, false);

        Assert.Equal(HaloAmbientLightStatus.WriteFailedOrUnknown, result.Status);
        Assert.Null(result.Snapshot);
        Assert.Single(device.Writes);
        Assert.Equal(3, device.Reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DisablingAfterRereadCancelsPendingWrite(bool turnOn)
    {
        var device = new FakeDevice { BeforeGuardedWrite = () => _settings.Enable = false };
        if (turnOn) device.SetOff();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;

        var result = turnOn ? controller.SetPower(expected, true)
            : controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);

        Assert.Equal(HaloAmbientLightStatus.NeedsReread, result.Status);
        Assert.Empty(device.Writes);
        Assert.Equal(2, device.Reads);
    }

    [Fact]
    public void CancellationAtSendBoundaryDoesNotWrite()
    {
        using var cancellation = new CancellationTokenSource();
        var device = new FakeDevice { BeforeGuardedWrite = cancellation.Cancel };
        var controller = new HaloAmbientLightController(device, _settings, cancellation.Token);
        var expected = controller.Read().Snapshot!;

        Assert.Throws<OperationCanceledException>(() => controller.SetPower(expected, false));
        Assert.Empty(device.Writes);
        Assert.Equal(2, device.Reads);
    }

    [Fact]
    public void ExplicitPowerUsesOnlyThePowerPayloadAndVerifiesReadback()
    {
        var device = new FakeDevice();
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;

        var offResult = controller.SetPower(expected, false);

        Assert.Equal(HaloAmbientLightStatus.Confirmed, offResult.Status);
        Assert.False(offResult.Snapshot!.IsOn);
        Assert.Equal(HaloAmbientLightMode.Off, offResult.Snapshot.ActiveMode);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 0, 0xFF, 0xFF }, device.Writes.Single()[6..13]);
        AssertValidWrite(device.Writes[0]);

        var onResult = controller.SetPower(offResult.Snapshot, true);
        Assert.Equal(HaloAmbientLightStatus.Confirmed, onResult.Status);
        Assert.True(onResult.Snapshot!.IsOn);
        Assert.Equal(new byte[] { 0, 0, 0, 0, 1, 0xFF, 0xFF }, device.Writes[1][6..13]);
        Assert.Equal(2, device.Writes.Count);
    }

    [Fact]
    public void FailedOrIgnoredWriteIsReportedUnknownWithoutRetry()
    {
        var device = new FakeDevice { IgnoreWrites = true };
        var controller = new HaloAmbientLightController(device, _settings);
        var expected = controller.Read().Snapshot!;

        var result = controller.Apply(expected, HaloAmbientLightMode.SolidColor, 0xFF6600, 20);

        Assert.Equal(HaloAmbientLightStatus.WriteFailedOrUnknown, result.Status);
        Assert.Single(device.Writes);
        Assert.Equal(3, device.Reads);
    }

    [Fact]
    public void OfflineAndTruncatedReadsReturnDistinctStatusesWithoutWriting()
    {
        var disconnected = new FakeDevice { IsConnected = false };
        Assert.Equal(HaloAmbientLightStatus.Offline, new HaloAmbientLightController(disconnected, _settings).Read().Status);

        var truncated = new FakeDevice { ReturnNull = true };
        Assert.Equal(HaloAmbientLightStatus.WriteFailedOrUnknown,
            new HaloAmbientLightController(truncated, _settings).Read().Status);
        Assert.Empty(truncated.Writes);
    }

    [Fact]
    public void UnrelatedRepliesAreBoundedAndBadTargetReplyIsNotSkipped()
    {
        var reads = 0;
        var screen = Protocol.ReadReply(0xEE, timeout =>
        {
            Assert.InRange(timeout, 1, 120);
            reads++;
            return FixedOnReport;
        });
        Assert.Null(screen);
        Assert.InRange(reads, 1, 8);

        var corrupt = FixedOnReport.ToArray();
        corrupt[50] ^= 1;
        reads = 0;
        var light = Protocol.ReadReply(0x6A, _ => reads++ == 0 ? corrupt : FixedOnReport);
        Assert.Null(HaloAmbientLightProtocol.ParseReport(light, new object()));
        Assert.Equal(1, reads);
    }

    private static byte[] CreateFixedOnReport()
    {
        var report = Convert.FromHexString(
            "2FBBEC6A002C13010166CCFF3C08020100003C0803C3B9FF3CFF040000003CFF050200003CFF060000003CFF07000001FFFF8F");
        Array.Resize(ref report, 64);
        return report;
    }

    private static void RecalculateChecksum(byte[] report)
    {
        var checksum = 0;
        for (var index = 1; index < 50; index++) checksum += report[index];
        report[50] = (byte)checksum;
    }

    private static void AssertValidWrite(byte[] packet)
    {
        Assert.Equal(64, packet.Length);
        Assert.Equal(new byte[] { 0x2E, 0xAA, 0xED, 0x6B, 0, 7 }, packet[..6]);
        var checksum = 0;
        for (var index = 1; index < 13; index++) checksum += packet[index];
        Assert.Equal((byte)checksum, packet[13]);
        Assert.All(packet[14..], value => Assert.Equal(0, value));
    }

    private sealed class FakeDevice : IHaloPixelBarDevice
    {
        private object _connectionId = new();
        public int Reads { get; private set; }
        public Action? BeforeGuardedWrite { get; set; }
        public Action? AfterWrite { get; set; }
        public bool IsConnected { get; set; } = true;
        public bool IgnoreWrites { get; init; }
        public bool ReturnNull { get; init; }
        public byte[] Configuration { get; private set; } = FixedOnReport[6..50];
        public List<byte[]> Writes { get; } = [];

        public bool Open() => IsConnected;
        public Protocol.ScreenState? ReadScreen() => null;
        public byte[]? ReadAmbientLight(out object? connectionId)
        {
            Reads++;
            connectionId = IsConnected ? _connectionId : null;
            return !IsConnected || ReturnNull ? null : BuildReport(Configuration);
        }

        public bool? Write(byte[] packet, object connectionId, Func<bool> canWrite)
        {
            BeforeGuardedWrite?.Invoke();
            return IsConnected && ReferenceEquals(_connectionId, connectionId) && canWrite() ? Write(packet) : null;
        }

        public bool Write(byte[] packet)
        {
            Writes.Add(packet.ToArray());
            if (!IsConnected || IgnoreWrites) return IsConnected;

            if (packet[6] == 0x13)
            {
                var mode = packet[7];
                Configuration[1] = mode;
                Array.Copy(packet, 8, Configuration, 3 + (mode - 1) * 6, 5);
            }
            else
            {
                var isOn = packet[10] == 1;
                Configuration[41] = isOn ? (byte)1 : (byte)0;
                Configuration[1] = isOn ? (byte)1 : (byte)7;
            }
            AfterWrite?.Invoke();
            return true;
        }

        public void SetOff()
        {
            Configuration[1] = 7;
            Configuration[41] = 0;
        }

        public void SetOnBaseline() => Configuration = FixedOnReport[6..50];

        public void Reconnect() => _connectionId = new object();

        public void Dispose() { }

        private static byte[] BuildReport(byte[] configuration)
        {
            var report = new byte[64];
            Convert.FromHexString("2FBBEC6A002C").CopyTo(report, 0);
            Array.Copy(configuration, 0, report, 6, 44);
            RecalculateChecksum(report);
            return report;
        }
    }
}
