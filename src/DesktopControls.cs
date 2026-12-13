using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

internal sealed class MapRegion
{
    public DesktopPartition Partition;
    public long Offset;
    public long Size;
    private const long SmallGap = 2 * DesktopStorage.MiB;

    public static List<MapRegion> Build(DesktopDisk disk, bool showSmallGaps = false)
    {
        var result = new List<MapRegion>();
        long gapThreshold = showSmallGaps ? 1 : SmallGap;
        long position = 0;
        foreach (DesktopPartition partition in disk.Partitions.OrderBy(part => part.Offset))
        {
            if (partition.Offset - position >= gapThreshold)
                result.Add(new MapRegion { Offset = position, Size = partition.Offset - position });
            result.Add(new MapRegion { Partition = partition, Offset = partition.Offset, Size = partition.Size });
            position = Math.Max(position, partition.Offset + partition.Size);
        }
        if (disk.Size - position >= gapThreshold)
            result.Add(new MapRegion { Offset = position, Size = disk.Size - position });
        return result;
    }
}

internal sealed class PartitionMap : Control
{
    private DesktopDisk disk;
    private List<MapRegion> regions = new List<MapRegion>();
    private readonly Dictionary<MapRegion, Rectangle> boxes = new Dictionary<MapRegion, Rectangle>();
    private readonly ToolTip tooltips = new ToolTip();
    private MapRegion tooltipRegion;
    public MapRegion Selected;
    public event Action<MapRegion> SelectPart;

    public PartitionMap()
    {
        DoubleBuffered = true;
        AccessibleName = "磁盘分区图";
        BackColor = Color.FromArgb(244, 247, 252);
        Cursor = Cursors.Hand;
    }

    public void SetDisk(DesktopDisk value, List<MapRegion> entries)
    {
        disk = value;
        regions = entries;
        LayoutRegions();
        Selected = null;
        tooltipRegion = null;
        tooltips.SetToolTip(this, "");
        Invalidate();
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutRegions();
        Invalidate();
    }

    private void LayoutRegions()
    {
        boxes.Clear();
        if (regions.Count == 0) return;
        // Reserve a clickable strip for tiny partitions; share the rest by capacity.
        int width = Math.Max(0, ClientSize.Width - 4);
        int minimum = Math.Min(32, width / (2 * regions.Count));
        int proportional = width - minimum * regions.Count;
        double total = regions.Sum(r => (double)r.Size);
        double consumed = 0;
        int left = 2;
        for (int i = 0; i < regions.Count; i++)
        {
            var region = regions[i];
            consumed += region.Size;
            int right = 2 + (i + 1) * minimum + (int)Math.Round(consumed / total * proportional);
            boxes[region] = new Rectangle(left, 5, right - left, Math.Max(0, Height - 10));
            left = right;
        }
    }

    private static Color Fill(MapRegion item)
    {
        if (item.Partition == null) return Color.FromArgb(223, 231, 239);
        if (item.Partition.Type == "System" || item.Partition.Type == "Recovery")
            return Color.FromArgb(102, 95, 166);
        return item.Partition.Number % 2 == 0 ? Color.FromArgb(0, 110, 111) : Color.FromArgb(34, 104, 157);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        if (disk == null || disk.Size <= 0) return;
        foreach (MapRegion item in regions)
        {
            Rectangle box = boxes[item];
            if (box.Width < 1 || box.Height < 1) continue;
            if (box.Width > 4) box.Width -= 2;
            using (var brush = new SolidBrush(Fill(item))) e.Graphics.FillRectangle(brush, box);
            var part = item.Partition;
            if (part != null && part.VolumeSize.GetValueOrDefault() > 0 && part.Available.HasValue && box.Width > 50)
            {
                double fraction = Math.Max(0, Math.Min(1, 1 - part.Available.Value / (double)part.VolumeSize.Value));
                int track = box.Width - 16;
                using (var shade = new SolidBrush(Color.FromArgb(75, Color.White)))
                    e.Graphics.FillRectangle(shade, box.Left + 8, box.Bottom - 10, track, 4);
                e.Graphics.FillRectangle(Brushes.White, box.Left + 8, box.Bottom - 10, (int)(track * fraction), 4);
            }
            Color text = item.Partition == null ? Color.FromArgb(25, 52, 71) : Color.White;
            if (box.Width >= 24)
            {
                string label = box.Width >= 105 ? Caption(item) : part == null ? "…" : part.Number.ToString();
                TextRenderer.DrawText(e.Graphics, label, Font, box, text, TextFormatFlags.HorizontalCenter |
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix |
                    TextFormatFlags.SingleLine);
            }
            if (ReferenceEquals(item, Selected))
            {
                Rectangle outline = box;
                outline.Width--;
                outline.Height--;
                using (var pen = new Pen(Color.FromArgb(245, 171, 45), 3))
                    e.Graphics.DrawRectangle(pen, outline);
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button != MouseButtons.Left && (e.Button != MouseButtons.Right || ContextMenuStrip == null)) return;
        MapRegion hit = regions.FirstOrDefault(item => boxes[item].Contains(e.Location));
        if (SelectPart != null && (hit != null || e.Button == MouseButtons.Right)) SelectPart(hit);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        MapRegion hit = regions.FirstOrDefault(item => boxes[item].Contains(e.Location));
        if (ReferenceEquals(hit, tooltipRegion)) return;
        tooltipRegion = hit;
        SectorRange extent;
        string bounds = hit != null && PartitionSelection.TryRange(disk, hit, out extent) ?
            String.Format("\nLBA {0:N0} – {1:N0}", extent.First, extent.Last) : "";
        tooltips.SetToolTip(this, hit == null ? "" : Caption(hit) + bounds + "\n小分区已放大显示");
    }

    private static string Caption(MapRegion item)
    {
        string capacity = RescueWindow.Capacity(item.Size);
        if (item.Partition == null) return "未分配  " + capacity;
        DesktopPartition part = item.Partition;
        string volume = String.IsNullOrEmpty(part.Letter) ? part.Label : part.Letter + ": " + part.Label;
        return (String.IsNullOrWhiteSpace(volume) ? "分区 " + part.Number : volume) + "   " + capacity;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) tooltips.Dispose();
        base.Dispose(disposing);
    }
}

internal sealed class ChoiceDialog : Form
{
    private readonly TableLayoutPanel layout;
    private readonly FlowLayoutPanel footer;

    public ChoiceDialog(string title, string description, string action = "继续")
    {
        Text = title;
        Font = new Font("Microsoft YaHei UI", 9);
        BackColor = Color.FromArgb(244, 247, 252);
        ForeColor = Color.FromArgb(22, 39, 57);
        MinimumSize = new Size(520, 158);
        StartPosition = FormStartPosition.CenterParent;
        FormBorderStyle = FormBorderStyle.FixedDialog;
        ShowInTaskbar = false;
        MaximizeBox = MinimizeBox = false;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(15),
            Dock = DockStyle.Fill, ColumnCount = 2
        };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 145));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 368));
        Controls.Add(layout);
        var message = new Label
        {
            Text = description, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(500, 0),
            Margin = new Padding(4, 5, 4, 10)
        };
        layout.Controls.Add(message, 0, 0);
        layout.SetColumnSpan(message, 2);
        var confirm = new Button { Text = action, DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "取消", DialogResult = DialogResult.Cancel, AutoSize = true };
        footer = new FlowLayoutPanel
        {
            FlowDirection = FlowDirection.RightToLeft, Dock = DockStyle.Fill, AutoSize = true, WrapContents = false
        };
        footer.Controls.AddRange(new Control[] { cancel, confirm });
        layout.Controls.Add(footer, 0, 1);
        layout.SetColumnSpan(footer, 2);
        AcceptButton = confirm;
        CancelButton = cancel;
    }

    private T Add<T>(string title, T item) where T : Control
    {
        int row = layout.GetRow(footer);
        layout.SetRow(footer, row + 1);
        layout.Controls.Add(new Label
        {
            Text = title, Dock = DockStyle.Fill, AutoSize = true, TextAlign = ContentAlignment.MiddleLeft
        }, 0, row);
        item.Dock = DockStyle.Fill;
        layout.Controls.Add(item, 1, row);
        return item;
    }

    public ComboBox Choice(string label, params string[] items)
    {
        var choice = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, DropDownWidth = 420 };
        choice.Items.AddRange(items);
        choice.SelectedIndex = 0;
        return Add(label, choice);
    }

    public TextBox Field(string label, string value)
    {
        return Add(label, new TextBox { Text = value });
    }

    public void ReadOnlyDetails(string title, string value)
    {
        Add(title, new TextBox { Text = value, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
            Height = 90, BackColor = Color.White, TabStop = false, MaxLength = 0 });
    }

    public CheckBox Toggle(string title)
    {
        return Add(title, new CheckBox { AccessibleName = title });
    }

    public Label Note(string value)
    {
        return Add("", new Label { Text = value, AutoSize = true, MaximumSize = new Size(360, 0) });
    }

    public void Link(string label, string url)
    {
        LinkLabel link = Add("", new LinkLabel { Text = label, AutoSize = true });
        link.LinkClicked += delegate
        {
            try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
            catch (System.ComponentModel.Win32Exception)
            {
                MessageBox.Show(this, "请在可联网的 Windows 环境访问：\n" + url, Text);
            }
        };
    }

    public NumericUpDown SizeField(string label, long minimum, long maximum, long value)
    {
        return Add(label, new NumericUpDown
        {
            Minimum = minimum, Maximum = maximum, Value = value, ThousandsSeparator = true
        });
    }
}

internal sealed class WindowLog : TextWriter
{
    private readonly Action<string> report;
    private readonly StringBuilder line = new StringBuilder();

    public WindowLog(Action<string> reportLine) { report = reportLine; }
    public override Encoding Encoding { get { return Encoding.UTF8; } }

    public override void Write(char value)
    {
        if (value == '\r' || value == '\n')
        {
            if (line.Length > 0)
            {
                report(line.ToString());
                line.Clear();
            }
        }
        else line.Append(value);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && line.Length > 0) report(line.ToString());
        base.Dispose(disposing);
    }
}
