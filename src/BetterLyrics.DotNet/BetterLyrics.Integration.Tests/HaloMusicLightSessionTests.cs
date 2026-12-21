using BetterLyrics.Core.Models.Domain;
using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public sealed class HaloMusicLightSessionTests
{
    // 用同一刻度驱动音频块和模拟灯，避免测试机器调度抖动触发 60 ms 过期保护。
    private const long AudioTimeMs = 10000;
    private static readonly byte[] Baseline = Convert.FromHexString(
        "13010166CCFF3C08020100003C0803C3B9FF3CFF040000003CFF050200003CFF060000003CFF07000001FFFF");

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
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        light.Change(41, 0);
        var manualState = light.Snapshot();

        Assert.Equal(HaloMusicLightStopReason.ManualLightChanged,
            await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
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
        var light = new FakeLight { FailWrites = true };
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        Assert.Equal(HaloMusicLightStopReason.LightNotConfirmed, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.Equal(1, light.Attempts);
        Assert.Equal(Baseline, light.Snapshot());
    }

    [Fact]
    public async Task FailedRestoreIsReportedInsteadOfSuccessfulStop()
    {
        var capture = new FakeCapture(44100);
        var light = new FakeLight();
        using var session = CreateSession(capture, light);
        session.Start();
        Assert.True(await session.Ready.WaitAsync(TimeSpan.FromSeconds(3)));
        capture.Publish(new float[4096]);
        await light.FirstWrite.Task.WaitAsync(TimeSpan.FromSeconds(3));
        light.FailWrites = true;
        session.Stop(HaloMusicLightStopReason.UserStopped);
        Assert.Equal(HaloMusicLightStopReason.RestoreFailed, await session.Completion.WaitAsync(TimeSpan.FromSeconds(3)));
        Assert.True(capture.Disposed);
        Assert.Single(light.Packets);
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

    private static HaloMusicLightSession CreateSession(FakeCapture capture, FakeLight light,
        Func<HaloLightPreview?>? createPreview = null,
        Func<bool>? isSourceAlive = null,
        Func<bool>? isDeviceAlive = null,
        Func<bool>? isTrackCurrent = null,
        IReadOnlyList<AppColor>? albumColors = null) => new(
        1,
        createPreview ?? (() => light.Open()),
        new FakeCaptureFactory(capture),
        _ => Task.FromResult<IReadOnlyList<AppColor>?>(albumColors),
        isSourceAlive ?? (() => true),
        isDeviceAlive ?? (() => true),
        isTrackCurrent ?? (() => true));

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
        public void Publish(float[] samples) => SamplesAvailable?.Invoke(samples, AudioTimeMs);
        public void Fail() => Stopped?.Invoke(new IOException("capture failed"));
        public void Dispose() => Disposed = true;
    }

    private sealed class FakeLight
    {
        private readonly object _sync = new();
        private readonly byte[] _state = Baseline.ToArray();
        internal List<byte[]> Packets { get; } = [];
        internal volatile bool FailWrites;
        internal int Attempts { get; private set; }
        internal Action? AfterFirstWrite;
        internal TaskCompletionSource<bool> FirstWrite { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Restored { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource<bool> Pulsed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // 与正式灯控走同一入口，避免测试用另一套预算构造。
        internal HaloLightPreview Open() =>
            HaloLightPreview.ForCurrentSong(Snapshot, Write, static () => AudioTimeMs);

        internal byte[] Snapshot()
        {
            lock (_sync) return _state.ToArray();
        }

        internal void Change(int offset, byte value)
        {
            lock (_sync) _state[offset] = value;
        }

        private void Write(byte[] packet)
        {
            lock (_sync)
            {
                Attempts++;
                if (FailWrites) throw new IOException("USB write failed");
                Packets.Add(packet.ToArray());
                _state[1] = packet[7];
                Array.Copy(packet, 8, _state, 3 + 6 * (_state[1] - 1), 5);
                if (Packets.Count == 1) AfterFirstWrite?.Invoke();
                FirstWrite.TrySetResult(true);
                if (packet[7] == 3 && packet[11] == 40) Pulsed.TrySetResult(true);
                if (_state.AsSpan().SequenceEqual(Baseline)) Restored.TrySetResult(true);
            }
        }
    }
}
