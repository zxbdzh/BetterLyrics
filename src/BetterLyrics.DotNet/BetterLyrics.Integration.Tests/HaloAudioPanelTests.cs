using BetterLyrics.WinUI3.Services.HaloPixelBar;
using PixelBar.Sdk.Protocol;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloAudioPanelTests
{
    [Fact]
    public void OnlyQueriesVolumeAndPresetUsingRecordedRequestFormat()
    {
        var reads = new List<byte[]>();
        var state = HaloAudioState.Read(packet =>
        {
            reads.Add(packet);
            byte[] frame = new byte[64];
            byte[] reply = reads.Count == 1 ? [0x2F, 0xBB, 0xEC, 0x66, 0, 2, 16, 10, 0x29]
                : [0x2F, 0xBB, 0xEC, 0xD5, 0, 1, 0, 0x7D];
            reply.CopyTo(frame, 0);
            return frame;
        });
        Assert.Equal(2, reads.Count);
        Assert.Equal(new byte[] { 0x2E, 0xAA, 0xED, 0x66, 0, 0, 0xFD }, reads[0][..7]);
        Assert.Equal(new byte[] { 0x2E, 0xAA, 0xED, 0xD5, 0, 0, 0x6C }, reads[1][..7]);
        Assert.All(reads, frame => { Assert.Equal(64, frame.Length); Assert.All(frame[7..], b => Assert.Equal(0, b)); });
        Assert.Equal(new HaloAudioState(16, 10, 0), state);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(8)]
    public void CorruptStatusNeverYieldsPartialValues(int offset)
    {
        var device = new HaloVirtualSpeaker();
        var count = 0;
        Assert.Null(HaloAudioState.Read(request =>
        {
            count++;
            var reply = device.Reply(request)!;
            reply[offset] ^= 1;
            return reply;
        }));
        Assert.Equal(1, count);
        Assert.Null(HaloAudioState.Read(request => request[3] == 0x66 ? device.Reply(request) : null));
        Assert.Contains("未知音效（11）", new HaloAudioState(16, 1, 11).Summary);
    }

    [Fact]
    public void VirtualSpeakerPreservesStateAndSkipsUnsupportedPreset()
    {
        var device = new HaloVirtualSpeaker();
        Assert.True(device.Apply(7, 11));
        Assert.Equal(new HaloAudioState(16, 7, 12), device.Read());
        device.Usb = false;
        Assert.Null(device.Read());
        Assert.False(device.Apply(16, 0));
        device.Usb = true;
        Assert.False(device.Apply(17, 0));
        Assert.Equal(new HaloAudioState(16, 7, 12), device.Read());
    }

    [Fact]
    public void VirtualEqualizerShowsBoostAndCutAtExpectedFrequencies()
    {
        var flat = HaloVirtualSpeaker.Response(0, 0, 0);
        Assert.All(Enumerable.Range(0, 256), x => Assert.True(flat[x, 16]));
        var curve = HaloVirtualSpeaker.Response(9, 0, -6);
        Assert.True(curve[57, 7]);
        Assert.True(curve[227, 22]);
    }

    [Fact]
    public void MatchInterfaceNotProductNameAndNeverFallBackToAnotherDevice()
    {
        var a = new HaloEndpoint("a", 0x2D99, 0xA106, 0xFF140001, 64, 64);
        var b = a with { Path = "b" };
        var targets = new HaloTargets();
        Assert.Null(targets.Resolve([a with { Product = 0xA160 }, a with { Usage = 0xFF140002 },
            a with { Vendor = 1 }, a with { Input = 63 }, a with { Output = 65 }]));
        Assert.Equal("a", targets.Resolve([a]));
        Assert.Null(targets.Resolve([a, b]));
        Assert.False(targets.Choose("unknown"));
        Assert.True(targets.Choose("b"));
        Assert.Equal("b", targets.Resolve([b, a]));
        Assert.Null(targets.Resolve([a]));
        Assert.True(targets.Choose("a"));
        targets.Disconnected();
        Assert.Null(targets.Resolve([a]));
    }

    [Fact]
    public void HardwareGateBlocksBothPowerPacketsButNotPresets()
    {
        Assert.False(HaloCapabilities.AllowsOutput(HaloLightReportEncoder.EncodePower(false)));
        Assert.False(HaloCapabilities.AllowsOutput(HaloLightReportEncoder.EncodePower(true)));
        var preset = HaloLightReportEncoder.EncodePreset(1, [1, 2, 3, 20, 8]);
        Assert.True(HaloCapabilities.AllowsOutput(preset));
        preset[6] = 0x20;
        Assert.False(HaloCapabilities.AllowsOutput(preset));
    }

    [Fact]
    public void OnlyKnownDisplayAndLightCommandsCanUseTheOutputPath()
    {
        Assert.True(HaloCapabilities.AllowsOutput(Protocol.BuildUIModelPacket(Protocol.UIModel.Clock)));
        foreach (var layout in Enum.GetValues<Protocol.Layout>())
            Assert.True(HaloCapabilities.AllowsOutput(Protocol.BuildLayoutPacket(layout)));
        for (int i = 1; i <= 11; i++) Assert.True(HaloCapabilities.AllowsOutput(PatternReportEncoder.Encode(i)));
        for (int i = 1; i <= 4; i++) Assert.True(HaloCapabilities.AllowsOutput(SceneReportEncoder.EncodeSpectrum(i)));
        for (byte i = 1; i <= 6; i++) Assert.True(HaloCapabilities.AllowsOutput(HaloLightReportEncoder.EncodePreset(i, [1, 2, 3, 20, 8])));
        var text = Protocol.BuildTextPacket(new string('a', Protocol.TextByteBudget));
        Assert.True(HaloCapabilities.AllowsOutput(text));
        text[8] ^= 1;
        Assert.False(HaloCapabilities.AllowsOutput(text));
        text[7] = 255;
        Assert.False(HaloCapabilities.AllowsOutput(text));
        Assert.False(HaloCapabilities.AllowsOutput(Protocol.BuildUIModelPacket(Protocol.UIModel.Game)));
        Assert.False(HaloCapabilities.AllowsOutput(HaloAudioState.Query(true)));
        Assert.False(HaloCapabilities.AllowsOutput(new byte[64]));
        Assert.False(HaloCapabilities.AllowsOutput([]));
    }

    [Fact]
    public void SimulatedSelectionRequiresConfirmationAndReadsOnlyTheChosenSpeaker()
    {
        var targets = new HaloVirtualTargets();
        targets.Begin(2);
        targets.Confirm("不存在");
        Assert.Null(targets.Active);
        targets.Confirm(targets.Choices[0]);
        Assert.True(targets.Active!.Apply(4, 3));
        targets.Confirm(targets.Choices[1]);
        Assert.Equal(new HaloAudioState(16, 10, 0), targets.Active!.Read());
        Assert.True(targets.Active.Apply(7, 2));
        targets.Begin(3);
        Assert.Null(targets.Active);
        Assert.Single(targets.Choices);
        targets.Confirm(targets.Choices[0]);
        Assert.Equal(new HaloAudioState(16, 4, 3), targets.Active!.Read());
        targets.Begin(1);
        Assert.Null(targets.Active);
        Assert.Empty(targets.Choices);
    }
}
