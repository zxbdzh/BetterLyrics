using System;
using System.Collections.Generic;
using System.IO;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 来自 HaloLightPreviewTests 的内存端。仅按假时钟处理预设，不能打开设备，也不持有任何 USB 对象。
internal class HaloVirtualLight
{
    // 来自 A106 的 0x6A 载荷。呼吸灯和恒亮各自记忆最后一次颜色。
    private static readonly byte[] Baseline = Convert.FromHexString(
        "13010166CCFF3C08020100003C0803C3B9FF3CFF040000003CFF050200003CFF060000003CFF07000001FFFF");
    public long Now;
    public byte[] State = (byte[])Baseline.Clone();
    public List<byte[]> Sent { get; } = [];
    public Action? AfterRead;
    public Action? AfterWrite;
    public bool Connected { get; set; } = true;
    public int ReadCount { get; private set; }
    public bool Original => Connected && State.AsSpan().SequenceEqual(Baseline);
    public HaloLightPreview Open() => new(Read, Write, () => Now);
    public HaloLightPreview OpenForCurrentSong() => HaloLightPreview.ForCurrentSong(Read, Write, () => Now);

    public byte[] Read()
    {
        if (!Connected) throw new IOException("模拟连接已失效");
        ReadCount++;
        var snapshot = (byte[])State.Clone();
        AfterRead?.Invoke();
        return snapshot;
    }

    protected virtual void Write(byte[] packet)
    {
        if (!Connected || !HaloCapabilities.AllowsOutput(packet) || packet[3] != 0x6B || packet[7] is not (1 or 3))
            throw new IOException("模拟端拒绝无效预设");
        Sent.Add(packet);
        State[1] = packet[7];
        Array.Copy(packet, 8, State, 3 + 6 * (State[1] - 1), 5);
        var action = AfterWrite;
        AfterWrite = null;
        action?.Invoke();
    }
}
