using NAudio.Dsp;
using System;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// A106 的只读查询使用本机记录的 ED 头。索引来自 dsh-pixelbar-studio 的
// pixelbar/protocol.py (81835947, MIT, PixelBar.Studio/LICENSE)，不表示每款固件均支持。
internal readonly record struct HaloAudioState(byte Maximum, byte Volume, byte Preset)
{
    internal static readonly (byte Id, string Name)[] Presets =
    [
        (0, "音乐"), (1, "纯净"), (2, "电影"), (3, "DIY"), (4, "古典"), (5, "复古"), (6, "游戏"),
        (7, "流行"), (8, "摇滚"), (9, "动态"), (10, "低音"), (12, "发烧"), (13, "户外"),
        (14, "监听"), (15, "人声"), (16, "DIY（无文件）"), (17, "低音增强"), (18, "人声清晰"), (19, "高频增强")
    ];

    public string Summary
    {
        get
        {
            var id = Preset;
            var name = Presets.FirstOrDefault(p => p.Id == id).Name ?? "未知音效";
            return $"硬件音量 {Volume}/{Maximum} · {name}（{id}）";
        }
    }

    internal static byte[] Query(bool volume)
    {
        var frame = new byte[Protocol.PacketLen];
        frame[0] = 0x2E;
        frame[1] = 0xAA;
        frame[2] = 0xED;
        frame[3] = volume ? (byte)0x66 : (byte)0xD5;
        frame[6] = Sum(frame.AsSpan(1, 5));
        return frame;
    }

    internal static byte Sum(ReadOnlySpan<byte> data)
    {
        int total = 0;
        foreach (var b in data) total += b;
        return unchecked((byte)total);
    }

    private static bool Valid(ReadOnlySpan<byte> frame, byte code, byte size) =>
        frame.Length == Protocol.PacketLen && frame[0] == 0x2F && frame[1] == 0xBB && frame[2] == 0xEC &&
        frame[3] == code && frame[4] == 0 && frame[5] == size && Sum(frame.Slice(1, 5 + size)) == frame[6 + size];

    public static HaloAudioState? Read(Func<byte[], byte[]?> query)
    {
        var volume = query(Query(true));
        if (volume == null || !Valid(volume, 0x66, 2) || volume[6] == 0 || volume[7] > volume[6]) return null;
        var maximum = volume[6];
        var current = volume[7];
        var preset = query(Query(false));
        return preset != null && Valid(preset, 0xD5, 1) ? new(maximum, current, preset[6]) : null;
    }
}

// 用同一个目标选择器重演多台设备和重插，模拟实例永不持有硬件路径或设备服务。
internal sealed class HaloVirtualTargets
{
    private static readonly HaloEndpoint A = new("模拟 A", 0x2D99, 0xA106, 0xFF140001, 64, 64);
    private static readonly HaloEndpoint B = A with { Path = "模拟 B" };
    private readonly HaloVirtualSpeaker _first = new(), _second = new();
    private HaloTargets _targets = new();
    private HaloEndpoint[] _endpoints = [];
    public string[] Choices => _targets.Paths;
    public string Status => _targets.Status;
    public HaloVirtualSpeaker? Active { get; private set; }
    public string? Name { get; private set; }

    public void Begin(int scenario)
    {
        _targets = new();
        if (scenario == 3) _targets.Disconnected();
        _endpoints = scenario switch
        {
            0 or 3 => [A],
            1 => [A with { Product = 0xA160 }],
            2 => [A, B],
            _ => []
        };
        Resolve();
    }

    public void Confirm(string path)
    {
        if (_targets.Choose(path)) Resolve();
    }

    private void Resolve()
    {
        Name = _targets.Resolve(_endpoints);
        Active = Name == A.Path ? _first : Name == B.Path ? _second : null;
    }
}

// 模拟端完全在内存中运行，只通过同一套查询解析器产生读数，不提供真实写入通道。
internal sealed class HaloVirtualSpeaker
{
    public HaloDeviceLab Lab { get; } = new();
    private byte _level = 10, _preset;
    public bool Usb { get; set; } = true;
    public HaloAudioState? Read() => HaloAudioState.Read(Reply);

    public bool Apply(int volume, int presetIndex)
    {
        if (!Usb || volume is < 0 or > 16 || (uint)presetIndex >= HaloAudioState.Presets.Length) return false;
        _level = (byte)volume;
        _preset = HaloAudioState.Presets[presetIndex].Id;
        return true;
    }

    // 模拟三段均衡器的单位脉冲响应。频点和 Q 是本机演示参数，不推断固件各预设的曲线。
    internal static HaloPixels Response(int bass, int mid, int treble)
    {
        const int bits = 12, size = 1 << bits, rate = 48000;
        static BiQuadFilter Filter(int hz, int db) => BiQuadFilter.PeakingEQ(rate, hz, 1, Math.Clamp(db, -12, 12));
        var low = Filter(125, bass);
        var middle = Filter(1000, mid);
        var high = Filter(8000, treble);
        var bins = new Complex[size];
        for (var i = 0; i < size; i++)
            bins[i].X = high.Transform(middle.Transform(low.Transform(i == 0 ? 1f : 0f)));
        FastFourierTransform.FFT(true, bits, bins);
        var pixels = new HaloPixels();
        var previous = 16;
        for (int x = 0; x < HaloPixels.Width; x++)
        {
            int bin = (int)Math.Round(31.25 * Math.Pow(2, x * 9d / 255) * size / rate);
            var value = bins[bin];
            double db = 10 * Math.Log10((value.X * value.X + value.Y * value.Y) * size * size + 1e-12);
            int y = Math.Clamp(16 - (int)Math.Round(db), 0, 31);
            if (x % 6 == 0) pixels[x, 16] = true;
            if (x == 0) previous = y;
            for (int row = Math.Min(previous, y); row <= Math.Max(previous, y); row++) pixels[x, row] = true;
            previous = y;
        }
        return pixels;
    }
    internal byte[]? Reply(byte[] packet)
    {
        if (!Usb || packet.Length != Protocol.PacketLen) return null;
        var volume = packet[3] == 0x66;
        if (!packet.AsSpan().SequenceEqual(HaloAudioState.Query(volume))) return null;
        var frame = new byte[Protocol.PacketLen];
        frame[0] = 0x2F;
        frame[1] = 0xBB;
        frame[2] = 0xEC;
        frame[3] = packet[3];
        frame[5] = volume ? (byte)2 : (byte)1;
        frame[6] = volume ? (byte)16 : _preset;
        if (volume) frame[7] = _level;
        frame[6 + frame[5]] = HaloAudioState.Sum(frame.AsSpan(1, 5 + frame[5]));
        return frame;
    }
}
