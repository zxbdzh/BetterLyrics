using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 只有已应用方案的显示器持有此缓存。预览、导入和加载草稿都不打开外部文件。
internal sealed class HaloBoardFeed
{
    private sealed class Slot
    {
        internal Task? Pending;
        internal long Next;
        internal volatile Reading? Current;
    }
    internal sealed record Reading(string Text, long At, long Until)
    {
        internal string? ValueAt(long utc) => At <= utc && utc < Until ? Text : null;
    }
    private readonly Dictionary<string, Slot> _files = new(StringComparer.OrdinalIgnoreCase);

    internal string? Value(string path, long now)
    {
        if (!_files.TryGetValue(path, out var slot)) _files.Add(path, slot = new());
        if (now >= slot.Next && slot.Pending is not { IsCompleted: false })
        {
            slot.Next = now + 1000;
            slot.Pending = Task.Run(() => { slot.Current = Read(path); });
        }
        // 不等待文件锁，不因一直有旧值而忽略过期时间。
        return slot.Current?.ValueAt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    internal static Reading? Read(string path)
    {
        try
        {
            // 盘符语法已在布局确认时校验。每次读取仍须排除映射网络盘和后换的目录联接。
            if (!HaloLayout.LocalJson(path) ||
                new DriveInfo(path[..3]).DriveType != DriveType.Fixed) return null;
            var file = new FileInfo(path);
            for (var parent = file.Directory; parent != null; parent = parent.Parent)
                if ((parent.Attributes & FileAttributes.ReparsePoint) != 0) return null;
            if ((file.Attributes & (FileAttributes.ReparsePoint | FileAttributes.Offline | FileAttributes.Directory)) != 0) return null;
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var bytes = new byte[4097];
            int length = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            if (length == bytes.Length) return null;
            using var json = JsonDocument.Parse(bytes.AsMemory(0, length), new() { MaxDepth = 2 });
            return Parse(json.RootElement);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or
            NotSupportedException or JsonException or InvalidOperationException or System.Security.SecurityException)
        {
            return null;
        }
    }

    private static Reading? Parse(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        long at = 0;
        int ttl = 0, fields = 0;
        string? text = null;
        foreach (var property in root.EnumerateObject())
        {
            fields++;
            var value = property.Value;
            switch (property.Name)
            {
                case "version" when value.TryGetInt32(out int version) && version == 1: break;
                case "at" when at == 0 && value.TryGetInt64(out at) && at > 0: break;
                case "ttl" when ttl == 0 && value.TryGetInt32(out ttl) && ttl is >= 1 and <= 300: break;
                case "text" when text == null && value.ValueKind == JsonValueKind.String:
                    text = value.GetString();
                    break;
                case "value" when text == null && value.TryGetDecimal(out var number):
                    text = number.ToString(CultureInfo.InvariantCulture);
                    break;
                default: return null;
            }
        }
        if (fields != 4 || at <= 0 || ttl <= 0 || at > long.MaxValue - ttl * 1000L ||
            string.IsNullOrWhiteSpace(text) || text.Length > 128) return null;
        foreach (var rune in text.EnumerateRunes())
            if (Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format or
                UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator or UnicodeCategory.OtherNotAssigned ||
                rune == Rune.ReplacementChar) return null;
        return new(text.Trim(), at, at + ttl * 1000L);
    }
}
