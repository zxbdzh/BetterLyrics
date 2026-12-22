using PixelBar.Sdk.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 设备路径仅用于本次连接的选择，不进入设置、日志或备份。HidSharp 的长度包含报告 ID。
internal readonly record struct HaloEndpoint(string Path, int Vendor, int Product, uint Usage, int Input, int Output)
{
    public bool Supported => Vendor == 0x2D99 && Product == 0xA106 && Usage == 0xFF140001 &&
        Input == Protocol.PacketLen && Output == Protocol.PacketLen && !string.IsNullOrWhiteSpace(Path);
}

internal sealed class HaloTargets
{
    private string? _requested;
    private bool _needsChoice;
    public string[] Paths { get; private set; } = [];
    public string Status { get; private set; } = "等待 A106";

    public bool Choose(string path)
    {
        if (!Paths.Contains(path)) return false;
        _requested = path;
        Status = "正在重新核对目标…";
        return true;
    }

    public void Disconnected()
    {
        _requested = null;
        _needsChoice = true;
        Paths = [];
        Status = "连接已失效，请重新选择";
    }

    public string? Resolve(IReadOnlyList<HaloEndpoint> devices)
    {
        var paths = devices.Where(d => d.Supported).Select(d => d.Path).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (!paths.SequenceEqual(Paths) && _requested != null) _requested = null;
        if (paths.Length > 1) _needsChoice = true;
        Paths = paths;
        if (paths.Length == 0)
        {
            Status = devices.Any(d => d.Product == 0xA160) ? "A160 未适配 · 仅本机预览"
                : devices.Count == 0 ? "未连接 A106" : "A106 接口不匹配 · 暂停连接";
            return null;
        }
        if (_needsChoice && _requested == null)
        {
            Status = "请选择要连接的 A106";
            return null;
        }
        Status = "正在连接 A106";
        return _requested ?? paths[0];
    }
}

internal static class HaloCapabilities
{
    public const string Summary = "A106 · 时钟与歌词 / 灯效预设与亮度 · 音量、音效只读 · 开关灯请用实体键";

    // 只放行现有编码器生成的钟面、文字布局、固件频谱与 A106 预设。查询另走只读入口。
    private static readonly byte[][] Scenes = [
        Protocol.BuildUIModelPacket(Protocol.UIModel.Clock),
        .. Enum.GetValues<Protocol.Layout>().Select(Protocol.BuildLayoutPacket),
        .. Enumerable.Range(1, PatternReportEncoder.MaxPattern).Select(PatternReportEncoder.Encode),
        .. Enumerable.Range(1, SceneReportEncoder.MaxSpectrumStyle).Select(SceneReportEncoder.EncodeSpectrum)
    ];

    public static bool AllowsOutput(ReadOnlySpan<byte> data)
    {
        if (data.Length != Protocol.PacketLen) return false;
        if (data[3] == 0xE8) return Protocol.IsTextPacket(data);
        if (data[3] == 0x6B)
            return data[6] == 0x13 && data[7] is >= 1 and <= 6 &&
                data.SequenceEqual(HaloLightReportEncoder.EncodePreset(data[7], data.Slice(8, 5)));
        if (data[3] == 0xEF)
            foreach (var scene in Scenes)
                if (data.SequenceEqual(scene)) return true;
        return false;
    }
}
