using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Windows.Forms;

internal sealed class PartitionSelection : Form
{
    private readonly DesktopDisk disk;
    private readonly ListView rows = new ListView();
    private readonly TextBox custom = new TextBox();
    private readonly Label summary = new Label();
    private readonly Button next = new Button();
    private readonly PartitionMap map = new PartitionMap();
    private readonly List<MapRegion> regions;
    public string Ranges { get; private set; }
    public string Coverage { get; private set; }

    public PartitionSelection(DesktopDisk source, DesktopPartition initial, string operation)
    {
        disk = source;
        Text = operation;
        Font = new Font("Microsoft YaHei UI", 9);
        MinimumSize = new Size(690, 430);
        Size = new Size(860, 580);
        StartPosition = FormStartPosition.CenterParent;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(18), ColumnCount = 1, RowCount = 7 };
        foreach (int h in new[] { 36, 60, 0, 23, 30, 42, 38 })
            layout.RowStyles.Add(h == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, h));
        Controls.Add(layout);
        layout.Controls.Add(new Label { Text = source.Key + "   ·   " + RescueWindow.Capacity(source.Size) +
            "   ·   每逻辑扇区 " + source.Sector + " B", Dock = DockStyle.Fill }, 0, 0);
        regions = !source.LayoutKnown ?
            new List<MapRegion>() : MapRegion.Build(source, true);
        map.Dock = DockStyle.Fill;
        map.SetDisk(source, regions);
        layout.Controls.Add(map, 0, 1);
        rows.Dock = DockStyle.Fill;
        rows.View = View.Details;
        rows.CheckBoxes = true;
        rows.FullRowSelect = true;
        rows.MultiSelect = false;
        rows.HideSelection = false;
        rows.Columns.Add("分区 / 区域", 220);
        rows.Columns.Add("类型", 120);
        rows.Columns.Add("起始 LBA", 125);
        rows.Columns.Add("结束 LBA", 125);
        rows.Columns.Add("覆盖情况", 150);
        foreach (MapRegion region in regions)
        {
            var part = region.Partition;
            var item = new ListViewItem(RegionName(region));
            item.SubItems.Add(part == null ? "分区外区域" : String.IsNullOrEmpty(part.FileSystem) ? part.Type : part.FileSystem);
            SectorRange range;
            bool valid = TryRange(source, region, out range);
            item.SubItems.Add(valid ? range.First.ToString("N0") : "未知");
            item.SubItems.Add(valid ? range.Last.ToString("N0") : "未知");
            item.SubItems.Add("");
            item.Tag = region;
            item.Checked = valid && initial != null && ReferenceEquals(initial, part);
            rows.Items.Add(item);
        }
        rows.ItemChecked += delegate { RefreshSummary(); };
        rows.SelectedIndexChanged += delegate
        {
            map.Selected = rows.SelectedItems.Count == 0 ? null : (MapRegion)rows.SelectedItems[0].Tag;
            map.Invalidate();
        };
        map.SelectPart += region =>
        {
            foreach (ListViewItem item in rows.Items)
            {
                if (!ReferenceEquals(item.Tag, region)) continue;
                item.Selected = true;
                item.Checked = !item.Checked;
                item.EnsureVisible();
                break;
            }
        };
        layout.Controls.Add(rows, 0, 2);
        layout.Controls.Add(new Label { Text = "附加 LBA 范围（可留空，例：0,34-40）", Dock = DockStyle.Fill }, 0, 3);
        custom.Dock = DockStyle.Fill;
        custom.TextChanged += delegate { RefreshSummary(); };
        layout.Controls.Add(custom, 0, 4);
        summary.Dock = DockStyle.Fill;
        layout.Controls.Add(summary, 0, 5);
        var footer = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft };
        var cancel = new Button { Text = "取消", AutoSize = true, DialogResult = DialogResult.Cancel };
        next.Text = "使用选定范围";
        next.AutoSize = true;
        next.DialogResult = DialogResult.OK;
        footer.Controls.AddRange(new Control[] { cancel, next });
        layout.Controls.Add(footer, 0, 6);
        CancelButton = cancel;
        AcceptButton = next;
        RefreshSummary();
    }

    private void RefreshSummary()
    {
        Ranges = null;
        Coverage = null;
        next.Enabled = false;
        foreach (ListViewItem row in rows.Items) row.SubItems[4].Text = "";
        var values = new List<string>();
        foreach (ListViewItem item in rows.CheckedItems)
        {
            SectorRange range;
            if (!TryRange(disk, (MapRegion)item.Tag, out range))
            {
                summary.Text = "所选区域无法换算为完整逻辑扇区。请取消勾选该区域。";
                return;
            }
            values.Add(FormatRange(range));
        }
        if (!String.IsNullOrWhiteSpace(custom.Text)) values.Add(custom.Text.Trim());
        if (values.Count == 0)
        {
            summary.Text = regions.Count == 0 ? "当前环境未返回可核对的分区布局。可手动指定已知 LBA。" :
                "勾选分区或输入 LBA。分区外区域可能包含引导数据及分区表。";
            return;
        }
        try
        {
            DiskImage plan = Imaging.Plan(disk.Size, disk.Sector, String.Join(",", values));
            int full = 0, partial = 0;
            var coverage = new List<string>();
            foreach (ListViewItem row in rows.Items)
            {
                var region = (MapRegion)row.Tag;
                SectorRange extent;
                if (!TryRange(disk, region, out extent)) continue;
                long covered = Covered(extent, plan.Ranges);
                row.SubItems[4].Text = covered == 0 ? "未包含" : covered == extent.Count ? "全部包含" : "部分包含";
                if (covered != 0)
                    coverage.Add(RegionName(region) + " · " + row.SubItems[4].Text + " · " + covered + "/" + extent.Count + " 扇区"
                        + "（区域 LBA " + FormatRange(extent) + "）");
                if (region.Partition == null) continue;
                if (covered == extent.Count) full++;
                else if (covered != 0) partial++;
            }
            Ranges = String.Join(",", plan.Ranges.Select(FormatRange));
            Coverage = disk.LayoutKnown ? String.Join(Environment.NewLine, coverage) : "分区布局未读取，无法确认分区覆盖。";
            string size = RescueWindow.Capacity(plan.PayloadBytes);
            summary.Text = disk.LayoutKnown ?
                String.Format("完整分区 {0} 个，部分分区 {1} 个，共 {2} 个范围，IMG 大小 {3}。", full, partial, plan.Ranges.Length, size) :
                String.Format("分区覆盖未知，共 {0} 个 LBA 范围，IMG 大小 {1}。", plan.Ranges.Length, size);
            next.Enabled = true;
        }
        catch (FormatException error) { summary.Text = error.Message; }
        catch (System.IO.InvalidDataException error) { summary.Text = error.Message; }
        catch (System.IO.IOException error) { summary.Text = error.Message; }
        catch (OverflowException) { summary.Text = "所选扇区范围超出支持的容量。"; }
    }

    internal static bool TryRange(DesktopDisk disk, MapRegion entry, out SectorRange range)
    {
        range = null;
        if (disk.Sector <= 0 || entry.Offset < 0 || entry.Size <= 0 || entry.Offset > disk.Size ||
            entry.Size > disk.Size - entry.Offset || entry.Offset % disk.Sector != 0 || entry.Size % disk.Sector != 0)
            return false;
        range = new SectorRange { First = entry.Offset / disk.Sector, Last = (entry.Offset + entry.Size) / disk.Sector - 1 };
        return true;
    }

    internal static long Covered(SectorRange extent, IEnumerable<SectorRange> ranges)
    {
        return ranges.Sum(range => Math.Max(0, Math.Min(extent.Last, range.Last) - Math.Max(extent.First, range.First) + 1));
    }

    private static string FormatRange(SectorRange range)
    {
        string first = range.First.ToString(CultureInfo.InvariantCulture);
        return range.First == range.Last ? first : first + "-" + range.Last.ToString(CultureInfo.InvariantCulture);
    }

    private static string RegionName(MapRegion region)
    {
        var part = region.Partition;
        if (part == null) return "分区外区域";
        return "分区 " + part.Number + (String.IsNullOrWhiteSpace(part.Letter) ? "" : " · " + part.Letter + ":") +
            (String.IsNullOrWhiteSpace(part.Label) ? "" : " · " + part.Label);
    }
}
