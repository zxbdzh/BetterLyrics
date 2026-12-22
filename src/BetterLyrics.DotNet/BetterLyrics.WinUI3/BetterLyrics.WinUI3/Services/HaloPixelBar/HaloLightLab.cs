using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloLightFault { None, StaleOnce, ManualOff, Changed, Disconnect, RestoreIgnored, WriteIgnored }
internal enum HaloLightFinish { Restored, Yielded, Lost, NotConfirmed, Ignored }

// 对照在后台预计算，拖动只取已生成的帧；每次实验从相同配置、同一段 PCM 开始。
internal sealed class HaloLightLab
{
    private readonly record struct Point(int Ms, HaloLightFrame Frame);
    private readonly List<Point> _smooth = [], _pulses = [];
    private readonly List<int> _beats = [];
    private readonly List<(int Ms, double Low, double Mid, double High, double Rms, double Voice)> _bands = [];
    private bool HasVoice { get; }
    public int Duration { get; }
    public int Detected => _beats.Count;
    public int Generated => _pulses.Count(p => p.Frame.IsPulse);
    public IReadOnlyList<int> Beats => _beats;

    internal static float[] Drums(int rate, int durationMs, params int[] onsets)
    {
        var stereo = new float[2 * (rate * durationMs / 1000)];
        foreach (var ms in onsets)
        {
            var start = rate * ms / 1000;
            for (var i = 0; i < rate / 5 && start + i < stereo.Length / 2; i++)
            {
                var t = (double)i / rate;
                var phase = 50 * t + 2.5 * (1 - Math.Exp(-t / 0.025));
                var value = (float)(0.5 * Math.Sin(Math.Tau * phase) * Math.Exp(-t / 0.06));
                stereo[2 * (start + i)] = stereo[2 * (start + i) + 1] = value;
            }
        }
        return stereo;
    }

    public static HaloWave Example(int bpm, int rate = 44100)
    {
        if (bpm is < 60 or > 180 || rate is not (44100 or 48000)) throw new ArgumentOutOfRangeException();
        var starts = Enumerable.Range(0, 16).Select(i => 500 + (int)Math.Round(60000d * i / bpm)).ToArray();
        var ms = starts[^1] + 500;
        return new(rate, 2, Drums(rate, ms, starts), 0, ms);
    }

    // NAudio 负责混声道与重采样，原来的双声道频谱缓存保持不变。
    private sealed class ClipProvider(HaloWave clip) : ISampleProvider
    {
        private int _at;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(clip.Rate, clip.Channels);
        public int Read(Span<float> buffer)
        {
            var count = Math.Min(buffer.Length, clip.Samples.Length - _at);
            clip.Samples.AsSpan(_at, count).CopyTo(buffer);
            _at += count;
            return count;
        }
    }

    public HaloLightLab(HaloWave clip, AppColor accent, HaloRhythmSettings style, CancellationToken token, HaloWave? voice = null)
    {
        token.ThrowIfCancellationRequested();
        if (voice != null && (voice.OffsetMs != clip.OffsetMs || voice.LengthMs != clip.LengthMs))
            throw new InvalidDataException();
        ISampleProvider pcm = new ClipProvider(clip);
        if (clip.Channels == 1) pcm = new MonoToStereoSampleProvider(pcm);
        if (clip.Rate is not (44100 or 48000)) pcm = new WdlResamplingSampleProvider(pcm, 48000);
        int rate = pcm.WaveFormat.SampleRate;
        Duration = (int)Math.Round(clip.Samples.Length * 1000d / (clip.Rate * clip.Channels));
        var pulse = new HaloMusicLight(rate, false, style);
        var smooth = new HaloMusicLight(rate, true, style);
        pulse.TrySetAlbumColors(pulse.Reset(), [accent]);
        smooth.TrySetAlbumColors(smooth.Reset(), [accent]);
        _pulses.Add(new(0, pulse.AlbumBase));
        _smooth.Add(new(0, smooth.AlbumBase));
        int Time(long sample) => (int)(sample * 1000 / rate);
        HasVoice = voice != null;
        int frames = 0;
        var buffer = new float[rate / 25];
        while (pcm.Read(buffer) is var count && count > 0)
        {
            token.ThrowIfCancellationRequested();
            pulse.Process(buffer.AsSpan(0, count), (at, frame) => _pulses.Add(new(Time(at), frame)), at => _beats.Add(Time(at)));
            smooth.Process(buffer.AsSpan(0, count), (at, frame) => _smooth.Add(new(Time(at), frame)));
            // 两个 WAV 允许不同采样率。用同一时间窗计算独立人声轨的 RMS，绝不混入灯光输入。
            double vocal = 0;
            if (voice != null)
            {
                int Index(int sample) => Math.Min(voice.Samples.Length, (int)((long)sample * voice.Rate / rate) * voice.Channels);
                int start = Index(frames), end = Index(frames + count / 2);
                for (int i = start; i < end; i++) vocal += (double)voice.Samples[i] * voice.Samples[i];
                vocal = end > start ? Math.Sqrt(vocal / (end - start)) : 0;
            }
            frames += count / 2;
            var (low, mid, high) = smooth.Bands;
            double energy = 0;
            for (int i = 0; i < count; i++) energy += (double)buffer[i] * buffer[i];
            _bands.Add((Time(frames), low, mid, high, Math.Sqrt(energy / count), vocal));
        }
    }

    public sealed class Run
    {
        private readonly HaloVirtualLight _speaker = new();
        private readonly List<Point> _confirmed = [];
        private readonly HaloLightLab _source;
        public bool Smooth { get; }
        public int Verified { get; private set; }
        public int Expired { get; private set; }
        public int Spacing { get; private set; }
        public int Writes => _speaker.Sent.Count;
        public int Reads => _speaker.ReadCount;
        public int RestoreWrites { get; private set; }
        public HaloLightFinish Finish { get; }
        public int Duration => _source.Duration;
        public bool Original => _speaker.Original;
        public int GenerationSkips => _source.Detected - _source.Generated;
        public int Detected => _source.Detected;
        public int Unconfirmed => Smooth ? 0 : Detected - GenerationSkips - Verified - Spacing - Expired;

        public Run(HaloLightLab source, bool smooth, int latency, bool jitter, HaloLightFault fault)
        {
            _source = source;
            Smooth = smooth;
            var session = _speaker.OpenForCurrentSong();
            bool failed = false;
            // 只读到一次旧包时允许核对第二次，永不重发。
            if (fault is HaloLightFault.StaleOnce or HaloLightFault.WriteIgnored)
            {
                var previous = (byte[])_speaker.State.Clone();
                _speaker.AfterWrite = () =>
                {
                    var actual = _speaker.State;
                    _speaker.State = previous;
                    if (fault == HaloLightFault.StaleOnce)
                        _speaker.AfterRead = () => { _speaker.AfterRead = null; _speaker.State = actual; };
                };
            }
            try
            {
                int ordinal = 0;
                foreach (var point in smooth ? source._smooth : source._pulses)
                {
                    bool measure = smooth ? point.Ms > 0 : point.Frame.IsPulse;
                    int lag = measure ? jitter ? (++ordinal % 2) * 60 : Math.Clamp(latency, 0, 1000) : 0;
                    _speaker.Now = point.Ms + lag;
                    var result = session.ApplyFrame(point.Frame, point.Ms, smooth);
                    if (result == HaloFrameDecision.Verified)
                        _confirmed.Add(new((int)_speaker.Now, point.Frame));
                    if (measure)
                    {
                        if (result == HaloFrameDecision.Verified) Verified++;
                        if (result == HaloFrameDecision.Expired) Expired++;
                        if (result == HaloFrameDecision.Spacing) Spacing++;
                    }
                    if (!session.CanControl) break;
                    if (point.Ms == 0 && fault is HaloLightFault.ManualOff or HaloLightFault.Changed or HaloLightFault.Disconnect)
                    {
                        if (fault == HaloLightFault.Disconnect) _speaker.Connected = false;
                        else if (fault == HaloLightFault.Changed) _speaker.State[15] ^= 1;
                        else { _speaker.State[41] = 0; _speaker.State[1] = 7; }
                        session.CheckOwnership();
                        break;
                    }
                }
            }
            catch (IOException) { failed = true; }
            finally
            {
                int before = Writes;
                if (fault == HaloLightFault.RestoreIgnored)
                {
                    var previous = (byte[])_speaker.State.Clone();
                    _speaker.AfterWrite = () => _speaker.State = previous;
                }
                try { session.Dispose(); }
                catch (IOException) { failed = true; }
                RestoreWrites = Writes - before;
            }
            Finish = !_speaker.Connected ? HaloLightFinish.Lost
                : failed ? Original ? HaloLightFinish.Ignored : HaloLightFinish.NotConfirmed
                : Original ? HaloLightFinish.Restored : HaloLightFinish.Yielded;
        }

        public string Inspect()
        {
            if (!_speaker.Connected) return "模拟连接已失效 · 旧读数已清除";
            var state = _speaker.Read();
            return Original ? "重新读取：原配置一致" : state[41] == 0 ? "重新读取：灯光已关闭"
                : state[1] == 3 ? "重新读取：仍为静光，不自动重启" : "重新读取：配置已变化";
        }

        private static Point At(List<Point> points, int ms)
        {
            for (int i = points.Count - 1; i >= 0; i--)
                if (points[i].Ms <= ms) return points[i];
            return default;
        }

        public (AppColor Desired, AppColor Actual) Colors(int ms)
        {
            var desired = At(Smooth ? _source._smooth : _source._pulses, ms).Frame.Color;
            return (desired, Finish is HaloLightFinish.Yielded or HaloLightFinish.Lost ? default : At(_confirmed, ms).Frame.Color);
        }

        private int SampleAt(int ms)
        {
            int start = 0, end = _source._bands.Count;
            while (start < end)
            {
                int i = (start + end) / 2;
                if (_source._bands[i].Ms <= ms) start = i + 1;
                else end = i;
            }
            return start - 1;
        }

        public (double Low, double Mid, double High) Bands(int ms)
        {
            int i = SampleAt(ms);
            if (i < 0) return default;
            var point = _source._bands[i];
            return (point.Low, point.Mid, point.High);
        }

        public bool HasVoice => _source.HasVoice;
        public double? VoiceDb(int ms)
        {
            int index = SampleAt(ms);
            if (index < 0 || _source._bands[index].Voice <= 0) return null;
            return 20 * Math.Log10(_source._bands[index].Voice);
        }

        public double? LevelDb(int ms)
        {
            int i = SampleAt(ms);
            if (i < 0 || _source._bands[i].Rms <= 0) return null;
            return 20 * Math.Log10(_source._bands[i].Rms);
        }

        public HaloPixels BandGraph(int ms)
        {
            var map = new HaloPixels();
            for (int x = 0; x < 256; x++)
            {
                int time = x * Duration / 255;
                var bands = Bands(time);
                void Bar(int y, double amount)
                {
                    for (int i = 0; i < Math.Round((HasVoice ? 7 : 9) * amount); i++) map[x, y - i] = true;
                }
                if (HasVoice)
                {
                    Bar(7, bands.Low); Bar(15, bands.Mid); Bar(23, bands.High);
                    if (VoiceDb(time) is double level) Bar(31, Math.Clamp(1 + level / 60, 0, 1));
                }
                else { Bar(9, bands.Low); Bar(20, bands.Mid); Bar(31, bands.High); }
            }
            for (int y = 0; y < 32; y += 2) map[255 * ms / Duration, y] = true;
            return map;
        }

        public HaloPixels Timeline(int ms)
        {
            var pixels = new HaloPixels();
            int Column(int t) => (int)(255L * t / Duration);
            void Plot(List<Point> points, int offset)
            {
                for (int x = 0; x < 256; x++)
                {
                    var color = At(points, x * Duration / 255).Frame.Color;
                    if (color.A != 0) pixels[x, offset + 13 - Math.Max(color.R, Math.Max(color.G, color.B)) * 12 / 255] = true;
                }
            }
            void Mark(int t, int offset)
            {
                for (int y = 1; y <= 13; y++) pixels[Column(t), offset + y] = true;
            }
            Plot(_source._smooth, 0);
            foreach (var beat in _source._beats) Mark(beat, 0);
            if (Finish is not (HaloLightFinish.Yielded or HaloLightFinish.Lost))
            {
                if (Smooth) Plot(_confirmed, 17);
                else foreach (var point in _confirmed) if (point.Frame.IsPulse) Mark(point.Ms, 17);
            }
            for (var x = 0; x < 256; x += 4) pixels[x, 15] = true;
            for (int y = 0; y < 32; y += 2) pixels[Column(ms), y] = true;
            return pixels;
        }
    }
}
