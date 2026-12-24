using BetterLyrics.Core.Models.Settings;
using System;
using System.Collections.Generic;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloSource { None, Computer, Herdr, Hardware, External, Weather, Personal, Agenda }

internal sealed record HaloSourceUse(HaloScene Scene, HaloLayoutEdit Slot)
{
    internal HaloSource Source => HaloLayout.Source(Slot.Item.Part);
}

internal static partial class HaloLayout
{
    internal static HaloSource Source(HaloPart part) => part switch
    {
        HaloPart.Cpu or HaloPart.Memory => HaloSource.Computer,
        HaloPart.Waiting or HaloPart.Phase => HaloSource.Herdr,
        HaloPart.Uptime or HaloPart.Battery or >= HaloPart.Network and <= HaloPart.PeripheralBattery => HaloSource.Hardware,
        HaloPart.External => HaloSource.External,
        HaloPart.Weather or HaloPart.Range or HaloPart.Rain => HaloSource.Weather,
        HaloPart.Event or HaloPart.Phrase => HaloSource.Personal,
        HaloPart.Agenda => HaloSource.Agenda,
        _ => HaloSource.None
    };

    // 统计配置而非当前帧：轮播中没显示的成员也要算，旧时钟按原选择投影，不写回布局。
    internal static IEnumerable<HaloSourceUse> Sources(HaloLayouts layouts, HaloClockSettings clock)
    {
        foreach (var scene in Enum.GetValues<HaloScene>())
        {
            var row = layouts.Get(scene) ?? Default(scene, clock);
            for (int column = 0; column < row.Columns.Length; column++)
            for (int item = 0; item < row.Columns[column].Items.Length; item++)
                if (Source(row.Columns[column].Items[item].Part) != HaloSource.None)
                    yield return new(scene, new(row, column, item));
        }
    }

    // 预览只有样例。这里只判断配置前提，不能拿样例、文件名或开关作为读数正常的证明。
    internal static string? MissingSource(HaloItem item, HaloDeskOptions desk, bool sharePhase, string phrases, int meetings) => item.Part switch
    {
        HaloPart.Phase when !sharePhase => "未开启任务阶段",
        HaloPart.Uptime when !desk.Uptime => "未允许：开机时长",
        HaloPart.Battery when !desk.Battery => "未允许：电脑电量",
        HaloPart.Weather or HaloPart.Range or HaloPart.Rain when desk.Place == null => "未选择城市",
        HaloPart.Range when !desk.TemperatureRange => "未开启今日高低温",
        HaloPart.Rain when !desk.Rain => "未开启降水概率",
        HaloPart.Event when desk.Anniversary == null => "未设置纪念日",
        HaloPart.Phrase when string.IsNullOrWhiteSpace(phrases) => "未填写短句",
        HaloPart.Agenda when meetings == 0 => "未导入日程",
        HaloPart.External when item.Path == null => "未绑定 JSON",
        >= HaloPart.Network and <= HaloPart.PeripheralBattery when !desk.Allows((HaloMeter)(item.Part - HaloPart.Network))
            => $"未允许：{Label(item.Part)}",
        _ => null
    };
}
