using BetterLyrics.Core.Helpers;
using Xunit;

namespace BetterLyrics.Core.Tests;

/// <summary>
/// 实时底鼓检测的契约核验。只喂内存里的合成单声道 PCM，不接触音频设备、播放器、麦克风或外部文件。
/// 生产实现：BetterLyrics.Core.Helpers.HaloBeatDetector。
/// </summary>
public class HaloBeatDetectorTests
{
    private const int WindowMs = 20;
    private const int HopMs = 10;
    private const int WarmupFrames = 20;
    private const int MinBeatIntervalMs = 300;

    /// 常规底鼓：音高 150→50 Hz 快速下滑，峰值 0.5。
    private static readonly Kick NormalKick = new(150.0, 50.0, 0.025, 0.5, 0.060, 240);

    /// 较高、较轻的底鼓：音高 190→65 Hz，峰值减半。旧规则对它大量漏拍，新规则必须检出。
    private static readonly Kick HigherLighterKick = new(190.0, 65.0, 0.020, 0.25, 0.045, 240);

    [Theory]
    [InlineData(0)]
    [InlineData(8000)]
    [InlineData(22050)]
    [InlineData(44101)]
    [InlineData(48001)]
    [InlineData(96000)]
    [InlineData(-44100)]
    public void ConstructorRejectsUnsupportedSampleRates(int sampleRate)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => { _ = new HaloBeatDetector(sampleRate); });
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void SupportedSampleRatesAcceptSilenceAndEmptyChunks(int sampleRate)
    {
        var detector = new HaloBeatDetector(sampleRate);
        var beats = new List<long>();

        detector.Process(ReadOnlySpan<float>.Empty, beats.Add);
        detector.Process(new float[CountSamples(sampleRate, 1000)], beats.Add);

        Assert.Empty(beats);
    }

    [Theory]
    [InlineData(44100, 120)]
    [InlineData(44100, 132)]
    [InlineData(44100, 140)]
    [InlineData(48000, 140)]
    public void FourFastKicksAreDetectedBeforeTheSelectedDensityIsApplied(int sampleRate, int bpm)
    {
        var onsets = Enumerable.Range(0, 4).Select(i => Onset(sampleRate, 500 + (int)Math.Round(60000d * i / bpm))).ToArray();
        var samples = BuildSignal(sampleRate, 2400, onsets, NormalKick);
        AssertBeatsMatchKicks(sampleRate, Collect(sampleRate, samples, 512), onsets);
    }

    [Fact]
    public void ProcessRejectsNullCallback()
    {
        var detector = new HaloBeatDetector(44100);
        var samples = new float[CountSamples(44100, 100)];

        Assert.Throws<ArgumentNullException>(() => detector.Process(samples, null!));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void DetectsNormalKickAtItsFrameTail(int sampleRate)
    {
        var onsets = StandardOnsets(sampleRate);
        var samples = BuildSignal(sampleRate, 2000, onsets, NormalKick);

        var beats = Collect(sampleRate, samples, samples.Length);

        AssertBeatsMatchKicks(sampleRate, beats, onsets);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void DetectsHigherLighterKickAtItsFrameTail(int sampleRate)
    {
        var onsets = StandardOnsets(sampleRate);
        var samples = BuildSignal(sampleRate, 2000, onsets, HigherLighterKick);

        var beats = Collect(sampleRate, samples, samples.Length);

        AssertBeatsMatchKicks(sampleRate, beats, onsets);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void ReportsExactlyTheNumberOfSamplesConsumedAtCallback(int sampleRate)
    {
        // 逐样本输入能识别提前预测、回填一帧及最后样本下标与已消费数量混用。
        var onsets = StandardOnsets(sampleRate);
        var samples = BuildSignal(sampleRate, 2000, onsets, NormalKick);
        var detector = new HaloBeatDetector(sampleRate);
        var beats = new List<long>();
        var consumed = 0;
        Action<long> onBeat = end =>
        {
            Assert.Equal((long)consumed, end);
            beats.Add(end);
        };
        for (consumed = 1; consumed <= samples.Length; consumed++)
            detector.Process(samples.AsSpan(consumed - 1, 1), onBeat);

        AssertBeatsMatchKicks(sampleRate, beats, onsets);
        Assert.Equal(Collect(sampleRate, samples, samples.Length), beats);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void ChunkingAndEmptyBlocksDoNotChangeDetections(int sampleRate)
    {
        var samples = BuildSignal(sampleRate, 2000, StandardOnsets(sampleRate), NormalKick);
        var whole = Collect(sampleRate, samples, samples.Length);
        Assert.NotEmpty(whole);
        foreach (var size in new[] { 7, 64, 97, CountSamples(sampleRate, HopMs) })
            Assert.Equal(whole, Collect(sampleRate, samples, size));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void FirstEligibleWindowEndsAt220Milliseconds(int sampleRate)
    {
        // 同一底鼓分别对准第 20、21 个窗尾；预热必须挡住 210 ms，不能挡住 220 ms。
        var later = CountSamples(sampleRate, 700);
        var before = BuildSignal(sampleRate, 1000, [CountSamples(sampleRate, 180), later], NormalKick);
        var atBoundary = BuildSignal(sampleRate, 1000, [CountSamples(sampleRate, 190), later], NormalKick);

        AssertBeatsMatchKicks(sampleRate, Collect(sampleRate, before, 512), [later]);
        var beats = Collect(sampleRate, atBoundary, 512);
        AssertBeatsMatchKicks(sampleRate, beats, [CountSamples(sampleRate, 190), later]);
        Assert.Equal(CountSamples(sampleRate, WindowMs + WarmupFrames * HopMs), beats[0]);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void SuppressedBeatsDoNotRestartTheMinimumInterval(int sampleRate)
    {
        int[] onsets = [Onset(sampleRate, 500), Onset(sampleRate, 700), Onset(sampleRate, 900), Onset(sampleRate, 1100)];
        var samples = BuildSignal(sampleRate, 1500, onsets, NormalKick);
        AssertBeatsMatchKicks(sampleRate, Collect(sampleRate, samples, 512), [onsets[0], onsets[2]]);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void AcceptsExactlyThreeHundredMillisecondsButNotOneHopLess(int sampleRate)
    {
        var first = Onset(sampleRate, 500);
        var boundary = first + CountSamples(sampleRate, MinBeatIntervalMs);
        var tooSoon = boundary - CountSamples(sampleRate, HopMs);
        var below = BuildSignal(sampleRate, 1200, [first, tooSoon], NormalKick);
        var exact = BuildSignal(sampleRate, 1200, [first, boundary], NormalKick);

        AssertBeatsMatchKicks(sampleRate, Collect(sampleRate, below, 512), [first]);
        var beats = Collect(sampleRate, exact, 512);
        AssertBeatsMatchKicks(sampleRate, beats, [first, boundary]);
        Assert.Equal(CountSamples(sampleRate, MinBeatIntervalMs), beats[1] - beats[0]);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void ResetMakesTheDetectorBehaveLikeANewOne(int sampleRate)
    {
        var onsets = new[] { Onset(sampleRate, 500), Onset(sampleRate, 1000) };
        var samples = BuildSignal(sampleRate, 1400, onsets, NormalKick);
        var detector = new HaloBeatDetector(sampleRate);

        var first = new List<long>();
        Feed(detector, samples, 512, first);
        Assert.NotEmpty(first);

        detector.Reset();

        var second = new List<long>();
        Feed(detector, samples, 512, second);

        Assert.Equal(first, second);
        Assert.Equal(Collect(sampleRate, samples, 512), second);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void ResetDropsBufferedAudioAndHistory(int sampleRate)
    {
        // 底鼓落在片段末尾，Reset 之后不能再为残留的缓冲补报。
        var samples = BuildSignal(sampleRate, 1000, new[] { CountSamples(sampleRate, 900) }, NormalKick);
        var detector = new HaloBeatDetector(sampleRate);
        var before = new List<long>();
        Feed(detector, samples, 256, before);

        detector.Reset();

        var after = new List<long>();
        detector.Process(new float[CountSamples(sampleRate, 1000)], after.Add);

        Assert.Empty(after);
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void ResetClearsTheMinimumIntervalTimer(int sampleRate)
    {
        var detector = new HaloBeatDetector(sampleRate);

        var firstOnset = Onset(sampleRate, 500);
        var firstBeats = new List<long>();
        Feed(detector, BuildSignal(sampleRate, 800, new[] { firstOnset }, NormalKick), 512, firstBeats);
        Assert.NotEmpty(firstBeats);

        detector.Reset();

        // 新片段的拍点比上一片段的触发更早：计时和限速都必须清零，否则这一拍会被旧计时压掉。
        var secondOnset = Onset(sampleRate, 250);
        var secondBeats = new List<long>();
        Feed(detector, BuildSignal(sampleRate, 600, new[] { secondOnset }, NormalKick), 512, secondBeats);

        AssertBeatsMatchKicks(sampleRate, secondBeats, new[] { secondOnset });
    }

    [Fact]
    public void CallbackFailurePreservesConsumedFrameAndReleasesReentrancyGuard()
    {
        const int rate = 48000;
        var detector = new HaloBeatDetector(rate);
        var onsets = StandardOnsets(rate);
        var samples = BuildSignal(rate, 2000, onsets, NormalKick);
        var beats = new List<long>();
        var failure = new InvalidOperationException();

        var thrown = Assert.Throws<InvalidOperationException>(() => detector.Process(samples, end =>
        {
            beats.Add(end);
            Assert.Throws<InvalidOperationException>(detector.Reset);
            Assert.Throws<InvalidOperationException>(() => detector.Process(samples, beats.Add));
            throw failure;
        }));

        Assert.Same(failure, thrown);
        var consumed = (int)Assert.Single(beats);
        detector.Process(samples.AsSpan(consumed), beats.Add);
        AssertBeatsMatchKicks(rate, beats, onsets);
    }

    [Theory]
    [InlineData(44100, 60)]
    [InlineData(44100, 110)]
    [InlineData(48000, 60)]
    [InlineData(48000, 110)]
    public void SteadyLowToneProducesNoBeats(int sampleRate, int frequencyHz)
    {
        // 低频持续存在但没有起音和降调，不能当底鼓。
        var length = CountSamples(sampleRate, 2000);
        var samples = new float[length];
        for (var index = 0; index < length; index++)
        {
            samples[index] = 0.4f * (float)Math.Sin(2.0 * Math.PI * frequencyHz * index / sampleRate);
        }

        Assert.Empty(Collect(sampleRate, samples, 512));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void NonFiniteSamplesDoNotTriggerBeats(int sampleRate)
    {
        var samples = new float[CountSamples(sampleRate, 2000)];
        Array.Fill(samples, float.NaN, Onset(sampleRate, 600), 40);
        Array.Fill(samples, float.PositiveInfinity, Onset(sampleRate, 1000), 40);
        Array.Fill(samples, float.NegativeInfinity, Onset(sampleRate, 1400), 40);

        Assert.Empty(Collect(sampleRate, samples, 512));
    }

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void NonFiniteSamplesDoNotPoisonLaterKicks(int sampleRate)
    {
        var onsets = StandardOnsets(sampleRate);
        var samples = BuildSignal(sampleRate, 2000, onsets, NormalKick);
        var justBefore = CountSamples(sampleRate, 5);
        var earlier = CountSamples(sampleRate, 120);

        foreach (var onset in onsets)
        {
            Array.Fill(samples, float.NaN, onset - justBefore, 20);
            Array.Fill(samples, float.PositiveInfinity, onset - earlier, 30);
        }

        var beats = Collect(sampleRate, samples, 512);

        AssertBeatsMatchKicks(sampleRate, beats, onsets);
    }

    [Theory]
    [InlineData(44100, float.PositiveInfinity)]
    [InlineData(48000, float.NaN)]
    [InlineData(48000, float.NegativeInfinity)]
    public void RecoveringFromMissingAudioIsNotAnAttack(int sampleRate, float missing)
    {
        // 持续信号中间的数据丢失，不能把恢复瞬间当成底鼓。
        var samples = new float[CountSamples(sampleRate, 1400)];
        Array.Fill(samples, 0.4f);
        Array.Fill(samples, missing, CountSamples(sampleRate, 400), CountSamples(sampleRate, 600));

        Assert.Empty(Collect(sampleRate, samples, 511));
    }

    [Theory]
    [InlineData(0.0767679, false)]
    [InlineData(0.0768058, true)]
    public void RiseThresholdMatchesOfflineReference(double gain, bool expected)
    {
        // 离线标定：100 Hz 底音的基线为 1500，530 ms 窗的 RMS 分别为 2025、2026。
        // 双精度的 1.35 × 1500 略大于 2025；用整数交叉相乘会多报一拍。
        const int rate = 44100;
        var onset = Onset(rate, 500);
        var samples = BuildSignal(rate, 800, [onset], NormalKick);
        for (var i = 0; i < CountSamples(rate, 450); i++)
            samples[i] = (float)(0.0214538 * Math.Sin(2 * Math.PI * 100 * i / rate));
        for (var i = onset; i < samples.Length; i++)
            samples[i] *= (float)gain;

        var beats = Collect(rate, samples, 512);
        if (expected)
            Assert.Equal(CountSamples(rate, 530), Assert.Single(beats));
        else
            Assert.Empty(beats);
    }

    private static int CountSamples(int sampleRate, int milliseconds) => sampleRate * milliseconds / 1000;

    /// 起点故意偏离 10 毫秒网格，避免检测结果恰好卡在帧边界上。
    private static int Onset(int sampleRate, int milliseconds) =>
        CountSamples(sampleRate, milliseconds) + (sampleRate == 44100 ? 137 : 211);

    private static int[] StandardOnsets(int sampleRate) =>
        [Onset(sampleRate, 500), Onset(sampleRate, 1000), Onset(sampleRate, 1500)];

    private static float[] BuildSignal(int sampleRate, int totalMs, IReadOnlyList<int> onsets, Kick kick)
    {
        var samples = new float[CountSamples(sampleRate, totalMs)];
        foreach (var onset in onsets)
        {
            AddKick(samples, sampleRate, onset, kick);
        }

        return samples;
    }

    /// 衰减正弦底鼓：相位从 0 累积，音高按指数下滑到终值，幅度按指数衰减，起点样本位置由调用方给定。
    private static void AddKick(float[] samples, int sampleRate, int onsetSample, Kick kick)
    {
        var length = CountSamples(sampleRate, kick.DurationMs);
        var phase = 0.0;

        for (var index = 0; index < length; index++)
        {
            var target = onsetSample + index;
            if (target >= samples.Length)
            {
                break;
            }

            var seconds = (double)index / sampleRate;
            var frequency = kick.EndHz + (kick.StartHz - kick.EndHz) * Math.Exp(-seconds / kick.PitchDecaySeconds);
            var amplitude = kick.PeakAmplitude * Math.Exp(-seconds / kick.AmplitudeDecaySeconds);
            samples[target] += (float)(amplitude * Math.Sin(2.0 * Math.PI * phase));
            phase += frequency / sampleRate;
        }
    }

    private static List<long> Collect(int sampleRate, float[] samples, int chunkSize)
    {
        var detector = new HaloBeatDetector(sampleRate);
        var beats = new List<long>();
        Feed(detector, samples, chunkSize, beats);

        return beats;
    }

    private static void Feed(HaloBeatDetector detector, float[] samples, int chunkSize, List<long> beats)
    {
        Action<long> onBeat = beats.Add;
        for (var offset = 0; offset < samples.Length; offset += chunkSize)
        {
            var length = Math.Min(chunkSize, samples.Length - offset);
            detector.Process(samples.AsSpan(offset, length), onBeat);
            detector.Process(ReadOnlySpan<float>.Empty, onBeat);
        }
    }
    // 起点由合成器给定。每拍必须且只能在拍后 35 ms 内触发一次。
    private static void AssertBeatsMatchKicks(int sampleRate, List<long> beats, IReadOnlyList<int> onsets)
    {
        Assert.Equal(onsets.Count, beats.Count);
        for (var i = 0; i < onsets.Count; i++)
        {
            Assert.InRange((beats[i] - onsets[i]) * 1000, 0L, 35L * sampleRate);
            Assert.Equal(0L, beats[i] % CountSamples(sampleRate, HopMs));
        }
    }
    private sealed record Kick(
        double StartHz,
        double EndHz,
        double PitchDecaySeconds,
        double PeakAmplitude,
        double AmplitudeDecaySeconds,
        int DurationMs);
}
