using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using BetterLyrics.Core.Helpers;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal static class HaloMusicLightProcessMatcher
{
    internal static HaloMusicLightStopReason Find(string? playerId, out Process? process)
    {
        process = null;
        if (!PlayerIdHelper.IsOhMyGoMusic(playerId))
            return HaloMusicLightStopReason.UnsupportedPlayer;
        // App ID 无法可靠对应 PID，只接受已知的 Windows 可执行文件名。
        if (playerId is null || !playerId.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            return HaloMusicLightStopReason.PlayerProcessNotFound;

        using var current = Process.GetCurrentProcess();
        Process[] candidates;
        int sessionId;
        try
        {
            sessionId = current.SessionId;
            candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(playerId));
        }
        catch { return HaloMusicLightStopReason.PlayerProcessNotFound; }

        var matches = new List<Process>();
        var inspectionFailed = false;
        foreach (var candidate in candidates)
        {
            try
            {
                if (candidate.Id != current.Id && candidate.SessionId == sessionId && !candidate.HasExited)
                    matches.Add(candidate);
                else
                    candidate.Dispose();
            }
            catch
            {
                inspectionFailed = true;
                candidate.Dispose();
            }
        }

        if (inspectionFailed || matches.Count != 1)
        {
            foreach (var candidate in matches) candidate.Dispose();
            return matches.Count > 1
                ? HaloMusicLightStopReason.MultiplePlayerProcesses
                : HaloMusicLightStopReason.PlayerProcessNotFound;
        }
        process = matches[0];
        return HaloMusicLightStopReason.None;
    }
}
