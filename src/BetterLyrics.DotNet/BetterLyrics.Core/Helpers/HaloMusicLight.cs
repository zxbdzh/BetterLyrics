using BetterLyrics.Core.Models.Domain;
using BetterLyrics.Core.Models.Settings;
using NAudio.Dsp;
using Vector3 = System.Numerics.Vector3;

namespace BetterLyrics.Core.Helpers;

/// <summary>亮度默认沿用旧试灯的两档；日常模式还按设备上限校准。</summary>
public readonly record struct HaloLightFrame(AppColor Color, bool IsPulse)
{
    public byte Brightness => IsPulse ? (byte)40 : (byte)20;
    public bool IsBeatReturn { get; init; }
}

/// <summary>
/// 从当前播放器的交错立体声算出灯色，不采集、不调度硬件。单线程顺序调用。
/// </summary>
public sealed class HaloMusicLight
{
    private const int FftBits = 11;
    private const int FftSize = 1 << FftBits;
    public const int PulseHoldMs = 145;
    public static int GetBeatSpacingMs(int density) => density switch { 0 => 520, 2 => 300, _ => 390 };
    public const float BeatBaseScale = 0.5f;
    public static float GetBeatStrength(int strength) => strength switch { 0 => 0.28f, 2 => 0.86f, _ => 0.52f };
    private static readonly Vector3 SkyBlue = new(102, 204, 255);
    private readonly HaloRhythmSettings _rhythm;
    private readonly Vector3 _warm, _cool;

    private readonly HaloBeatDetector _beats;
    private readonly Action<long> _rememberBeat;
    private readonly int _rate;
    private readonly int _spacing;
    private readonly int _hold;
    private readonly bool _smooth;
    private readonly bool _smoothBeat;
    private readonly bool _continuous;
    private readonly float[] _mono;
    private readonly float[] _stereo;
    private readonly float[] _hann;
    private readonly Complex[] _fft = new Complex[FftSize];
    private readonly double _windowEnergy;
    private int _writeIndex;
    private int _hopIndex;
    private long _frames;
    private long _candidate;
    private long _nextPulse;
    private long _release;
    private long _track;
    private bool _processing;
    private Vector3 _accent = SkyBlue;
    private Vector3 _ambient = SkyBlue * 0.5f;

    /// <summary>最近 40 毫秒的三频能量占比。静音或坏窗为全零。</summary>
    public (double Low, double Mid, double High) Bands { get; private set; }

    /// <summary>进入恒亮时直接使用封面底色，不必等到第一拍回落。</summary>
    public HaloLightFrame AlbumBase => BaseFrame(_accent * (_continuous ? 0.12f : 0.5f));

    /// <summary>跟随音乐平滑变化的底色，供短闪回落时取用。</summary>
    public HaloLightFrame Ambient => BaseFrame(_ambient);

    // 留出 RGB 余量，即使设备亮度档被限定在 20 也能提亮。
    private HaloLightFrame BaseFrame(Vector3 rgb) => new(ToColor(rgb * (_smoothBeat ? BeatBaseScale : 1f)), false);

    public HaloMusicLight(int sampleRate, bool smooth = false, HaloRhythmSettings? rhythm = null, bool continuous = false)
    {
        _smooth = smooth;
        _continuous = continuous;
        _rhythm = rhythm ?? new();
        _smoothBeat = smooth && _rhythm.BeatEnabled;
        _warm = Rgb(_rhythm.Bass);
        _cool = Rgb(_rhythm.Treble);
        _beats = new HaloBeatDetector(sampleRate);
        _rememberBeat = end => _candidate = end;
        _rate = sampleRate;
        _spacing = sampleRate * (_smoothBeat ? GetBeatSpacingMs(_rhythm.BeatDensity) : 460) / 1000;
        _hold = (sampleRate * PulseHoldMs + 999) / 1000;
        _mono = new float[sampleRate / 100];
        _hann = new float[_mono.Length * 4];
        _stereo = new float[2 * _hann.Length];
        for (var i = 0; i < _hann.Length; i++)
        {
            _hann[i] = (float)(0.5 - 0.5 * Math.Cos(Math.Tau * i / (_hann.Length - 1)));
            _windowEnergy += _hann[i] * _hann[i];
        }
    }

    /// <summary>切歌或重新定位。取消未完成的脉冲，返回异步取封面时要携带的本段编号。</summary>
    public long Reset()
    {
        EnsureIdle();
        _beats.Reset();
        Array.Clear(_stereo);
        Array.Clear(_mono);
        _writeIndex = _hopIndex = 0;
        _frames = _candidate = _nextPulse = _release = 0;
        Bands = default;
        // 从实际显示的底色过渡；快速切歌时，刚收到但没显示过的封面不应闪现。
        _ambient = Normalize(_ambient) * 0.5f;
        _accent = SkyBlue;
        return ++_track;
    }

    /// <summary>传入 GetAlbumArtAccentColorsAsync 的结果；已切歌的结果不再生效。</summary>
    public bool TrySetAlbumColors(long track, IReadOnlyList<AppColor>? colors)
    {
        EnsureIdle();
        if (track != _track) return false;

        _accent = SkyBlue;
        if (colors != null)
        {
            foreach (var color in colors)
            {
                // 纯亮封面经深色筛选后可能只剩黑色占位，不让它把整灯变黑。
                if (color.A == 0 || Math.Max(color.R, Math.Max(color.G, color.B)) < (_continuous ? 1 : 32)) continue;
                _accent = Normalize(new Vector3(color.R, color.G, color.B));
                break;
            }
        }
        if (_rhythm.UseAccent && Rgb(_rhythm.Accent) is var accent && accent.LengthSquared() > 0)
            _accent = Normalize(accent);
        if (_smooth && _frames == 0) _ambient = _accent * (_continuous ? 0.12f : 0.5f);
        return true;
    }

    /// <summary>
    /// 输入为归一化的 L、R 成对样本。平滑底色每 250 毫秒报告，重拍期间只报告提亮和最新回落。
    /// 时间来自音频，不是设备时钟。发送端仍须丢弃过期事件、限制次数并处理暂停或断流。
    /// </summary>
    public void Process(ReadOnlySpan<float> stereo, Action<long, HaloLightFrame> onChange) =>
        Process(stereo, onChange, null);

    // 观测原检测点，不另起节拍分析器。真实发送路径不订阅，也不修改任何时间门槛。
    public void Process(ReadOnlySpan<float> stereo, Action<long, HaloLightFrame> onChange, Action<long>? onBeat)
    {
        ArgumentNullException.ThrowIfNull(onChange);
        if (stereo.Length % 2 != 0) throw new ArgumentException("需要成对的左右声道样本。", nameof(stereo));
        EnsureIdle();
        _processing = true;
        try
        {
            for (var i = 0; i < stereo.Length; i += 2)
            {
                var left = stereo[i];
                var right = stereo[i + 1];
                if (Math.Abs(left) > 1 || Math.Abs(right) > 1) left = right = float.NaN;
                _stereo[_writeIndex++] = left;
                _stereo[_writeIndex++] = right;
                if (_writeIndex == _stereo.Length) _writeIndex = 0;
                _mono[_hopIndex++] = (left + right) * 0.5f;
                _frames++;

                if (_hopIndex == _mono.Length)
                {
                    _hopIndex = 0;
                    if (!_smooth || _smoothBeat) _beats.Process(_mono, _rememberBeat);
                    if (_frames >= _hann.Length) UpdateAmbient();
                    if (_candidate == _frames)
                    {
                        onBeat?.Invoke(_frames);
                        if (_frames >= _nextPulse) EmitPulse(onChange);
                    }
                    if (_smooth && _release == 0 && _frames % (_rate / 4) == 0) onChange(_frames, Ambient);
                }

                // 145 毫秒不是 10 毫秒的整数倍，不能等下一分析窗才回落。
                if (_release == _frames)
                {
                    _release = 0;
                    onChange(_frames, Ambient with { IsBeatReturn = _smoothBeat });
                }
            }
        }
        finally
        {
            _processing = false;
        }
    }

    private void EmitPulse(Action<long, HaloLightFrame> onChange)
    {
        _nextPulse = _frames + _spacing;
        _release = _frames + _hold;
        if (_smoothBeat)
        {
            // 强度只改变亮暗差，不参与检测、间隔或持续时间。
            var basis = _ambient * BeatBaseScale;
            var strength = GetBeatStrength(_rhythm.BeatStrength);
            onChange(_frames, new(ToColor(Vector3.Lerp(basis, Normalize(basis), strength)), true));
        }
        else
        {
            // 旧实验保留瞬时三频混色与写灯预算。
            onChange(_frames, new(ToColor(Normalize(Mix(0.58f, 0.42f))), true));
        }
    }

    private void UpdateAmbient()
    {
        var (bands, rms) = AnalyzeStereo();
        Bands = bands;
        // -54 至 -12 dBFS 映射到半亮至全亮 RGB，低于底噪时柔和地回到主色。
        var level = rms > 0 ? (float)Math.Clamp((20 * Math.Log10(rms) + 54 + _rhythm.Sensitivity) / 42, 0, 1) : 0;
        // 日常跟随保留封面色相，静音只留底光；实验区仍沿用旧版取色与试听预算。
        var target = _continuous ? Mix(0.12f * level, 0.15f * level) * (0.12f + 0.88f * level)
            : Mix(0.24f * level, 0.40f * level) * (0.5f + 0.5f * level);
        // 平滑模式用约 250 毫秒的响应时间，弱化瞬态，保留无鼓段落的音量起伏。
        var response = _smooth ? 0.04f : 0.12f;
        if (_smooth && _rhythm.Response == 1) target = Vector3.Lerp(_accent * (_continuous ? 0.12f : 0.5f), target, 0.35f);
        if (_smooth && _rhythm.Response == 2 && target.LengthSquared() < _ambient.LengthSquared()) response = 0.016f;
        _ambient = Vector3.Lerp(_ambient, target, response);
    }

    // 三频按能量加权，中频保留封面主色，不在频段交界处硬切。
    private static Vector3 Rgb(AppColor color) => new(color.R, color.G, color.B);

    private Vector3 Mix(float warmth, float sparkle)
    {
        if (_rhythm.Style == 1) return _accent;
        var bass = _rhythm.Style == 3 ? 0 : _rhythm.Style == 2 ? 1.6f : 1;
        var treble = _rhythm.Style == 2 ? 0 : _rhythm.Style == 3 ? 1.6f : 1;
        return _accent + (_warm - _accent) * (float)Bands.Low * warmth * bass
            + (_cool - _accent) * (float)Bands.High * sparkle * treble;
    }

    private ((double Low, double Mid, double High) Bands, double Rms) AnalyzeStereo()
    {
        double low = 0, mid = 0, high = 0, energy = 0;
        // 先合成单声道会抵消反相高音。复用同一缓冲，分别变换后再加能量。
        for (var channel = 0; channel < 2; channel++)
        {
            var index = _writeIndex + channel;
            for (var i = 0; i < _hann.Length; i++)
            {
                var value = _stereo[index] * _hann[i];
                if (!float.IsFinite(value)) return default;
                energy += value * value;
                _fft[i].X = value;
                _fft[i].Y = 0;
                index += 2;
                if (index >= _stereo.Length) index -= _stereo.Length;
            }
            Array.Clear(_fft, _hann.Length, FftSize - _hann.Length);
            FastFourierTransform.FFT(true, FftBits, _fft);
            for (var bin = 1; bin * _rate < 12000 * FftSize; bin++)
            {
                var frequency = bin * _rate;
                if (frequency < 50 * FftSize) continue;
                var value = _fft[bin];
                var power = value.X * value.X + value.Y * value.Y;
                if (frequency < 250 * FftSize) low += power;
                else if (frequency < 2000 * FftSize) mid += power;
                else high += power;
            }
        }
        var total = low + mid + high;
        var rms = Math.Sqrt(energy / (2 * _windowEnergy));
        if (rms < 0.001 || total == 0) return default;
        return ((low / total, mid / total, high / total), rms);
    }

    private static Vector3 Normalize(Vector3 color) => color * (255f / Math.Max(color.X, Math.Max(color.Y, color.Z)));

    private static AppColor ToColor(Vector3 rgb) => new(255,
        (byte)MathF.Round(rgb.X), (byte)MathF.Round(rgb.Y), (byte)MathF.Round(rgb.Z));

    private void EnsureIdle()
    {
        if (_processing) throw new InvalidOperationException("不能在音频回调内重入或切换歌曲。");
    }
}
