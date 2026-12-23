using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

internal readonly record struct HaloTextPage(string Text, int StartIndex, int EndIndex);

// 所有断点都按实际像素宽度和 HID 字节预算计算；跨页不重复或丢弃唱词。
internal static class HaloLyricPages
{
    private readonly record struct Element(string Text, int Start, int End, int Width, int Bytes);

    private static List<Element> Elements(string text)
    {
        var elements = new List<Element>();
        var iterator = StringInfo.GetTextElementEnumerator(text);
        while (iterator.MoveNext())
        {
            var value = iterator.GetTextElement();
            var index = iterator.ElementIndex;
            if (Protocol.DisplayWidth(value) <= Protocol.LineCells &&
                Encoding.UTF8.GetByteCount(value) <= Protocol.TextByteBudget)
            {
                elements.Add(new(value, index, index + value.Length,
                    Protocol.DisplayWidth(value), Encoding.UTF8.GetByteCount(value)));
                continue;
            }

            // 极端组合字形可能本身超出一包，退到 Unicode 标量，不能整段丢弃。
            int offset = 0;
            foreach (var rune in value.EnumerateRunes())
            {
                var scalar = rune.ToString();
                elements.Add(new(scalar, index + offset, index + offset + scalar.Length,
                    Protocol.DisplayWidth(scalar), Encoding.UTF8.GetByteCount(scalar)));
                offset += scalar.Length;
            }
        }

        return elements;
    }

    // 同一行只排一次，播放和模拟器拖动都直接定位到目标窗口，不另启墙钟动画。
    internal static HaloTextPage[] Scroll(string text, int threshold)
    {
        var elements = Elements(text);
        var windows = new List<HaloTextPage>();
        for (int start = 0; start < elements.Count; start++)
        {
            int cells = 0, bytes = 0, end = start;
            while (end < elements.Count && (cells += elements[end].Width) <= threshold &&
                (bytes += elements[end].Bytes) <= Protocol.TextByteBudget) end++;
            // 单个组合字形可能比自定义窗口更宽，但一定装得下物理屏。
            int from = elements[start].Start, to = elements[Math.Max(start, end - 1)].End;
            var window = text[from..to].Trim();
            if (window.Length > 0) windows.Add(new(window, from, to));
            if (to == text.Length) break;
        }
        return windows.ToArray();
    }

    internal static HaloTextPage[] Alternate(string text, HashSet<int>? boundaries)
    {
        int half = Protocol.DisplayWidth(text) / 2, cells = 0;
        foreach (var element in Elements(text))
        {
            cells += element.Width;
            if (cells < half) continue;
            var first = text[..element.End].TrimEnd();
            var last = text[element.End..].TrimStart();
            if (first.Length > 0 && last.Length > 0 && Fits(first) && Fits(last))
                return [new(first, 0, first.Length), new(last, text.Length - last.Length, text.Length)];
            break;
        }
        // 两半仍装不下时轮换所有自然页，不能让固件截掉每半句的末尾。
        return Split(text, boundaries);
    }

    public static HaloTextPage[] Split(string text, HashSet<int>? boundaries = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return [];
        var elements = Elements(text);
        // 先算出每个起点至少还需几屏，只在不会增加屏数的范围内回找自然断点。
        var counts = new int[elements.Count + 1];
        for (int i = elements.Count - 1; i >= 0; i--)
        {
            if (IsWhitespace(elements[i].Text))
            {
                counts[i] = counts[i + 1];
                continue;
            }
            int end = i, cells = 0, bytes = 0;
            while (end < elements.Count && (cells += elements[end].Width) <= Protocol.LineCells &&
                   (bytes += elements[end].Bytes) <= Protocol.TextByteBudget) end++;
            counts[i] = 1 + counts[Math.Max(end, i + 1)];
        }
        var pages = new List<HaloTextPage>();
        int start = 0;
        while (start < elements.Count)
        {
            int width = 0, bytes = 0, end = start;
            while (end < elements.Count && width + elements[end].Width <= Protocol.LineCells &&
                   bytes + elements[end].Bytes <= Protocol.TextByteBudget)
            {
                width += elements[end].Width;
                bytes += elements[end].Bytes;
                end++;
            }
            if (end == start) end++;

            int cut = end < elements.Count ? BestBreak(elements, start, end, boundaries, counts) : end;
            if (cut <= start) cut = end;
            int visibleStart = start;
            while (visibleStart < cut && IsWhitespace(elements[visibleStart].Text)) visibleStart++;
            int visibleEnd = cut;
            while (visibleEnd > visibleStart && IsWhitespace(elements[visibleEnd - 1].Text)) visibleEnd--;
            if (visibleEnd > visibleStart)
            {
                var value = string.Concat(elements.Skip(visibleStart).Take(visibleEnd - visibleStart).Select(item => item.Text));
                pages.Add(new(value, elements[visibleStart].Start, elements[visibleEnd - 1].End));
            }
            start = cut;
            while (start < elements.Count && IsWhitespace(elements[start].Text)) start++;
        }
        return pages.ToArray();
    }

    public static string FitPrefix(string text, string suffix)
    {
        if (Fits(text + suffix)) return text;
        var result = new StringBuilder();
        foreach (var rune in text.EnumerateRunes())
        {
            var candidate = result.ToString() + rune;
            if (!Fits(candidate + "…" + suffix)) break;
            result.Append(rune.ToString());
        }
        return result.Append('…').ToString();
    }

    private static int BestBreak(List<Element> elements, int start, int end, HashSet<int>? boundaries, int[] counts)
    {
        var best = end;
        var priority = 0;
        for (int cut = end; cut > start && counts[cut] == counts[end]; cut--)
        {
            var left = elements[cut - 1].Text;
            var right = elements[cut];
            int rank = IsPunctuation(left) ? 4 : IsWhitespace(left) || IsWhitespace(right.Text) ? 3 :
                boundaries?.Contains(right.Start) == true ? 2 : IsWord(left) != IsWord(right.Text) ? 1 : 0;
            if (rank <= priority) continue;
            priority = rank;
            best = cut;
        }
        // 没有词界可用时，末屏不足前屏四分之一的长句尽量平分，仍须两屏都放得下。
        if (priority == 0 && counts[end] == 1 && (elements.Count - end) * 4 < end - start)
        {
            int middle = start + (elements.Count - start) / 2;
            if (counts[middle] == 1 && elements[middle - 1].Width == 2 && elements[middle].Width == 2)
                return middle;
        }
        return best;
    }

    private static bool Fits(string text) => Protocol.DisplayWidth(text) <= Protocol.LineCells && Protocol.FitsSinglePacket(text);
    private static bool IsWhitespace(string text) => text.EnumerateRunes().All(Rune.IsWhiteSpace);
    private static bool IsWord(string text)
    {
        var rune = text.EnumerateRunes().First();
        return Rune.IsLetterOrDigit(rune) || Rune.GetUnicodeCategory(rune) is
            UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.ConnectorPunctuation;
    }

    private static bool IsPunctuation(string text)
    {
        var category = Rune.GetUnicodeCategory(text.EnumerateRunes().Last());
        return category is >= UnicodeCategory.ConnectorPunctuation and <= UnicodeCategory.OtherPunctuation;
    }
}