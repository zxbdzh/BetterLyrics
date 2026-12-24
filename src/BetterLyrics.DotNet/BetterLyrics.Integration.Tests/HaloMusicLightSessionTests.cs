using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public sealed class HaloMusicLightSessionTests
{
    // 用同一刻度驱动音频块和模拟灯，避免测试机器调度抖动触发 60 ms 过期保护。
    private const long AudioTimeMs = 10000;
    private static readonly byte[] Baseline = Convert.FromHexString(
        "13010166CCFF3C08020100003C0803C3B9FF3CFF040000003CFF050200003CFF060000003CFF07000001FFFF");

    [Fact]
    public void WindowColorsUseTheSameSongAndAcceptWhiteButNotBlackOrTransparent()
    {
        var song = new BetterLyrics.Core.Models.SongInfo();
        var palette = new BetterLyrics.Core.Models.NowPlayingPalette
        {
            SourceSong = song, AccentColor1 = new(255, 250, 120, 60),
            PlayedCurrentLineFillColor = new(255, 255, 255, 255), SpectrumColor = new(255, 50, 100, 255)
        };
        var colors = new HaloWindowPalette(palette);
        Assert.Equal(palette.AccentColor1, colors.Read(HaloWindowColor.Theme, song));
        Assert.Equal(palette.PlayedCurrentLineFillColor, colors.Read(HaloWindowColor.PlayedLyrics, song));
        Assert.Equal(palette.SpectrumColor, colors.Read(HaloWindowColor.Spectrum, song));
        Assert.Null(colors.Read(HaloWindowColor.Theme, new BetterLyrics.Core.Models.SongInfo()));
        Assert.Null(colors.Read(HaloWindowColor.Theme, null));
        Assert.DoesNotContain("SourceSong", System.Text.Json.JsonSerializer.Serialize(palette));
        palette.SpectrumColor = new(0, 255, 255, 255);
        palette.PlayedCurrentLineFillColor = new(255, 0, 0, 0);
        Assert.Null(new HaloWindowPalette(palette).Read(HaloWindowColor.Spectrum, song));
        Assert.Null(new HaloWindowPalette(palette).Read(HaloWindowColor.PlayedLyrics, song));
    }

    [Fact]
    public void LiveWindowChangesRetargetTheFadeWithoutWaitingForCoverArt()
    {
        AppColor blue = new(255, 0, 0, 240), white = new(255, 255, 255, 255), red = new(255, 255, 0, 0);
        AppColor? selected = white;
        var colors = new HaloCoverTransition(blue, null, true, () => selected);
        Assert.False(colors.Waiting);
        colors.Supply([red]);
        Assert.Equal(blue, colors.At(10000));
        Assert.Equal(white, colors.At(12000));
        selected = red;
        Assert.Equal(white, colors.At(12000));
        var midway = colors.At(13000);
        Assert.Equal(HaloScore.Blend(white, red, 0.5), midway);
        selected = null;
        Assert.Equal(midway, colors.At(13000));
        Assert.Equal(blue, colors.At(15000));
    }

    [Fact]
    public void LateCoverFadesFromTheVisibleColorAndFixedColorNeverWaits()
    {
        AppColor blue = new(255, 0, 0, 240), orange = new(255, 240, 80, 0), fallback = new(255, 102, 204, 255);
        var colors = new HaloCoverTransition(fallback, blue, true);
        colors.Supply([new(255, 240, 240, 240)]);
        Assert.Equal(blue, colors.At(10000));
        Assert.Equal(blue, colors.At(12000));
        var between = colors.At(13000);
        Assert.Equal(HaloScore.Blend(blue, fallback, 0.5), between);
        colors.Supply([orange]);
        Assert.Equal(between, colors.At(13000));
        Assert.Equal(orange, colors.At(15000));
        var fixedColor = new HaloCoverTransition(orange, blue, false);
        Assert.False(fixedColor.Waiting);
        Assert.Equal(orange, fixedColor.At(10000));
    }

    [Theory]
    [InlineData(20, 0, 20)]
    [InlineData(60, 0, 40)]
    [InlineData(60, 20, 20)]
    [InlineData(20, 60, 60)]
    public void ContinuousLightDimsWithoutRestoringAndNeverRaisesTheChosenLimit(byte original, int ceiling, byte expected)
    {
        var light = new FakeLight();
        light.Change(6, original);
        var before = light.Snapshot();
        using var control = light.Continuous(ceiling);
        Assert.False(control.IsDimmed);
        control.Apply(new(new(255, 10, 50, 255), false), AudioTimeMs, true);
        Assert.Equal(expected, light.Snapshot()[18]);
        Assert.False(control.IsDimmed);
        control.Dim();
        Assert.True(control.IsDimmed);
        control.Dim();
        Assert.Equal(2, light.Attempts);
        Assert.Equal(3, light.Snapshot()[1]);
        Assert.Equal(30, light.Snapshot()[17]);
        Assert.Equal(20, light.Snapshot()[18]);
        control.Dispose();
        Assert.Equal(before, light.Snapshot());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OtherPresetsNeedExactApprovalAndAUserChangeDuringPauseAlwaysWins(bool manual)
    {
        var light = new FakeLight();
        light.Change(1, 2);
        var before = light.Snapshot();
        using var denied = light.Continuous(0, Baseline);
        Assert.False(denied.CanControl);
        using var control = light.Continuous(0, before);
        Assert.True(control.CanControl);
        Assert.Empty(light.Packets);
        control.Apply(new(new(255, 0, 0, 240), false), AudioTimeMs, true);
        Assert.Equal(new byte[] { 1, 3 }, light.Packets.Select(p => p[7]));
        control.Dim();
        if (manual) light.Change(41, 0);
        control.Dispose();
        Assert.Equal(manual, control.ManualChange);
        if (manual) Assert.Equal(3, light.Attempts);
        else Assert.Equal(before, light.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecheckingInterruptedRestoreNeverAdoptsTheIntermediatePreset(bool manual)
    {
        var light = new FakeLight();
        var fail = true;
        byte[] Read() => fail && light.Attempts == 2 ? throw new IOException("missing reply") : light.Snapshot();
        using var preview = light.Open(Read);
        preview.Apply(new(new(255, 1, 2, 3), false), AudioTimeMs);
        Assert.Throws<IOException>(preview.Dispose);
        Assert.Equal(3, light.Snapshot()[1]);
        fail = false;
        if (manual) light.Change(41, 0);
        preview.ConfirmExpected(light.Snapshot());
        preview.Dispose();
        Assert.Equal(manual ? 2 : 3, light.Attempts);
        if (manual) Assert.Equal(0, light.Snapshot()[41]);
        else Assert.Equal(Baseline, light.Snapshot());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyAConfirmedIntermediateStateCanResumeTheMissingModeChange(bool manual)
    {
        var light = new FakeLight { FailAt = 3 };
        using var preview = light.Open();
        preview.Apply(new(new(255, 1, 2, 3), false), AudioTimeMs);
        Assert.Throws<IOException>(preview.Dispose);
        Assert.Equal(3, light.Attempts);
        if (manual) light.Change(41, 0);
        var state = light.Snapshot();
        Assert.Equal(!manual, preview.CanResumeRestore(state));
        preview.ConfirmExpected(state);
        preview.Dispose();
        Assert.Equal(manual ? 3 : 4, light.Attempts);
        Assert.Equal(manual ? state : Baseline, light.Snapshot());
        Assert.Equal(manual ? new byte[] { 3, 3 } : new byte[] { 3, 3, 1 }, light.Packets.Select(p => p[7]));
    }

    [Fact]
    public async Task SongChangeStopsCaptureWithoutReleasingTheSharedLight()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var control = light.Continuous(20);
        var cover = new TaskCompletionSource<IReadOnlyList<AppColor>?>();
        using var session = new HaloMusicLightSession(1, () => control, new FakeCaptureFactory(capture),
            _ => cover.Task, () => true, () => true, () => true, true, colors: new(new(255, 0, 60, 240), null, true));
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        Assert.True(await session.FirstVerifiedFrame.WaitAsync(TimeSpan.FromSeconds(3)));
        session.Stop(HaloMusicLightStopReason.SongChanged);
        Assert.Equal(HaloMusicLightStopReason.SongChanged, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        cover.SetResult([new(255, 240, 0, 0)]);
        Assert.True(capture.Disposed);
        Assert.Single(light.Packets);
        Assert.True(control.CanControl);
        control.Dispose();
        Assert.Equal(Baseline, light.Snapshot());
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopsCaptureAndRestoresTheOriginalLightPreset(bool captureFails)
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));

        if (captureFails) capture.Fail();
        else session.Stop(HaloMusicLightStopReason.UserStopped);
        var expected = captureFails ? HaloMusicLightStopReason.CaptureFailed : HaloMusicLightStopReason.UserStopped;
        Assert.Equal(expected, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(capture.Disposed);
        Assert.Equal(Baseline, light.Snapshot());
        Assert.All(light.Packets, packet => Assert.Equal(0x13, packet[6]));
    }

    [Theory]
    [InlineData(false)] // 先到另一条命令的回复
    [InlineData(true)]  // 第一份灯光回读仍是上次确认的完整配置
    public async Task DelayedReplyAfterEachWriteDoesNotEndFollowingOrStrandTheSolidPreset(bool previousValue)
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        var confirmed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var screen = new byte[64];
        Convert.FromHexString("2FBBECEE000C0066CCFF00010803FF00FFFFDB").CopyTo(screen, 0);
        var seenWrites = 0;
        var previous = light.Snapshot();
        byte[] Read()
        {
            var afterWrite = seenWrites != light.Packets.Count;
            seenWrites = light.Packets.Count;
            if (previousValue && afterWrite) return previous;

            var report = new byte[64];
            Convert.FromHexString("2FBBEC6A002C").CopyTo(report, 0);
            light.Snapshot().CopyTo(report, 6);
            report[50] = (byte)report[1..50].Sum(b => (int)b);
            var reads = 0;
            var reply = Protocol.ReadReply(0x6A, _ => afterWrite && reads++ == 0 ? screen : report);
            var snapshot = HaloAmbientLightProtocol.ParseReport(reply, light) ?? throw new IOException();
            previous = snapshot.CopyConfiguration();
            if (seenWrites == 1) confirmed.TrySetResult(true);
            return previous;
        }

        using var session = CreateSession(capture, light, () => light.Open(Read));
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await Task.WhenAny(confirmed.Task, session.Completion).WaitAsync(TimeSpan.FromSeconds(3));
        session.Stop(HaloMusicLightStopReason.UserStopped);
        var reason = await session.Completion.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(reason == HaloMusicLightStopReason.UserStopped,
            $"{reason}: {Convert.ToHexString(light.Snapshot())}");
        Assert.True(confirmed.Task.IsCompletedSuccessfully);
        Assert.Equal(3, light.Attempts);
        Assert.Equal(Baseline, light.Snapshot());
    }

    [Fact]
    public async Task SlowDeviceCannotAccumulatePlaybackChangesOrReplayThemLater()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var session = CreateSession(capture, light);
        // 在首帧已写入、回读还没返回时连续改变播放状态，不依赖线程调度或真实延时。
        light.AfterFirstWrite = () =>
        {
            for (var i = 0; i < 32; i++)
            {
                session.Pause();
                session.Resume();
            }
        };
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        Assert.Equal(HaloMusicLightStopReason.LightNotConfirmed,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(3, light.Packets.Count); // 只发底色、还原恒亮、回呼吸。
        Assert.Equal(Baseline, light.Snapshot());
        Assert.True(capture.Disposed);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IntroWithoutDrumsUsesCoverOrFallbackOnTheVeryFirstWrite(bool hasCover)
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var session = CreateSession(capture, light,
            albumColors: hasCover ? [new AppColor(255, 200, 0, 0)] : null);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var first = light.Snapshot();
        session.Stop(HaloMusicLightStopReason.UserStopped);
        Assert.Equal(HaloMusicLightStopReason.UserStopped, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        if (hasCover) Assert.True(first[15] > 0 && first[16] == 0 && first[17] == 0);
        else Assert.True(first[17] > first[16] && first[16] > first[15]);
        Assert.Equal(20, first[18]);
        Assert.Equal(3, light.Packets.Count);
        Assert.Equal(Baseline, light.Snapshot());
    }

    [Fact]
    public async Task StopsWhenTheUserChangesTheLightDuringPlayback()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var session = CreateSession(capture, light, isSourceAlive: () =>
        {
            // 播放期间持续送入静音，避免慢轮询先触发断流保护，测不到手动关灯。
            if (capture.Started.Task.IsCompleted) capture.Publish([0f, 0f]);
            return true;
        });
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        Assert.True(await session.FirstVerifiedFrame.WaitAsync(TimeSpan.FromSeconds(3)));
        light.Change(41, 0);
        var manualState = light.Snapshot();

        Assert.Equal(HaloMusicLightStopReason.ManualLightChanged,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Single(light.Packets);
        Assert.Equal(manualState, light.Snapshot());
    }

    [Fact]
    public async Task ResumeRejectsAChangedBreathingPresetAndDropsPausedAudio()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Pause();
        await light.Restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var packetCount = light.Packets.Count;
        capture.Publish(new float[4096]);
        light.Change(3, 42);
        var manualState = light.Snapshot();
        session.Resume();

        Assert.Equal(HaloMusicLightStopReason.ManualLightChanged,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(packetCount, light.Packets.Count);
        Assert.Equal(manualState, light.Snapshot());
    }

    [Fact]
    public async Task WaitingForTheLightOnResumeIsNotAnAudioStall()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        var reopening = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        HaloMusicLightSession? active = null;
        using var session = CreateSession(capture, light, () =>
        {
            if (light.Restored.Task.IsCompleted)
                reopening.TrySetResult(active!.IsAudioStalled(Environment.TickCount64 + 2000));
            return light.Open();
        });
        active = session;
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.True(session.IsAudioStalled(Environment.TickCount64 + 2000));
        session.Pause();
        await light.Restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Resume();
        Assert.False(await reopening.Task.WaitAsync(TimeSpan.FromSeconds(3)));
        // 模拟边播放边恢复：只有重新接管后收到的底鼓才可以点亮恒亮预设。
        var drum = HaloMusicLightTests.Drums(44100, 550, 500);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        while (!session.AcceptsAudio) await Task.Delay(5, deadline.Token);
        capture.Publish(drum);
        await light.Pulsed.Task.WaitAsync(deadline.Token);
        Assert.Equal(40, light.Snapshot()[18]);
        session.Stop(HaloMusicLightStopReason.UserStopped);
        Assert.Equal(HaloMusicLightStopReason.UserStopped, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(Baseline, light.Snapshot());
    }

    [Fact]
    public async Task FailedFirstColorWriteDoesNotClaimAConnectionFailureOrRetry()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight { FailAt = 1 };
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        Assert.Equal(HaloMusicLightStopReason.LightNotConfirmed, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await session.FirstVerifiedFrame);
        Assert.Equal(1, light.Attempts);
        Assert.Equal(Baseline, light.Snapshot());
    }

    [Fact]
    public async Task LostConfirmationAfterRestoringBreathingDoesNotResendOrClaimSuccess()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        byte[] Read() => light.Restored.Task.IsCompleted ? throw new IOException("read failed") : light.Snapshot();
        using var session = CreateSession(capture, light, () => light.Open(Read));
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Stop(HaloMusicLightStopReason.UserStopped);

        Assert.Equal(HaloMusicLightStopReason.RestoreFailed, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal("read failed", session.RestoreFailure?.Detail);
        Assert.Equal(3, light.Attempts);
        Assert.Equal(Baseline, light.Snapshot());
    }

    [Theory]
    [InlineData(2)] // 恢复原静光预设时写入失败
    [InlineData(3)] // 已恢复静光预设，切回呼吸时写入失败
    public async Task FailedRestoreIsReportedInsteadOfSuccessfulStop(int failedWrite)
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight { FailAt = failedWrite };
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Stop(HaloMusicLightStopReason.UserStopped);
        Assert.Equal(HaloMusicLightStopReason.RestoreFailed, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(HaloMusicLightStopReason.UserStopped, session.RestoreFailure?.Trigger);
        Assert.Equal("USB write failed", session.RestoreFailure?.Detail);
        Assert.True(capture.Disposed);
        Assert.Equal(failedWrite, light.Attempts);
        Assert.Equal(failedWrite - 1, light.Packets.Count);
        if (failedWrite == 3)
        {
            var saved = Baseline.ToArray();
            saved[1] = 3;
            Assert.Equal(saved, light.Snapshot());
        }
    }

    [Fact]
    public async Task InitializationFailureCompletesBothReadinessAndSession()
    {
        var capture = new FakeCapture(44100);
        using var session = CreateSession(capture, new FakeLight(), () => throw new IOException("read failed"));
        session.Start();
        Assert.False(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(HaloMusicLightStopReason.DeviceUnavailable,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.False(await session.FirstVerifiedFrame);
        Assert.False(capture.Started.Task.IsCompleted);
    }

    [Fact]
    public async Task UnsupportedCaptureFormatDoesNotWriteTheLight()
    {
        var capture = new FakeCapture(48000);
        var light = new FakeLight();
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.False(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(HaloMusicLightStopReason.UnsupportedAudioFormat,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(capture.Disposed);
        Assert.Empty(light.Packets);
    }

    [Theory]
    [InlineData(1000L, 1764L, 1323L, 990L)]
    [InlineData(1040L, 3528L, 3087L, 1030L)]
    [InlineData(1080L, 5292L, 4851L, 1070L)]
    [InlineData(2040L, 1764L, 1323L, 2030L)] // 暂停恢复后重新累计帧数。
    public void CumulativeFrameTimesRemainCorrectAcrossChunksAndReset(
        long chunkEndMs, long framesAtEnd, long eventFrame, long expectedMs)
    {
        Assert.Equal(expectedMs, HaloMusicLightSession.GetFrameCapturedAtMs(chunkEndMs, framesAtEnd, eventFrame));
    }

    [Fact]
    public async Task SongChangeAfterStartStopsAndRestoresTheLight()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        var trackCurrent = true;
        using var session = CreateSession(capture, light, isTrackCurrent: () => Volatile.Read(ref trackCurrent));
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Volatile.Write(ref trackCurrent, false);

        Assert.Equal(HaloMusicLightStopReason.SongChanged,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        // 换歌后灯上不能残留上一首的颜色：会话结束时必须回到进入前的呼吸配置。
        Assert.Equal(Baseline, light.Snapshot());
        Assert.True(capture.Disposed);
    }

    [Fact]
    public async Task LostPlayerProcessAfterStartStopsAndRestoresTheLight()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        var sourceAlive = true;
        using var session = CreateSession(capture, light, isSourceAlive: () => Volatile.Read(ref sourceAlive));
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));

        Volatile.Write(ref sourceAlive, false);

        Assert.Equal(HaloMusicLightStopReason.PlayerExited,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(Baseline, light.Snapshot());
        Assert.True(capture.Disposed);
    }

    [Fact]
    public async Task SmoothSessionChangesAQuietBaseWithoutDrumsAndRestoresOnPause()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        long now = AudioTimeMs;
        using var session = CreateSession(capture, light,
            () => light.Open(clock: () => Interlocked.Read(ref now)), smooth: true);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish([0f, 0f]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        var tone = new float[2 * (44100 / 4 - 1)];
        for (var i = 0; i < tone.Length / 2; i++)
            tone[2 * i] = tone[2 * i + 1] = (float)(0.4 * Math.Sin(Math.Tau * 880 * i / 44100));
        capture.Publish(tone, Interlocked.Add(ref now, 250));
        await light.SecondWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Pause();
        await light.Restored.Task.WaitAsync(TimeSpan.FromSeconds(3));
        session.Stop(HaloMusicLightStopReason.UserStopped);
        Assert.Equal(HaloMusicLightStopReason.UserStopped, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(Baseline, light.Snapshot());
        Assert.Equal(4, light.Packets.Count);
        Assert.All(light.Packets.Take(2), p => Assert.Equal(20, p[11]));
        Assert.NotEqual(light.Packets[0][8..11], light.Packets[1][8..11]);
    }

    [Theory]
    [InlineData(145, false)] // 没有后续 PCM：仍压暗，不等下次写灯或断流超时。
    [InlineData(400, false)] // 回读超时：还原，不重放排队的旧拍。
    [InlineData(145, true)]  // 提亮已确认，回落前用户手动关灯。
    public async Task SmoothBeatSessionReturnsWithoutAudioAndNeverReplaysAfterSlowOrManualChanges(int writeMs, bool manualOff)
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        long now = AudioTimeMs;
        var slowed = false;
        var rhythm = new HaloRhythmSettings { BeatEnabled = true, BeatDensity = 2, BeatStrength = 1 };
        byte[] Read()
        {
            var state = light.Snapshot();
            if (light.Pulsed.Task.IsCompleted && !slowed)
            {
                slowed = true;
                Interlocked.Add(ref now, writeMs);
                if (manualOff) light.Change(41, 0);
                if (writeMs > 145)
                {
                    var queued = HaloMusicLightTests.Drums(44100, 4000, 500, 929, 1357, 1786, 2214, 2643, 3071, 3500);
                    capture.Publish(queued, Interlocked.Read(ref now) - 90);
                }
            }
            return state;
        }
        using var preview = new HaloLightPreview(Read, light.Write, () => Interlocked.Read(ref now),
            long.MaxValue, int.MaxValue, ceiling: 60);
        using var session = new HaloMusicLightSession(1, () => preview, new FakeCaptureFactory(capture),
            _ => Task.FromResult<IReadOnlyList<AppColor>?>(null), () => true, () => true, () => true,
            true, rhythm, new(new(255, 102, 204, 255), null, false));
        session.Start();
        var timeout = TimeSpan.FromSeconds(3);
        Assert.True(await session.Ready.WaitAsync(timeout));
        capture.Publish([0f, 0f]);
        Assert.True(await session.FirstVerifiedFrame.WaitAsync(timeout));
        capture.Publish(HaloMusicLightTests.Drums(44100, 550, 500));
        await light.Pulsed.Task.WaitAsync(timeout);
        if (manualOff || writeMs > 145)
        {
            Assert.Equal(manualOff ? HaloMusicLightStopReason.ManualLightChanged : HaloMusicLightStopReason.LightNotConfirmed,
                await session.Completion.WaitAsync(timeout));
            Assert.Equal(manualOff ? 2 : 4, light.Packets.Count);
            if (manualOff) Assert.Equal(0, light.Snapshot()[41]);
            else Assert.Equal(Baseline, light.Snapshot());
        }
        else
        {
            await light.Dimmed.Task.WaitAsync(timeout);
            Assert.True(preview.CanControl);
            Assert.Equal(20, light.Snapshot()[18]);
            session.Stop(HaloMusicLightStopReason.UserStopped);
            Assert.Equal(HaloMusicLightStopReason.UserStopped, await session.Completion.WaitAsync(timeout));
            Assert.Equal(3, light.Packets.Count);
            preview.Dispose();
            Assert.Equal(Baseline, light.Snapshot());
        }
    }

    private static HaloMusicLightSession CreateSession(FakeCapture capture, FakeLight light,
        Func<HaloLightPreview?>? createPreview = null,
        Func<bool>? isSourceAlive = null,
        Func<bool>? isDeviceAlive = null,
        Func<bool>? isTrackCurrent = null,
        IReadOnlyList<AppColor>? albumColors = null, bool smooth = false) => new(
        1,
        createPreview ?? (() => light.Open()),
        new FakeCaptureFactory(capture),
        _ => Task.FromResult<IReadOnlyList<AppColor>?>(albumColors),
        isSourceAlive ?? (() => true),
        isDeviceAlive ?? (() => true),
        isTrackCurrent ?? (() => true), smooth);

    private sealed class FakeCaptureFactory(FakeCapture capture) : IHaloAudioCaptureFactory
    {
        public Task<IHaloAudioCapture> CreateAsync(int processId, CancellationToken token) =>
            Task.FromResult<IHaloAudioCapture>(capture);
    }

    private sealed class FakeCapture(int sampleRate) : IHaloAudioCapture
    {
        internal readonly TaskCompletionSource<bool> Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal bool Disposed { get; private set; }
        public int SampleRate => sampleRate;
        public event Action<ReadOnlyMemory<float>, long>? SamplesAvailable;
        public event Action<Exception?>? Stopped;
        public void Start() => Started.TrySetResult(true);
        public void Stop() { }
        public void Publish(float[] samples, long at = AudioTimeMs) => SamplesAvailable?.Invoke(samples, at);
        public void Fail() => Stopped?.Invoke(new IOException("capture failed"));
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLight
    {
        private readonly object _sync = new();
        private readonly byte[] _state = Baseline.ToArray();
        internal List<byte[]> Packets { get; } = [];
        internal int FailAt { get; init; }
        internal int Attempts { get; private set; }
        internal Action? AfterFirstWrite;
        internal TaskCompletionSource<bool> FirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> SecondWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Restored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Pulsed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Dimmed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // 与正式灯控走同一入口，避免测试用另一套预算构造。
        internal HaloLightPreview Open(Func<byte[]>? read = null, Func<long>? clock = null) =>
            HaloLightPreview.ForCurrentSong(read ?? Snapshot, Write, clock ?? (() => AudioTimeMs));

        internal HaloLightPreview Continuous(int ceiling, byte[]? approved = null) =>
            new(Snapshot, Write, () => AudioTimeMs, long.MaxValue, int.MaxValue, ceiling, approved);
        internal byte[] Snapshot()
        {
            lock (_sync) return _state.ToArray();
        }

        internal void Change(int offset, byte value)
        {
            lock (_sync) _state[offset] = value;
        }

        internal void Write(byte[] packet)
        {
            lock (_sync)
            {
                Attempts++;
                if (Attempts == FailAt) throw new IOException("USB write failed");
                Packets.Add(packet.ToArray());
                _state[1] = packet[7];
                Array.Copy(packet, 8, _state, 3 + 6 * (_state[1] - 1), 5);
                if (Packets.Count == 1) AfterFirstWrite?.Invoke();
                FirstWrite.TrySetResult(true);
                if (Packets.Count == 2) SecondWrite.TrySetResult(true);
                if (packet[7] == 3 && packet[11] == 40) Pulsed.TrySetResult(true);
                if (Pulsed.Task.IsCompleted && packet[7] == 3 && packet[11] == 20 &&
                    packet[8] <= 30 && packet[9] <= 30 && packet[10] <= 30) Dimmed.TrySetResult(true);
                if (_state.AsSpan().SequenceEqual(Baseline)) Restored.TrySetResult(true);
            }
        }
    }
}
