using System;
using System.IO;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal static class HaloLocalFile
{
    // 保证写入中途失败时，原有工程仍能打开。临时文件与目标必须位于同一卷。
    public static async System.Threading.Tasks.Task SaveAsync(string path, byte[] data)
    {
        var temp = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, true))
                await stream.WriteAsync(data).ConfigureAwait(false);
            File.Move(temp, path, true);
        }
        finally { try { File.Delete(temp); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
    }
}

// 本机素材册。槽位只用于演练冲突，与固件槽位和 USB 命令无关。
internal sealed class HaloArtShelf
{
    internal sealed record Artwork(string Name, HaloPixelArt Art, int Delay, int Threshold, bool Invert);
    public const int Size = 8;
    private readonly Artwork?[] _slots = new Artwork?[Size];
    public Artwork? this[int slot] => _slots[slot];
    public bool Put(int slot, Artwork? item, Artwork? expected)
    {
        if ((uint)slot >= Size || !ReferenceEquals(_slots[slot], expected)) return false;
        if (item != null && !Valid(item.Name)) return false;
        _slots[slot] = item;
        return true;
    }

    private static bool Valid(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 32 && !Array.Exists(name.ToCharArray(), char.IsControl);

    internal byte[] Save()
    {
        using var stream = new MemoryStream();
        using var output = new BinaryWriter(stream, Encoding.UTF8, true);
        output.Write("HSL1"u8);
        foreach (var item in _slots)
        {
            output.Write(item != null);
            if (item == null) continue;
            output.Write(item.Name);
            var project = item.Art.Project(item.Delay, item.Threshold, item.Invert);
            output.Write(project.Length);
            output.Write(project);
        }
        return stream.ToArray();
    }

    internal static HaloArtShelf Open(Stream stream)
    {
        if (stream.Length > 3_000_000) throw new InvalidDataException();
        using var reader = new BinaryReader(stream, new UTF8Encoding(false, true), true);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("HSL1"u8)) throw new InvalidDataException();
        var result = new HaloArtShelf();
        for (int i = 0; i < Size; i++)
        {
            var present = reader.ReadByte();
            if (present == 0) continue;
            if (present != 1) throw new InvalidDataException();
            var name = reader.ReadString();
            var length = reader.ReadInt32();
            if (!Valid(name) || length is < 10 or > 327690 || length > stream.Length - stream.Position) throw new InvalidDataException();
            using var data = new MemoryStream(reader.ReadBytes(length));
            var art = HaloPixelArt.OpenProject(data, out var threshold, out var invert);
            result._slots[i] = new(name, art, art.Delay, threshold, invert);
        }
        if (stream.Position != stream.Length) throw new InvalidDataException();
        return result;
    }
}
