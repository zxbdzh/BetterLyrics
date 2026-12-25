using BetterLyrics.Core.Enums;
using BetterLyrics.Core.Extensions;
using BetterLyrics.Core.Helpers;
using BetterLyrics.Core.Models;
using System;
using System.IO;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

public sealed partial class HaloPixelBarService
{
    // 采音会话只活一首歌，灯光快照则跨切歌、短暂停留复用。二者都不能跨 USB 连接。
    private HaloLightPreview? _lightPreview;
    private bool _renewLight;
    private Func<bool>? _currentTrack;
    private SongInfo? _lightRetrySong;
    private byte[]? _needsBreathing;
    private byte[]? _approvedLight;
    private (long Until, bool Buffering)? _lightHold;
    private long _checkLightAt;
    private bool _lightOff;
    private bool _lightUnsupported;

    internal string LightStatus
    {
        get
        {
            lock (_sync)
            {
                if (!_profiles.Enabled) return "未接管";
                if (_trayPaused) return "已暂停联动";
                if (NeedsTargetConfirmation) return "待确认";
                if (_profiles.Light == HaloControl.Yielded) return "已让出";
                if (_profiles.Light == HaloControl.Paused) return "已暂停更新";
                if (!IsDeviceConnected) return "待连接";
                if (!_profiles.Confirmed.MusicLight) return "未开启";
                if (_lightPaused) return "本次已暂停";
                if (_lightOff) return "灯已关闭";
                if (_needsBreathing != null || _lightUnsupported || _lightRetrySong != null) return "未生效";
                if (_lightHold is { } hold)
                return _lightPreview?.IsDimmed == true ? "已压暗" : hold.Buffering ? "缓冲中" : "已暂停";
                return _musicLightStatus.State switch
                {
                    HaloMusicLightState.Active => "已接管",
                    HaloMusicLightState.Starting => "正在跟随",
                    HaloMusicLightState.Stopping => "正在停止",
                    _ => "等待播放"
                };
            }
        }
    }

    internal string? LightDetail
    {
        get
        {
            lock (_sync)
            {
                if (!Settings.Enable || !IsDeviceConnected || _profiles.Light == HaloControl.Yielded) return null;
                if (_profiles.Light == HaloControl.Paused) return "无法确认灯光设置，已停止写灯。";
                if (!_profiles.Confirmed.MusicLight) return null;
                if (_lightPaused) return "可从托盘恢复灯光律动。";
                if (_lightOff) return "请用音响实体键开灯。";
                if (_lightUnsupported) return "无法安全恢复当前灯效，请先在音响上选择呼吸灯。";
                if (_needsBreathing != null) return "当前不是呼吸灯。允许切换后才会跟随，结束时尝试恢复原灯效。";
                if (_lightRetrySong == null) return null;
                return _musicLightStatus.Reason switch
                {
                    HaloMusicLightStopReason.UnsupportedPlayer => "音乐律动仅支持 Oh MyGo Music。",
                    HaloMusicLightStopReason.MultiplePlayerProcesses => "无法确认唯一的 Oh MyGo Music 播放进程。",
                    HaloMusicLightStopReason.PlayerProcessNotFound or HaloMusicLightStopReason.PlayerExited => "找不到正在播放的 Oh MyGo Music 进程。",
                    HaloMusicLightStopReason.UnsupportedAudioFormat => "当前播放器的音频格式不支持律动。",
                    _ => "未能获取播放器音频，可重试或等下一首。"
                };
            }
        }
    }

    internal string? LightAction
    {
        get
        {
            lock (_sync)
            {
                if (_trayPaused || _lightPaused) return null;
                if (!Settings.Enable || !IsDeviceConnected || _locked || _musicLightSession != null) return null;
                if (_profiles.Light == HaloControl.Yielded) return "恢复灯光接管";
                if (_profiles.Light == HaloControl.Paused) return "重新核对灯光";
                if (!_profiles.Confirmed.MusicLight || _lightOff || _lightUnsupported) return null;
                if (_needsBreathing != null) return "切换到呼吸并跟随";
                return _lightRetrySong != null && _musicLightStatus.Reason != HaloMusicLightStopReason.UnsupportedPlayer ? "重试灯光" : null;
            }
        }
    }

    internal void RunLightAction(object? connection, string? action) => Execute(() =>
    {
        if (connection == null || !ReferenceEquals(connection, ConnectionId) || action != LightAction) return;
        if (LightAction == null || HaloDesktopStatus.IsLocked() || _device?.ConnectionId is not { } id) return;
        var actual = ReadLight(_device, id);
        if (actual == null) { SuspendLight(); return; }
        // 没有写前快照时无法证明灯态未被换过，核对操作不能代替用户授权。
        if (_profiles.Light == HaloControl.Paused && !actual.AsSpan().SequenceEqual(_profiles.ExpectedLight) &&
            _lightPreview?.CanResumeRestore(actual) != true)
        {
            YieldLight();
            return;
        }
        if (_needsBreathing != null)
        {
            // 用户同意的是刚看到的完整灯态，不能把确认套用到另一种预设上。
            if (!actual.AsSpan().SequenceEqual(_needsBreathing)) { YieldLight(); return; }
            _approvedLight = actual;
        }
        if (!Save(_profiles with { Light = HaloControl.Ready, ExpectedLight = actual })) return;
        _lightPreview?.ConfirmExpected(actual);
        if (_lightPreview?.IsRestoring == true) ReleaseLight();
        _lightRetrySong = null;
        _needsBreathing = null;
        _checkLightAt = 0;
        UpdateContinuousLight(Environment.TickCount64);
    });

    private static byte[]? ReadLight(HaloPixelBarDevice device, object id)
    {
        // 一次异常只重查一次；新连接、坏校验或不完整回复都不能用作写入依据。
        for (int i = 0; i < 2 && ReferenceEquals(device.ConnectionId, id); i++)
        {
            var report = device.ReadAmbientLight(out var connection);
            if (!ReferenceEquals(connection, id)) return null;
            if (report != null && HaloAmbientLightProtocol.ParseReport(report, id) is { } snapshot)
                return snapshot.CopyConfiguration();
        }
        return null;
    }

    private bool AcquireLight(long now)
    {
        if (_lightPreview != null) return true;
        if (now < _checkLightAt || _device is not { ConnectionId: { } id } device) return false;
        _checkLightAt = now + 2000;
        var actual = ReadLight(device, id);
        if (actual == null) { SuspendLight(); return false; }
        if ((_profiles.ExpectedLight ?? _needsBreathing) is { } expected && !expected.AsSpan().SequenceEqual(actual))
        {
            YieldLight();
            return false;
        }
        _lightOff = actual[41] == 0;
        _lightUnsupported = !_lightOff && (actual[19] != 0xff || actual[actual[1] * 6] is not (20 or 40 or 60));
        if (_lightOff || _lightUnsupported) return false;
        if (actual[1] != 1 && !actual.AsSpan().SequenceEqual(_approvedLight))
        {
            _needsBreathing = actual;
            return false;
        }
        if (_profiles.ExpectedLight == null && !Save(_profiles with { ExpectedLight = actual })) return false;
        _needsBreathing = null;
        // 首次只读，首帧发送前由预览器再次核对同一连接与全部 44 字节。
        bool initial = true;
        byte[] Read()
        {
            lock (_sync)
            {
                if (initial) { initial = false; return actual; }
                return ReadLight(device, id) ?? throw new IOException("灯光状态未确认");
            }
        }
        HaloLightPreview? owner = null;
        bool CanWrite() => ReferenceEquals(device, _device) && ReferenceEquals(id, device.ConnectionId) &&
            _profiles.Light == HaloControl.Ready && _lightPreview is { } preview && ReferenceEquals(preview, owner) &&
            (preview.IsRestoring || _started && Settings.Enable && !_lightPaused && _profiles.Confirmed.MusicLight &&
                (preview.Dimming || !_locked && _musicLightSession is { CanWriteFrame: true } && _gsmtcService.CurrentIsPlaying && _currentTrack?.Invoke() == true));
        bool Write(byte[] packet, Func<bool> beginWrite)
        {
            lock (_sync)
            {
                if (!CanWrite()) throw new OperationCanceledException();
                return device.Write(packet, id, () =>
                {
                    if (!beginWrite()) return false;
                    // 查灯态期间可能换歌。拒绝旧帧时不能留下未发送的目标作为写入证据。
                    if (!CanWrite()) throw new OperationCanceledException();
                    return true;
                }) == true;
            }
        }
        _lightPreview = owner = new HaloLightPreview(Read, Write, static () => Environment.TickCount64,
            long.MaxValue, int.MaxValue, _profiles.Confirmed.Brightness, _approvedLight);
        return true;
    }

    private void YieldLight()
    {
        ResetLight();
        Remember(_profiles with { Light = HaloControl.Yielded, ExpectedLight = null });
    }

    private void SuspendLight()
    {
        _lightHold = null;
        _needsBreathing = _approvedLight = null;
        Remember(_profiles with { Light = HaloControl.Paused, ExpectedLight = _lightPreview?.Expected ?? _profiles.ExpectedLight });
    }

    private void ResetLight()
    {
        _lightPreview = null;
        _lightHold = null;
        _lightOff = _lightUnsupported = false;
        _needsBreathing = _approvedLight = null;
        _checkLightAt = 0;
        _lightRetrySong = null;
    }

    private void ReleaseLight()
    {
        _lightHold = null;
        if (_lightPreview is not { } preview || _profiles.Light != HaloControl.Ready) return;
        try
        {
            preview.Dispose();
            if (preview.ManualChange) { YieldLight(); return; }
            var restored = preview.Expected;
            if (!restored.AsSpan().SequenceEqual(_profiles.ExpectedLight)) Remember(_profiles with { ExpectedLight = restored });
            _lightPreview = null;
            _checkLightAt = 0;
        }
        catch (IOException) { SuspendLight(); }
    }

    // 只在写线程退出后执行。正常切歌不释放原预设，避免插播一帧呼吸灯。
    private void FinishLight(SongInfo? song, HaloMusicLightStopReason reason)
    {
        if (_lightPreview?.ManualChange == true || reason == HaloMusicLightStopReason.ManualLightChanged) YieldLight();
        else if (reason is HaloMusicLightStopReason.LightNotConfirmed or HaloMusicLightStopReason.DeviceUnavailable) SuspendLight();
        else if (reason is HaloMusicLightStopReason.CaptureFailed or HaloMusicLightStopReason.UnsupportedAudioFormat
            or HaloMusicLightStopReason.PlayerExited or HaloMusicLightStopReason.UnsupportedLightState)
        {
            if (ReferenceEquals(song, _gsmtcService.CurrentSongInfo)) _lightRetrySong = song;
            ReleaseLight();
        }
        else if (_renewLight || reason is HaloMusicLightStopReason.SourceChanged or HaloMusicLightStopReason.SettingsDisabled) ReleaseLight();
        _renewLight = false;
        SetMusicLightStatusLocked(_lightRetrySong == null ? HaloMusicLightState.Off : HaloMusicLightState.Unavailable, reason);
        if (!_started || !Settings.Enable || _lightPaused || !_profiles.Confirmed.MusicLight || !IsDeviceConnected) ReleaseLight();
        else UpdateContinuousLight(Environment.TickCount64);
        if (!_started) StopDevice();
    }

    private void UpdateContinuousLight(long now)
    {
        if (_lightPaused || _musicLightSession?.IsStopping == true || _profiles.Light != HaloControl.Ready ||
            !_profiles.Confirmed.MusicLight && _musicLightSession == null && _lightPreview == null) return;
        var song = _gsmtcService.CurrentSongInfo;
        // 系统可能先报告缓冲，稍后才通知曲目信息；不要在这段间隙切回原灯效。
        var status = _gsmtcService.CurrentPlaybackStatus;
        var pending = status == SessionPlaybackStatus.Changing || _gsmtcService.IsCurrentSongPending;
        var stopped = !pending && (status == SessionPlaybackStatus.Stopped || song == SongInfoExtensions.Placeholder);
        var playing = _isPlaying && _gsmtcService.CurrentIsPlaying && !pending && !stopped;
        if (!_profiles.Confirmed.MusicLight || _locked || !playing || !ReferenceEquals(song, _musicLightSong))
        {
            if (_musicLightSession != null)
            {
                StopCurrentSongMusicLight(playing || pending ? HaloMusicLightStopReason.SongChanged : HaloMusicLightStopReason.PlaybackNotPlaying);
                return;
            }
            if (!_profiles.Confirmed.MusicLight || _locked || stopped)
            {
                ReleaseLight();
                if (!_profiles.Confirmed.MusicLight) _needsBreathing = _approvedLight = null;
                return;
            }
            if (!playing)
            {
                if (_lightPreview == null) return;
                // 暂停和缓冲各自计时。只在两者切换时重置，轮询不会延长停留时间。
                if (_lightHold is not { } hold || hold.Buffering != pending)
                    _lightHold = (now + (pending ? 2000 : Settings.PauseReturnSeconds * 1000L), pending);
                else if (now < hold.Until && now < _checkLightAt) return;
                if (now >= _lightHold.Value.Until) { ReleaseLight(); return; }
                _checkLightAt = now + 500;
                try
                {
                    if (!_lightPreview.CheckOwnership()) { YieldLight(); return; }
                    _lightPreview.Dim();
                    if (_lightPreview.ManualChange) YieldLight();
                }
                catch (IOException) { SuspendLight(); }
                return;
            }
        }
        _lightHold = null;
        if (_musicLightSession != null || ReferenceEquals(song, _lightRetrySong)) return;
        if (!PlayerIdHelper.IsOhMyGoMusic(song.PlayerId))
        {
            ReleaseLight();
            _lightRetrySong = song;
            SetMusicLightStatusLocked(HaloMusicLightState.Unavailable, HaloMusicLightStopReason.UnsupportedPlayer);
            return;
        }
        if (!AcquireLight(now)) return;
        _lightRetrySong = null;
        if (!StartCurrentSongMusicLight()) { _lightRetrySong = song; ReleaseLight(); }
    }
}
