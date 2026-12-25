using System;
using System.IO;
using System.IO.Compression;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloUpdates;

internal static class HaloUpgradeNotice
{
    // 只在实际运行的版本已经变化时提示，未完成的下载和等待退出都不算成功。
    internal static string? FirstRun(string folder, Version current, string? installedPath = null)
    {
        try
        {
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, "last-run");
            var previous = File.Exists(path) && Version.TryParse(File.ReadAllText(path), out var seen) ? seen : null;
            if (previous != null && current <= previous) return null;
            File.WriteAllText(path, current.ToString());
            if (previous == null && !FromOldUpdater(folder, installedPath)) return null;
            var notes = Path.Combine(folder, "next-notes");
            if (File.Exists(notes))
            {
                using var reader = File.OpenText(notes);
                if (reader.ReadLine() == current.ToString()) return reader.ReadToEnd().Trim();
            }
            return current == new Version(1, 3, 566, 11)
                ? "新增睡眠唤醒恢复、托盘快捷控制、实时布局预览、天气诊断和 Herdr 主动提醒。"
                : "花再版安装成功。";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    // 首版更新器没有版本记录，仅在缓存包和已安装包的签名文件一致时认定升级。
    private static bool FromOldUpdater(string folder, string? installedPath)
    {
        if (installedPath == null) return false;
        var signaturePath = Path.Combine(installedPath, "AppxSignature.p7x");
        if (!File.Exists(signaturePath)) return false;
        byte[]? installed = null;
        foreach (var file in Directory.EnumerateFiles(folder, "*.msix"))
        {
            var name = Path.GetFileNameWithoutExtension(file);
            if (name.Length != 64 || !name.All(Uri.IsHexDigit)) continue;
            try
            {
                using var archive = ZipFile.OpenRead(file);
                if (archive.GetEntry("AppxSignature.p7x") is not { Length: > 0 and <= 1048576 } signature) continue;
                installed ??= File.ReadAllBytes(signaturePath);
                if (installed.Length != signature.Length) continue;
                using var data = signature.Open();
                byte[] cached = new byte[installed.Length];
                data.ReadExactly(cached);
                if (cached.SequenceEqual(installed)) return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                // 单个旧包损坏或被占用时仍要检查其余缓存。
            }
        }
        return false;
    }

    internal static void Remember(string folder, HaloRelease release)
    {
        try { File.WriteAllText(Path.Combine(folder, "next-notes"), release.Version + "\n" + release.Notes.Trim()); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
