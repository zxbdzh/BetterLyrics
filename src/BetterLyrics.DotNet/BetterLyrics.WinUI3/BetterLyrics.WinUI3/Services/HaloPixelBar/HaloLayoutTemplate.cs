using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 公开格式独立于本机方案。白名单里没有文件路径、设备身份或授权开关。
internal sealed record HaloTemplate(int Version, HaloTemplate.Column[] Columns)
{
    internal sealed record Column(int Width, Item[] Items, int Seconds, bool Primary, bool Alert);
    internal sealed record Item(HaloPart Part, int Format, int Align);
}

[JsonSourceGenerationOptions(GenerationMode = JsonSourceGenerationMode.Metadata, MaxDepth = 8,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true,
    AllowDuplicateProperties = false, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(HaloTemplate))]
internal partial class HaloTemplateJson : JsonSerializerContext { }

internal static partial class HaloLayout
{
    public static string Export(HaloRow row)
    {
        var template = new HaloTemplate(1, row.Columns.Select(c => new HaloTemplate.Column(c.Width,
            c.Items.Select(i => new HaloTemplate.Item(i.Part, i.Format, i.Align)).ToArray(),
            c.Seconds, c.Primary, c.Alert)).ToArray());
        return JsonSerializer.Serialize(template, HaloTemplateJson.Default.HaloTemplate);
    }

    public static HaloRow? Import(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 65536 || Encoding.UTF8.GetByteCount(json) > 65536) return null;
        try
        {
            var template = JsonSerializer.Deserialize(json, HaloTemplateJson.Default.HaloTemplate);
            if (template is not { Version: 1, Columns.Length: > 0 and <= Protocol.LineCells } ||
                template.Columns.Any(c => c?.Items is not { Length: > 0 and <= 32 } || c.Items.Contains(null))) return null;
            var row = new HaloRow(template.Columns.Select(c => new HaloColumn(c.Width,
                c.Items.Select(i => new HaloItem(i.Part, i.Format, i.Align)).ToArray(),
                c.Seconds, c.Primary, c.Alert)).ToArray());
            // 播放场景容纳全部组件，目标场景的限制由编辑器单独提示。
            return Error(row, HaloScene.Gap) == null ? row : null;
        }
        catch (JsonException) { return null; }
    }

    internal static bool LocalJson(string path)
    {
        if (path.Length is < 8 or > 1024 || !char.IsAsciiLetter(path[0]) || path[1] != ':' ||
            path[2] is not ('\\' or '/') || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return false;
        foreach (string segment in path[3..].Split('\\', '/'))
        {
            if (segment.Length is 0 or > 255 || segment[^1] is '.' or ' ' ||
                segment.Any(c => char.IsControl(c) || "<>:\"|?*".Contains(c))) return false;
            var name = segment.Split('.')[0].TrimEnd().ToUpperInvariant();
            if (name is "CON" or "AUX" or "NUL" or "PRN" or "CONIN$" or "CONOUT$" ||
                name.Length == 4 && (name[..3] is "COM" or "LPT") && "0123456789¹²³".Contains(name[3])) return false;
        }
        return true;
    }
}
