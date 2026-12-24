using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 游标只随实际可见的组推进。页面按组件位置和文字分段识别，不按易变的读数识别。
internal sealed class HaloLayoutPlayer
{
    private readonly record struct Page(int Item, int Part, string Text, string? Device = null)
    {
        internal bool SameSlot(Page other) => Item == other.Item && Part == other.Part && Device == other.Device;
    }
    private struct Cursor()
    {
        internal readonly List<Page> Pages = [];
        internal Page? Current;
        internal long Due;
        internal long? HiddenAt;
        internal bool Shown, Resume, Pinned, Pinnable;
        internal int Manual;

        internal void Choose(long at, double remaining, int period)
        {
            if (HiddenAt is long since)
            {
                Due += at - since;
                HiddenAt = null;
            }
            if (Pages.Count == 0)
            {
                if (!Pinned) Current = null;
                return;
            }
            int index = Current is { } old ? Pages.FindIndex(old.SameSlot) : -1;
            if (index < 0 && Pinned && Manual == 0) return;
            if (index < 0)
            {
                int next = Current is { } missing ? Pages.FindIndex(p => p.Item > missing.Item) : 0;
                index = Math.Max(0, next);
                if (Shown) Due = at + period;
            }
            else if (Resume) index = (index + 1) % Pages.Count;
            Resume = false;
            if (Manual != 0)
            {
                index = (index + Manual % Pages.Count + Pages.Count) % Pages.Count;
                Manual = 0;
                Due = at + period;
            }
            // 自然播放看实际余量。拖到某处的首帧则要定位到当时本应显示的页。
            long through = remaining >= 2000 ? at : Shown ? -1 : at - (long)Math.Ceiling(2000 - remaining);
            if (!Pinned && through >= Due)
            {
                long steps = 1 + (through - Due) / period;
                index = (int)((index + steps) % Pages.Count);
                Due += steps * period;
            }
            Current = Pages[index];
        }

        internal string? Visible()
        {
            if (Current is not { } current) return null;
            foreach (var p in Pages)
                if (p.SameSlot(current)) return p.Text;
            return null;
        }
    }

    private Cursor[] _columns = [];
    private Cursor[] _next = [];
    private long _last;
    private int _cover = -1;

    internal void Pause(long at)
    {
        foreach (ref var state in _columns.AsSpan()) state.HiddenAt ??= at;
    }
    public bool WaitingVisible { get; private set; }

    // 当前页可能是长文本的后半段，也可能跳过了没有读数的项。编辑器按实际帧选中组件。
    internal int? VisibleItem(int column) =>
        _cover != -2 && _cover != column && (uint)column < _columns.Length && _columns[column].Visible() != null
            ? _columns[column].Current?.Item : null;

    public bool CanAdvance(int column) => _cover != -2 && _cover != column && (uint)column < _columns.Length && _columns[column].Pages.Count > 1;
    public bool CanPin(int column) => CanAdvance(column) && _columns[column] is { Pinnable: true, Pinned: false };
    public bool Pinned(int column) => (uint)column < _columns.Length && _columns[column].Pinned;

    public void Pin(int column, bool pin)
    {
        if ((uint)column >= _columns.Length) return;
        ref var state = ref _columns[column];
        state.Pinned = pin;
        if (!pin) state.Due = _last;
    }

    public void Next(int column, bool previous = false)
    {
        if (CanAdvance(column)) _columns[column].Manual += previous ? -1 : 1;
    }

    public void Restart(bool resume)
    {
        _last = 0;
        WaitingVisible = false;
        _cover = -1;
        if (!resume) { _columns = _next = []; return; }
        foreach (ref var state in _columns.AsSpan())
        {
            state.Resume = state.Shown && !state.Pinned;
            state.Shown = false;
            state.HiddenAt = null;
            state.Due = 0;
        }
    }

    public string Render(HaloRow row, long elapsedMs, double availableMs, Func<HaloItem, string?> read,
        string? notice = null, HaloReading[]? meters = null, (int Column, int Item)? preview = null)
    {
        if (elapsedMs < _last) Restart(false);
        _last = elapsedMs;
        if (_columns.Length != row.Columns.Length)
        {
            _columns = new Cursor[row.Columns.Length];
            _next = new Cursor[_columns.Length];
            for (int i = 0; i < _columns.Length; i++) _columns[i] = new();
        }
        WaitingVisible = false;
        int borrow = -1;
        for (int i = 0; i < _columns.Length; i++)
        {
            var column = row.Columns[i];
            ref var state = ref _columns[i];
            int period = (column.Seconds == 0 ? 4 : column.Seconds) * 1000;
            if (state.Due == 0) state.Due = period;
            state.Pages.Clear();
            for (int j = 0; j < column.Items.Length; j++)
            {
                var item = column.Items[j];
                if (meters != null && item.Part is HaloPart.PeripheralBattery or HaloPart.Controller)
                {
                    // 固定的是本次连接中的设备，列表顺序和读数可以变化。
                    var kind = (HaloMeter)(item.Part - HaloPart.Network);
                    foreach (var meter in meters)
                        if (meter.Meter == kind && Protocol.DisplayWidth(meter.Page) <= column.Width &&
                            Encoding.UTF8.GetByteCount(meter.Page) <= column.Width * Protocol.TextByteBudget / Protocol.LineCells)
                            state.Pages.Add(new(j, 0, meter.Page, meter.Key.Item2));
                    continue;
                }
                if (item.Part == HaloPart.Space || read(item) is not string value || string.IsNullOrWhiteSpace(value)) continue;
                AddPages(state.Pages, j, item.Part, value.Trim(), column.Width);
            }
            if (notice != null && column.Alert && Protocol.DisplayWidth(notice) <= column.Width) borrow = i;
            // 先算出本帧各列。已显示待办时只更新数量，不能以翻页前的旧画面判定提醒已送达。
            ref var next = ref _next[i];
            next = state;
            if (notice != null && next.Due <= elapsedMs && next.Current is { } was &&
                column.Items[was.Item].Part == HaloPart.Waiting && next.Visible() != null)
                next.Due = elapsedMs + period;
            next.Choose(elapsedMs, availableMs, period);
            // 仅定格试排指定成员。已在长文本的后半页时保持原页，无读数时留空。
            if (preview is { } focus && focus.Column == i && focus.Item != next.Current?.Item)
            {
                int index = next.Pages.FindIndex(page => page.Item == focus.Item);
                next.Current = index < 0 ? null : next.Pages[index];
                next.Due = elapsedMs + period;
            }
            // XInput 槽位可被其他手柄复用。手动翻到手柄时解除固定，保留本页完整停留时间。
            next.Pinnable = next.Current is { } page && column.Items[page.Item].Part != HaloPart.Controller;
            if (!next.Pinnable) next.Pinned = false;
            if (next.Current is { } current && column.Items[current.Item].Part == HaloPart.Waiting && next.Visible() != null)
                WaitingVisible = true;
        }
        if (WaitingVisible) notice = null;
        _cover = notice == null ? -1 : borrow < 0 ? -2 : borrow;
        for (int i = 0; i < _columns.Length; i++)
        {
            if (_cover == -2 || _cover == i) _columns[i].HiddenAt ??= elapsedMs;
            else _columns[i] = _next[i];
        }
        if (_cover == -2) return notice!;
        var line = new StringBuilder(Protocol.LineCells);
        for (int i = 0; i < _columns.Length; i++)
        {
            ref var state = ref _columns[i];
            var column = row.Columns[i];
            bool borrowed = notice != null && borrow == i;
            string text = borrowed ? notice! : state.Visible() ?? "";
            if (!borrowed && text.Length > 0) state.Shown = true;
            int space = column.Width - Protocol.DisplayWidth(text);
            int align = borrowed || state.Current == null ? 0 : column.Items[state.Current.Value.Item].Align;
            // 借用右列的提醒要和正常轮播的待处理数对齐，否则整行会跳半格。
            if (borrowed && HaloLayout.IsCenteredMusic(row)) align = 1;
            int before = align == 2 ? space : align == 1 ? space / 2 : 0;
            line.Append(' ', before).Append(text).Append(' ', space - before);
        }
        return line.ToString().TrimEnd();
    }

    private static void AddPages(List<Page> pages, int index, HaloPart part, string value, int width)
    {
        // 按列宽分摊额外 UTF-8 字节，避免前列变化截掉后列。含单位的读数绝不截成另一数值。
        int bytes = width * Protocol.TextByteBudget / Protocol.LineCells;
        bool Fits(string text) => Protocol.DisplayWidth(text) <= width && Encoding.UTF8.GetByteCount(text) <= bytes;
        // 时长带小时位时，整组进度可能放不下。保留完整的已播时间，不挤占下一列。
        if (part == HaloPart.Progress && value.Length > width)
        {
            int slash = value.IndexOf('/');
            if (slash > 0) value = value[..slash].TrimEnd();
        }
        if (Fits(value))
        {
            pages.Add(new(index, 0, value));
            return;
        }
        if (part == HaloPart.Weather)
        {
            int split = value.IndexOf(' ');
            if (split <= 0 || split == value.Length - 1) return;
            // 「晴 26°C」去掉间隔可放进 6 格。双字天气或负温仍超宽时按语义翻页，不拆负号或单位。
            var compact = value.Remove(split, 1);
            if (Fits(compact))
                pages.Add(new(index, 0, compact));
            else
            {
                var sky = value[..split];
                var temperature = value[(split + 1)..];
                if (Fits(sky))
                    pages.Add(new(index, 0, sky));
                if (Fits(temperature))
                    pages.Add(new(index, 1, temperature));
            }
            return;
        }
        if (part is HaloPart.Network or HaloPart.Disk && HaloClockHome.SplitRates(value) is { } rates)
        {
            if (rates.All(Fits))
            {
                pages.Add(new(index, 0, rates[0]));
                pages.Add(new(index, 1, rates[1]));
            }
            return;
        }
        // 外部数据没有单独的单位字段，含数值的整条读数必须完整显示。
        if (part == HaloPart.External && value.Any(char.IsDigit)) return;
        if (part is not (HaloPart.Title or HaloPart.Artist or HaloPart.Phrase or HaloPart.Agenda or HaloPart.External or HaloPart.Event)) return;
        int start = 0, cells = 0, size = 0, page = 0;
        var glyphs = StringInfo.GetTextElementEnumerator(value);
        while (glyphs.MoveNext())
        {
            var glyph = glyphs.GetTextElement();
            int w = Protocol.DisplayWidth(glyph), n = Encoding.UTF8.GetByteCount(glyph);
            if (w > width || n > bytes) { pages.RemoveAll(p => p.Item == index); return; }
            if (cells + w > width || size + n > bytes)
            {
                int end = glyphs.ElementIndex;
                string piece = value[start..end].Trim();
                if (piece.Length > 0) pages.Add(new(index, page++, piece));
                start = end;
                cells = size = 0;
            }
            cells += w;
            size += n;
        }
        string last = value[start..].Trim();
        if (last.Length > 0) pages.Add(new(index, page, last));
    }
}
