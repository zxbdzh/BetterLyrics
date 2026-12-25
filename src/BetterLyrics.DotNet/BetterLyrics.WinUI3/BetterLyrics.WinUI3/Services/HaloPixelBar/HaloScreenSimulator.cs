using BetterLyrics.Core.Models.Lyrics;
using BetterLyrics.Core.Models.Settings;
using System;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloPreviewScene { Day, Night, Progress, Reminder, Lyrics, Herdr, Desk, Spectrum, Animation, Pet, Strip, Speaker, LightLab, PixelClock }

public sealed record HaloScreenFrame(string Text, Protocol.Layout Layout)
{
    internal BetterLyrics.Core.Models.Domain.AppColor? Tint { get; init; }
    internal HaloPixels? Pixels { get; init; }
    internal const int CellWidth = 8, Width = Protocol.LineCells * CellWidth, Height = 32;
    internal int Cells => Protocol.DisplayWidth(Text);
    private int FreeWidth => Math.Max(0, Width - Cells * CellWidth);
    internal int Left => Layout switch
    {
        Protocol.Layout.Right => FreeWidth,
        Protocol.Layout.Center => FreeWidth / 2,
        _ => 0
    };
}

// 预览使用独立的播放状态和内存屏。只读歌词偏好，既不注册播放器，也没有真实设备的引用。
internal sealed class HaloScreenSimulator : IDisposable
{
    private readonly Screen _screen = new();
    private readonly DisplayEngine _engine;
    private readonly HaloPlaybackDisplay _display;
    private readonly HaloClockSettings _clock;
    private readonly HaloPreviewScene _scene;
    private readonly HaloPixelBarSettings _source;
    private readonly HaloPixelBarSettings _demo = new();
    private long _start;
    private long? _pausedAt;
    private long _cycle;
    private bool _restartLine;
    public const int DemoDurationMs = 34000;
    public int LengthMs { get; } = DemoDurationMs;
    public int PositionMs { get; private set; }
    public bool IsPaused => _pausedAt.HasValue;
    public bool ShowingHome => _display.ShowingHome;
    public bool FreeForArt => !IsPaused && _scene == HaloPreviewScene.Lyrics && _display.FreeForArt;
    public int HoldSecondsLeft { get; private set; }
    public HaloClockHome Home => _display.Home;
    internal HaloBoard Board => _display.Board;

    internal void NextPage(long now, bool previous)
    {
        if (Board.Active != null) Board.Run(HaloClockAction.Next, previous);
        else Home.Next(now, previous);
    }

    // 预览只需一份固定读数，由正式轮播逻辑决定顺序和分屏，不读取日历、外设或性能计数器。
    internal static readonly HaloDeskPages ExampleDesk = new(null, "晴 26°C", "纪念日-7天", "开机 3h20", "电量 85%",
        "15:00 示例项目会", "3h 降水 20%",
        [
            new(HaloMeter.Network, "下 128.5M 上12.4M/s"), new(HaloMeter.Disk, "读 256.2M 写28.5M/s"),
            new(HaloMeter.Gpu, "GPU 28%"), new(HaloMeter.Memory, "显存 2.4G"), new(HaloMeter.Fps, "FPS 60"),
            new(HaloMeter.CpuTemperature, "CPU温度 52°C"), new(HaloMeter.GpuTemperature, "GPU温度 60°C"),
            new(HaloMeter.Controller, "XInput1 充足"), new(HaloMeter.Battery, "耳机1 83%")
        ], Range: "18~26°C");

    public HaloScreenSimulator(HaloPixelBarSettings settings, HaloClockSettings clock, string[] phrases,
        HaloPreviewScene scene, long now, HaloRehearsal? rehearsal = null)
    {
        _clock = clock;
        _scene = scene;
        _start = now;
        _source = settings;
        // 暂停后预览当前时段的时钟草稿，不更改真实的启用状态，也不模拟固件内置时钟。
        _demo.ClockHome = clock.IsValid ? clock with { Enabled = true } : new();
        _engine = new DisplayEngine(_screen, _demo);
        _display = new HaloPlaybackDisplay(_engine, _demo);
        Home.Computer = (18, 62);
        Home.SetPhrases(phrases);
        if (scene == HaloPreviewScene.Reminder) Home.SetPending(2, 10000);
        if (scene != HaloPreviewScene.Lyrics) return;

        _demo.PropertyChanged += (_, args) =>
        {
            // 暂停中调秒数不能重置已等待的时间；其他偏好在下一帧按原进度重排。
            if (args.PropertyName != nameof(HaloPixelBarSettings.PauseReturnSeconds)) _restartLine = true;
        };
        if (rehearsal != null)
        {
            LengthMs = rehearsal.Duration;
            _display.SetSong(rehearsal.Song);
            _display.SetLyrics(rehearsal.Data);
            return;
        }
        _display.SetSong(new() { Title = "夜航", DurationMs = DemoDurationMs });
        var timed = new LyricsLine
        {
            PrimaryText = "沿着星光出发", SecondaryText = "Follow the stars", TertiaryText = "yan zhe xing guang chu fa",
            StartMs = 11000, AgentId = "A", IsPrimaryHasRealSyllableInfo = true,
            PrimarySyllables = [
                new() { Text = "沿着", StartIndex = 0, StartMs = 11000, EndMs = 11800 },
                new() { Text = "星光", StartIndex = 2, StartMs = 11800, EndMs = 13000 },
                new() { Text = "出发", StartIndex = 4, StartMs = 13000, EndMs = 14000 }
            ]
        };
        timed.RebuildPrimaryChars();
        _display.SetLyrics(new([
            new() { PrimaryText = "风把晚霞吹向海面", SecondaryText = "Wind over the sea",
                TertiaryText = "feng ba wan xia chui xiang hai mian", StartMs = 3000 },
            new() { PrimaryText = "灯塔在远方亮起", SecondaryText = "A distant beacon glows",
                TertiaryText = "deng ta zai yuan fang liang qi", StartMs = 7000 },
            timed,
            new() { PrimaryText = "等你靠岸", SecondaryText = "Till you reach shore", TertiaryText = "deng ni kao an",
                StartMs = 14000, SourceEndMs = 17000, AgentId = "B" },
            new() { PrimaryText = "一起回家", SecondaryText = "Home together", TertiaryText = "yi qi hui jia",
                StartMs = 23000, AgentId = "group" },
            new() { PrimaryText = "当潮声漫过这座小城我们还会记得那片海", SecondaryText = "The sea stays with us as the tide rolls through town",
                TertiaryText = "dang chao sheng man guo zhe zuo xiao cheng", StartMs = 26000 }
        ]));
    }

    internal (int Start, int End)? FindClip(int scene, int clip)
    {
        SyncPreferences();
        return _display.FindClip(scene, clip, LengthMs);
    }

    // 试调的时间来自独立时间轴。定格不等于暂停，拖动和对比也不改变真实播放进度。
    internal HaloScreenFrame RenderAt(DateTime local, long now, int position, int? pausedFor = null)
    {
        SyncPreferences();
        _demo.ClockHome = _clock;
        if (_restartLine || position < PositionMs || Math.Abs(position - PositionMs) > 1500) Board.Seek();
        if (_restartLine || position < PositionMs || pausedFor != null) _display.Reset();
        _restartLine = false;
        PositionMs = position;
        long at = now - (pausedFor ?? 0);
        _display.Update(position, at, true, localTime: local);
        if (pausedFor.HasValue)
        {
            _display.Update(position, at, false, localTime: local);
            _display.Update(position, now, false, localTime: local);
        }
        return _screen.Frame;
    }

    private void SyncPreferences()
    {
        _demo.PauseReturnSeconds = _source.PauseReturnSeconds;
        _demo.ScreenFollowPlayback = _source.ScreenFollowPlayback;
        _demo.LyricMode = _source.LyricMode;
        _demo.TextAlignment = _source.TextAlignment;
        _demo.DuetAlignment = _source.DuetAlignment;
        _demo.ShowCountdown = _source.ShowCountdown;
        _demo.Typewriter = _source.Typewriter;
        _demo.TypewriterSpeed = _source.TypewriterSpeed;
        _demo.TypewriterSync = _source.TypewriterSync;
        _demo.LatencyCompMs = _source.LatencyCompMs;
        _demo.SyncOffsetMs = _source.SyncOffsetMs;
        _demo.AutoScroll = _source.AutoScroll;
        _demo.ScrollThreshold = _source.ScrollThreshold;
        _demo.AlternateSplit = _source.AlternateSplit;
        _demo.AlternateInterval = _source.AlternateInterval;
    }

    public void TogglePause(long now)
    {
        if (_scene != HaloPreviewScene.Lyrics) return;
        if (_pausedAt is long paused)
        {
            _start += now - paused;
            _pausedAt = null;
            _restartLine = true;
        }
        else _pausedAt = now;
    }

    public void Seek(int positionMs, long now)
    {
        if (_scene != HaloPreviewScene.Lyrics) return;
        // 暂停拖动只改续播位置，不能让正在保留的词或已返回的时钟重新播放。
        _start = (_pausedAt ?? now) - Math.Clamp(positionMs, 0, LengthMs - 1);
        _restartLine = true;
    }

    public int NoticeExample { get; set; }
    public int PixelFace { get; set; }
    private string TryReminder(DateTime local)
    {
        // 每次都用模拟器自己的新等待，不读取或消费服务中的事件。
        Home.SetPending(0, 0);
        Home.SetPending(2, NoticeExample == 3 ? 1500 : 8000);
        var gap = NoticeExample switch { 1 => 3000, 2 => 1750, 4 => 6000, _ => 5000 };
        return Home.Notice(local, 0, true, gap) ?? HaloClockHome.Progress(local, 17000, DemoDurationMs);
    }

    public int? LiveCount { get; private set; }

    public void UpdateHerdr(HaloWaitSnapshot? snapshot, long utc)
    {
        // 用户主动选择实时预览时保留有效数量。此处不消费音响的单次提醒。
        LiveCount = _scene == HaloPreviewScene.Herdr && snapshot?.Fresh(utc) == true ? snapshot.Count : null;
    }

    public HaloScreenFrame Render(DateTime local, long now)
    {
        if (_scene == HaloPreviewScene.PixelClock)
        {
            var clock = _clock.IsValid ? _clock : new HaloClockSettings();
            return HaloPixelClock.Draw(local, PixelFace, ReferenceEquals(clock.At(local.TimeOfDay), clock.Night));
        }
        var elapsed = Math.Max(0, (_pausedAt ?? now) - _start);
        if (_scene == HaloPreviewScene.Lyrics)
        {
            SyncPreferences();
            PositionMs = (int)(elapsed % LengthMs);
            if (!IsPaused && (_restartLine || _cycle != elapsed / LengthMs))
            {
                _display.Reset();
                Board.Seek();
                _restartLine = false;
            }
            _cycle = elapsed / LengthMs;
            _display.Update(PositionMs, now, !IsPaused, localTime: local);
            HoldSecondsLeft = _pausedAt is long since && !ShowingHome
                ? Math.Max(0, _demo.PauseReturnSeconds - (int)((now - since) / 1000)) : 0;
        }
        else if (_scene == HaloPreviewScene.Desk)
        {
            bool sample = Home.Desk.Template == 1 || Home.Desk.Template == 3 && Home.Desk.Pair?.UsesComputer == true;
            _display.ShowHome(new(Computer: sample) { Desk = true }, local, now);
        }
        else if (_scene is HaloPreviewScene.Day or HaloPreviewScene.Night && _clock.IsValid)
        {
            var night = _scene == HaloPreviewScene.Night;
            var theme = night ? _clock.Night : _clock.Day;
            if (!Board.LivePreview && !ReferenceEquals(_clock.At(local.TimeOfDay), theme))
                local = local.Date + (night ? _clock.NightStart : _clock.DayStart);
            Board.StartFrame(!night);
            _display.ShowHome(theme, local, now, dayPeriod: !night);
        }
        else
        {
            var text = _scene switch
            {
                HaloPreviewScene.Progress => HaloClockHome.Progress(local, 135000 + elapsed % 135000 / 1000 * 1000, 270000),
                HaloPreviewScene.Reminder => TryReminder(local),
                HaloPreviewScene.Herdr => HaloClockHome.Reminder(local, LiveCount),
                _ => "—"
            };
            _display.ShowCaption(text, Protocol.Layout.Left);
        }
        return _screen.Frame;
    }

    public void Dispose() => _engine.Dispose();

    private sealed class Screen : IHaloPixelBarDevice
    {
        private Protocol.ScreenState _state = new(1, 0, 0);
        public volatile HaloScreenFrame Frame = new("", Protocol.Layout.Left);
        public bool IsConnected => true;
        public bool Open() => true;
        public Protocol.ScreenState? ReadScreen() => _state;

        public bool Write(byte[] packet)
        {
            if (packet[3] == 0xef)
            {
                _state = new(packet[11], packet[12], packet[13]);
                if (_state.Mode == 1) Frame = new("—", Protocol.Layout.Center);
            }
            else if (packet[3] == 0xe8)
            {
                // 布局和文字分两包发出，收齐再一次发布，避免旧文字先跳到新位置。
                var layout = _state.Style switch
                {
                    0 => Protocol.Layout.Left,
                    2 => Protocol.Layout.Right,
                    _ => Protocol.Layout.Center
                };
                Frame = new(Encoding.UTF8.GetString(packet, 8, packet[7]), layout);
            }
            return true;
        }

        public byte[]? ReadAmbientLight(out object? connectionId) { connectionId = null; return null; }
        public bool? Write(byte[] packet, object connectionId, Func<bool> canWrite) => null;
        public void Dispose() { }
    }
}
