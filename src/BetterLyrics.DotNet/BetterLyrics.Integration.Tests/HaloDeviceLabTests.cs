using BetterLyrics.WinUI3.Services.HaloPixelBar;
using Xunit;

namespace BetterLyrics.Core.Tests;

public class HaloDeviceLabTests
{
    private static byte[] Reply(byte cmd, params byte[] payload)
    {
        byte[] data = new byte[64];
        new byte[] {0x2F, 0xBB, 0xEC, cmd, 0, (byte)payload.Length}.CopyTo(data,0);
        payload.CopyTo(data,6);
        data[payload.Length+6] = HaloAudioState.Sum(data.AsSpan(1, payload.Length+5));
        return data;
    }

    [Fact]
    public void LocalCopyIncludesOnlyValidatedSimulationPreferences()
    {
        var p = HaloDeviceProfile.Default with { Volume=7, Scene=21, Bass=-6, Green=44, PowerDown=3, Prompts=false };
        var bytes = p.Save();
        var loaded = HaloDeviceProfile.Open(new MemoryStream(bytes));
        Assert.Equal(p, loaded);
        Assert.Contains("音量 10→7", HaloDeviceProfile.Default.Changes(loaded));
        Assert.Contains("提示音", HaloDeviceProfile.Default.Changes(loaded));
        Assert.Throws<InvalidDataException>(() => HaloDeviceProfile.Open(new MemoryStream([..bytes,32])));
        Assert.Throws<InvalidDataException>(() => HaloDeviceProfile.Open(new MemoryStream(new byte[5000])));
        Assert.Throws<InvalidDataException>(() => (p with { Scene = 22 }).Save());
        Assert.Throws<InvalidDataException>(() => (p with { Volume = 17 }).Save());
        Assert.Throws<InvalidDataException>(() => (p with { Mid = -13 }).Save());
        Assert.Throws<InvalidDataException>(() => (p with { BreathingRate = 0 }).Save());
    }

    [Fact]
    public void ClockAndCardNeverCrossTargetsOrGetRestoredFromFile()
    {
        var devices = new HaloVirtualTargets();
        devices.Begin(2);
        devices.Confirm(devices.Choices[0]);
        var a = devices.Active!.Lab;
        var now = new DateTime(2028,2,29,23,59,59);
        a.Sync(now, 10);
        var p = HaloDeviceProfile.Default with { Red = 150, Blue = 50, Treble=4 };
        Assert.True(a.Apply(p));
        Assert.Equal(255, p.Calibrate(HaloDeviceLab.Chart[0]).R);
        Assert.Equal(92, p.Calibrate(HaloDeviceLab.Chart[0]).B);
        Assert.Equal(now.AddSeconds(2), a.Clock(2010));
        devices.Confirm(devices.Choices[1]);
        var b = devices.Active!.Lab;
        Assert.NotSame(a,b);
        Assert.Equal(HaloDeviceProfile.Default, b.Settings);
        Assert.True(b.Apply(HaloDeviceProfile.Open(new MemoryStream(p.Save()))));
        Assert.Null(b.Clock(2010));
        Assert.False(b.Apply(p with { Red = -1 }));
        Assert.Equal(p,b.Settings);
    }

    [Fact]
    public void CommunityReportsDoNotEnableMoreOutputs()
    {
        var packet = Reply(0xD8, new byte[28]);
        Assert.Contains("28", HaloDeviceLab.Inspect(packet));
        Assert.Contains("自动断电", HaloDeviceLab.Inspect(Reply(0xD7, 1, 1)));
        Assert.Contains("自动关机", HaloDeviceLab.Inspect(Reply(0xD3, 0, 0)));
        Assert.Contains("智能灯光", HaloDeviceLab.Inspect(Reply(0x84, 5, 1)));
        Assert.Contains("提示音", HaloDeviceLab.Inspect(Reply(0x86, 14, 1, 1)));
        Assert.Contains("040000500100", HaloDeviceLab.Inspect(Reply(0xF2, 4, 0, 0, 80, 1, 0)));
        Assert.Contains("无效", HaloDeviceLab.Inspect(Reply(0xF2, 4, 0, 0, 80, 1)));
        Assert.Contains("校时", HaloDeviceLab.Inspect(Reply(0x77,1)));
        Assert.Contains("无效", HaloDeviceLab.Inspect(Reply(0x77,0)));
        Assert.Contains("隔离", HaloDeviceLab.Inspect(Reply(0x6A, [0x20, .. new byte[43]])));
        Assert.Contains("长度", HaloDeviceLab.Inspect(packet.AsSpan(0,63)));
        packet[6] = 1;
        Assert.Contains("校验失败", HaloDeviceLab.Inspect(packet));
        packet[4] = 1;
        Assert.Contains("长度", HaloDeviceLab.Inspect(packet));
        Assert.Contains("不是设备回包", HaloDeviceLab.Inspect(HaloAudioState.Query(true)));
        foreach (byte cmd in new byte[]{0xD8,0x77,0x67,0xD5,0x66})
        {
            var data=Reply(cmd,1);
            Assert.False(HaloCapabilities.AllowsOutput(data));
            data[0]=0x2E; data[1]=0xAA; data[2]=0xED;
            Assert.False(HaloCapabilities.AllowsOutput(data));
        }
    }

    [Fact]
    public void SdkChecksAreSeparatedFromUnconfirmedCategories()
    {
        var speaker = new HaloVirtualSpeaker();
        Assert.Equal(HaloDeviceLab.SceneCount, HaloDeviceLab.Scenes.Length);
        for (int scene=0; scene<HaloDeviceLab.SceneCount; scene++)
        {
            Assert.True(speaker.Lab.Apply(speaker.Lab.Settings with { Scene = scene }));
            var message = speaker.Lab.Check(speaker);
            Assert.Contains(scene < 15 ? "SDK 格式通过" : "仅示意", message);
            Assert.Contains("固件版本未知", message);
        }
    }
}
