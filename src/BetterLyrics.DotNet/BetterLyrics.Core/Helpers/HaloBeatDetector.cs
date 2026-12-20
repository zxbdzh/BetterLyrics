namespace BetterLyrics.Core.Helpers;

/// <summary>
/// 从单声道归一化 float PCM 中检测实时底鼓起音。
/// </summary>
/// <remarks>
/// 仅允许在一个线程上顺序调用；回调中不得重入 <see cref="Process"/> 或调用 <see cref="Reset"/>。
/// </remarks>
public sealed class HaloBeatDetector
{
    private const int FrequencyCount = 5;
    private const int FirstFrequencyBin = 2;
    private const int HistoryFrameCount = 20;
    private const int BaselineFrameCount = 17;

    private readonly int _windowLength;
    private readonly int _hopLength;
    private readonly int _transformLength;
    private readonly long _minimumBeatSamples;
    private readonly float[] _sampleWindow;
    private readonly double[] _hannWindow;
    private readonly double[] _cosine;
    private readonly double[] _sine;
    private readonly int[] _rmsHistory = new int[HistoryFrameCount];
    private readonly int[] _baselineScratch = new int[BaselineFrameCount];
    private readonly double _hannEnergy;

    private int _sampleWriteIndex;
    private int _samplesUntilNextFrame;
    private int _historyWriteIndex;
    private int _historyCount;
    private long _samplesProcessed;
    private long _lastCleanFrameEnd;
    private long _lastBeatSample = -1;
    private int _previousRms;
    private double _previousCenter;
    private bool _previousActive;
    private bool _isProcessing;

    /// <summary>
    /// 创建支持 44.1 kHz 或 48 kHz 的检测器。
    /// </summary>
    /// <param name="sampleRate">输入 PCM 的采样率。</param>
    /// <exception cref="ArgumentOutOfRangeException">采样率不是 44100 或 48000 Hz。</exception>
    public HaloBeatDetector(int sampleRate)
    {
        if (sampleRate is not (44100 or 48000))
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "仅支持 44100 或 48000 Hz。");
        }

        _windowLength = sampleRate / 50;
        _hopLength = sampleRate / 100;
        _transformLength = sampleRate * 40 / 1000;
        _minimumBeatSamples = sampleRate * 300L / 1000;
        _samplesUntilNextFrame = _windowLength;
        _sampleWindow = new float[_windowLength];
        _hannWindow = new double[_windowLength];
        _cosine = new double[_windowLength * FrequencyCount];
        _sine = new double[_windowLength * FrequencyCount];

        // Hann 窗和五个 DFT 频点只在构造时计算，避免热路径分配及三角函数。
        for (var index = 0; index < _windowLength; index++)
        {
            _hannWindow[index] = 0.5 - 0.5 * Math.Cos(2.0 * Math.PI * index / (_windowLength - 1));
            _hannEnergy += _hannWindow[index] * _hannWindow[index];

            for (var frequency = 0; frequency < FrequencyCount; frequency++)
            {
                var coefficientIndex = frequency * _windowLength + index;
                var angle = 2.0 * Math.PI * (FirstFrequencyBin + frequency) * index / _transformLength;
                _cosine[coefficientIndex] = Math.Cos(angle);
                _sine[coefficientIndex] = Math.Sin(angle);
            }
        }
    }

    /// <summary>
    /// 消费一段 PCM，并在检测到的底鼓上沿处报告已消费样本数。
    /// </summary>
    /// <param name="samples">单声道归一化 float PCM；空块合法，含非有限值的窗口只推进时间，不参与检测。</param>
    /// <param name="onBeat">每次保留的底鼓触发回调，参数是从最近一次重置起累计的窗尾样本数。</param>
    /// <exception cref="ArgumentNullException"><paramref name="onBeat"/> 为 null。</exception>
    /// <exception cref="InvalidOperationException">处理期间重入此方法。</exception>
    /// <remarks>回调只报告当前块已消费到的窗尾，不预测或回填时间戳。回调异常原样传播，当前帧状态已更新，块内后续样本尚未消费。</remarks>
    public void Process(ReadOnlySpan<float> samples, Action<long> onBeat)
    {
        ArgumentNullException.ThrowIfNull(onBeat);
        if (_isProcessing)
        {
            throw new InvalidOperationException("HaloBeatDetector 不支持重入调用。");
        }

        _isProcessing = true;
        try
        {
            foreach (var sample in samples)
            {
                _sampleWindow[_sampleWriteIndex] = sample;
                _sampleWriteIndex++;
                if (_sampleWriteIndex == _windowLength)
                {
                    _sampleWriteIndex = 0;
                }

                _samplesProcessed++;
                _samplesUntilNextFrame--;
                if (_samplesUntilNextFrame != 0)
                {
                    continue;
                }

                _samplesUntilNextFrame = _hopLength;
                AnalyzeFrame(onBeat);
            }
        }
        finally
        {
            _isProcessing = false;
        }
    }

    /// <summary>
    /// 清除音频窗口、检测历史、限速状态及累计样本时间。
    /// </summary>
    /// <exception cref="InvalidOperationException">正在处理音频或执行触发回调。</exception>
    public void Reset()
    {
        if (_isProcessing)
        {
            throw new InvalidOperationException("不能在处理音频或执行触发回调时重置 HaloBeatDetector。");
        }

        Array.Clear(_sampleWindow, 0, _sampleWindow.Length);
        Array.Clear(_rmsHistory, 0, _rmsHistory.Length);
        Array.Clear(_baselineScratch, 0, _baselineScratch.Length);
        _sampleWriteIndex = 0;
        _samplesUntilNextFrame = _windowLength;
        _historyWriteIndex = 0;
        _historyCount = 0;
        _samplesProcessed = 0;
        _lastCleanFrameEnd = 0;
        _lastBeatSample = -1;
        _previousRms = 0;
        _previousCenter = 0;
        _previousActive = false;
    }

    private void AnalyzeFrame(Action<long> onBeat)
    {
        Span<double> real = stackalloc double[FrequencyCount];
        Span<double> imaginary = stackalloc double[FrequencyCount];
        real.Clear();
        imaginary.Clear();
        var ringIndex = _sampleWriteIndex;
        var totalEnergy = 0.0;

        for (var index = 0; index < _windowLength; index++)
        {
            // 丢弃含坏样本的整个窗。补零会制造一段假静音，信号恢复时容易误报。
            var sample = _sampleWindow[ringIndex];
            if (!float.IsFinite(sample)) return;

            var windowedSample = sample * _hannWindow[index];
            totalEnergy += windowedSample * windowedSample;
            ringIndex++;
            if (ringIndex == _windowLength)
            {
                ringIndex = 0;
            }

            for (var frequency = 0; frequency < FrequencyCount; frequency++)
            {
                var coefficientIndex = frequency * _windowLength + index;
                real[frequency] += windowedSample * _cosine[coefficientIndex];
                imaginary[frequency] += windowedSample * _sine[coefficientIndex];
            }
        }

        var bandEnergy = 0.0;
        var weightedCenter = 0.0;
        for (var frequency = 0; frequency < FrequencyCount; frequency++)
        {
            var magnitudeSquared = real[frequency] * real[frequency] + imaginary[frequency] * imaginary[frequency];
            var power = 2.0 * magnitudeSquared;
            bandEnergy += power;
            weightedCenter += power * (FirstFrequencyBin + frequency) * 25.0;
        }

        var rmsValue = 100_000.0 * Math.Sqrt(bandEnergy / (_transformLength * _hannEnergy));
        var rms = (int)Math.Round(rmsValue, MidpointRounding.ToEven);
        var center = weightedCenter / Math.Max(bandEnergy, 1e-15);
        var share = bandEnergy / Math.Max(_transformLength * totalEnergy, 1e-15);

        // 不能跨缺口比较重心。30 毫秒内连一个完整窗都没有时，起音基线也要重新预热。
        var elapsed = _samplesProcessed - _lastCleanFrameEnd;
        _lastCleanFrameEnd = _samplesProcessed;
        if (elapsed > 3 * _hopLength)
        {
            _historyCount = 0;
        }

        var active = _historyCount == HistoryFrameCount && elapsed == _hopLength
            && rms >= 1200 && share >= 0.10
            && _previousCenter - center >= 7.0 && center <= 130.0 && _previousRms >= 0.20 * rms
            && rms >= 1.8 * _rmsHistory[(_historyWriteIndex + HistoryFrameCount - 3) % HistoryFrameCount]
            && IsAboveBaseline(rms);
        var risingEdge = active && !_previousActive;

        _previousActive = active;
        _previousCenter = center;
        _previousRms = rms;
        _rmsHistory[_historyWriteIndex] = rms;
        _historyWriteIndex = (_historyWriteIndex + 1) % HistoryFrameCount;
        if (_historyCount < HistoryFrameCount)
        {
            _historyCount++;
        }

        // 限速作用于上沿事件，限速期间的持续高电平不会延迟补报。
        if (risingEdge && (_lastBeatSample < 0 || _samplesProcessed - _lastBeatSample >= _minimumBeatSamples))
        {
            _lastBeatSample = _samplesProcessed;
            onBeat(_samplesProcessed);
        }
    }

    // 只对候选起音求中位数，排除最近三帧以免把本次起音算进基线。
    private bool IsAboveBaseline(int rms)
    {
        for (var i = 0; i < BaselineFrameCount; i++)
        {
            _baselineScratch[i] = _rmsHistory[(_historyWriteIndex + i) % HistoryFrameCount];
        }

        Array.Sort(_baselineScratch);
        // 保留离线原型的双精度比较，整数交叉相乘会改变临界值的判定。
        return rms >= 1.35 * _baselineScratch[BaselineFrameCount / 2];
    }
}
