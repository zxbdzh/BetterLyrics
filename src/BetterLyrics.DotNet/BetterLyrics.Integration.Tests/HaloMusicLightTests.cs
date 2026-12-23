using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloMusicLightTests
{
    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void OppositePhaseTrebleStillContributesItsPower(int rate)
    {
        // 1:2:3 振幅对应 1:4:9 能量。仅右侧高音反相，先混为单声道就会丢掉 9/14。
        var samples = new float[rate];
        for (var i = 0; i < samples.Length / 2; i++)
        {
            var phase = Math.Tau * i / rate;
            var common = 0.1 * Math.Sin(83 * phase) + 0.2 * Math.Sin(997 * phase);
            var treble = 0.3 * Math.Sin(6031 * phase);
            samples[2 * i] = (float)(common + treble);
            samples[2 * i + 1] = (float)(common - treble);
        }

        var light = new HaloMusicLight(rate);
        light.Process(samples, NoFlash);
        var (low, mid, high) = light.Bands;
        Assert.InRange(low, 0.06, 0.08);
        Assert.InRange(mid, 0.28, 0.30);
        Assert.InRange(high, 0.63, 0.66);

        var reversed = light.Ambient;
        for (var i = 0; i < samples.Length; i += 2) samples[i + 1] = samples[i];
        light = new HaloMusicLight(rate);
        light.Process(samples, NoFlash);
        Assert.InRange(Math.Abs(high - light.Bands.High), 0, 0.002);
        Assert.InRange(Math.Abs(reversed.Color.B - light.Ambient.Color.B), 0, 1);
    }

    [Fact]
    public void WeightsEnergyNotChannelVotes()
    {
        var samples = Tone(1000, 0.1);
        for (var i = 0; i < samples.Length / 2; i++)
            samples[2 * i + 1] = (float)(0.3 * Math.Sin(Math.Tau * 6000 * i / 48000));
        var light = new HaloMusicLight(48000);
        light.Process(samples, NoFlash);
        Assert.InRange(light.Bands.High, 0.89, 0.91);
        Assert.InRange(light.Bands.Mid, 0.09, 0.11);
    }

    [Fact]
    public void ToneColorFollowsAlbumWithWarmBassAndBrightTrebleWithoutExtraFlashes()
    {
        var light = new HaloMusicLight(48000);
        var track = light.Reset();
        Assert.True(light.TrySetAlbumColors(track,
            [new(0, 255, 255, 255), new(255, 3, 2, 0), new(255, 30, 180, 60)]));
        light.Process(Tone(1000, 0.4), NoFlash);
        var mid = light.Ambient.Color;
        Assert.True(mid.G > 2 * mid.B && mid.B > mid.R);
        light.Process(Tone(120, 0.4), NoFlash);
        var low = light.Ambient.Color;
        light.Process(Tone(6000, 0.4), NoFlash);
        var high = light.Ambient.Color;
        Assert.True(low.R > mid.R + 20 && low.G > low.R);
        Assert.True(high.B > mid.B + 20 && high.G > high.B);
        Assert.Equal(20, light.Ambient.Brightness);
    }

    [Fact]
    public void VolumeChangesAreSmoothedAndReturnToDimAccentInSilence()
    {
        var light = new HaloMusicLight(48000);
        light.Process(Tone(997, 0.01), NoFlash);
        var quiet = light.Ambient.Color.B;
        var loud = Tone(997, 0.5);
        light.Process(loud.AsSpan(0, 4800), NoFlash);
        var rising = light.Ambient.Color.B;
        light.Process(loud.AsSpan(4800), NoFlash);
        var peak = light.Ambient.Color.B;
        Assert.True(quiet < rising && rising < peak);
        light.Process(new float[48000], NoFlash);
        Assert.InRange(light.Ambient.Color.B, (byte)127, (byte)129);
        Assert.True(light.Ambient.Color.B < quiet);
        Assert.Equal((0d, 0d, 0d), light.Bands);
    }

    [Fact]
    public void DiscardsLateCoversAndFadesToSkyBlueWhenNewPaletteIsUnusable()
    {
        var light = new HaloMusicLight(48000);
        var first = light.Reset();
        light.TrySetAlbumColors(first, [new(255, 200, 0, 0)]);
        var silence = new float[48000];
        light.Process(silence, NoFlash);
        var red = light.Ambient.Color;
        Assert.True(red.R > 120 && red.B < 5);

        var next = light.Reset();
        Assert.True(light.TrySetAlbumColors(next, [default, new(255, 0, 0, 0)]));
        Assert.False(light.TrySetAlbumColors(first, [new(255, 0, 255, 0)]));
        light.Process(silence.AsSpan(0, 4800), NoFlash);
        var transition = light.Ambient.Color;
        Assert.True(transition.R < red.R && transition.R > 60 && transition.B > 0);
        light.Process(silence, NoFlash);
        var fallback = light.Ambient.Color;
        Assert.True(fallback.B > fallback.G && fallback.G > fallback.R && fallback.R > 40);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void RetainsBeatDetectorSampleTimesAndNeverReplaysBlockedBeats(int rate)
    {
        // 第二拍在限速内，第三拍不能被它推迟。第四拍恰好在 460 ms 边界。
        var samples = Drums(rate, 2000, 500, 820, 1200, 1660);
        var beats = new List<long>();
        var mono = new float[samples.Length / 2];
        for (var i = 0; i < mono.Length; i++) mono[i] = samples[2 * i];
        new HaloBeatDetector(rate).Process(mono, beats.Add);
        Assert.Equal(4, beats.Count);

        var all = Render(samples, rate, samples.Length / 2);
        Assert.Equal(all, Render(samples, rate, 257));
        Assert.Equal(6, all.Count);
        Assert.Equal(new[] { beats[0], beats[2], beats[3] }, all.Where(e => e.Frame.IsPulse).Select(e => e.At));
        for (var i = 0; i < all.Count; i += 2)
        {
            var (on, pulse) = all[i];
            var (off, ambient) = all[i + 1];
            Assert.Equal(40, pulse.Brightness);
            Assert.Equal(20, ambient.Brightness);
            Assert.True(pulse.Color.R > ambient.Color.R);
            Assert.InRange((off - on) * 1000 - 145L * rate, 0L, 999L);
        }
    }

    [Fact]
    public void ResetDuringPulseCancelsReturnAndClearsDetectionHistory()
    {
        var light = new HaloMusicLight(48000);
        var events = new List<HaloLightFrame>();
        light.Process(Drums(48000, 580, 500), (_, frame) => events.Add(frame));
        Assert.True(Assert.Single(events).IsPulse);
        light.Reset();
        Assert.Equal((0d, 0d, 0d), light.Bands);
        light.Process(new float[48000], NoFlash);
    }

    [Fact]
    public void DamagedAudioDoesNotPoisonColorOrGenerateARecoveryBeat()
    {
        var light = new HaloMusicLight(48000);
        var tone = Tone(100, 0.15);
        light.Process(tone, NoFlash);
        var broken = Tone(100, 0.15);
        for (var i = 1; i < broken.Length; i += 2) broken[i] = float.NaN;
        light.Process(broken, NoFlash);
        Assert.Equal((0d, 0d, 0d), light.Bands);
        light.Process(tone, NoFlash);
        Assert.True(light.Bands.Low > 0.95 && light.Ambient.Color.B > 140);
    }

    [Fact]
    public void RejectsHalfAFrameBeforeConsumingAnyAudio()
    {
        var light = new HaloMusicLight(44100);
        Assert.Throws<ArgumentException>(() => light.Process(new float[4411], NoFlash));
        light.Process([], NoFlash);
        long first = 0;
        light.Process(Drums(44100, 700, 500), (at, frame) => { if (frame.IsPulse) first = at; });
        Assert.InRange(first, 22050L, 23594L);
    }

    [Fact]
    public void SmoothModeTracksNonPercussiveMusicAndNeverRaisesHardwareBrightness()
    {
        var light = new HaloMusicLight(48000, smooth: true);
        light.TrySetAlbumColors(light.Reset(), [new(255, 32, 192, 64)]);
        Assert.Equal(light.AlbumBase, light.Ambient);
        var changes = new List<(long At, HaloLightFrame Frame)>();
        void Record(long at, HaloLightFrame frame) => changes.Add((at, frame));
        light.Process(Tone(880, 0.4), Record);
        light.Process(new float[48000], Record);
        light.Process(Drums(48000, 1000, 200, 700), Record);
        Assert.Equal(Enumerable.Range(1, 8).Select(i => 12000L * i), changes.Select(e => e.At));
        Assert.All(changes, e => Assert.True(!e.Frame.IsPulse && e.Frame.Brightness == 20));
        Assert.True(changes[0].Frame.Color.G > light.AlbumBase.Color.G);
        Assert.True(changes[1].Frame.Color.G > changes[0].Frame.Color.G);
        Assert.True(changes[3].Frame.Color.G < changes[2].Frame.Color.G);
        Assert.True(changes[3].Frame.Color.G < changes[1].Frame.Color.G);
    }

    [Fact]
    public void SmoothBeatDensityChangesTimingWithoutChangingStrengthOrBase()
    {
        const int rate = 48000;
        var drums = Drums(rate, 2300, 500, 929, 1357, 1786);
        List<(long At, HaloLightFrame Frame)> Run(int density, int strength)
        {
            var rhythm = new HaloRhythmSettings { BeatEnabled = true, BeatDensity = density, BeatStrength = strength };
            var light = new HaloMusicLight(rate, smooth: true, rhythm: rhythm, continuous: true);
            light.TrySetAlbumColors(light.Reset(), [new(255, 32, 192, 64)]);
            var events = new List<(long At, HaloLightFrame Frame)>();
            light.Process(drums, (at, frame) => events.Add((at, frame)));
            Assert.All(events.Where(e => e.At > 2000L * rate / 1000), e => Assert.False(e.Frame.IsPulse));
            return events;
        }

        var weak = Run(2, 0);
        var strong = Run(2, 2);
        Assert.Equal(weak.Select(e => e.At), strong.Select(e => e.At));
        Assert.Equal(weak.Where(e => !e.Frame.IsPulse), strong.Where(e => !e.Frame.IsPulse));
        var pulses = weak.Where(e => e.Frame.IsPulse).ToArray();
        Assert.Equal(4, pulses.Length);
        Assert.Equal(4, Run(1, 0).Count(e => e.Frame.IsPulse));
        Assert.Equal(2, Run(0, 0).Count(e => e.Frame.IsPulse));
        foreach (var (at, pulse) in pulses)
        {
            var (_, ambient) = Assert.Single(weak, e => e.At == at + rate * HaloMusicLight.PulseHoldMs / 1000);
            Assert.True(ambient.IsBeatReturn && !ambient.IsPulse);
            Assert.True(ambient.Color.G < pulse.Color.G);
            Assert.True(pulse.Color.G < Assert.Single(strong, e => e.At == at).Frame.Color.G);
        }
    }

    private static void NoFlash(long at, HaloLightFrame frame) => Assert.Fail($"Unexpected change at {at}: {frame}");

    private static float[] Tone(int hz, double gain)
    {
        var stereo = new float[48000];
        for (var i = 0; i < stereo.Length / 2; i++)
            stereo[2 * i] = stereo[2 * i + 1] = (float)(gain * Math.Sin(Math.Tau * hz * i / 48000));
        return stereo;
    }

    internal static float[] Drums(int rate, int durationMs, params int[] onsets) =>
        BetterLyrics.WinUI3.Services.HaloPixelBar.HaloLightLab.Drums(rate, durationMs, onsets);

    private static List<(long At, HaloLightFrame Frame)> Render(float[] stereo, int rate, int chunkFrames)
    {
        var light = new HaloMusicLight(rate);
        var changes = new List<(long, HaloLightFrame)>();
        void Record(long at, HaloLightFrame frame) => changes.Add((at, frame));
        for (var i = 0; i < stereo.Length; i += 2 * chunkFrames)
            light.Process(stereo.AsSpan(i, Math.Min(stereo.Length - i, 2 * chunkFrames)), Record);
        return changes;
    }
}
