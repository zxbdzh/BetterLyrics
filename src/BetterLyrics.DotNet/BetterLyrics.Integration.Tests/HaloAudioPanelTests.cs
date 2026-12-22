using BetterLyrics.WinUI3.Services.HaloPixelBar;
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
}
