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

internal sealed class HaloHerdrFeed(string? path = null) : IDisposable
{
    private readonly string _file = path ?? HaloHerdr.SnapshotPath;
    private FileSystemWatcher? _watcher;
    private Task? _reading;
    private volatile HaloWaitSnapshot? _last;
    private long _nextRead;
    private int _changed;

    // 通知线程只标记变更。下一帧合并重复事件，后台校验数据，不在文件回调里写屏。
    internal HaloWaitSnapshot? Poll(long now)
    {
        if (_reading is not { IsCompleted: false } && (System.Threading.Interlocked.Exchange(ref _changed, 0) != 0 || now >= _nextRead))
        {
            if (_watcher == null) Watch();
            _nextRead = now + 1000;
            _reading = Task.Run(() => _last = HaloWaitSnapshot.Read(_file));
        }
        return _last;
    }

    private void Watch()
    {
        var folder = Path.GetDirectoryName(_file);
        if (!Directory.Exists(folder)) return;
        try
        {
            _watcher = new FileSystemWatcher(folder, Path.GetFileName(_file));
            _watcher.Changed += Changed;
            _watcher.Created += Changed;
            _watcher.Deleted += Changed;
            _watcher.Renamed += Changed;
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            // 文件夹不存在或系统不支持通知时，保留定时核对。
            Dispose();
        }
    }

    private void Changed(object sender, FileSystemEventArgs args) => System.Threading.Interlocked.Exchange(ref _changed, 1);

    public void Dispose()
    {
        _watcher?.Dispose();
        _watcher = null;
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
        var suffix = _upgrade.Length == 0 ? "" : " · " + _upgrade;
        if (snapshot != null && snapshot.Fresh(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            return ((snapshot.Count == 0 ? "已连接 · 暂无明确等待" : $"已连接 · 待处理 {snapshot.Count}") + suffix, false, snapshot);
        var mods = Path.Combine(Home, "mods");
        if (!Directory.Exists(mods)) return ("未找到本机 Herdr，请先打开 Herdr", false, null);
        if (Directory.Exists(Path.Combine(mods, Mod))) return ("未收到有效数据，请在 Herdr 当前布局中显示提醒栏" + suffix, false, null);
        return ("可选 · 在当前 Herdr 布局底部添加一行提醒", true, null);
    }

    private static readonly string[] Files = ["main.js", "waits.js", "mod.json"];
    private static volatile string _upgrade = "";

    internal static void UpdateInstalled() => _upgrade = Upgrade(Home);
    internal static bool Install(string home) => Deploy(home, false) == "已添加";

    internal static string Upgrade(string home) => Deploy(home, true);

    private static string Deploy(string home, bool upgrade)
    {
        var mods = Path.Combine(home, "mods");
        var target = Path.Combine(mods, Mod);
        if (!Directory.Exists(mods) || upgrade != Directory.Exists(target)) return "";
        var staged = Path.Combine(home, $".{Mod}-{Guid.NewGuid():N}");
        var backup = staged + ".backup";
        const string modified = "提醒栏内容有改动或版本未知，已保留原文件";
        try
        {
            if (upgrade && ((File.GetAttributes(mods) | File.GetAttributes(target)) & FileAttributes.ReparsePoint) != 0)
                return modified;
            Directory.CreateDirectory(staged);
            foreach (var name in Files)
            {
                using var source = typeof(HaloHerdr).Assembly.GetManifestResourceStream("HaloHerdr." + name);
                if (source == null) return "随包提醒栏不完整";
                using var file = new FileStream(Path.Combine(staged, name), FileMode.CreateNew, FileAccess.Write);
                source.CopyTo(file);
            }
            if (!upgrade)
            {
                Directory.CreateDirectory(Path.Combine(home, "data"));
                Directory.Move(staged, target);
                return "已添加";
            }

            var installed = Fingerprint(target);
            if (installed == Fingerprint(staged)) return "";
            // 仓库 c7b90ecc、5e1d1655 两版原装文件。按文件分别校验，兼容 Windows 换行。
            if (installed is not (
                "0E2C73C181DDD9F056164FA34D637536E8AB4AE02A1372AB56806562C298E8D8:BA5DE6DBF5685FAEAF66C35694CE9B7134DBBFFA3C5AAA618A88518F427BD610:F7265958978BBFD4D6B4570FC1B037FA86414DA108028BCD93311E28078FC59E" or
                "F1151D0827E36B7AE2CFD426885CFAAACE9C2D393461912450C38251C253DDA0:D00951DABE0F0F6831AF4D46133F35A40234DE718CA3CA1598C19D4325CB08F8:F7265958978BBFD4D6B4570FC1B037FA86414DA108028BCD93311E28078FC59E"))
                return modified;

            // 备份不放进 mods。移动后再核对一次，避免覆盖检查期间发生的手动修改。
            Directory.Move(target, backup);
            try
            {
                if (Fingerprint(backup) != installed) return modified;
                Directory.Move(staged, target);
            }
            finally
            {
                if (!Directory.Exists(target)) Directory.Move(backup, target);
            }
            return "提醒栏已备份并更新，如未生效请重新加载提醒栏";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Directory.Exists(backup) ? $"更新未完成，原版保存在 {Path.GetFileName(backup)}" : "提醒栏更新失败，请检查目录权限";
        }
        finally
        {
            try { if (Directory.Exists(staged)) Directory.Delete(staged, true); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    private static string? Fingerprint(string folder)
    {
        if (Directory.GetFileSystemEntries(folder).Length != Files.Length) return null;
        var hashes = new string[Files.Length];
        for (int i = 0; i < Files.Length; i++)
        {
            var info = new FileInfo(Path.Combine(folder, Files[i]));
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length > 65536) return null;
            var bytes = File.ReadAllBytes(info.FullName);
            if (Array.IndexOf(bytes, (byte)'\r') >= 0)
                bytes = System.Text.Encoding.Latin1.GetBytes(System.Text.Encoding.Latin1.GetString(bytes).Replace("\r\n", "\n"));
            hashes[i] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
        }
        return string.Join(":", hashes);
    }

    internal static bool Install() => Install(Home);
}
