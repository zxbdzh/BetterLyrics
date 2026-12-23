using PixelBar.Sdk.Protocol;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 设备路径仅用于本次连接的选择，不进入设置、日志或备份。HidSharp 的长度包含报告 ID。
internal readonly record struct HaloEndpoint(string Path, int Vendor, int Product, uint Usage, int Input, int Output, string? Key = null)
{
    public bool Supported => Vendor == 0x2D99 && Product == 0xA106 && Usage == 0xFF140001 &&
        Input == Protocol.PacketLen && Output == Protocol.PacketLen && !string.IsNullOrWhiteSpace(Path);

    // 无序列号的同型号音响可能共用一个 USB 端口。路径和型号都不能用来认领旧方案。
    public static string? DeviceKey(string? serial)
    {
        var id = serial?.Trim().TrimEnd('\0');
        if (string.IsNullOrWhiteSpace(id) || id.Length < 4 || id.All(c => c == id[0]) ||
            id is "123456" or "12345678" or "123456789" or "0123456789" or "00000001" or "A106") return null;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("A106:" + id)));
    }
}

internal sealed class HaloTargets
{
    private string? _requested;
    private bool _needsChoice;
    internal string[]? AmbiguousKeys { get; set; }
    public string? SelectedKey { get; private set; }
    public bool UserSelected { get; private set; }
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
        SelectedKey = null;
        UserSelected = false;
        Paths = [];
        Status = "连接已失效，请重新选择";
    }

    internal void Observe(IEnumerable<HaloEndpoint> devices)
    {
        // 一旦证实同一个标识属于多个接口，拔掉其中一台不能让另一台变成唯一原机。
        foreach (var group in devices.Where(d => d.Supported && d.Key != null).GroupBy(d => d.Key!))
            if (group.Select(d => d.Path).Distinct().Skip(1).Any() && AmbiguousKeys?.Contains(group.Key) != true)
                AmbiguousKeys = [.. AmbiguousKeys ?? [], group.Key];
    }

    public string? Resolve(IReadOnlyList<HaloEndpoint> devices, bool bound = false, string? target = null)
    {
        SelectedKey = null;
        UserSelected = false;
        var paths = devices.Where(d => d.Supported).Select(d => d.Path).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (!paths.SequenceEqual(Paths) && _requested != null) _requested = null;
        if (paths.Length > 1)
        {
            _needsChoice = true;
            Observe(devices);
        }
        Paths = paths;
        if (paths.Length == 0)
        {
            Status = devices.Any(d => d.Product == 0xA160) ? "A160 未适配 · 仅本机预览"
                : devices.Count == 0 ? "未连接 A106" : "A106 接口不匹配 · 暂停连接";
            return null;
        }
        if (bound && _requested == null)
        {
            var matches = devices.Where(d => d.Supported && target != null && d.Key == target).ToArray();
            if (matches.Length == 1 && AmbiguousKeys?.Contains(target!) != true)
            {
                SelectedKey = target;
                Status = "正在连接原音响";
                return matches[0].Path;
            }
            _needsChoice = true;
        }
        if (_needsChoice && _requested == null)
        {
            Status = "请选择要连接的 A106";
            return null;
        }
        Status = "正在连接 A106";
        var path = _requested ?? paths[0];
        UserSelected = _requested != null;
        _requested = null;
        SelectedKey = devices.First(d => d.Supported && d.Path == path).Key;
        return path;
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
