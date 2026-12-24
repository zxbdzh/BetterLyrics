using System;
using System.Linq;

namespace BetterLyrics.WinUI3.Services.HaloPixelBar;

// 行与草稿、已确认方案可能共享数组。每次编辑只替换改动的列，不就地改动历史快照。
internal sealed record HaloLayoutEdit(HaloRow Row, int Column = 0, int Index = 0)
{
    internal HaloColumn Group => Row.Columns[Column];
    internal HaloItem Item => Group.Items[Index];

    internal HaloLayoutEdit Update(HaloColumn column)
    {
        var columns = Row.Columns.ToArray();
        for (int i = 0; i < columns.Length; i++)
        {
            if (i == Column) { columns[i] = column; continue; }
            // 常用组和提醒位置可以在同一列，转移时两项须分别清除。
            if (column.Primary && columns[i].Primary) columns[i] = columns[i] with { Primary = false };
            if (column.Alert && columns[i].Alert) columns[i] = columns[i] with { Alert = false };
        }
        return this with { Row = new(columns) };
    }

    internal HaloLayoutEdit Replace(HaloItem item)
    {
        var items = Group.Items.ToArray();
        items[Index] = item;
        return Update(Group with { Items = items });
    }

    internal HaloLayoutEdit MoveColumn(int before)
    {
        var columns = Row.Columns.ToList();
        columns.RemoveAt(Column);
        if (before > Column) before--;
        columns.Insert(before, Group);
        return new(new([.. columns]), before, Index);
    }

    internal HaloLayoutEdit Remove()
    {
        if (Group.Items.Length == 1)
        {
            if (Row.Columns.Length == 1) return this;
            var columns = Row.Columns.ToList();
            columns.RemoveAt(Column);
            return new(new([.. columns]), Math.Min(Column, columns.Count - 1));
        }
        var items = Group.Items.ToList();
        items.RemoveAt(Index);
        return Update(Group with { Items = [.. items] }) with { Index = Math.Min(Index, items.Count - 1) };
    }

    // insert 表示两列之间的落点。拖动已有组员时，先删除来源再校正落点。
    internal HaloLayoutEdit Place(int target, bool insert, int seconds, HaloPart? add = null, int? before = null)
    {
        var item = add is { } part ? new HaloItem(part) : Item;
        if (!insert && (item.Part == HaloPart.Space || Row.Columns[target].Items[0].Part == HaloPart.Space)) return this;
        if (add == null && insert && Group.Items.Length == 1) return MoveColumn(target);
        if (add == null && !insert && target == Column && Group.Items.Length == 1) return this;
        var columns = Row.Columns.ToList();
        if (add == null)
        {
            if (Group.Items.Length == 1)
            {
                columns.RemoveAt(Column);
                if (target > Column) target--;
            }
            else
            {
                var items = Group.Items.ToList();
                items.RemoveAt(Index);
                columns[Column] = Group with { Items = [.. items] };
                if (!insert && target == Column && before > Index) before--;
            }
        }
        if (insert)
        {
            if (columns.Count >= Protocol.LineCells) return this;
            int left = Protocol.LineCells - columns.Sum(c => c.Width);
            int width = HaloLayout.Width(item.Part);
            if (left >= HaloLayout.Minimum(item)) width = Math.Min(left, width);
            columns.Insert(target, new(width, [item]));
            return new(new([.. columns]), target);
        }
        var group = columns[target];
        if (group.Items.Length >= 32) return this;
        int at = before ?? group.Items.Length;
        var members = group.Items.ToList();
        members.Insert(at, item);
        columns[target] = group with { Items = [.. members], Seconds = group.Seconds > 0 ? group.Seconds : seconds };
        return new(new([.. columns]), target, at);
    }
}
