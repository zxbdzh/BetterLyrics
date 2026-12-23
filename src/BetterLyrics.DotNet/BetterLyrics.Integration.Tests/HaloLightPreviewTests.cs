using BetterLyrics.Core.Helpers;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using BetterLyrics.Core.Models.Settings;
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

    [Theory]
    [InlineData(120, 20, 2, 0)]
    [InlineData(132, 40, 2, 1)]
    [InlineData(140, 60, 2, 2)]
    [InlineData(140, 20, 1, 0)]
    [InlineData(140, 40, 2, 0)]
    [InlineData(140, 60, 2, 0)]
    public void FourDrumsProduceFourDistinctHidBrightenAndReturnPairs(int bpm, int ceiling, int density, int strength)
    {
        const int rate = 44100;
        var starts = Enumerable.Range(0, 4).Select(i => 500 + (int)Math.Round(60000d * i / bpm)).ToArray();
        var light = new HaloMusicLight(rate, smooth: true, continuous: true,
            rhythm: new HaloRhythmSettings { BeatEnabled = true, BeatDensity = density, BeatStrength = strength });
        light.TrySetAlbumColors(light.Reset(), [new(255, 102, 204, 255)]);
        var device = new Speaker();
        using var preview = device.Continuous(ceiling);
        var spacing = HaloMusicLight.GetBeatSpacingMs(density);
        Assert.Equal(HaloFrameDecision.Verified, preview.ApplyFrame(light.AlbumBase, 0, true, spacing));
        var onsets = new List<long>();
        var on = 0;
        var returned = 0;
        long lastOn = 0;
        light.Process(HaloMusicLightTests.Drums(rate, 2400, starts), (at, frame) =>
        {
            device.Now = at * 1000 / rate;
            var previous = Output(device.Sent[^1]);
            var decision = preview.ApplyFrame(frame, device.Now, true, spacing);
            if (frame.IsPulse)
            {
                Assert.Equal(HaloFrameDecision.Verified, decision);
                on = Output(device.Sent[^1]);
                Assert.True(on > previous);
                if (strength == 2) Assert.Equal(ceiling, device.Sent[^1][11]);
                lastOn = device.Now;
                onsets.Add(lastOn);
            }
            else if (frame.IsBeatReturn)
            {
                Assert.Equal(HaloFrameDecision.Verified, decision);
                Assert.True(Output(device.Sent[^1]) < on);
                Assert.Equal((long)HaloMusicLight.PulseHoldMs, device.Now - lastOn);
                returned++;
            }
        });
        Assert.Equal(4, onsets.Count);
        Assert.Equal(4, returned);
        for (var i = 0; i < starts.Length; i++) Assert.InRange(onsets[i] - starts[i], 0L, 35L);
        Assert.All(device.Sent, p => Assert.InRange((int)p[11], 20, ceiling));
        preview.Dispose();
        Assert.True(device.Original);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SmoothBeatDropsExpiredFramesAndYieldsToManualOffBeforeTheReturn(bool manualOff)
    {
        var device = new Speaker();
        using var preview = device.Continuous(20);
        var spacing = HaloMusicLight.GetBeatSpacingMs(2);
        preview.ApplyFrame(Dim, 0, true, spacing);
        device.Now = 480;
        preview.ApplyFrame(new(new(255, 50, 125, 40), false), 480, true, spacing);
        device.Now = 561;
        Assert.Equal(HaloFrameDecision.Expired, preview.ApplyFrame(Pulse, 500, true, spacing));
        Assert.Equal(HaloFrameDecision.Ignored, preview.ReturnBeat(Dim, 645, spacing));
        Assert.Equal(2, device.Sent.Count);
        device.Now = 1000;
        preview.ApplyFrame(Dim, 1000, true, spacing);
        device.Now = 1010;
        Assert.Equal(HaloFrameDecision.Verified, preview.ApplyFrame(Pulse, 1010, true, spacing));
        Assert.Equal(HaloFrameDecision.Ignored, preview.ApplyFrame(Dim, 1020, true, spacing));
        var count = device.Sent.Count;
        if (manualOff) device.State[41] = 0;
        device.Now = manualOff ? 1155 : 1216;
        Assert.Equal(manualOff ? HaloFrameDecision.Stopped : HaloFrameDecision.Expired,
            preview.ReturnBeat(Dim, 1155, spacing));
        Assert.False(preview.CanControl);
        Assert.Equal(manualOff, preview.ManualChange);
        Assert.Equal(count + (manualOff ? 0 : 2), device.Sent.Count);
        if (manualOff) Assert.Equal(0, device.State[41]);
        else Assert.True(device.Original);
    }

    [Fact]
    public void MatchingAmbientEndsBeatWithoutRepeatingTheWrite()
    {
        var device = new Speaker();
        using var preview = device.Continuous(40);
        const int spacing = 300;
        preview.ApplyFrame(Dim, 0, true, spacing);
        preview.ApplyFrame(Pulse, device.Now = 500, true, spacing);
        var ambient = Pulse with { IsPulse = false };
        Assert.Equal(HaloFrameDecision.Verified, preview.ReturnBeat(ambient, device.Now = 645, spacing));
        Assert.Equal(2, device.Sent.Count);
        Assert.Equal(HaloFrameDecision.Verified, preview.ApplyFrame(Dim, device.Now = 900, true, spacing));
    }

    [Fact]
    public void ExpiryInsideTheSendLockDoesNotWriteOrLeaveAnUnconfirmedPulse()
    {
        var device = new Speaker();
        using var control = device.Continuous(20, () =>
        {
            if (device.Now != 550) return;
            device.Now += 11;
        });
        var spacing = HaloMusicLight.GetBeatSpacingMs(2);
        control.ApplyFrame(Dim, 0, true, spacing);
        device.Now = 550;
        Assert.Equal(HaloFrameDecision.Expired, control.ApplyFrame(Pulse, 500, true, spacing));
        Assert.Single(device.Sent);
        Assert.True(control.CanControl);
        device.Now = 1000;
        Assert.Equal(HaloFrameDecision.Verified, control.ApplyFrame(Pulse, 1000, true, spacing));
        Assert.Equal(2, device.Sent.Count);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)] // 压暗两次未确认，恢复前已关灯。
    [InlineData(3)] // 恢复读到旧快照，等到写入时用户已关灯。
    public void LostEndOfSongDimRestoresOnlyIfTheLightIsStillOurs(int offAfterRead)
    {
        var device = new Speaker();
        using var preview = device.Continuous(40);
        var spacing = HaloMusicLight.GetBeatSpacingMs(2);
        preview.ApplyFrame(Dim, 0, true, spacing);
        preview.ApplyFrame(Pulse, device.Now = 500, true, spacing);
        var bright = device.State.ToArray();
        device.AfterWrite = () =>
        {
            device.State = bright;
            int reads = 0;
            device.AfterRead = () =>
            {
                if (++reads != offAfterRead) return;
                device.State[1] = 7;
                device.State[41] = 0;
            };
        };
        Assert.Throws<IOException>(preview.EndBeat);
        Assert.False(preview.CanControl);
        bool manualOff = offAfterRead > 0;
        Assert.Equal(manualOff, preview.ManualChange);
        Assert.Equal(manualOff ? 3 : 5, device.Sent.Count);
        if (manualOff) Assert.Equal(0, device.State[41]);
        else Assert.True(device.Original);
    }

    [Theory]
    [InlineData(0)] // 首帧底光
    [InlineData(1)] // 提亮
    [InlineData(2)] // 回落
    public void ManualOffWhileWaitingForPlaybackWritePreventsThatPacket(int beforePacket)
    {
        var device = new Speaker();
        using var preview = device.Continuous(40, () =>
        {
            if (device.Sent.Count != beforePacket) return;
            device.State[1] = 7;
            device.State[41] = 0;
        });
        const int spacing = 300;
        preview.ApplyFrame(Dim, 0, true, spacing);
        preview.ApplyFrame(Pulse, device.Now = 500, true, spacing);
        preview.ReturnBeat(Dim, device.Now = 645, spacing);
        preview.Dispose();
        Assert.True(preview.ManualChange);
        Assert.Equal(beforePacket, device.Sent.Count);
        // 一次初始快照，每个成功帧最多写前、写后各一次，最后一次读到关灯即停。
        Assert.InRange(device.ReadCount, 1, 2 + 2 * beforePacket);
        Assert.Equal(7, device.State[1]);
        Assert.Equal(0, device.State[41]);
    }

    [Theory]
    [InlineData(0, 41)] // 恢复恒亮颜色前关灯
    [InlineData(1, 41)] // 切回呼吸前关灯
    [InlineData(1, 3)]  // 手动修改非当前预设
    public void ManualChangeWhileWaitingForEitherRestoreWriteYieldsWithoutSending(int restored, int offset)
    {
        var device = new Speaker();
        byte[]? manual = null;
        using var preview = device.Continuous(40, () =>
        {
            if (device.Sent.Count != 1 + restored) return;
            device.State[offset] ^= 1;
            if (offset == 41) device.State[1] = 7; // 关灯时模式与开关位一同变化。
            manual = device.State.ToArray();
        });
        preview.Apply(Dim, 0, smooth: true);
        preview.Dispose();
        Assert.NotNull(manual);
        Assert.True(preview.ManualChange);
        Assert.Equal(1 + restored, device.Sent.Count);
        Assert.Equal(manual, device.State);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BeatDeadlinesAndSpacingUseTheFinalWriteLockTime(bool lateReturn)
    {
        var device = new Speaker();
        using var control = device.Continuous(40, () =>
        {
            if (device.Now == 500) device.Now += 55;
            else if (device.Now == 645 && lateReturn) device.Now += 61;
        });
        const int spacing = 300;
        control.ApplyFrame(Dim, 0, true, spacing);
        Assert.Equal(HaloFrameDecision.Verified, control.ApplyFrame(Pulse, device.Now = 500, true, spacing));
        var result = control.ReturnBeat(Dim, device.Now = 645, spacing);
        if (lateReturn)
        {
            Assert.Equal(HaloFrameDecision.Expired, result);
            Assert.True(device.Original);
            Assert.Equal(4, device.Sent.Count); // 底光、提亮、两步还原，不补发过期回落。
            return;
        }
        Assert.Equal(HaloFrameDecision.Verified, result);
        Assert.Equal(HaloFrameDecision.Spacing, control.ApplyFrame(Pulse, device.Now = 854, true, spacing));
        Assert.Equal(HaloFrameDecision.Verified, control.ApplyFrame(Pulse, device.Now = 855, true, spacing));
    }

    private static int Output(byte[] packet) => Math.Max(packet[8], Math.Max(packet[9], packet[10])) * packet[11];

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
        internal HaloLightPreview Continuous(int ceiling, Action? beforeWrite = null) =>
            new(Read, (packet, beginWrite) =>
            {
                beforeWrite?.Invoke();
                if (!beginWrite()) return false;
                Write(packet);
                return true;
            }, () => Now, long.MaxValue, int.MaxValue, ceiling);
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
