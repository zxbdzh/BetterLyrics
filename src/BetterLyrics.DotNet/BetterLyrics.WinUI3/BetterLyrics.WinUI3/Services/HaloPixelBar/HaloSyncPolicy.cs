using BetterLyrics.Core.Helpers;
using System;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

/// <summary>
/// Halo 歌词的行选择与校时策略。
/// 外部播放器通常只上报播放位置，没有独立的 seek 事件，因此“回拖”和“普通校时”
/// 只能按相邻两次上报是否明显后退来启发式区分；边界就是下面的死区。
/// </summary>
public static class HaloSyncPolicy
{
    // 闲置仅保留半秒的锁屏检查；没有显示目标时，重连由独立的低频定时器负责。
    internal static int RefreshInterval(bool connected, bool following, bool playing, bool previewing) =>
        !connected ? System.Threading.Timeout.Infinite :
        previewing || following && playing ? HaloPlaybackDisplay.RefreshMs : 500;
    // 与原有行为一致的死区：小于该值的进度差视为本地插值误差，不打断当前显示。
    public const double CorrectionDeadZoneMs = 500;

    // 只有播放中、且本次上报相对上一次上报后退超过死区，才算可信回拖。
    public static bool IsCredibleRewind(bool isPlaying, double lastReportedMs, double positionMs) =>
        isPlaying && lastReportedMs >= 0 && lastReportedMs - positionMs >= CorrectionDeadZoneMs;

    // 只在确认回拖后核对曲尾。复用播放器的重播窗口，稀疏采样可能错过开头第一秒。
    public static bool IsEndToStart(double lastReportedMs, double positionMs, double durationMs) =>
        durationMs > 0 && lastReportedMs >= durationMs - 2000 &&
        positionMs <= PlaybackPositionTracker.GetReplayWindow(TimeSpan.FromMilliseconds(durationMs)).TotalMilliseconds;

    // 播放中的普通校时偏差超过死区才需要对齐时钟；暂停时始终同步位置，供重新选行使用。
    public static bool NeedsClockCorrection(bool isPlaying, bool isRewind, double localMs, double positionMs) =>
        !isPlaying || isRewind || Math.Abs(localMs - positionMs) >= CorrectionDeadZoneMs;

    // 同一歌词集内，普通校时不能把已经显示过的更晚行退回去；
    // 只有可信回拖才允许恢复更早的目标行。
    public static int ResolveLineIndex(int candidateIndex, int currentIndex, bool isRewind) =>
        !isRewind && currentIndex >= 0 && candidateIndex < currentIndex ? currentIndex : candidateIndex;
}
