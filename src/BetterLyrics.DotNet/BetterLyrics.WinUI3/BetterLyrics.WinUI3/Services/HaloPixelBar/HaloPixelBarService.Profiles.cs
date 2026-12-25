using BetterLyrics.Core.Models.Settings;
using Microsoft.Extensions.Logging;
using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed partial class HaloPixelBarService
{
    // 绑定和桌面隐私信息不在应用导出的 LocalFolder 中。每次只持久化完整快照。
    private readonly HaloProfileStore _store = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "BetterLyrics", "Halo", "profiles.json"));
    private HaloProfiles _profiles;
    private bool _loadFailed;
    private string? _unsavedControl;
    private bool _saveFailed;
    private long _discoverUntil;
    private const string StorageError = "本机方案保存失败，请检查磁盘空间和目录权限";

    internal HaloProfile DraftProfile { get { lock (_sync) return _profiles.Draft; } }
    internal HaloProfile ComparisonProfile { get { lock (_sync) return _profiles.Comparison; } }
    internal HaloProfile ConfirmedProfile { get { lock (_sync) return _profiles.Confirmed; } }
    internal HaloProfile? PendingProfile { get { lock (_sync) return _profiles.Pending; } }
    internal bool TakeoverEnabled { get { lock (_sync) return _profiles.Enabled; } }
    internal object? LyricsIdentity => _gsmtcService.CurrentLyricsData;
    internal double PlaybackPositionMs { get { lock (_sync) return _localPositionMs + (_gsmtcService.CurrentMediaSourceProviderInfo?.PositionOffset ?? 0); } }
    // 预览只复用当前歌曲已采集、已确认的灯色；换歌或释放会话后不能借用旧帧。
    internal BetterLyrics.Core.Models.Domain.AppColor? ReadPlayingColor(object? song)
    {
        lock (_sync) return song != null && ReferenceEquals(song, _musicLightSong) &&
            _musicLightSession?.AcceptsAudio == true && _currentTrack?.Invoke() == true ? _lightPreview?.CurrentColor : null;
    }

    internal bool Playing => _gsmtcService.CurrentIsPlaying;
    internal string? ProfileError => _loadFailed ? "本机方案无法读取，已停用自动接管，原文件已保留"
        : _unsavedControl ?? (_saveFailed ? StorageError : null);
    internal bool NeedsTargetConfirmation { get { lock (_sync) return !_trayPaused && !_sleeping && _profiles.Enabled && IsDeviceConnected && !Settings.Enable; } }
    internal bool CanConfirmOriginal { get { lock (_sync) return NeedsTargetConfirmation &&
        _profiles.NeedsConfirmation(_device?.SelectedKey); } }

    internal void RetryProfileSave()
    {
        lock (_sync) if (_unsavedControl != null) Save(_profiles);
    }

    private HaloProfiles LoadProfiles(HaloPixelBarSettings old)
    {
        try
        {
            if (_store.Load() is { } saved) return saved;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
        {
            _loadFailed = true;
            _logger.LogWarning("花再方案读取失败，已停止自动接管");
        }
        var initial = HaloProfile.Migrate(old, ReadClockPhrases() ?? "", Desk.Options);
        return new(initial, initial);
    }

    private bool Save(HaloProfiles next)
    {
        if (_loadFailed || !next.Valid()) return false;
        if (!_saveFailed && next == _profiles) return true;
        try
        {
            _store.Save(next);
            _profiles = next;
            _saveFailed = false;
            _unsavedControl = null;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            if (!_saveFailed) _logger.LogWarning("花再方案保存失败");
            _saveFailed = true;
            return false;
        }
    }

    // 控制权已被用户收回时，存盘失败也必须立即停写。
    private void Remember(HaloProfiles next)
    {
        if (Save(next)) return;
        _profiles = next;
        _unsavedControl ??= "控制状态仅本次生效，重启可能恢复原接管，请重试保存。";
    }

    internal bool SaveDraft(HaloProfile draft)
    {
        lock (_sync) return Save(_profiles with { Draft = draft });
    }

    internal void CancelPendingProfile()
    {
        lock (_sync)
        {
            if (_profiles.Pending == null) { RetryProfileSave(); return; }
            Remember(_profiles with { Pending = null });
            if (_saveFailed) _unsavedControl = "已暂停待应用，但取消未保存。重启后仍可能应用，请重试保存。";
        }
    }

    internal void DiscardDraft()
    {
        lock (_sync) Save(_profiles.Discard());
    }

    internal string? QueueProfile(HaloProfile? draft = null, HaloProfile? comparedWith = null)
    {
        lock (_sync)
        {
            if (!_profiles.Enabled || IsDeviceConnected) return "连接状态已变化，请重新核对音响";
            if (comparedWith != null && comparedWith != _profiles.Comparison) return "待应用方案已变化，请重新核对";
            var next = draft ?? _profiles.Draft;
            return Save(_profiles with { Draft = next, Pending = next }) ? null : ProfileError ?? StorageError;
        }
    }

    internal string? ApplyProfile(object? expectedConnection = null, HaloProfile? draft = null)
    {
        lock (_sync)
        {
            if (_trayPaused) return "请先在托盘恢复联动";
            if (_sleeping || _reopenAfterPause) return "正在重新确认音响";
            if (!_started || _device is not { IsConnected: true }) return "请先连接并确认目标音响";
            if (NeedsTargetConfirmation) return "请先核对原音响，换绑前须停止原接管";
            if (!_profiles.Enabled && _musicLightSession != null) return "正在恢复原灯效，请稍后接管";
            var previous = _profiles.Confirmed;
            // 提交用户眼前这一版，连接变化时不能把同一次点击转交给另一台音响。
            if (draft != null && (expectedConnection == null || !ReferenceEquals(expectedConnection, _device.ConnectionId)))
                return "连接已变化，请重新确认目标音响";
            var next = _profiles with { Draft = draft ?? _profiles.Draft };
            if (!Save(next.Apply(_device.SelectedKey))) return ProfileError ?? StorageError;
            if (_profiles.Confirmed.ScreenFollowPlayback != previous.ScreenFollowPlayback) _followOverride = null;
            ActivateProfile(previous);
            return null;
        }
    }

    internal void StopTakeover()
    {
        lock (_sync)
        {
            if (!_profiles.Enabled) return;
            _trayPaused = false;
            _followOverride = null;
            Remember(_profiles.Stop());
            if (_saveFailed) _unsavedControl = "本次已停止，设置未保存。重启后仍可能自动接管，请重试保存。";
            Settings.Enable = false;
            _deviceGeneration++;
            ReleaseScreen();
            if (_musicLightSession != null) StopCurrentSongMusicLight(HaloMusicLightStopReason.SettingsDisabled);
            else ReleaseLight();
        }
    }

    // 设置页定期请求发现。未接管时不常驻占用设备，也不会创建显示引擎。
    internal void Discover()
    {
        lock (_sync)
        {
            var now = Environment.TickCount64;
            if (now >= _discoverUntil && !_profiles.Enabled) _reconnectTimer?.Change(0, 3000);
            _discoverUntil = now + 6000;
        }
    }

    private void TrackDuplicateKeys()
    {
        if (_device == null) return;
        if (_device.IsConnected) _device.CheckDuplicates();
        if (_device.AmbiguousKeys is not { } keys || keys == _profiles.AmbiguousKeys) return;
        Remember(_profiles with { AmbiguousKeys = keys });
        if (_unsavedControl == null) return;

        // 主文件或临时文件被占用时，不能让下次启动把同号的另一台当成原机。
        try { _store.RecordDuplicates(keys); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("花再设备重号记录未能保存");
        }
    }

    private bool _sleeping;
    private bool _trayPaused;
    private bool? _followOverride;

    internal (string? Pause, string? Follow) QuickActions
    {
        get
        {
            lock (_sync)
            {
                if (!_started || _sleeping || !_profiles.Enabled) return default;
                if (_trayPaused) return ("恢复联动", null);
                if (!Settings.Enable || !IsDeviceConnected || _locked) return default;
                return ("暂停联动", HasYielded || IsPreviewing ? null :
                    Settings.ScreenFollowPlayback ? "本次只显示时钟" : "本次跟随播放");
            }
        }
    }

    internal void RunQuickAction(object? connection, string action) => Execute(() =>
    {
        var menu = QuickActions;
        if (!ReferenceEquals(connection, ConnectionId) || HaloDesktopStatus.IsLocked()) return;
        if (action == menu.Pause && menu.Pause != null)
        {
            _trayPaused = !_trayPaused;
            if (_trayPaused) PauseOutput();
            else _reconnectTimer?.Change(0, 3000);
        }
        else if (action == menu.Follow && menu.Follow != null)
        {
            Settings.ScreenFollowPlayback = !Settings.ScreenFollowPlayback;
            _followOverride = Settings.ScreenFollowPlayback == _profiles.Confirmed.ScreenFollowPlayback
                ? null : Settings.ScreenFollowPlayback;
            _display?.Reset();
            _display?.Home.ResetWaiting();
            SendCurrentLine(true);
        }
    });

    // 睡眠和托盘暂停彼此独立。恢复时走原有的设备身份及手动切换核对，不重放草稿。
    internal void SetSleeping(bool asleep)
    {
        Task? cleanup;
        lock (_sync)
        {
            if (!_started || _sleeping == asleep) return;
            _sleeping = asleep;
            if (_trayPaused) return;
            if (!asleep)
            {
                _reconnectTimer?.Change(0, 3000);
                return;
            }
            PauseOutput();
            cleanup = _lightCleanup;
        }
        cleanup?.Wait(TimeSpan.FromSeconds(1));
    }

    private void PauseOutput()
    {
        _deviceGeneration++;
        Settings.Enable = false;
        ReleaseScreen();
        if (_musicLightSession != null) StopCurrentSongMusicLight(HaloMusicLightStopReason.SettingsDisabled);
        else ReleaseLight();
        _reopenAfterPause = true;
    }

    private bool _reopenAfterPause;
    private void ConnectTarget()
    {
        RetryProfileSave();
        if (_device == null) return;
        if (_sleeping || _trayPaused) return;
        if (_reopenAfterPause)
        {
            if (_musicLightSession != null) return;
            _device.Close();
            _reopenAfterPause = false;
        }
        if (_device.IsConnected) TrackDuplicateKeys();
        if (_musicLightSession != null) return;
        if (!_profiles.Enabled && Environment.TickCount64 >= _discoverUntil)
        {
            if (_device.IsConnected) _device.Dispose();
            _device = new HaloPixelBarDevice();
            return;
        }
        if (_device.IsConnected)
        {
            if (!Settings.Enable || HasYielded) _device.ReadScreen(); // 只查存活，不能据此自动收回控制。
            if (_device.IsConnected) return;
        }
        TrackScreen();
        _engine?.BeforeReconnect();
        _engine?.Dispose();
        _engine = null;
        _display = null;
        _herdr = null;
        Settings.Enable = false;
        ResetLight();
        var opened = _device.Open(_profiles.Enabled, _profiles.Target, _profiles.AmbiguousKeys);
        // 没有打开接口也可能刚刚发现重号，必须在等待选择时就保存。
        TrackDuplicateKeys();
        if (!opened) return;
        _deviceGeneration++;
        // 选中接口只代表允许连接。无唯一设备标识时，不能把排队方案派发到同型号的另一台。
        ResumeTarget();
    }

    internal void ConfirmOriginal(object? connection)
    {
        lock (_sync)
        {
            if (!CanConfirmOriginal || connection == null || !ReferenceEquals(connection, _device?.ConnectionId)) return;
            if (_sleeping || _trayPaused || _reopenAfterPause) return;
            ResumeTarget(confirmedOriginal: true);
        }
    }

    private void ResumeTarget(bool confirmedOriginal = false)
    {
        var previous = _profiles.Confirmed;
        if (_device == null || _profiles.Reconnect(_device.SelectedKey, confirmedOriginal) is not { } next) return;
        if (!Save(next)) { _device.Close(); return; }
        ActivateProfile(previous);
    }

    private void ActivateProfile(HaloProfile previous)
    {
        var active = _profiles.Confirmed;
        active.Configure(Settings);
        if (_followOverride is bool follow) Settings.ScreenFollowPlayback = follow;
        Desk.Configure(active.Desk);
        Desk.Agenda(active.Agenda);
        if (_engine == null || _display == null)
        {
            SyncPosition();
            _engine = new DisplayEngine(_device!, Settings, takeover: true);
            _engine.RestoreOwnership(_profiles.Screen == HaloControl.Yielded, _profiles.Screen == HaloControl.Paused, _profiles.ExpectedScreen);
            _display = new HaloPlaybackDisplay(_engine, Settings);
            _display.Home.SetPhrases(HaloClockHome.Lines(active.Phrases));
            _display.SetSong(_gsmtcService.CurrentSongInfo);
            _display.SetLyrics(_gsmtcService.CurrentLyricsData);
            _checkLockAt = 0;
            _lightRetrySong = null;
        }
        else
        {
            if (previous.Phrases != active.Phrases) _display.Home.SetPhrases(HaloClockHome.Lines(active.Phrases));
            else if (previous.ClockHome != active.ClockHome || previous.Desk != active.Desk || previous.Agenda != active.Agenda)
                _display.Home.Auto();
            if (_isPlaying && active.ScreenFollowPlayback && (previous.Lyrics != active.Lyrics || previous.LyricMode != active.LyricMode ||
                previous.SyncOffsetMs != active.SyncOffsetMs ||
                previous.DuetAlignment != active.DuetAlignment || previous.ShowCountdown != active.ShowCountdown)) _display.Reset();
            if (previous.MusicLight != active.MusicLight || previous.FollowCover != active.FollowCover ||
                previous.Rhythm != active.Rhythm || previous.Brightness != active.Brightness)
            {
                _lightRetrySong = null;
                if (_musicLightSession == null) ReleaseLight();
                else
                {
                    // 切歌可能已发出停止请求，不能只凭旧会话的结束原因决定是否沿用亮度上限。
                    _renewLight = true;
                    StopCurrentSongMusicLight(HaloMusicLightStopReason.SettingsDisabled);
                }
            }
        }
        _display.Board.Configure(active);
        if (previous.ClockStyle != active.ClockStyle) _engine.ApplyClockStyle();
        SendCurrentLine(true);
    }

    private void TrackScreen()
    {
        if (_engine == null) return;
        var state = !_engine.HasYielded ? HaloControl.Ready : _engine.Uncertain ? HaloControl.Paused : HaloControl.Yielded;
        var expected = _engine.Expected;
        if (state != _profiles.Screen || expected != _profiles.ExpectedScreen)
            Remember(_profiles with { Screen = state, ExpectedScreen = expected });
    }

    private void ReleaseScreen()
    {
        _engine?.Dispose();
        TrackScreen();
        _display = null;
        _engine = null;
        _herdr = null;
    }

    internal string? ScreenDetail => _trayPaused ? "请在托盘的花再音响菜单中恢复联动。" : NeedsTargetConfirmation
        ? CanConfirmOriginal ? "认不出原音响。请确认是原音响，或停止原接管后重新接管。" : "当前不是原音响。换绑请先停止原接管。"
        : TakeoverEnabled && _profiles.Screen == HaloControl.Paused ? "无法确认画面类型和排版，已停止写屏。" : null;
    internal string ScreenStatus => _trayPaused ? "已暂停联动" : !TakeoverEnabled ? "未接管" : NeedsTargetConfirmation ? "待确认" : _profiles.Screen switch
    {
        HaloControl.Paused => "已暂停更新",
        HaloControl.Yielded => "已让出",
        _ => !IsDeviceConnected ? "待连接" : _locked ? "锁屏保护" : "已接管"
    };

    internal string? ScreenAction => !TakeoverEnabled || !IsDeviceConnected || !Settings.Enable || _locked ? null : _profiles.Screen switch
    {
        HaloControl.Paused => "重新核对屏幕", HaloControl.Yielded => "恢复屏幕接管", _ => null
    };

    internal void RunScreenAction(object? connection, string? action) => Execute(() =>
    {
        if (connection == null || !ReferenceEquals(connection, ConnectionId) || action != ScreenAction) return;
        if (ScreenAction == null || _engine == null || HaloDesktopStatus.IsLocked()) return;
        var restored = _engine.Uncertain ? _engine.RecheckScreen() : _engine.ResumeControl();
        TrackScreen();
        if (!restored) return;
        _display?.Reset();
        SendCurrentLine(true);
    });
}
