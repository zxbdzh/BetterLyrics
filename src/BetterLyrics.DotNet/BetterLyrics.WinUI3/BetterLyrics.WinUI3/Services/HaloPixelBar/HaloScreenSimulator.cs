using BetterLyrics.Core.Models.Settings;
using System;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal enum HaloPreviewScene { Day, Night, Progress, Reminder, Lyrics }

public sealed record HaloScreenFrame(string Text, Protocol.Layout Layout)
{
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
    private readonly long _start;
    private const int DemoDuration = 11000;
    private long _cycle;
    public HaloClockHome Home => _display.Home;

    public HaloScreenSimulator(HaloPixelBarSettings settings, HaloClockSettings clock, string[] phrases,
        HaloPreviewScene scene, long now)
    {
        _clock = clock;
        _scene = scene;
        _start = now;
        _engine = new DisplayEngine(_screen, settings);
        _display = new HaloPlaybackDisplay(_engine, settings);
        Home.Computer = (18, 62);
        Home.SetPhrases(phrases);
        if (scene == HaloPreviewScene.Reminder) Home.SetPending(2, 10000);
        if (scene != HaloPreviewScene.Lyrics) return;

        _display.SetSong(new() { Title = "夜航", DurationMs = DemoDuration });
        _display.SetLyrics(new([
            new() { PrimaryText = "风把晚霞吹向海面", StartMs = 3000 },
            new() { PrimaryText = "灯塔在远方亮起", StartMs = 7000 }
        ]));
    }

    public HaloScreenFrame Render(DateTime local, long now)
    {
        var elapsed = now - _start;
        if (_scene == HaloPreviewScene.Lyrics)
        {
            // 循环到开头必须取消上一句尚未完成的逐字或滚动回调。
            if (_cycle != elapsed / DemoDuration) _display.Reset();
            _cycle = elapsed / DemoDuration;
            _display.Update(elapsed % DemoDuration, now, true, localTime: local);
        }
        else if (_scene is HaloPreviewScene.Day or HaloPreviewScene.Night && _clock.IsValid)
        {
            var night = _scene == HaloPreviewScene.Night;
            var theme = night ? _clock.Night : _clock.Day;
            if (!ReferenceEquals(_clock.At(local.TimeOfDay), theme))
                local = local.Date + (night ? _clock.NightStart : _clock.DayStart);
            _display.ShowHome(theme, local, now);
        }
        else
        {
            var text = _scene switch
            {
                HaloPreviewScene.Progress => HaloClockHome.Progress(local, 135000 + elapsed % 135000 / 5000 * 5000, 270000),
                HaloPreviewScene.Reminder => Home.Notice(local, 0, true, 5000) ?? "—",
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
                _state = new(packet[11], packet[12], packet[13]);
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
