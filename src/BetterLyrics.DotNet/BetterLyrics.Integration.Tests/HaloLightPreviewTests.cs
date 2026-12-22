using BetterLyrics.Core.Helpers;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloLightPreviewTests
{
    // 来自 A106 的 0x6A 载荷。呼吸灯和恒亮各自记忆最后一次颜色。
    private static readonly byte[] Baseline = Convert.FromHexString(
        "13010166CCFF3C08020100003C0803C3B9FF3CFF040000003CFF050200003CFF060000003CFF07000001FFFF");
    private static readonly HaloLightFrame Dim = new(new(255, 32, 120, 40), false);
    private static readonly HaloLightFrame Pulse = new(new(255, 160, 250, 60), true);

    [Theory]
    [InlineData(44100)]
    [InlineData(48000)]
    public void MixedMusicKeepsTheTwoColorWriteBudgetAndRestoresBothPresets(int rate)
    {
        var device = new Speaker();
        using var preview = device.Open();
        var light = new HaloMusicLight(rate);
        light.TrySetAlbumColors(light.Reset(), [new(255, 30, 180, 60)]);
        var samples = HaloMusicLightTests.Drums(rate, 7500,
            Enumerable.Range(1, 14).Select(i => 500 * i).ToArray());
        // 同一底鼓叠加反相的中高音，单声道鼓点不变，但三频取色应随每段改变。
        for (var i = 0; i < samples.Length / 2; i++)
        {
            var tone = i < rate * 3 ? 997 : 6031;
            var value = (float)(0.2 * Math.Sin(Math.Tau * tone * i / rate));
            samples[i * 2] += value;
            samples[i * 2 + 1] -= value;
        }
        light.Process(samples.AsSpan(0, rate / 2), (_, _) => Assert.Fail("Unexpected early beat"));
        device.Now = 250;
        preview.Apply(light.Ambient, device.Now);
        var beats = 0;
        light.Process(samples.AsSpan(rate / 2), (at, frame) =>
        {
            device.Now = at * 1000 / rate;
            if (frame.IsPulse) beats++;
            preview.Apply(frame, device.Now);
        });
        Assert.Equal(14, beats);
        Assert.Equal(27, device.Sent.Count);
        for (var i = 1; i < 25; i++)
            Assert.Equal(i % 2 == 1 ? 40 : 20, device.Sent[i][11]);
        Assert.True(device.Sent[2][9] > device.Sent[2][10]);
        Assert.True(device.Sent[14][10] > device.Sent[2][10] + 25);
        Assert.NotEqual(device.Sent[1][8..11], device.Sent[13][8..11]);
        Assert.Equal(Convert.FromHexString("1303C3B9FF3CFF"), device.Sent[^2][6..13]);
        Assert.Equal(Convert.FromHexString("130166CCFF3C0892"), device.Sent[^1][6..14]);
        Assert.Equal(Baseline, device.State);
    }

    [Theory]
    [InlineData(41)] // 关灯
    [InlineData(1)]  // 切换效果
    [InlineData(15)] // 改当前颜色
    [InlineData(3)]  // 改另一套预设
    public void ManualChangesCancelPendingReturnAndRestore(int offset)
    {
        var device = new Speaker();
        var preview = device.Open();
        preview.Apply(Dim, 0);
        preview.Apply(Pulse, device.Now = 500);
        device.State[offset] ^= 1;
        var manual = device.State.ToArray();
        preview.Apply(Dim, device.Now = 645);
        preview.Apply(Pulse, device.Now = 1100);
        preview.Dispose();
        Assert.Equal(2, device.Sent.Count);
        Assert.Equal(manual, device.State);
    }

    [Fact]
    public void NeverStartsFromOffUnknownOrTruncatedState()
    {
        foreach (var offset in new[] { 0, 1, 14, 19, 41, -1 })
        {
            var device = new Speaker();
            if (offset < 0) device.State = device.State[..20];
            else device.State[offset] ^= 1;
            using var preview = device.Open();
            preview.Apply(Dim, 0);
            Assert.Empty(device.Sent);
        }
    }

    [Fact]
    public void AlreadyExpiredBeatsSkipDeviceQueriesButLateReleaseStillRestores()
    {
        var device = new Speaker();
        using var preview = device.Open();
        preview.Apply(Dim, 0);
        var reads = 0;
        device.AfterRead = () => reads++;
        device.Now = 600;
        preview.Apply(Pulse, 500);
        Assert.Equal(0, reads);
        Assert.Single(device.Sent);

        preview.Apply(Pulse, device.Now = 1000);
        device.Now = 1300;
        preview.Apply(Dim, 1145);
        Assert.False(preview.CanControl);
        Assert.Equal(Baseline, device.State);
    }

    [Fact]
    public void DropsLateAndCrowdedBeatsWithoutSendingTheirReturnsAndStopsOnTimeout()
    {
        var device = new Speaker();
        using var preview = device.Open();
        preview.Apply(Dim, 0);
        device.Now = 550;
        device.AfterRead = () => device.Now += 11;
        preview.Apply(Pulse, 500);
        preview.Apply(Dim, device.Now = 645);
        Assert.Single(device.Sent);
        preview.Apply(Pulse, device.Now = 1000);
        preview.Apply(Dim, device.Now = 1145);
        preview.Apply(Pulse, device.Now = 1459);
        preview.Apply(Dim, device.Now = 1604);
        Assert.Equal(3, device.Sent.Count);
        preview.Apply(Pulse, device.Now = 12000);
        Assert.Equal(5, device.Sent.Count);
        Assert.Equal(Baseline, device.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void InterruptedPulseCanBeRecoveredOnlyWhenReadbackMatches(bool changed)
    {
        var device = new Speaker();
        var preview = device.Open();
        preview.Apply(Dim, 0);
        device.AfterWrite = () => throw new IOException("interrupted");
        Assert.Throws<IOException>(() => preview.Apply(Pulse, device.Now = 500));
        if (changed) device.State[41] = 0;
        preview.Dispose();
        Assert.Equal(changed ? 2 : 4, device.Sent.Count);
        if (changed) Assert.Equal(0, device.State[41]);
        else Assert.Equal(Baseline, device.State);
    }

    [Fact]
    public void IgnoredWriteDoesNotRetryOrLeaveThePreviousFlashActive()
    {
        var device = new Speaker();
        var preview = device.Open();
        preview.Apply(Dim, 0);
        preview.Apply(Pulse, device.Now = 500);
        var previous = device.State.ToArray();
        device.AfterWrite = () => device.State = previous;
        Assert.Throws<IOException>(() => preview.Apply(Dim, device.Now = 645));
        preview.Dispose();
        Assert.Equal(5, device.Sent.Count);
        Assert.Equal(Baseline, device.State);
    }

    [Fact]
    public void ManualOffDuringConfirmationStopsBeforeAnyRestoreWrite()
    {
        var device = new Speaker();
        var preview = device.OpenForCurrentSong();
        preview.Apply(Dim, 0);
        var previous = device.State.ToArray();
        device.AfterWrite = () =>
        {
            device.State = previous;
            device.AfterRead = () => device.State[41] = 0;
        };
        preview.Apply(Pulse, device.Now = 500);
        Assert.False(preview.CanControl);
        preview.Dispose();
        Assert.Equal(0, device.State[41]);
        Assert.Equal(2, device.Sent.Count);
    }

    [Fact]
    public void ManualOffBetweenRestoreStepsPreventsSwitchingBackToBreathing()
    {
        var device = new Speaker();
        var preview = device.Open();
        preview.Apply(Dim, 0);
        preview.Apply(Pulse, device.Now = 500);
        // 恒亮已还原，回读刚完成，下一条切呼吸的指令还未发出。
        device.AfterRead = () =>
        {
            if (device.Sent.Count == 3) device.State[41] = 0;
        };
        preview.Dispose();
        Assert.Equal(3, device.Sent.Count);
        Assert.Equal(0, device.State[41]);
        Assert.Equal(3, device.State[1]);
    }

    [Fact]
    public void ForCurrentSongKeepsControlPastTheTrialBudgetAndStillRestores()
    {
        var device = new Speaker();
        var preview = device.OpenForCurrentSong();
        preview.Apply(Dim, 0);
        // 14 拍、末拍在 13.5 秒之后：正式灯控不受 12 拍和 12 秒的试听预算限制。
        for (var i = 0; i < 14; i++)
        {
            preview.Apply(Pulse, device.Now = 500 + i * 1000);
            preview.Apply(Dim, device.Now += 145);
        }

        Assert.True(preview.CanControl);
        Assert.Equal(29, device.Sent.Count);

        preview.Dispose();
        Assert.False(preview.CanControl);
        Assert.Equal(Baseline, device.State);
    }

    [Theory]
    [InlineData(true)]  // 12 拍用尽
    [InlineData(false)] // 12 秒用尽
    public void DefaultPreviewStillEndsAtTheTrialBudget(bool byPulses)
    {
        var device = new Speaker();
        using var preview = device.Open();
        preview.Apply(Dim, 0);
        if (byPulses)
            for (var i = 0; i < 12; i++)
            {
                preview.Apply(Pulse, device.Now = 500 + i * 500);
                preview.Apply(Dim, device.Now += 145);
            }
        else
            preview.Apply(Pulse, device.Now = 12000);

        Assert.False(preview.CanControl);
        Assert.Equal(Baseline, device.State);
    }

    [Fact]
    public void SmoothFramesRespectSpacingExpiryAndManualControl()
    {
        var device = new Speaker();
        var changed = new HaloLightFrame(new(255, 80, 200, 80), false);
        using var preview = device.OpenForCurrentSong();
        preview.Apply(Dim, 0, smooth: true);
        preview.Apply(changed, device.Now = 200, smooth: true);
        preview.Apply(Pulse, device.Now = 250, smooth: true);
        preview.Apply(Dim, device.Now = 500, smooth: true);
        device.Now = 750;
        preview.Apply(changed, 650, smooth: true);
        Assert.Single(device.Sent);
        preview.Apply(changed, device.Now = 1000, smooth: true);
        Assert.Equal(2, device.Sent.Count);
        Assert.All(device.Sent, packet => Assert.Equal(20, packet[11]));
        device.State[41] = 0;
        var manual = device.State.ToArray();
        preview.Apply(Dim, device.Now = 1250, smooth: true);
        Assert.False(preview.CanControl);
        preview.Dispose();
        Assert.Equal(2, device.Sent.Count);
        Assert.Equal(manual, device.State);
    }

    [Fact]
    public void SmoothFramesCannotBypassTheShortPreviewBudget()
    {
        var device = new Speaker();
        using var preview = device.Open();
        preview.Apply(Dim, 0, smooth: true);
        Assert.Empty(device.Sent);
    }

    private static HaloLightLab Lab(int bpm = 140, int rate = 44100) => new(HaloLightLab.Example(bpm, rate),
        new(255, 102, 204, 255), new(), default);

    [Theory]
    [InlineData(90, 16)]
    [InlineData(120, 16)]
    [InlineData(128, 16)]
    [InlineData(130, 16)]
    [InlineData(132, 9)]
    [InlineData(140, 8)]
    [InlineData(150, 8)]
    [InlineData(160, 8)]
    public void LabSeparatesRealDetectionFromTwoThrottleGates(int bpm, int expected)
    {
        foreach (var rate in new[] { 44100, 48000 })
        {
            var lab = Lab(bpm, rate);
            Assert.Equal(16, lab.Detected);
            Assert.Equal(expected, lab.Generated);
            foreach (int ms in new[] { 0, 60, 61 })
            {
                var run = new HaloLightLab.Run(lab, false, ms, false, HaloLightFault.None);
                Assert.Equal(ms <= 60 ? expected : 0, run.Verified);
                Assert.Equal(ms == 61 ? expected : 0, run.Expired);
                Assert.Equal(0, run.Unconfirmed);
                Assert.Equal(16, run.Verified + run.GenerationSkips + run.Expired + run.Spacing);
                Assert.True(run.Original);
                Assert.Equal(2, run.RestoreWrites);
            }
        }
    }

    [Fact]
    public void LabJitterDoesNotChargeBothGatesForOneBeat()
    {
        var lab = Lab(130);
        var run = new HaloLightLab.Run(lab, false, 0, true, HaloLightFault.None);
        Assert.Equal(0, run.Expired + run.GenerationSkips + run.Unconfirmed);
        Assert.Equal(8, run.Spacing);
        Assert.Equal(8, run.Verified);
        Assert.True(run.Original);
        foreach (var t in lab.Beats) Assert.True(run.Timeline(t)[(int)(255L * t / run.Duration), 3]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LabFailureNeverReplaysAgainstNewOrManualState(bool smooth)
    {
        var lab = Lab();
        HaloLightLab.Run Test(HaloLightFault fault) => new(lab, smooth, 0, false, fault);
        var normal = Test(HaloLightFault.None);
        Assert.Equal(HaloLightFinish.Restored, normal.Finish);
        var stale = Test(HaloLightFault.StaleOnce);
        Assert.True(stale.Original);
        Assert.Equal(normal.Reads + 1, stale.Reads);
        Assert.Equal(normal.Writes, stale.Writes);
        foreach (var fault in new[] { HaloLightFault.ManualOff, HaloLightFault.Changed, HaloLightFault.Disconnect, HaloLightFault.WriteIgnored })
        {
            var run = Test(fault);
            Assert.Equal(fault switch
            {
                HaloLightFault.Disconnect => HaloLightFinish.Lost,
                HaloLightFault.WriteIgnored => HaloLightFinish.Ignored,
                _ => HaloLightFinish.Yielded
            }, run.Finish);
            Assert.Equal(0, run.RestoreWrites);
            Assert.Equal(0, run.Verified);
            Assert.NotEmpty(run.Inspect());
            Assert.Equal(1, run.Writes);
        }
        var ignored = Test(HaloLightFault.RestoreIgnored);
        Assert.Equal(HaloLightFinish.NotConfirmed, ignored.Finish);
        Assert.Equal(1, ignored.RestoreWrites);
        Assert.Contains("仍为静光", ignored.Inspect());
        Assert.Equal(normal.Writes - 1, ignored.Writes);
    }

    [Fact]
    public void LabSharesSelectedMonoClipAndResamplesWithoutChangingInput()
    {
        var samples = new float[2 * 32000];
        for (int i = 0; i < 32000; i++) samples[i] = (float)(0.45 * Math.Sin(i * Math.Tau * 200 / 32000));
        var original = samples.ToArray();
        var clip = new HaloWave(32000, 1, samples, 3500, 6000);
        var lab = new HaloLightLab(clip, new(255, 102, 204, 255), new(), default);
        Assert.Equal(2000, lab.Duration);
        var smooth = new HaloLightLab.Run(lab, true, 0, false, HaloLightFault.None);
        Assert.True(smooth.Verified > 0);
        Assert.NotEqual(smooth.Colors(500).Actual, smooth.Colors(1800).Actual);
        Assert.Equal(original, clip.Samples);
        Assert.Throws<OperationCanceledException>(() => new HaloLightLab(clip, default, new(), new(true)));
    }

    private sealed class Speaker : HaloVirtualLight
    {
        protected override void Write(byte[] packet)
        {
            Assert.Equal(64, packet.Length);
            Assert.Equal(Convert.FromHexString("2EAAED6B000713"), packet[..7]);
            Assert.True(packet[7] is 1 or 3);
            Assert.Equal(packet[1..13].Sum(v => (int)v) % 256, packet[13]);
            Assert.All(packet[14..], b => Assert.Equal(0, b));
            base.Write(packet);
        }
    }
}
