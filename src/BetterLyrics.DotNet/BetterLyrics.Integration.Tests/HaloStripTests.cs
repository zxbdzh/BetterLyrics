using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloStripTests
{
    private static readonly AppColor Cyan = new(255, 102, 204, 255);

    [Fact]
    public void SixEffectsLoopWithThreeBrightnessLevels()
    {
        for (int i = 1; i <= 6; i++)
        {
            var mode = (HaloAmbientLightMode)i;
            var high = HaloStrip.Preview(mode, Cyan, 2, 0);
            var low = HaloStrip.Preview(mode, Cyan, 0, 0);
            Assert.Equal(high, HaloStrip.Preview(mode, Cyan, 2, 1));
            Assert.True(high[0].R + high[0].G + high[0].B > low[0].R + low[0].G + low[0].B);
            if (mode == HaloAmbientLightMode.SolidColor) Assert.All(high, c => Assert.Equal(Cyan, c));
            else Assert.False(high.SequenceEqual(HaloStrip.Preview(mode, Cyan, 2, 0.25)));
        }
    }

    [Fact]
    public void GainAndAccentAffectOnlyRgb()
    {
        var options = new HaloRhythmSettings { Style = 1, UseAccent = true, Accent = new(255, 255, 0, 0) };
        var quiet = new HaloMusicLight(44100, true, options with { Sensitivity = -12 });
        var loud = new HaloMusicLight(44100, true, options with { Sensitivity = 12 });
        float[] samples = new float[88200];
        for (var i = 0; i < samples.Length; i++)
            samples[i] = (float)(0.03 * Math.Sin((i / 2) * 110 * Math.Tau / 44100));
        List<long> a = [], b = [];
        quiet.TrySetAlbumColors(quiet.Reset(), [Cyan]);
        loud.TrySetAlbumColors(loud.Reset(), [Cyan]);
        quiet.Process(samples, (at, frame) => { a.Add(at); Assert.Equal(20, frame.Brightness); });
        loud.Process(samples, (at, frame) => { b.Add(at); Assert.Equal(20, frame.Brightness); });
        Assert.Equal(4, a.Count);
        Assert.Equal(a, b);
        Assert.Equal(0, loud.Ambient.Color.B);
        Assert.True(quiet.Ambient.Color.R < loud.Ambient.Color.R);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void PaletteCannotIncreaseBeatRate(int style)
    {
        var original = new HaloLightDemo(Cyan, default);
        var themed = new HaloLightDemo(Cyan, default, false, new()
        {
            Style = style, Sensitivity = 20, Bass = new(255, 0, 0, 0), UseAccent = true, Accent = default
        });
        for (int i = 0; i < 4000; i += 5) Assert.Equal(original.At(i).IsPulse, themed.At(i).IsPulse);
    }
}
