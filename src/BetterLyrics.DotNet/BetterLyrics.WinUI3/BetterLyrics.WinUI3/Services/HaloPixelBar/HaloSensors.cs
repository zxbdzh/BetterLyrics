using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
#if WINDOWS
using System.Management;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
#endif

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 使用 Windows 已有的只读数据源。没有提供方的项目不返回 0，也不安装驱动。
internal sealed class HaloSensors
{
    internal static string Rate(double bytes) => bytes switch
    {
        >= 1073741824 => $"{Math.Min(999, bytes / 1073741824):0.#}G",
        >= 1048576 => $"{bytes / 1048576:0.#}M",
        _ => $"{bytes / 1024:0}K"
    };

    internal static string? Power(string type, int? level, bool charging) => level is >= 0 and <= 100
        ? $"{type} {level}%{(charging ? " 充电" : "")}" : null;

    // 读请求只允许一个在途；即使 WMI 提供方不响应也不会不断创建后台任务。
    private Task<string[]>? _reading;
    private long _next, _expires;
    private (bool Hardware, bool Peripheral, bool Game) _mode;
    private string[] _last = [];
    private int _generation, _issued;
    public void Reset()
    {
        _generation++;
        _last = [];
        _next = _expires = 0;
    }

    public string[] Sample(long now, HaloDeskOptions options)
    {
        var mode = (options.Hardware, options.Peripherals, options.Game);
        if (_mode != mode) { Reset(); _mode = mode; }
        if (!mode.Hardware && !mode.Peripherals && !mode.Game) return [];
        if (_reading is { IsCompleted: true } done)
        {
            _reading = null;
            if (_issued == _generation && now <= _next + 5000)
            {
                _last = done.IsCompletedSuccessfully ? done.Result : [];
                _expires = now + 35000;
            }
            _ = done.Exception;
        }
        if (now >= _next && _reading == null)
        {
            _next = now + 15000;
            _issued = _generation;
            _reading = Task.Run(() => ReadAsync(options));
        }
        return now < _expires ? _last : [];
    }

#if WINDOWS
    private static void Rows(string ns, string query, Action<ManagementBaseObject> process)
    {
        try
        {
            using var search = new ManagementObjectSearcher(ns, query, new System.Management.EnumerationOptions
                { ReturnImmediately = true, Timeout = TimeSpan.FromSeconds(2), Rewindable = false });
            using var results = search.Get();
            foreach (ManagementBaseObject item in results)
                using (item) process(item);
        }
        catch (Exception) { /* 计数器不存在、第三方监视程序未运行或权限不足 */ }
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetBatteryInformation(uint index, byte type, out ushort battery);

    private static async Task<string[]> ReadAsync(HaloDeskOptions options)
    {
        List<string> pages = [];
        const string system = @"root\cimv2";
        if (options.Hardware)
        {
            double down = 0, up = 0;
            bool seen = false;
            Rows(system, "SELECT BytesReceivedPersec, BytesSentPersec FROM Win32_PerfFormattedData_Tcpip_NetworkInterface", r =>
            {
                if (r["BytesReceivedPersec"] == null || r["BytesSentPersec"] == null) return;
                down += Convert.ToDouble(r["BytesReceivedPersec"]);
                up += Convert.ToDouble(r["BytesSentPersec"]);
                seen = true;
            });
            if (seen) pages.Add($"下 {Rate(down)} 上{Rate(up)}/s");
            Rows(system, "SELECT DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'", r =>
            {
                if (r["DiskReadBytesPersec"] != null && r["DiskWriteBytesPersec"] != null)
                    pages.Add($"读 {Rate(Convert.ToDouble(r["DiskReadBytesPersec"]))} 写{Rate(Convert.ToDouble(r["DiskWriteBytesPersec"]))}/s");
            });
            // 按物理引擎合并进程，取最忙的引擎；不能直接累加不同引擎的百分比。
            Dictionary<string, double> engines = [];
            Rows(system, "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine", r =>
            {
                var name = r["Name"] as string;
                int i = name?.IndexOf("_luid_", StringComparison.Ordinal) ?? -1;
                if (i < 0 || r["UtilizationPercentage"] == null) return;
                string key = name![i..];
                engines[key] = engines.GetValueOrDefault(key) + Convert.ToDouble(r["UtilizationPercentage"]);
            });
            if (engines.Count > 0) pages.Add($"GPU {Math.Clamp(engines.Values.Max(), 0, 100):0}%");
            double? memory = null;
            Rows(system, "SELECT DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory", r =>
            {
                if (r["DedicatedUsage"] != null) memory = (memory ?? 0) + Convert.ToDouble(r["DedicatedUsage"]);
            });
            if (memory is double m) pages.Add("显存 " + Rate(m));
        }
        if (options.Hardware || options.Game)
        {
            Dictionary<string, double> peaks = [];
            foreach (var ns in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
            {
                Rows(ns, "SELECT Name, Identifier, SensorType, Value FROM Sensor", r =>
                {
                    string id = (r["Identifier"] as string ?? "").ToLowerInvariant();
                    if (r["Value"] == null) return;
                    double v = Convert.ToDouble(r["Value"]);
                    string caption = (r["Name"] as string ?? "").ToLowerInvariant();
                    if (options.Game && (id.Contains("fps") || caption is "fps" or "framerate" or "frame rate") && v is > 0 and <= 2000) peaks["FPS"] = v;
                    if (!options.Hardware || r["SensorType"] as string != "Temperature" || v is not (> 0 and < 150)) return;
                    string key = id.Contains("gpu") ? "GPU" : id.Contains("cpu") ? "CPU" : "";
                    if (key != "") peaks[key] = Math.Max(peaks.GetValueOrDefault(key), v);
                });
                if (peaks.Count == 3) break;
            }
            foreach (var p in peaks) pages.Add(p.Key == "FPS" ? $"FPS {p.Value:0}" : $"{p.Key}温度 {p.Value:0}°C");
        }
        if (options.Peripherals)
        {
            try
            {
                for (uint i = 0; i < 4; i++)
                    if (XInputGetBatteryInformation(i, 0, out ushort b) == 0 && (b & 255) is 2 or 3 && b >> 8 <= 3)
                        pages.Add($"手柄{i + 1} {(b >> 8) switch { 0 => "耗尽", 1 => "低", 2 => "中", _ => "充足" }}");
            }
            catch (Exception) { }
            try
            {
                const string level = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
                const string connected = "System.Devices.Connected";
                const string category = "System.Devices.CategoryIds";
                var devices = await DeviceInformation.FindAllAsync("System.Devices.Connected:=System.StructuredQueryType.Boolean#True",
                    new[] { level, connected, category }, DeviceInformationKind.DeviceContainer);
                foreach (var d in devices)
                {
                    if (!d.Properties.TryGetValue(level, out var v) || v is not byte percent || percent > 100 ||
                        !d.Properties.TryGetValue(category, out var c) || c is not string[] categories) continue;
                    var ids = string.Join(' ', categories).ToLowerInvariant();
                    string? type = ids.Contains("mouse") ? "鼠标" : ids.Contains("keyboard") ? "键盘" :
                        ids.Contains("headset") || ids.Contains("headphone") ? "耳机" : null;
                    if (type != null) pages.Add(Power(type, percent, false)!);
                    if (pages.Count >= 16) break;
                }
            }
            catch (Exception) { }
        }
        return pages.Where(s => Protocol.DisplayWidth(s) <= 22).ToArray();
    }
#else
    private static Task<string[]> ReadAsync(HaloDeskOptions options) => Task.FromResult(Array.Empty<string>());
#endif
}
