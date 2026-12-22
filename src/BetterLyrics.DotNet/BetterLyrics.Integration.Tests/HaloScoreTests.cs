using BetterLyrics.Core.Models;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloScoreTests
{
    private static readonly AppColor Red = new(255, 240, 0, 0), Blue = new(255, 0, 0, 240);

    [Fact]
    public void SeekRebuildsOverlappingFadesWithoutPlaybackHistory()
    {
        HaloCue[] cues = [new(1000, Blue), new(1250, Red)];
        Assert.Equal(Red, HaloScore.At(cues, 999, 1, Red));
        Assert.Equal(Red, HaloScore.At(cues, 1750, 1, Red));
        Assert.Equal(new AppColor(255, 180, 0, 60), HaloScore.At(cues, 1500, 1, Red));
        Assert.Equal(new AppColor(255, 120, 0, 120), HaloScore.At(cues, 1250, 1, Red));
        Assert.Equal(Blue, HaloScore.At(cues, 1000, 0, Red));
    }

    [Fact]
    public void SongRecallUsesIdentityAndRejectsMalformedTimelines()
    {
        var song = new SongInfo { Title = "测试歌曲", SongId = "A1" };
        string? key = HaloScore.Key(song);
        Assert.NotNull(key);
        Assert.DoesNotContain(song.Title, key);
        song.SongId = "B2";
        Assert.NotEqual(key, HaloScore.Key(song));
        song.SongId = null;
        Assert.Null(HaloScore.Key(song));
        HaloScore score = new(HaloScore.Preset(2), false, Enumerable.Range(0,16).Select(i => new HaloCue(i * 5000, Red)).ToArray(), 2, 1);
        var copy = HaloScore.Decode(score.Encode());
        Assert.NotNull(copy);
        Assert.Equal(score.Rhythm, copy.Rhythm);
        Assert.Equal(score.Cues, copy.Cues);
        Assert.Null(HaloScore.Decode(score.Encode()[..^1]));
        Assert.Null(HaloScore.Decode("{}"));
        Assert.Throws<ArgumentException>(() => (score with { Cues = [new(1, Red), new(1, Blue)] }).Encode());
    }

    [Fact]
    public void BreakArtworkNeverReplacesCountdownLyricsOrPause()
    {
        using var sim = new HaloScreenSimulator(new(), new(), [], HaloPreviewScene.Lyrics, 0);
        void At(int ms, bool allowed)
        {
            sim.Seek(ms, ms);
            sim.Render(DateTime.Today, ms);
            Assert.Equal(allowed, sim.FreeForArt);
        }
        At(15000, false);
        At(17000, true);
        At(19999, true);
        At(20000, false);
        At(23000, false);
        At(18500, true);
        sim.TogglePause(19000);
        sim.Render(DateTime.Today, 19000);
        Assert.False(sim.FreeForArt);
    }

    [Theory]
    [InlineData(110, 0)]
    [InlineData(850, 1)]
    [InlineData(5500, 2)]
    public void FrequencyPlotUsesTheSameStereoStream(int hz, int expected)
    {
        float[] pcm = new float[96000];
        for (int i=0; i<48000; i++) pcm[i*2]=pcm[i*2+1]=(float)(0.2*Math.Sin(i*Math.Tau*hz/48000));
        var lab = new HaloLightLab(new(48000, 2, pcm, 0, 1000), Blue, new(), default);
        var run = new HaloLightLab.Run(lab, true, 0, false, HaloLightFault.None);
        var (a, b, c) = run.Bands(500);
        Assert.InRange(run.LevelDb(500)!.Value, -18.0, -16.0);
        Assert.True(new[] {a,b,c}[expected] > .95);
        Assert.True(run.BandGraph(500)[150, 9 + 11 * expected]);
    }

    [Fact]
    public void InstrumentalStartsWithTitleAndAllowsSpectrumOnlyAfterThat()
    {
        using var sim = new HaloScreenSimulator(new(), new(), [], HaloPreviewScene.Lyrics, 0, HaloRehearsal.Instrumental());
        sim.Render(DateTime.Today, 1999);
        Assert.False(sim.FreeForArt);
        sim.Render(DateTime.Today, 2000);
        Assert.True(sim.FreeForArt);
        sim.Render(DateTime.Today, 60000);
        Assert.False(sim.FreeForArt);
        var score = new HaloScore(new(), true, [], 1, 3);
        Assert.Equal(3, HaloScore.Decode(score.Encode())!.Gap);
    }

    [Fact]
    public void SeparateVocalUsesTimeAcrossSampleRatesWithoutChangingTheLightInput()
    {
        var clip = new HaloWave(48000, 2, HaloLightLab.Drums(48000, 2000, 500, 1000), 2000, 4000);
        float[] voice = new float[16000];
        Array.Fill(voice, .5f, 8000, 8000);
        var track = new HaloWave(8000, 1, voice, 2000, 4000);
        HaloLightLab.Run Run(HaloWave? layer) => new(new HaloLightLab(clip, Blue, new(), default, layer), true, 0, false, HaloLightFault.None);
        var single = Run(null);
        var dual = Run(track);
        Assert.False(single.HasVoice);
        Assert.True(dual.HasVoice);
        Assert.Null(dual.VoiceDb(900));
        Assert.InRange(dual.VoiceDb(1200)!.Value, -6.03, -6.01);
        Assert.True(dual.BandGraph(500)[200, 31]);
        Assert.False(dual.BandGraph(500)[80, 31]);
        Assert.Equal(single.Colors(1100), dual.Colors(1100));
        Assert.Equal(single.Bands(1100), dual.Bands(1100));
        Assert.Throws<InvalidDataException>(() => Run(track with { OffsetMs = 0 }));
        Assert.Throws<InvalidDataException>(() => Run(track with { LengthMs = 3000 }));
    }
}
