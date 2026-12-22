using NAudio.Dsp;
using NAudio.Wave;
using System;
using System.IO;
using System.Threading;
using static BetterLyrics.WinUI3.Services.HaloPixelBar.HaloPixels;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 单次有界读取；把相同的原始双声道片段交给频谱和灯光，而非重复解码或录音。
internal sealed record HaloWave(int Rate, int Channels, float[] Samples, int OffsetMs, int LengthMs)
{
    public static HaloWave Read(Stream input, int offsetMs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        using var wave = new WaveFileReader(input);
        var format = wave.WaveFormat;
        int channels = format.Channels, rate = format.SampleRate;
        if (channels is < 1 or > 2 || rate is < 8000 or > 96000 || offsetMs < 0 ||
            format.BlockAlign <= 0 || format.BitsPerSample is not (8 or 16 or 24 or 32) ||
            format.BlockAlign != channels * format.BitsPerSample / 8) throw new InvalidDataException();
        long start = (long)offsetMs * rate / 1000 * format.BlockAlign;
        if (start >= wave.Length) throw new InvalidDataException();
        wave.Position = start;
        var source = wave.ToSampleProvider();
        var samples = new float[2 * rate * channels];
        int used = 0;
        while (used < samples.Length)
        {
            token.ThrowIfCancellationRequested();
            int count = source.Read(samples.AsSpan(used));
            if (count == 0) break;
            used += count;
        }
        if (used == 0) throw new InvalidDataException();
        for (var i = 0; i < used; i++) samples[i] = float.IsFinite(samples[i]) ? Math.Clamp(samples[i], -1, 1) : 0;
        int lengthMs = checked((int)((wave.Length / format.BlockAlign * 1000 + rate - 1) / rate));
        return new(rate, channels, samples, offsetMs, lengthMs);
    }
}

// 缓存 2 秒的频谱数据。改变显示方式时重排频带，不重新读取音频。
internal sealed class HaloSpectrum
{
    private const int Bits = 11, Size = 1 << Bits;
    private readonly float[,] _power = new float[Limit, Size / 2];
    private readonly int _rate;

    private HaloSpectrum(int rate, int channels, float[] samples, CancellationToken token)
    {
        _rate = rate;
        var fft = new Complex[Size];
        var window = new float[Size];
        for (var i = 0; i < Size; i++) window[i] = (float)FastFourierTransform.HannWindow(i, Size);
        // 每 100 ms 取多个窗的峰值，短音不会刚好落在未采样的位置。左右声道独立。
        for (int frame = 0; frame < Limit; frame++)
            for (int start = frame * rate / 10; start < (frame + 1) * rate / 10; start += Size / 2)
                for (int channel = 0; channel < channels; channel++)
                {
                    token.ThrowIfCancellationRequested();
                    for (var i = 0; i < Size; i++)
                    {
                        int index = (start + i) * channels + channel;
                        float value = index < samples.Length ? samples[index] : 0;
                        fft[i].X = float.IsFinite(value) ? Math.Clamp(value, -1, 1) * window[i] : 0;
                        fft[i].Y = 0;
                    }
                    FastFourierTransform.FFT(true, Bits, fft);
                    for (var k = 1; k < Size / 2; k++)
                        _power[frame, k] = Math.Max(_power[frame, k], fft[k].X * fft[k].X + fft[k].Y * fft[k].Y);
                }
    }

    public static HaloSpectrum FromWave(Stream input, CancellationToken token) => FromClip(HaloWave.Read(input, 0, token), token);
    public static HaloSpectrum FromClip(HaloWave wave, CancellationToken token) => new(wave.Rate, wave.Channels, wave.Samples, token);

    public static HaloSpectrum Example(CancellationToken token)
    {
        const int rate = 44100;
        var samples = new float[2 * rate];
        for (var i = 0; i < samples.Length; i++)
        {
            var t = i / (double)rate;
            var beat = Math.Exp(-7 * (t % 0.5));
            for (var j = 0; j < 40; j++)
            {
                double hz = 60 * Math.Pow(160, j / 40d);
                samples[i] += (float)(0.032 * Math.Sin(Math.Tau * hz * t) *
                    (1 + Math.Cos(j * 0.47 - t * Math.Tau)) * (0.19 + beat));
            }
        }
        return new(rate, 1, samples, token);
    }

    public HaloPixels[] Draw(int style, int bars, int gain)
    {
        if (bars is not (16 or 32 or 64) || style is < 0 or > 2) throw new ArgumentOutOfRangeException();
        int step = Width / bars;
        var frames = new HaloPixels[Limit];
        var previous = new int[bars];
        for (var frame = 0; frame < Limit; frame++)
        {
            var pixels = frames[frame] = new HaloPixels();
            for (int i = 0; i < bars; i++)
            {
                int Bin(int index) => Math.Clamp((int)Math.Round(48 * Math.Pow(Math.Min(12000, _rate / 2) / 48d,
                    index / (double)bars) * Size / _rate), 1, Size / 2 - 1);
                float peak = 0;
                int first = Bin(i), last = Math.Max(first + 1, Bin(i + 1));
                for (var k = first; k < last; k++) peak = Math.Max(peak, _power[frame, k]);
                var db = 10 * Math.Log10(peak + 1e-12) + Math.Clamp(gain, -18, 18);
                int h = Math.Max(previous[i] - 6, (int)Math.Clamp((db + 68) * Height / 56, 0, Height));
                previous[i] = h;
                for (int x = i * step; x < i * step + step - 1; x++)
                    for (int y = 0; y < h; y++)
                        if (style != 2 || y % 3 < 2)
                            pixels[x, (style == 1 ? (Height - h) / 2 : Height - h) + y] = true;
            }
        }
        return frames;
    }
}
