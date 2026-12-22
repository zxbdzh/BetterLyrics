using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using NAudio.Wave;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloArtTests
{
    [Fact]
    public void StudioWireMatchesReferenceRecordsAcrossFrames()
    {
        var a = new HaloPixels();
        a[0, 0] = a[0, 7] = a[128, 8] = a[255, 31] = true;
        var b = new HaloPixels();
        b[0, 1] = true;
        var wire = HaloPixels.Encode([a, b], 100, 4);
        Assert.Equal(2128, wire.Length);
        Assert.Equal(new byte[] { 4, 0, 0, 0, 100, 129 }, wire[..6]);
        Assert.Equal(1, wire[133 * 3 + 5]);
        Assert.Equal(128, wire[1063]);
        Assert.Equal(new byte[] { 4, 0, 8, 0, 100, 2 }, wire[1064..1070]);
        var art = HaloPixelArt.Load(new MemoryStream(wire), true, default);
        Assert.Equal(wire, HaloPixels.Encode(art.Convert(128, false), art.Delay, art.Category));
        wire[1066] = 0;
        Assert.Throws<InvalidDataException>(() => HaloPixels.Decode(wire, out _, out _));
        Assert.Throws<InvalidDataException>(() => HaloPixels.Decode(new byte[1040], out _, out _));
        Assert.Throws<InvalidDataException>(() => HaloPixels.Decode(new byte[1064 * 21], out _, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PetGifRoundTripsThroughImageSharp(bool resting)
    {
        var frames = HaloPixelArt.Cat(resting);
        var data = HaloPixelArt.Gif(frames, 120);
        var art = HaloPixelArt.Load(new MemoryStream(data), false, default);
        Assert.Equal(120, art.Delay);
        Assert.Equal(20, art.Count);
        Assert.Equal(HaloPixels.Encode(frames, 120), HaloPixels.Encode(art.Convert(128, false), 120));
        Assert.False(art.Convert(128, true)[1][12, 27]);
        Assert.NotEqual(HaloPixels.Encode([frames[0]], 120), HaloPixels.Encode([frames[11]], 120));
    }

    [Fact]
    public void SpectrumUsesActualPcmWithNoStereoCancellation()
    {
        static byte[] Sample(float level)
        {
            using var file = new MemoryStream();
            using (var writer = new WaveFileWriter(file, new WaveFormat(44100, 16, 2)))
                for (int i = 0; i < 4410; i++)
                {
                    var x = (float)Math.Sin(i * Math.Tau * 440 / 44100) * level;
                    writer.WriteSample(x);
                    writer.WriteSample(-x);
                }
            return file.ToArray();
        }
        var fft = HaloSpectrum.FromWave(new MemoryStream(Sample(0.75f)), default);
        var silence = HaloSpectrum.FromWave(new MemoryStream(Sample(0)), default);
        foreach (var bars in new[] { 16, 32, 64 })
            foreach (var style in new[] { 0, 1, 2 })
            {
                var frames = fft.Draw(style, bars, 0);
                Assert.Contains(Enumerable.Range(0, 256), x => frames[0][x, 16]);
                Assert.DoesNotContain(Enumerable.Range(0, 256), x => frames[^1][x, 16]);
                Assert.NotEqual(HaloPixels.Encode(silence.Draw(style, bars, 0), 100), HaloPixels.Encode(frames, 100));
            }
    }

    [Theory]
    [InlineData(0, "22:08  周二 12/22")]
    [InlineData(1, "22:08  12/22 周二")]
    [InlineData(2, "10:08PM  周二 12/22")]
    public void ClockFacesKeepLocalDateAndFit(int face, string left)
    {
        var home = new HaloClockHome();
        home.SetPhrases(["一二三四五六七八"]);
        var text = home.Render(new HaloClockTheme(Date: true, Phrases: true) { Face = face }, new DateTime(2026,12,22,22,8,0), 0);
        Assert.StartsWith(left, text);
        Assert.Contains("一二三四五", text);
        Assert.True(Protocol.FitsSinglePacket(text));
        Assert.True(Protocol.DisplayWidth(text) <= 32);
    }
}
