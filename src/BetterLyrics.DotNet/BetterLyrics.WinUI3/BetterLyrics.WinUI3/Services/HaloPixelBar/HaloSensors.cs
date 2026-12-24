using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
#if WINDOWS
using System.Management;
using System.Runtime.InteropServices;
using Windows.Devices.Enumeration;
#endif

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 顺序只存类别，不把设备信息或本次会话的外设编号写入偏好。
internal enum HaloMeter { Network, Disk, Gpu, Memory, Fps, CpuTemperature, GpuTemperature, Controller, Battery }

// 合页和固定页按类别识别读数，外设再以会话内的编号区分。
internal readonly record struct HaloReading(HaloMeter Meter, string Page)
{
    public (HaloMeter, string?) Key => (Meter, Meter is HaloMeter.Controller or HaloMeter.Battery ? Page.Split(' ')[0] : null);
}

internal sealed record HaloMeterPlan(string Order = "012345678", int Hidden = 0)
{
    internal static readonly string[] Labels = ["网络上下行", "磁盘读写", "GPU 占用", "专用显存", "游戏帧率", "CPU 温度", "GPU 温度", "XInput 手柄", "系统外设电量"];
    public bool Valid() => Order?.Length == Labels.Length && Order.Order().SequenceEqual("012345678") && Hidden is >= 0 and < 512;
    public bool Includes(HaloMeter meter) => (Hidden & (1 << (int)meter)) == 0;
    public HaloMeterPlan Change(int index, string action, out int selected)
    {
        selected = index;
        if (action == "Reset") { selected = 0; return new(); }
        if ((uint)index >= Order.Length) return this;
        if (action == "Hide") return this with { Hidden = Hidden ^ (1 << (Order[index] - '0')) };
        selected = Math.Clamp(index + (action == "Up" ? -1 : 1), 0, Order.Length - 1);
        var order = Order.ToCharArray();
        (order[index], order[selected]) = (order[selected], order[index]);
        return this with { Order = new string(order) };
    }

    public HaloReading[] Arrange(IEnumerable<(HaloMeter Meter, string Page)> readings) => readings
        .Where(r => Includes(r.Meter) && Protocol.DisplayWidth(r.Page) <= 22)
        .OrderBy(r => Order.IndexOf((char)('0' + (int)r.Meter)))
        .Select(r => new HaloReading(r.Meter, r.Page)).ToArray();
}

// 使用 Windows 已有的只读数据源。没有提供方的项目不返回 0，也不安装驱动。
internal sealed class HaloSensors
{
    internal static string Rate(double bytes) => bytes switch
    {
        >= 1073741824 => $"{Math.Min(999, bytes / 1073741824):0.#}G",
        >= 1048576 => $"{bytes / 1048576:0.#}M",
        _ => $"{bytes / 1024:0}K"
    };

    // 12 小时制加月日至少占 14 格，两个速率连同标签和单位最多占 18 格。
    internal static string Throughput(bool disk, double first, double second)
    {
        static string Short(double bytes)
        {
            var value = Rate(bytes);
            if (Protocol.DisplayWidth(value) <= 5) return value;
            var divisor = value[^1] == 'G' ? 1073741824d : 1048576d;
            return $"{bytes / divisor:0}{value[^1]}";
        }
        return disk ? $"读 {Short(first)} 写{Short(second)}/s" : $"下 {Short(first)} 上{Short(second)}/s";
    }

    internal static string? Power(string type, int? level, bool charging) => level is >= 0 and <= 100
        ? $"{type} {level}%{(charging ? " 充电" : "")}" : null;

    // 使用设备容器的标准电量与充电字段，部分蓝牙设备只提供旧的百分比属性。
    internal static string? Peripheral(IEnumerable<string> categories, object? battery, object? legacy, object? charging)
    {
        var ids = string.Join(' ', categories).ToLowerInvariant();
        string? type = ids.Contains("mouse") ? "鼠标" : ids.Contains("keyboard") ? "键盘" :
            ids.Contains("headset") || ids.Contains("headphone") ? "耳机" :
            ids.Contains("gamepad") || ids.Contains("gamingcontroller") ? "手柄" : null;
        int? percent = battery is byte b && b <= 100 ? b : legacy as byte?;
        return type == null ? null : Power(type, percent, charging is true or (byte)1);
    }

    // 同类设备重排或断开时也不复用编号。设备容器标识仅在本次进程的采集器内使用。
    private readonly Dictionary<(string Type, string Id), int> _numbers = [];
    internal string Numbered(string id, string page)
    {
        int space = page.IndexOf(' ');
        var type = page[..space];
        if (!_numbers.TryGetValue((type, id), out int number))
        {
            number = _numbers.Keys.Count(item => item.Type == type) + 1;
            _numbers.Add((type, id), number);
        }
        return type + number + page[space..];
    }

    // 读请求只允许一个在途；即使 WMI 提供方不响应也不会不断创建后台任务。
    private Task? _reading;
    private CancellationTokenSource? _cancel;
    private HaloReading[] _collected = [];
    private long _next, _expires;
    private (bool Hardware, bool Peripheral, bool Game, HaloMeterPlan? Plan) _mode;
    private HaloReading[] _last = [];
    private int _generation, _issued;
    public void Reset()
    {
        Interlocked.Increment(ref _generation);
        _cancel?.Cancel();
        _cancel?.Dispose();
        _cancel = null;
        _last = [];
        _next = _expires = 0;
    }

    // 设置页只查看尚未过期的结果，不因打开权限面板而启动采集。
    internal HaloReading[] Recent(long now) => now < _expires ? _last : [];

    public HaloReading[] Sample(long now, HaloDeskOptions options)
    {
        var mode = (options.Hardware, options.Peripherals, options.Game, options.MeterPlan);
        if (_mode != mode) { Reset(); _mode = mode; }
        if (!mode.Hardware && !mode.Peripherals && !mode.Game) return [];
        if (_reading is { IsCompleted: true } done)
        {
            _reading = null;
            _cancel?.Dispose();
            _cancel = null;
            if (_issued == _generation && now <= _next + 5000)
            {
                _last = done.IsCompletedSuccessfully ? _collected : [];
                _expires = now + 35000;
            }
            _collected = [];
            _ = done.Exception;
        }
        if (now >= _next && _reading == null)
        {
            _next = now + 15000;
            _issued = _generation;
            int generation = _issued;
            _cancel = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var token = _cancel.Token;
            _reading = Task.Run(async () =>
            {
                // 只有一个采集任务，主线程在它完成后才读取结果。旧任务不能发起下一项查询。
                _collected = await ReadAsync(options, generation, token).ConfigureAwait(false);
            });
        }
        return Recent(now);
    }

#if WINDOWS
    private bool Current(int generation) => generation == Volatile.Read(ref _generation);
    private void Rows(int generation, string ns, string query, Action<ManagementBaseObject> process)
    {
        if (!Current(generation)) return;
        try
        {
            using var search = new ManagementObjectSearcher(ns, query, new System.Management.EnumerationOptions
                { ReturnImmediately = true, Timeout = TimeSpan.FromSeconds(2), Rewindable = false });
            if (!Current(generation)) return;
            using var results = search.Get();
            using var rows = results.GetEnumerator();
            while (Current(generation) && rows.MoveNext())
            {
                using var item = rows.Current;
                if (!Current(generation)) return;
                process(item);
            }
        }
        catch (Exception) { /* 计数器不存在、第三方监视程序未运行或权限不足 */ }
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetBatteryInformation(uint index, byte type, out ushort battery);

    private async Task<HaloReading[]> ReadAsync(HaloDeskOptions options, int generation, CancellationToken token)
    {
        List<(HaloMeter, string)> pages = [];
        var plan = options.MeterPlan ?? new HaloMeterPlan();
        bool Want(HaloMeter meter) => plan.Includes(meter);
        const string system = @"root\cimv2";
        if (options.Hardware && Want(HaloMeter.Network))
        {
            double down = 0, up = 0;
            bool seen = false;
            Rows(generation, system, "SELECT BytesReceivedPersec, BytesSentPersec FROM Win32_PerfFormattedData_Tcpip_NetworkInterface", r =>
            {
                if (r["BytesReceivedPersec"] == null || r["BytesSentPersec"] == null) return;
                down += Convert.ToDouble(r["BytesReceivedPersec"]);
                up += Convert.ToDouble(r["BytesSentPersec"]);
                seen = true;
            });
            if (seen) pages.Add((HaloMeter.Network, Throughput(false, down, up)));
        }
        if (options.Hardware && Want(HaloMeter.Disk))
        {
            Rows(generation, system, "SELECT DiskReadBytesPersec, DiskWriteBytesPersec FROM Win32_PerfFormattedData_PerfDisk_PhysicalDisk WHERE Name='_Total'", r =>
            {
                if (r["DiskReadBytesPersec"] != null && r["DiskWriteBytesPersec"] != null)
                    pages.Add((HaloMeter.Disk, Throughput(true, Convert.ToDouble(r["DiskReadBytesPersec"]), Convert.ToDouble(r["DiskWriteBytesPersec"]))));
            });
        }
        if (options.Hardware && Want(HaloMeter.Gpu))
        {
            // 按物理引擎合并进程，取最忙的引擎；不能直接累加不同引擎的百分比。
            Dictionary<string, double> engines = [];
            Rows(generation, system, "SELECT Name, UtilizationPercentage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUEngine", r =>
            {
                var name = r["Name"] as string;
                int i = name?.IndexOf("_luid_", StringComparison.Ordinal) ?? -1;
                if (i < 0 || r["UtilizationPercentage"] == null) return;
                string key = name![i..];
                engines[key] = engines.GetValueOrDefault(key) + Convert.ToDouble(r["UtilizationPercentage"]);
            });
            if (engines.Count > 0) pages.Add((HaloMeter.Gpu, $"GPU {Math.Clamp(engines.Values.Max(), 0, 100):0}%"));
        }
        if (options.Hardware && Want(HaloMeter.Memory))
        {
            double? memory = null;
            Rows(generation, system, "SELECT DedicatedUsage FROM Win32_PerfFormattedData_GPUPerformanceCounters_GPUAdapterMemory", r =>
            {
                if (r["DedicatedUsage"] != null) memory = (memory ?? 0) + Convert.ToDouble(r["DedicatedUsage"]);
            });
            if (memory is double m) pages.Add((HaloMeter.Memory, "显存 " + Rate(m)));
        }
        var fps = options.Game && Want(HaloMeter.Fps);
        var cpuTemp = options.Hardware && Want(HaloMeter.CpuTemperature);
        var gpuTemp = options.Hardware && Want(HaloMeter.GpuTemperature);
        if (fps || cpuTemp || gpuTemp)
        {
            Dictionary<string, double> peaks = [];
            foreach (var ns in new[] { @"root\LibreHardwareMonitor", @"root\OpenHardwareMonitor" })
            {
                string query = "SELECT Name, Identifier, SensorType, Value FROM Sensor WHERE ";
                if (fps) query += "(Identifier LIKE '%fps%' OR Name='fps' OR Name='framerate' OR Name='frame rate')";
                if (cpuTemp || gpuTemp)
                {
                    if (fps) query += " OR ";
                    var filter = cpuTemp && gpuTemp ? "(Identifier LIKE '%cpu%' OR Identifier LIKE '%gpu%')"
                        : cpuTemp ? "Identifier LIKE '%cpu%'" : "Identifier LIKE '%gpu%'";
                    query += "(SensorType='Temperature' AND " + filter + ")";
                }
                Rows(generation, ns, query, r =>
                {
                    string id = (r["Identifier"] as string ?? "").ToLowerInvariant();
                    string caption = (r["Name"] as string ?? "").ToLowerInvariant();
                    var game = fps && (id.Contains("fps") || caption is "fps" or "framerate" or "frame rate");
                    string key = gpuTemp && id.Contains("gpu") ? "GPU" : cpuTemp && id.Contains("cpu") ? "CPU" : "";
                    if (!game && (key == "" || r["SensorType"] as string != "Temperature")) return;
                    if (r["Value"] == null) return;
                    double v = Convert.ToDouble(r["Value"]);
                    if (game) { if (v is > 0 and <= 2000) peaks["FPS"] = v; }
                    else if (v is > 0 and < 150) peaks[key] = Math.Max(peaks.GetValueOrDefault(key), v);
                });
                if (peaks.Count == 3) break;
            }
            foreach (var p in peaks)
            {
                var meter = p.Key switch { "FPS" => HaloMeter.Fps, "GPU" => HaloMeter.GpuTemperature, _ => HaloMeter.CpuTemperature };
                pages.Add((meter, p.Key == "FPS" ? $"FPS {p.Value:0}" : $"{p.Key}温度 {p.Value:0}°C"));
            }
        }
        if (options.Peripherals && Want(HaloMeter.Controller))
        {
            try
            {
                for (uint i = 0; i < 4 && Current(generation); i++)
                    if (XInputGetBatteryInformation(i, 0, out ushort b) == 0 && (b & 255) is 2 or 3 && b >> 8 <= 3)
                        pages.Add((HaloMeter.Controller, $"XInput{i + 1} {(b >> 8) switch { 0 => "耗尽", 1 => "低", 2 => "中", _ => "充足" }}"));
            }
            catch (Exception) { }
        }
        if (options.Peripherals && Want(HaloMeter.Battery))
        {
            try
            {
                const string legacy = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
                const string level = "System.Devices.BatteryLife";
                const string charging = "System.Devices.ChargingState";
                const string connected = "System.Devices.Connected";
                const string category = "System.Devices.CategoryIds";
                if (!Current(generation)) return [];
                var devices = await DeviceInformation.FindAllAsync(connected + ":=System.StructuredQueryType.Boolean#True",
                    new[] { level, legacy, charging, connected, category }, DeviceInformationKind.DeviceContainer).AsTask(token).ConfigureAwait(false);
                foreach (var d in devices)
                {
                    if (!Current(generation)) return [];
                    if (!d.Properties.TryGetValue(connected, out var online) || online is not true ||
                        !d.Properties.TryGetValue(category, out var c) || c is not IEnumerable<string> categories) continue;
                    d.Properties.TryGetValue(level, out var battery);
                    d.Properties.TryGetValue(legacy, out var fallback);
                    d.Properties.TryGetValue(charging, out var state);
                    if (Peripheral(categories, battery, fallback, state) is { } page) pages.Add((HaloMeter.Battery, Numbered(d.Id, page)));
                    if (pages.Count >= 16) break;
                }
            }
            catch (Exception) { }
        }
        return plan.Arrange(pages);
    }
#else
    private static Task<HaloReading[]> ReadAsync(HaloDeskOptions options, int generation, CancellationToken token) => Task.FromResult(Array.Empty<HaloReading>());
#endif
}
