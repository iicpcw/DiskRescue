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
        Selected = null;
        tooltipRegion = null;
        tooltips.SetToolTip(this, "");
        Invalidate();
    }

    private Rectangle BoundsFor(MapRegion item)
    {
        int width = Math.Max(1, Width - 2);
        int left = (int)(item.Offset / (double)disk.Size * width);
        int right = (int)((item.Offset + item.Size) / (double)disk.Size * width);
        return new Rectangle(1 + left, 9, Math.Max(2, right - left), Height - 21);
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
            Rectangle box = BoundsFor(item);
            using (var brush = new SolidBrush(Fill(item))) e.Graphics.FillRectangle(brush, box);
            Color text = item.Partition == null ? Color.FromArgb(25, 52, 71) : Color.White;
            if (box.Width >= 73)
            {
                box.Inflate(-8, -3);
                TextRenderer.DrawText(e.Graphics, Caption(item), Font, box, text,
                    TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            }
            if (ReferenceEquals(item, Selected))
            {
                Rectangle outline = BoundsFor(item);
                outline.Width -= 1;
                using (var pen = new Pen(Color.FromArgb(229, 152, 33), 2))
                    e.Graphics.DrawRectangle(pen, outline);
            }
        }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        MapRegion hit = regions.FirstOrDefault(item => BoundsFor(item).Contains(e.Location));
        if (hit != null && SelectPart != null) SelectPart(hit);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        MapRegion hit = regions.FirstOrDefault(item => BoundsFor(item).Contains(e.Location));
        if (ReferenceEquals(hit, tooltipRegion)) return;
        tooltipRegion = hit;
        tooltips.SetToolTip(this, hit == null ? "" : Caption(hit));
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
            Text = description, AutoSize = true, MaximumSize = new Size(500, 0),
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
