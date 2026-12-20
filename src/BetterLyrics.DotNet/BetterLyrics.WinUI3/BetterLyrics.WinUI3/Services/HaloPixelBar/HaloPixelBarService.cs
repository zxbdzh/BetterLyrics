using BetterLyrics.Core.Interfaces.Services;
using BetterLyrics.Core.Messages.Playback;
using BetterLyrics.Core.Models.Settings;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Messaging;
using Microsoft.Extensions.Logging;
using System;
using System.ComponentModel;
using System.Threading;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed class HaloPixelBarService : ObservableRecipient, IDisposable,
    IRecipient<CurrentPositionChangedMessage>,
    IRecipient<CurrentLyricsDataChangedMessage>,
    IRecipient<CurrentSongInfoChangedMessage>,
    IRecipient<CurrentIsPlayingChangedMessage>,
    IRecipient<CurrentMediaSourceProviderChangedMessage>
{
    private readonly object _sync = new();
    private readonly IGsmtcService _gsmtcService;
    private readonly ISettingsService _settingsService;
    private readonly ILogger<HaloPixelBarService> _logger;
    private HaloPixelBarDevice? _device;
    private DisplayEngine? _engine;
    private Timer? _syncTimer;
    private Timer? _reconnectTimer;
    private HaloPlaybackDisplay? _display;
    private double _localPositionMs;
    // 记录上一次上报的播放位置，用来区分真正的回拖和本地插值超前后的普通校时。
    private double _lastReportedPositionMs = -1;
    private long _lastTickCount;
    private bool _isPlaying;
    private bool _started;
    private bool _updatingSettings;

    private HaloPixelBarSettings Settings => _settingsService.AppSettings.HaloPixelBarSettings;

    public HaloPixelBarService(IGsmtcService gsmtcService, ISettingsService settingsService,
        ILogger<HaloPixelBarService> logger)
    {
        _gsmtcService = gsmtcService;
        _settingsService = settingsService;
        _logger = logger;
    }

    public bool IsDeviceConnected
    {
        get { lock (_sync) return _device?.IsConnected ?? false; }
    }

    public bool IsPreviewing
    {
        get { lock (_sync) return _engine?.IsPreviewing == true; }
    }

    public bool HasYielded
    {
        get { lock (_sync) return _engine?.HasYielded == true; }
    }

    public bool PreviewSpectrum(int style)
    {
        lock (_sync)
        {
            if (!_started || !Settings.Enable || _display == null) return false;
            return _display.PreviewSpectrum(style, Environment.TickCount64);
        }
    }

    public void StopPreview() => Execute(() =>
    {
        if (_engine?.IsPreviewing == true && _engine.EndPreview()) SendCurrentLine(true);
    });

    public void Start()
    {
        lock (_sync)
        {
            if (_started) return;
            _started = true;
            // 默认通道跟随当前播放源，不能同时接收内置播放器的独立通道。
            IsActive = true;
            Settings.PropertyChanged += OnSettingsChanged;
            ApplySettings(null);
        }
    }

    private void OnSettingsChanged(object? sender, PropertyChangedEventArgs args)
    {
        lock (_sync)
        {
            if (!_started || _updatingSettings) return;
            ApplySettings(args.PropertyName);
        }
    }

    private void ApplySettings(string? propertyName)
    {
        _updatingSettings = true;
        try
        {
            if (Settings.AutoScroll && Settings.AlternateSplit)
            {
                if (propertyName == nameof(HaloPixelBarSettings.AutoScroll))
                    Settings.AlternateSplit = false;
                else
                    Settings.AutoScroll = false;
            }

            if (!Settings.Enable)
            {
                StopDevice();
                return;
            }
            if (_device == null)
            {
                StartDevice();
                return;
            }
            _engine?.UpdateSettings(Settings);
            _display?.Reset();
            SendCurrentLine(true);
        }
        finally
        {
            _updatingSettings = false;
        }
    }

    private void StartDevice()
    {
        _device = new HaloPixelBarDevice();
        _engine = new DisplayEngine(_device, Settings);
        _display = new HaloPlaybackDisplay(_engine, Settings);
        _device.Open();
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        _isPlaying = _gsmtcService.CurrentIsPlaying;
        _display.SetSong(_gsmtcService.CurrentSongInfo);
        _display.SetLyrics(_gsmtcService.CurrentLyricsData);
        SendCurrentLine(true);

        _syncTimer = new Timer(_ => Execute(() =>
        {
            if (_device == null) return;
            var now = Environment.TickCount64;
            if (_isPlaying) _localPositionMs += now - _lastTickCount;
            _lastTickCount = now;
            SendCurrentLine(false);
        }), null, 100, 100);

        _reconnectTimer = new Timer(_ => Execute(() =>
        {
            if (_device is not { IsConnected: false } || !_device.Open()) return;
            _display?.Reset();
            _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
            _lastReportedPositionMs = _localPositionMs;
            _lastTickCount = Environment.TickCount64;
            SendCurrentLine(true);
        }), null, 3000, 3000);
    }

    public void Receive(CurrentLyricsDataChangedMessage message) => Execute(() =>
    {
        _display?.SetLyrics(message.Value);
        SendCurrentLine(true);
    });

    public void Receive(CurrentSongInfoChangedMessage message) => Execute(() =>
    {
        _engine?.EndPreview();
        _display?.SetSong(message.Value);
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true);
    });

    public void Receive(CurrentIsPlayingChangedMessage message) => Execute(() =>
    {
        if (_isPlaying != message.Value) _engine?.EndPreview();
        _isPlaying = message.Value;
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastTickCount = Environment.TickCount64;
        _lastReportedPositionMs = _localPositionMs;
        if (_isPlaying) _display?.Reset();
        SendCurrentLine(true);
    });

    public void Receive(CurrentMediaSourceProviderChangedMessage message) => Execute(() =>
    {
        // 播放源或时间偏移换了，之前的行选择不再可信，按当前位置重新选行。
        _display?.Reset();
        _localPositionMs = _gsmtcService.CurrentPosition.TotalMilliseconds;
        _lastReportedPositionMs = _localPositionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true);
    });

    public void Receive(CurrentPositionChangedMessage message) => Execute(() =>
    {
        var positionMs = message.Value.TotalMilliseconds;
        // 外部播放器只上报进度：只有相对上一次上报明显后退才算可信回拖；
        // 其余差异只是本地插值超前/落后，对齐时钟即可，不能触发整行动画重播。
        var rewound = HaloSyncPolicy.IsCredibleRewind(_isPlaying, _lastReportedPositionMs, positionMs);
        _lastReportedPositionMs = positionMs;
        if (!HaloSyncPolicy.NeedsClockCorrection(_isPlaying, rewound, _localPositionMs, positionMs)) return;
        _localPositionMs = positionMs;
        _lastTickCount = Environment.TickCount64;
        SendCurrentLine(true, rewound);
    });

    private void SendCurrentLine(bool force, bool rewind = false)
    {
        if (!Settings.Enable || _display == null) return;
        var positionMs = _localPositionMs + (_gsmtcService.CurrentMediaSourceProviderInfo?.PositionOffset ?? 0);
        _display.Update(positionMs, Environment.TickCount64, _isPlaying, force, rewind);
    }

    private void Execute(Action action)
    {
        lock (_sync)
        {
            if (!_started) return;
            try { action(); }
            catch (Exception exception) { _logger.LogError(exception, "Halo PixelBar operation failed."); }
        }
    }

    private void StopDevice()
    {
        _syncTimer?.Dispose();
        _syncTimer = null;
        _reconnectTimer?.Dispose();
        _reconnectTimer = null;
        _display = null;
        _engine?.Dispose();
        _engine = null;
        _device?.Dispose();
        _device = null;
    }

    public void Stop()
    {
        lock (_sync)
        {
            if (!_started) return;
            _started = false;
            Settings.PropertyChanged -= OnSettingsChanged;
            IsActive = false;
            StopDevice();
        }
    }

    public void Dispose() => Stop();
}
