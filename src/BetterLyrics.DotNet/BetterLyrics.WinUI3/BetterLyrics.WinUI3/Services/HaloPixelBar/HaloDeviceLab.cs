using BetterLyrics.Core.Models.Domain;
using PixelBar.Sdk.Protocol;
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 仅用作本机模拟存档，既不是原厂设置文件，也不包含设备 ID、固件或可发送的报文。
internal sealed record HaloDeviceProfile(int Volume, int PresetIndex, int Bass, int Mid, int Treble,
    int Scene, int Red, int Green, int Blue, int BreathingRate, int Standby, int PowerDown, bool Prompts, bool SmartLight)
{
    public static HaloDeviceProfile Default => new(10, 0, 0, 0, 0, 0, 100, 100, 100, 8, 0, 0, true, false);
    public bool Valid() => Volume is >= 0 and <= 16 && (uint)PresetIndex < HaloAudioState.Presets.Length &&
        Bass is >= -12 and <= 12 && Mid is >= -12 and <= 12 && Treble is >= -12 and <= 12 &&
        (uint)Scene < HaloDeviceLab.SceneCount && Red is >= 25 and <= 150 && Green is >= 25 and <= 150 && Blue is >= 25 and <= 150 &&
        BreathingRate is >= 1 and <= 10 && Standby is >= 0 and <= 4 && PowerDown is >= 0 and <= 4;

    public AppColor Calibrate(AppColor sample)
    {
        static byte Scale(byte value, int gain) => (byte)Math.Clamp((value * gain + 50) / 100, 0, 255);
        return new(255, Scale(sample.R, Red), Scale(sample.G, Green), Scale(sample.B, Blue));
    }

    public byte[] Save()
    {
        if (!Valid()) throw new InvalidDataException();
        var result = JsonSerializer.SerializeToUtf8Bytes(new HaloBackup("BetterLyrics.Simulator.A106", 1, this), HaloDeviceJson.Default.HaloBackup);
        // 规范化的本机快照；仅接受本程序输出的完整同版本数据。
        return result;
    }

    public static HaloDeviceProfile Open(Stream input)
    {
        Span<byte> raw = stackalloc byte[4097];
        int count = input.ReadAtLeast(raw, raw.Length, throwOnEndOfStream: false);
        if (count is 0 or > 4096) throw new InvalidDataException();
        var record = JsonSerializer.Deserialize(raw[..count], HaloDeviceJson.Default.HaloBackup);
        if (record is not { Version: 1, Target: "BetterLyrics.Simulator.A106", Data: { } data } ||
            !data.Valid() || !raw[..count].SequenceEqual(data.Save())) throw new InvalidDataException();
        return data;
    }

    public string Changes(HaloDeviceProfile other)
    {
        string[] fields = [Volume != other.Volume ? $"音量 {Volume}→{other.Volume}" : "",
            PresetIndex != other.PresetIndex ? "音效" : "", (Bass, Mid, Treble) != (other.Bass, other.Mid, other.Treble) ? "均衡器" : "",
            Scene != other.Scene ? "场景" : "", (Red, Green, Blue) != (other.Red, other.Green, other.Blue) ? "屏色" : "",
            BreathingRate != other.BreathingRate ? "呼吸速度" : "", Standby != other.Standby ? "自动关机" : "",
            PowerDown != other.PowerDown ? "自动断电" : "", Prompts != other.Prompts ? "提示音" : "", SmartLight != other.SmartLight ? "智能灯光" : ""];
        return string.Join("、", fields.Where(s => s.Length != 0));
    }
}

internal sealed record HaloBackup(string Target, int Version, HaloDeviceProfile Data);
[JsonSerializable(typeof(HaloBackup))]
internal partial class HaloDeviceJson : JsonSerializerContext { }

// 此处没有 HID 句柄，也不构造可排队的写请求。时间采用模拟校时瞬间的本地时刻和单调时钟。
internal sealed class HaloDeviceLab
{
    public const int SceneCount = 22; // 11 钟面 + 4 频谱 + 7 社区场景类别
    public static string[] Scenes => [.. Enumerable.Range(1, 11).Select(i => $"时钟 {i:00}"),
        .. Enumerable.Range(1, 4).Select(i => $"频谱 {i}"), "游戏", "工作", "阅读", "猫咪", "小狗", "表情", "赛博"];
    public static readonly AppColor[] Chart = [new(255, 184, 184, 184), new(255, 220, 45, 40), new(255, 43, 218, 72),
        new(255, 43, 104, 228), new(255, 245, 164, 74), new(255, 74, 216, 210), new(255, 172, 85, 210)];
    public HaloDeviceProfile Settings { get; private set; } = HaloDeviceProfile.Default;
    public bool Apply(HaloDeviceProfile value)
    {
        if (!value.Valid()) return false;
        Settings = value;
        return true;
    }

    private (DateTime Local, long Tick)? _clock;
    public DateTime? Clock(long now) => _clock is { } t && now >= t.Tick ? t.Local.AddMilliseconds(now - t.Tick) : null;
    public void Sync(DateTime local, long now) => _clock = (local, now);

    // 只检查离线样本。D8 按原始块计数，不把未经证实的位解释成可用功能。
    public static string Inspect(ReadOnlySpan<byte> report)
    {
        if (report.Length != Protocol.PacketLen) return "长度错误 · 应为 64 字节";
        if (report[0] != 0x2F || report[1] != 0xBB || report[2] != 0xEC) return "不是设备回包";
        int n = (report[4] << 8) | report[5];
        if (n > 57) return "载荷长度错误";
        if (report[n + 6] != HaloAudioState.Sum(report.Slice(1, n + 5))) return "校验失败 · 不采用读数";
        return report[3] switch
        {
            0xD8 when n > 0 => $"能力块 {n} 字节 · {Convert.ToHexString(report.Slice(6, n))} · 不推断标志位",
            // HuaZaiLyrics 的 hardware-verification 只确认了这些项目的读取记录。
            // 各值按原始字节展示，避免将未核对的位或时间单位映射为 A106 设置。
            0xD3 when n == 2 => Raw("自动关机", report, n),
            0xD7 when n == 2 => Raw("自动断电", report, n),
            0x84 when n == 2 => Raw("智能灯光", report, n),
            0x86 when n == 3 => Raw("提示音", report, n),
            0xF2 when n == 6 => Raw("设备状态", report, n),
            0x77 when n == 1 && report[6] == 1 => "符合社区校时确认格式 · 不代表已对时",
            0x66 when n == 2 && report[6] > 0 && report[7] <= report[6] => $"音量 {report[7]}/{report[6]}",
            0xD5 when n == 1 => $"音效编号 {report[6]}",
            0xEE when Protocol.ParseScreen(report) is { } screen => $"屏幕分类 {screen.Category} · 样式 {screen.Style}",
            0x6A when n == 44 && report[6] == 0x20 => "非 A106 灯光配置组 · 已隔离",
            0x6A when HaloAmbientLightProtocol.ParseReport(report, new object()) != null => "可解析 A106 灯光配置",
            _ => "未识别或字段无效 · 不采用读数"
        };
    }

    private static string Raw(string caption, ReadOnlySpan<byte> report, int n) =>
        $"{caption} · 原始字段 {Convert.ToHexString(report.Slice(6, n))} · 仅供对照";

    public string Check(HaloVirtualSpeaker speaker)
    {
        var scene = Settings.Scene;
        var packet = scene < 11 ? PatternReportEncoder.Encode(scene + 1) : scene < 15 ? SceneReportEncoder.EncodeSpectrum(scene - 10) : null;
        var label = packet == null ? "社区分类 · 仅示意" : HaloCapabilities.AllowsOutput(packet) ? "SDK 格式通过" : "格式不符";
        var volume = speaker.Reply(HaloAudioState.Query(true));
        return $"{label} · {(volume == null ? "无模拟回复" : Inspect(volume))} · 固件版本未知";
    }
}
