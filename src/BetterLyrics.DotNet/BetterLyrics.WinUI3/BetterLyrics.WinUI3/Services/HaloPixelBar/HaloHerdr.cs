using System;
using System.IO;
using System.Text.Json;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 只接收本机 Herdr 生成的汇总。不启动命令、不读取会话、不连接其他主机。
internal sealed record HaloWaitSnapshot(long At, int Count, long Latest, int Signal = -1)
{
    internal const int LifetimeMs = 8000;
    internal int Lifetime => Count == 0 && Signal < 0 ? 65000 : LifetimeMs;
    internal bool Fresh(long utc) => At > 0 && utc >= At && utc - At < Lifetime;

    internal static HaloWaitSnapshot? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> buffer = stackalloc byte[256];
            var length = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream: false);
            if (length == buffer.Length) return null;
            var reader = new Utf8JsonReader(buffer[..length]);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;
            long at = 0, latest = -1, count = -1, version = 0, signal = -1;
            // v1 四个数值字段，v2 仅额外允许一个阶段枚举。禁止正文、重复或未知字段。
            int fields = 0;
            var keys = new System.Collections.Generic.HashSet<string?>();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                if (++fields > 5 || reader.TokenType != JsonTokenType.PropertyName || reader.ValueIsEscaped) return null;
                var key = reader.GetString();
                if (!keys.Add(key) || !reader.Read() || reader.TokenType != JsonTokenType.Number || !reader.TryGetInt64(out var value)) return null;
                switch (key)
                {
                    case "version": version = value; break;
                    case "at": at = value; break;
                    case "count": count = value; break;
                    case "latest": latest = value; break;
                    case "signal": signal = value; break;
                    default: return null;
                }
            }
            if (reader.TokenType != JsonTokenType.EndObject || reader.Read() ||
                !(version == 1 && fields == 4 && signal == -1 || version == 2 && fields == 5 && signal is >= 0 and <= 5 && (signal == 5) == (count > 0)) || count is < 0 or > 9999 || at <= 0 || latest < 0 || latest > at ||
                count == 0 && latest != 0) return null;
            return new(at, (int)count, latest, (int)signal);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
            InvalidOperationException or NotSupportedException or ArgumentException)
        {
            return null;
        }
    }
}

internal sealed class HaloHerdrFeed(string? path = null)
{
    private Task? _reading;
    private volatile HaloWaitSnapshot? _last;
    private long _nextRead;

    // 后台只发布完整的不可变快照，播放线程不等待磁盘或上一轮任务。
    internal HaloWaitSnapshot? Poll(long now)
    {
        if (now >= _nextRead && _reading is not { IsCompleted: false })
        {
            _nextRead = now + 1000;
            _reading = Task.Run(() => { _last = HaloWaitSnapshot.Read(path ?? HaloHerdr.SnapshotPath); });
        }
        return _last;
    }
}

internal static class HaloHerdr
{
    private static string Home => Environment.GetEnvironmentVariable("HERDR_APP_HOME") is { Length: > 0 } path
        ? path : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "herdr-app");
    internal static string SnapshotPath => Path.Combine(Home, "data", "betterlyrics-halo.json");
    private const string Mod = "betterlyrics-halo";

    internal static (string Status, bool CanInstall, HaloWaitSnapshot? Snapshot) Status()
    {
        var snapshot = HaloWaitSnapshot.Read(SnapshotPath);
        if (snapshot != null && snapshot.Fresh(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            return (snapshot.Count == 0 ? "已连接 · 暂无明确等待" : $"已连接 · 待处理 {snapshot.Count}", false, snapshot);
        var mods = Path.Combine(Home, "mods");
        if (!Directory.Exists(mods)) return ("未找到本机 Herdr，请先打开 Herdr", false, null);
        if (Directory.Exists(Path.Combine(mods, Mod))) return ("未收到有效数据，请在 Herdr 当前布局中显示提醒栏", false, null);
        return ("可选 · 在当前 Herdr 布局底部添加一行提醒", true, null);
    }

    // 仅由用户点击安装触发。准备好完整目录后再交给 Herdr，不覆盖已有 mod 或编辑布局。
    internal static bool Install(string home)
    {
        var mods = Path.Combine(home, "mods");
        var staged = Path.Combine(home, $".{Mod}-{Guid.NewGuid():N}");
        if (!Directory.Exists(mods)) return false;
        try
        {
            Directory.CreateDirectory(staged);
            foreach (var name in new[] { "main.js", "waits.js", "mod.json" })
            {
                using var source = typeof(HaloHerdr).Assembly.GetManifestResourceStream("HaloHerdr." + name);
                if (source == null) return false;
                using var file = new FileStream(Path.Combine(staged, name), FileMode.CreateNew, FileAccess.Write);
                source.CopyTo(file);
            }
            Directory.CreateDirectory(Path.Combine(home, "data"));
            Directory.Move(staged, Path.Combine(mods, Mod));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        finally
        {
            try { if (Directory.Exists(staged)) Directory.Delete(staged, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static bool Install() => Install(Home);
}
