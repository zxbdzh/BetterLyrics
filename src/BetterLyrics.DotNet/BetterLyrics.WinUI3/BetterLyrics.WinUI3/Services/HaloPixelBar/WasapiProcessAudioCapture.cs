using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal sealed class WasapiProcessAudioCaptureFactory : IHaloAudioCaptureFactory
{
    public async Task<IHaloAudioCapture> CreateAsync(int processId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (processId <= 0) throw new HaloMusicLightCaptureException(HaloMusicLightStopReason.PlayerProcessNotFound);
        var recorderTask = new WasapiRecorderBuilder()
            .WithProcessLoopback((uint)processId, ProcessLoopbackMode.IncludeTargetProcessTree)
            .WithSharedMode()
            .WithEventSync()
            .WithBufferLength(40)
            .WithFormat(new WaveFormat(44100, 16, 2))
            .WithMmcssThreadPriority("Audio")
            .BuildAsync();
        WasapiRecorder recorder;
        try { recorder = await recorderTask.WaitAsync(token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // COM 激活本身不可取消，迟到的采集器也必须释放。
            _ = DisposeLateRecorderAsync(recorderTask);
            throw;
        }
        if (token.IsCancellationRequested)
        {
            recorder.Dispose();
            token.ThrowIfCancellationRequested();
        }
        var format = recorder.WaveFormat;
        if (format.Encoding != WaveFormatEncoding.Pcm || format.SampleRate != 44100 ||
            format.BitsPerSample != 16 || format.Channels != 2)
        {
            recorder.Dispose();
            throw new HaloMusicLightCaptureException(HaloMusicLightStopReason.UnsupportedAudioFormat);
        }
        return new WasapiProcessAudioCapture(recorder);
    }

    private static async Task DisposeLateRecorderAsync(Task<WasapiRecorder> recorderTask)
    {
        try { (await recorderTask.ConfigureAwait(false)).Dispose(); } catch { }
    }
}

internal sealed class WasapiProcessAudioCapture : IHaloAudioCapture
{
    private readonly WasapiRecorder _recorder;
    private int _stopped;

    internal WasapiProcessAudioCapture(WasapiRecorder recorder)
    {
        _recorder = recorder;
        _recorder.DataAvailable += OnDataAvailable;
        _recorder.RecordingStopped += OnRecordingStopped;
    }

    public int SampleRate => _recorder.WaveFormat.SampleRate;
    public event Action<ReadOnlyMemory<float>, long>? SamplesAvailable;
    public event Action<Exception?>? Stopped;
    public void Start() => _recorder.StartRecording();
    public void Stop()
    {
        try { _recorder.StopRecording(); } catch { }
    }

    public void Dispose()
    {
        _recorder.DataAvailable -= OnDataAvailable;
        _recorder.RecordingStopped -= OnRecordingStopped;
        Stop();
        _recorder.Dispose();
    }

    private void OnDataAvailable(ReadOnlySpan<byte> buffer, AudioClientBufferFlags flags, long _, long qpcPosition)
    {
        if (buffer.Length == 0) return;
        if (buffer.Length % (2 * sizeof(short)) != 0)
        {
            NotifyStopped(new InvalidDataException("进程回环音频缓冲区不是完整的双声道 16 位 PCM。"));
            return;
        }
        var samples = new float[buffer.Length / sizeof(short)];
        if ((flags & AudioClientBufferFlags.Silent) == 0)
        {
            var pcm = MemoryMarshal.Cast<byte, short>(buffer);
            for (var index = 0; index < pcm.Length; index++)
                samples[index] = pcm[index] / 32768f;
        }
        try { SamplesAvailable?.Invoke(samples, Environment.TickCount64); }
        catch (Exception error) { NotifyStopped(error); }
    }

    private void OnRecordingStopped(object? _, StoppedEventArgs args) => NotifyStopped(args.Exception);

    private void NotifyStopped(Exception? error)
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0) Stopped?.Invoke(error);
    }
}
