using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal static class DesktopProgram
{
    [STAThread]
    private static void Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        using (var window = new RescueWindow(args.Length == 2 && args[0] == "--render-preview"))
        {
            if (args.Length == 2 && args[0] == "--render-preview")
                window.ExportPreview(args[1]);
            else
                Application.Run(window);
        }
    }
}

internal sealed class RescueWindow : Form
{
    private static readonly Color Ink = Color.FromArgb(22, 39, 57);
    private static readonly Color Muted = Color.FromArgb(76, 95, 113);
    private static readonly Color Surface = Color.FromArgb(244, 247, 252);
    private static readonly Color Accent = Color.FromArgb(0, 103, 104);
    private readonly ListBox disks = new ListBox();
    private readonly ListView partitions = new ListView();
    private readonly PartitionMap map = new PartitionMap();
    private readonly Label title = new Label();
    private readonly Label details = new Label();
    private readonly Label status = new Label();
    private readonly TextBox log = new TextBox();
    private readonly TextBox properties = new TextBox();
    private readonly Button stopRecovery = new Button();
    private readonly Button openResults = new Button();
    private readonly List<Control> commands = new List<Control>();
    private readonly Button toolsButton, analyzeButton, browseButton, backupButton, restoreButton, cloneButton, createButton, resizeButton, tableButton, onlineButton, recoveryButton;
    private readonly bool preview;
    private DesktopDisk[] inventory = new DesktopDisk[0];
    private bool busy;
    private bool inventoryLoaded;
    private CancellationTokenSource recoveryStop;
    private string resultsFolder;

    public RescueWindow(bool previewMode)
    {
        preview = previewMode;
        Text = "DiskRescue · 磁盘与恢复";
        AutoScaleMode = AutoScaleMode.Dpi;
        Font = new Font("Microsoft YaHei UI", 9);
        Size = new Size(1180, 822);
        MinimumSize = new Size(940, 695);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Surface;
        ForeColor = Ink;
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 2 };
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 250));
        layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 37));
        Controls.Add(layout);

        var sidebar = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, BackColor = Color.FromArgb(21, 42, 61),
            Margin = Padding.Empty, Padding = new Padding(16), RowCount = 4, ColumnCount = 1
        };
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 50));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 39));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        sidebar.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        sidebar.Controls.Add(new Label
        {
            Text = "DiskRescue", Font = new Font(Font.FontFamily, 20, FontStyle.Bold),
            ForeColor = Color.White, Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
        }, 0, 0);
        sidebar.Controls.Add(new Label
        {
            Text = "物理磁盘", ForeColor = Color.FromArgb(187, 211, 229),
            Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
        }, 0, 1);
        disks.Dock = DockStyle.Fill;
        disks.IntegralHeight = false;
        disks.DrawMode = DrawMode.OwnerDrawFixed;
        disks.ItemHeight = 58;
        disks.BorderStyle = BorderStyle.None;
        disks.BackColor = sidebar.BackColor;
        disks.DrawItem += DrawDisk;
        disks.SelectedIndexChanged += delegate { ShowDisk(); };
        sidebar.Controls.Add(disks, 0, 2);
        sidebar.Controls.Add(Button("刷新磁盘  F5", RefreshDisks), 0, 3);
        layout.Controls.Add(sidebar, 0, 0);

        var workspace = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, Padding = new Padding(20, 14, 20, 8), RowCount = 9, ColumnCount = 1
        };
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 26));
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 71));
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 105));
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 45));
        workspace.RowStyles.Add(new RowStyle(SizeType.Absolute, 27));
        workspace.RowStyles.Add(new RowStyle(SizeType.Percent, 29));
        title.Font = new Font(Font.FontFamily, 19, FontStyle.Bold);
        title.Dock = details.Dock = DockStyle.Fill;
        title.TextAlign = ContentAlignment.MiddleLeft;
        title.AutoEllipsis = true;
        details.ForeColor = Muted;
        details.AutoEllipsis = true;
        workspace.Controls.Add(title, 0, 0);
        workspace.Controls.Add(details, 0, 1);
        map.Dock = DockStyle.Fill;
        map.SelectPart += SelectPartition;
        workspace.Controls.Add(map, 0, 2);

        partitions.Dock = DockStyle.Fill;
        partitions.View = View.Details;
        partitions.FullRowSelect = true;
        partitions.HideSelection = false;
        partitions.MultiSelect = false;
        partitions.BorderStyle = BorderStyle.FixedSingle;
        foreach (var column in new Dictionary<string, int>
        {
            { "分区", 85 }, { "卷标", 105 }, { "文件系统 / 类型", 117 }, { "容量", 95 },
            { "已用", 90 }, { "可用", 90 }, { "起始 LBA", 122 }, { "结束 LBA", 122 }, { "4K 对齐", 78 }
        }) partitions.Columns.Add(column.Key, column.Value);
        for (int i = 3; i < partitions.Columns.Count; i++)
            partitions.Columns[i].TextAlign = HorizontalAlignment.Right;
        partitions.ClientSizeChanged += delegate
        {
            int width = partitions.ClientSize.Width - 4;
            if (width < 400) return;
            bool compact = width < 815;
            int[] sizes = compact ? new[] { 82, 85, 98, 89, 0, 0, 110, 110, 78 } :
                new[] { 82, 75, 104, 85, 82, 82, 114, 114, 76 };
            sizes[1] += Math.Max(0, width - sizes.Sum());
            for (int i = 0; i < sizes.Length; i++)
                if (partitions.Columns[i].Width != sizes[i]) partitions.Columns[i].Width = sizes[i];
        };
        partitions.SelectedIndexChanged += delegate
        {
            map.Selected = partitions.SelectedItems.Count == 0 ? null : partitions.SelectedItems[0].Tag as MapRegion;
            map.Invalidate();
            UpdateProperties();
            SetCommandAvailability();
        };
        workspace.Controls.Add(partitions, 0, 3);
        properties.Dock = DockStyle.Fill;
        properties.Multiline = properties.ReadOnly = true;
        properties.BackColor = Color.White;
        properties.ForeColor = Ink;
        properties.BorderStyle = BorderStyle.FixedSingle;
        properties.ScrollBars = ScrollBars.Vertical;
        properties.AccessibleName = "磁盘或分区详细参数";
        workspace.Controls.Add(properties, 0, 4);

        backupButton = Button("备份磁盘", Backup, true);
        restoreButton = Button("还原镜像", Restore, true);
        cloneButton = Button("克隆扇区", Clone);
        createButton = Button("创建分区", Create);
        resizeButton = Button("调整大小", ResizePartition);
        tableButton = Button("分区表", Table);
        onlineButton = Button("联机 / 脱机", ChangeOnline);
        recoveryButton = Button("文件恢复", Recover);
        SetupPartitionMenu();
        toolsButton = Button("磁盘工具 ▾", DiskTools);
        analyzeButton = Button("空间分析", AnalyzeSpace);
        browseButton = Button("浏览文件", OpenVolume);
        workspace.Controls.Add(ButtonRow(backupButton, restoreButton, cloneButton, Button("镜像工具", ImageTools),
            toolsButton, analyzeButton), 0, 5);
        workspace.Controls.Add(ButtonRow(createButton, resizeButton, tableButton, onlineButton, recoveryButton, browseButton), 0, 6);
        workspace.Controls.Add(new Label
        {
            Text = "操作记录", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft
        }, 0, 7);
        log.Dock = DockStyle.Fill;
        log.Multiline = true;
        log.ReadOnly = true;
        log.ScrollBars = ScrollBars.Vertical;
        log.BackColor = Color.White;
        log.ForeColor = Muted;
        log.BorderStyle = BorderStyle.FixedSingle;
        workspace.Controls.Add(log, 0, 8);
        layout.Controls.Add(workspace, 1, 0);
        status.Dock = DockStyle.Fill;
        status.TextAlign = ContentAlignment.MiddleLeft;
        status.Padding = new Padding(15, 0, 0, 0);
        var bottom = new Panel { Dock = DockStyle.Fill, Margin = Padding.Empty, BackColor = Color.FromArgb(226, 235, 242) };
        var statusActions = new FlowLayoutPanel { Dock = DockStyle.Right, AutoSize = true, WrapContents = false };
        statusActions.Controls.AddRange(new Control[] { stopRecovery, openResults });
        stopRecovery.Text = "停止扫描";
        stopRecovery.AutoSize = true;
        stopRecovery.Visible = false;
        stopRecovery.Click += delegate
        {
            if (recoveryStop == null) return;
            stopRecovery.Enabled = false;
            status.Text = "正在停止扫描，已经输出的文件将保留。";
            recoveryStop.Cancel();
        };
        openResults.Text = "打开恢复目录";
        openResults.AutoSize = true;
        openResults.Visible = false;
        openResults.Click += delegate
        {
            try
            {
                if (!Directory.Exists(resultsFolder)) throw new IOException("恢复目录当前无法访问。");
                Process.Start(new ProcessStartInfo(resultsFolder) { UseShellExecute = true });
            }
            catch (Exception error) { ShowError(error); }
        };
        bottom.Controls.Add(status);
        bottom.Controls.Add(statusActions);
        layout.Controls.Add(bottom, 0, 1);
        layout.SetColumnSpan(bottom, 2);

        KeyPreview = true;
        KeyDown += delegate(object sender, KeyEventArgs args)
        {
            if (preview || busy || args.Modifiers != Keys.None) return;
            if (args.KeyCode != Keys.F5 && args.KeyCode != Keys.F12) return;
            args.SuppressKeyPress = true;
            try {
                if (args.KeyCode == Keys.F5) RefreshDisks();
                else LayoutCheck.ShowFor(this, ActiveDisk());
            }
            catch (Exception ex) { ShowError(ex); }
        };
        if (preview) SetInventory(PreviewDisks(), 0);
        else
        {
            SetCommandAvailability();
            Shown += delegate { RefreshDisks(); };
        }
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (!busy) return;
            e.Cancel = true;
            MessageBox.Show(this, "磁盘操作仍在进行，请等待操作完成。", Text);
        };
    }

    private void SetupPartitionMenu()
    {
        var menu = new ContextMenuStrip();
        var open = AddCommand(menu, "浏览分区文件", OpenVolume);
        var usage = AddCommand(menu, "分析空间占用…", AnalyzeSpace);
        var copy = AddCommand(menu, "复制分区信息", delegate
        {
            var row = partitions.SelectedItems[0];
            var columns = partitions.Columns.Cast<ColumnHeader>().Select(c => c.Text + " " + row.SubItems[c.Index].Text);
            Clipboard.SetText(Describe(ActiveDisk()) + Environment.NewLine +
                String.Join("  ·  ", columns) + Environment.NewLine + properties.Text);
        });
        ((ToolStripMenuItem)copy).ShortcutKeys = Keys.Control | Keys.C;
        AddCommand(menu, "检查分区布局    F12", () => LayoutCheck.ShowFor(this, ActiveDisk()));
        AddCommand(menu, "导出磁盘报告…", () => DiskReport.Export(this, ActiveDisk()));
        menu.Items.Add(new ToolStripSeparator());
        var backup = AddCommand(menu, "备份所选分区…", () => BackupRanges(ActiveDisk(), ActiveRegion().Partition));
        var recover = AddCommand(menu, "恢复文件…", Recover);
        var check = AddCommand(menu, "检查文件系统…", () => VolumeCheck.ShowFor(this, ActiveDisk(), ActiveRegion().Partition));
        menu.Items.Add(new ToolStripSeparator());
        var create = AddCommand(menu, "创建分区…", Create);
        var resize = AddCommand(menu, "调整大小…", ResizePartition);
        var edit = AddCommand(menu, "卷标和盘符…", delegate
        {
            if (VolumeTools.ShowFor(this, ActiveDisk(), ActiveRegion().Partition)) RefreshDisks();
        });
        menu.Opening += delegate(object sender, System.ComponentModel.CancelEventArgs args)
        {
            args.Cancel = preview || busy || partitions.SelectedItems.Count != 1;
            if (args.Cancel) return;
            DesktopDisk disk = ActiveDisk();
            DesktopPartition part = ActiveRegion().Partition;
            bool mounted = !disk.Offline && part != null && HasDriveLetter(part);
            usage.Visible = part != null;
            usage.Enabled = open.Enabled = check.Enabled = mounted;
            copy.Text = part == null ? "复制区域信息" : "复制分区信息";
            backup.Visible = recover.Visible = resize.Visible = edit.Visible = check.Visible = open.Visible = part != null;
            backup.Text = disk.Offline && !disk.Protected ? "备份所选分区…" : "预览备份范围…";
            create.Visible = part == null;
            create.Enabled = createButton.Enabled;
            resize.Enabled = resizeButton.Enabled;
            edit.Enabled = DesktopStorage.CanEditVolume(disk, part);
        };
        partitions.MouseDown += delegate(object sender, MouseEventArgs args)
        {
            if (args.Button != MouseButtons.Right) return;
            var item = partitions.GetItemAt(args.X, args.Y);
            if (item == null) partitions.SelectedItems.Clear();
            else item.Selected = true;
        };
        partitions.MouseDoubleClick += delegate(object sender, MouseEventArgs args)
        {
            if (args.Button != MouseButtons.Left || busy || preview || partitions.SelectedItems.Count != 1) return;
            try { OpenVolume(); }
            catch (Exception error) { ShowError(error); }
        };
        map.ContextMenuStrip = partitions.ContextMenuStrip = menu;
    }

    private ToolStripItem AddCommand(ContextMenuStrip menu, string name, Action action)
    {
        var item = menu.Items.Add(name);
        item.Click += delegate
        {
            if (preview || busy || partitions.SelectedItems.Count != 1) return;
            try { action(); }
            catch (Exception error) { ShowError(error); }
        };
        return item;
    }

    private static bool HasDriveLetter(DesktopPartition part)
    {
        return part != null && !String.IsNullOrEmpty(part.Letter) && part.Letter.Length == 1 &&
            Char.ToUpperInvariant(part.Letter[0]) >= 'A' && Char.ToUpperInvariant(part.Letter[0]) <= 'Z';
    }

    private void AnalyzeSpace()
    {
        var part = ActiveRegion().Partition;
        if (part == null || !HasDriveLetter(part) || ActiveDisk().Offline)
            throw new InvalidOperationException("请先选择带盘符的联机分区。");
        using (var form = new SpaceUsage(part.Letter + @":\")) form.ShowDialog(this);
    }

    private void OpenVolume()
    {
        var part = ActiveRegion().Partition;
        if (!HasDriveLetter(part) || ActiveDisk().Offline) return;
        string root = part.Letter + @":\";
        if (!Directory.Exists(root)) throw new IOException("此卷不可访问，请刷新磁盘列表。");
        Process.Start(new ProcessStartInfo(root) { UseShellExecute = true });
    }

    private Button Button(string label, Action action, bool primary = false)
    {
        var button = new Button
        {
            Text = label, AutoSize = true, MinimumSize = new Size(108, 33),
            FlatStyle = FlatStyle.Flat, Cursor = Cursors.Hand,
            BackColor = primary ? Accent : Color.White, ForeColor = primary ? Color.White : Ink
        };
        button.FlatAppearance.BorderColor = primary ? Accent : Color.FromArgb(193, 207, 219);
        button.Click += delegate
        {
            if (preview || busy) return;
            try { action(); }
            catch (Exception error) { ShowError(error); }
        };
        commands.Add(button);
        return button;
    }

    private static FlowLayoutPanel ButtonRow(params Button[] items)
    {
        var row = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty };
        row.Controls.AddRange(items);
        row.ClientSizeChanged += delegate {
            int width = Math.Max(80, row.ClientSize.Width / items.Length - 7);
            foreach (Button item in items)
            {
                item.AutoSize = false;
                item.MinimumSize = new Size(0, item.MinimumSize.Height);
                item.Width = width;
            }
        };
        return row;
    }

    private void DrawDisk(object sender, DrawItemEventArgs e)
    {
        if (e.Index < 0 || e.Index >= inventory.Length) return;
        DesktopDisk disk = inventory[e.Index];
        bool active = (e.State & DrawItemState.Selected) != 0;
        using (var fill = new SolidBrush(active ? Color.FromArgb(22, 91, 100) : disks.BackColor))
            e.Graphics.FillRectangle(fill, e.Bounds);
        var upper = new Rectangle(e.Bounds.X + 9, e.Bounds.Y + 9, e.Bounds.Width - 15, 20);
        var lower = new Rectangle(upper.X, upper.Y + 22, upper.Width, 18);
        TextRenderer.DrawText(e.Graphics, disk.Key, Font, upper, Color.White,
            TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
        TextRenderer.DrawText(e.Graphics, Capacity(disk.Size) + "   " + disk.Style + "   " + (disk.Offline ? "脱机" : "联机"),
            Font, lower, Color.FromArgb(187, 211, 229), TextFormatFlags.EndEllipsis);
        if ((e.State & DrawItemState.Focus) != 0) e.DrawFocusRectangle();
    }

    private DesktopDisk ActiveDisk()
    {
        if (disks.SelectedItem == null) throw new InvalidOperationException("请先选择一块磁盘。");
        return (DesktopDisk)disks.SelectedItem;
    }

    private MapRegion ActiveRegion()
    {
        if (partitions.SelectedItems.Count != 1) throw new InvalidOperationException("请先在分区列表中选择一项。");
        return (MapRegion)partitions.SelectedItems[0].Tag;
    }

    private void RefreshDisks()
    {
        int selected = disks.SelectedItem == null ? -1 : ActiveDisk().Number;
        Run("读取磁盘", async delegate
        {
            DesktopDisk[] current = await Task.Run(() => DesktopStorage.Scan());
            SetInventory(current, selected);
        });
    }

    private void SetInventory(DesktopDisk[] current, int selected)
    {
        var previous = disks.SelectedItem as DesktopDisk;
        bool firstLoad = !inventoryLoaded && selected < 0;
        inventoryLoaded = true;
        inventory = current ?? new DesktopDisk[0];
        disks.Items.Clear();
        disks.Items.AddRange(inventory);
        int index = firstLoad && inventory.Length != 0 ? 0 : Array.FindIndex(inventory, disk =>
            disk.Number == selected && (previous == null || DesktopStorage.SameDevice(previous, disk)));
        disks.SelectedIndex = index;
        if (index < 0)
        {
            ShowDisk();
            if (previous != null) Append("原磁盘已断开或身份发生变化。请重新选择磁盘。");
        }
        disks.Invalidate();
    }

    private void ShowDisk()
    {
        DesktopDisk disk = disks.SelectedItem as DesktopDisk;
        title.Text = disk == null ? "请选择磁盘" : disk.Key;
        details.Text = disk == null ? "" : String.Format("{0}   ·   {1}   ·   逻辑扇区 {2} B   ·   {3}   ·   序列号 {4}",
            Capacity(disk.Size), disk.Style, disk.Sector, disk.Offline ? "脱机" : "联机",
            String.IsNullOrEmpty(disk.Serial) ? "未知" : disk.Serial);
        var regions = disk == null || !disk.LayoutKnown ? new List<MapRegion>() : MapRegion.Build(disk);
        if (disk != null && !disk.LayoutKnown) details.Text += "   ·   布局未读取";
        map.SetDisk(disk, regions);
        partitions.BeginUpdate();
        partitions.Items.Clear();
        foreach (MapRegion region in regions)
        {
            DesktopPartition partition = region.Partition;
            var row = new ListViewItem(partition == null ? "未分配" :
                "分区 " + partition.Number + (HasDriveLetter(partition) ? "  " + partition.Letter + ":" : ""));
            row.SubItems.Add(partition == null ? "" : partition.Label);
            row.SubItems.Add(partition == null ? "" : String.IsNullOrEmpty(partition.FileSystem) ?
                partition.Type : partition.FileSystem);
            row.SubItems.Add(Capacity(region.Size));
            bool known = partition != null && partition.VolumeSize.HasValue && partition.Available.HasValue &&
                partition.VolumeSize.Value > 0 && partition.Available.Value >= 0 && partition.Available.Value <= partition.VolumeSize.Value;
            row.SubItems.Add(known ? Capacity(partition.VolumeSize.Value - partition.Available.Value) : "—");
            row.SubItems.Add(known ? Capacity(partition.Available.Value) : "—");
            if (partitions.Items.Count % 2 != 0) row.BackColor = Surface;
            SectorRange range;
            bool valid = PartitionSelection.TryRange(disk, region, out range);
            row.SubItems.Add(valid ? range.First.ToString("N0") : "未知");
            row.SubItems.Add(valid ? range.Last.ToString("N0") : "未知");
            var alignment = row.SubItems.Add(partition == null ? "—" : !valid ? "未知" :
                partition.Offset % 4096 == 0 ? "已对齐" : "未对齐");
            if (alignment.Text == "未对齐") { row.UseItemStyleForSubItems = false; alignment.ForeColor = Color.DarkOrange; }
            row.Tag = region;
            partitions.Items.Add(row);
        }
        partitions.EndUpdate();
        UpdateProperties();
        SetCommandAvailability();
    }

    private void UpdateProperties()
    {
        DesktopDisk disk = disks.SelectedItem as DesktopDisk;
        if (disk == null) { properties.Text = ""; return; }
        var lines = new List<string>
        {
            "总容量 " + disk.Size.ToString("N0") + " 字节  ·  总扇区 " +
                (disk.Sector > 0 ? (disk.Size / disk.Sector).ToString("N0") : "未知") +
                "  ·  物理扇区 " + (disk.PhysicalSector > 0 ? disk.PhysicalSector + " B" : "未知") +
                "  ·  接口 " + (disk.Bus ?? "未知") + "  ·  健康状态 " + (disk.Health == "Healthy" ? "正常" :
                    disk.Health == "Warning" ? "警告" : disk.Health == "Unhealthy" ? "异常" :
                    String.IsNullOrEmpty(disk.Health) || disk.Health == "Unknown" ? "未知" : disk.Health)
        };
        MapRegion region = partitions.SelectedItems.Count == 0 ? null : (MapRegion)partitions.SelectedItems[0].Tag;
        DesktopPartition part = region == null ? null : region.Partition;
        if (part != null)
        {
            lines.Add("分区 " + part.Number + "  ·  起始偏移 " + part.Offset.ToString("N0") + " 字节  ·  长度 " + part.Size.ToString("N0") + " 字节");
            if (part.Offset >= 0) lines.Add("4K 对齐检查  ·  " + (part.Offset % 4096 == 0 ?
                "起始位置已对齐" : "起始位置超出上一个 4 KiB 边界 " + (part.Offset % 4096) + " 字节"));
            if (part.VolumeSize.HasValue && part.Available.HasValue)
                lines.Add("已用 " + Capacity(part.VolumeSize.Value - part.Available.Value) + "  ·  可用 " + Capacity(part.Available.Value)
                    + "  ·  簇大小 " + (part.Cluster.GetValueOrDefault() > 0 ? part.Cluster.Value + " B" : "未知"));
            if (!String.IsNullOrEmpty(part.Guid)) lines.Add("分区 GUID  " + part.Guid);
            if (!String.IsNullOrEmpty(part.TypeGuid)) lines.Add("类型 GUID  " + part.TypeGuid);
            if (!String.IsNullOrEmpty(part.VolumePath)) lines.Add("卷路径  " + part.VolumePath);
        }
        if (region == null && disk.LayoutKnown && disk.Partitions != null)
        {
            int count = disk.Partitions.Length;
            int aligned = disk.Partitions.Count(p => p.Offset >= 0 && p.Offset % 4096 == 0);
            lines.Add("共 " + count + " 个分区  ·  " + aligned + " 个起始位置已按 4 KiB 对齐");
            lines.Add("单击分区查看详情，右键选择操作。双击带盘符的联机分区可浏览文件。");
        }
        properties.Lines = lines.ToArray();
    }

    private void SetCommandAvailability()
    {
        if (preview || busy) return;
        DesktopDisk disk = disks.SelectedItem as DesktopDisk;
        MapRegion area = partitions.SelectedItems.Count == 0 ? null : partitions.SelectedItems[0].Tag as MapRegion;
        DesktopPartition part = area == null ? null : area.Partition;
        bool canChange = disk != null && !disk.ReadOnly && !disk.Protected;
        bool online = disk != null && !disk.Offline;
        toolsButton.Enabled = disk != null;
        analyzeButton.Enabled = browseButton.Enabled = online && part != null && HasDriveLetter(part);
        backupButton.Enabled = disk != null;
        restoreButton.Enabled = canChange;
        cloneButton.Enabled = disk != null && disk.Offline && !disk.Protected;
        createButton.Enabled = canChange && online && disk.Style != "RAW" && area != null &&
            part == null && area.Size >= 3 * DesktopStorage.MiB;
        resizeButton.Enabled = canChange && online && part != null && !part.Protected &&
            (part.FileSystem == "NTFS" || part.FileSystem == "ReFS");
        tableButton.Enabled = disk != null && !disk.Protected && (disk.Offline
            ? !disk.ReadOnly || disk.Style == "GPT"
            : canChange && disk.LayoutKnown && disk.Partitions.Length == 0);
        onlineButton.Enabled = canChange;
        recoveryButton.Enabled = disk != null;
    }

    private void SelectPartition(MapRegion region)
    {
        foreach (ListViewItem item in partitions.Items)
        {
            item.Selected = ReferenceEquals(item.Tag, region);
            if (item.Selected) item.EnsureVisible();
        }
    }

    private void Backup()
    {
        DesktopDisk disk = ActiveDisk();
        using (var form = new ChoiceDialog("备份磁盘", Describe(disk)))
        {
            ComboBox method = form.Choice("备份范围", "完整磁盘", "选择分区或指定扇区", "已用块（Linux 救援环境）");
            if (form.ShowDialog(this) != DialogResult.OK) return;
            if (method.SelectedIndex == 2)
            {
                MessageBox.Show(this, "请在 Linux 救援环境运行 DiskRescue-Used.py backup。生成的 IMG 可在本界面校验及还原。", Text);
                return;
            }
            if (method.SelectedIndex == 1)
            {
                BackupRanges(disk, null);
                return;
            }
            RequireOffline(disk);
            string path = ChooseImage(true);
            if (path == null) return;
            RequireDifferentImageDisk(path, disk);
            Backend(new[] { "backup", DiskNumber(disk), path }, null, disk);
        }
    }

    private void BackupRanges(DesktopDisk disk, DesktopPartition selected)
    {
        bool previewOnly = !disk.Offline || disk.Protected;
        using (var plan = new PartitionSelection(disk, selected,
            previewOnly ? "预览备份范围 · 确认可复制 LBA，实际备份需脱机" : "选择备份范围"))
        {
            if (plan.ShowDialog(this) != DialogResult.OK) return;
            if (previewOnly)
            {
                Append("备份范围预览 · " + disk.Key + Environment.NewLine + plan.Coverage + Environment.NewLine + plan.Ranges);
                if (MessageBox.Show(this, "范围已记录。实际备份需要磁盘脱机，系统盘需在救援环境操作。\n要将选定的 LBA 复制到剪贴板吗？",
                    "备份范围预览", MessageBoxButtons.YesNo, MessageBoxIcon.Information) == DialogResult.Yes)
                    Clipboard.SetText(plan.Ranges);
                return;
            }
            RequireOffline(disk);
            string path = ChooseImage(true);
            if (path == null) return;
            RequireDifferentImageDisk(path, disk);
            Backend(new[] { "backup-sectors", DiskNumber(disk), path, plan.Ranges }, null, disk, plan.Coverage);
        }
    }

    internal sealed class RestoreChoice
    {
        public readonly string Text, Verb, Note;
        public RestoreChoice(string text, string verb, string note = "")
        {
            Text = text;
            Verb = verb;
            Note = note;
        }
    }

    internal static RestoreChoice[] RestoreChoices(DiskImage plan)
    {
        if (plan.Mode == "gpt")
            return new[] { new RestoreChoice("恢复 GPT 分区表", "restore-gpt",
                "将覆盖目标 GPT 元数据。请选择原磁盘或分区位置完全一致的脱机磁盘。") };
        if (!plan.WholeDisk)
            return new[] { new RestoreChoice("写入镜像内的指定扇区", "restore-sectors") };
        if (!String.IsNullOrEmpty(plan.TargetProfile))
            return new[] { new RestoreChoice("写入已匹配的整盘镜像", "restore-matched") };

        return new[]
        {
            new RestoreChoice("只还原 · 保留源盘 ID", "restore", "写入前将校验镜像并要求确认目标磁盘。"),
            new RestoreChoice("还原并匹配 · 先采集目标盘 ID", "restore-match",
                "此步只采集目标 ID。在 Linux 救援环境准备匹配镜像后，回到此界面选取它。")
        };
    }

    private void Restore()
    {
        DesktopDisk disk = ActiveDisk();
        RequireOffline(disk);
        string path = ChooseImage(false);
        if (path == null) return;
        RequireDifferentImageDisk(path, disk);
        DiskImage plan = Imaging.ReadManifest(path);
        RestoreChoice[] choices = RestoreChoices(plan);
        string description = "目标盘 · " + Describe(disk) + "\n镜像 · " + Path.GetFileName(path)
            + " · " + Capacity(plan.DiskBytes);
        using (var form = new ChoiceDialog("还原镜像", description, "下一步"))
        {
            ComboBox method = form.Choice("还原方式", choices.Select(choice => choice.Text).ToArray());
            if (!String.IsNullOrEmpty(choices[0].Note))
            {
                Label note = form.Note(choices[0].Note);
                method.SelectedIndexChanged += delegate
                {
                    note.Text = choices[method.SelectedIndex].Note;
                };
            }
            if (form.ShowDialog(this) != DialogResult.OK) return;
            RestoreChoice selected = choices[method.SelectedIndex];
            string command = selected.Verb;
            Backend(new[] { command, path, DiskNumber(disk) }, disk, command == "restore-match" ? disk : null);
        }
    }

    private void DiskTools()
    {
        DesktopDisk source = ActiveDisk();
        var menu = new ContextMenuStrip();
        Action<string, Action, bool> add = (label, action, enabled) => {
            var item = menu.Items.Add(label);
            item.Enabled = enabled;
            item.Click += delegate {
                if (busy || disks.SelectedItem != source) return;
                try { action(); }
                catch (Exception ex) { ShowError(ex); }
            };
        };
        add("检查分区布局    F12", () => LayoutCheck.ShowFor(this, source), true);
        add("导出磁盘报告…", () => DiskReport.Export(this, source), true);
        add("分析所选分区的空间占用…", AnalyzeSpace, analyzeButton.Enabled);
        menu.Items.Add(new ToolStripSeparator());
        bool offline = source.Offline && !source.Protected;
        if (!offline) add("以下操作需要非系统盘处于脱机状态", null, false);
        add("检查 GPT 主备表（只读）…", () => CheckGpt(source), offline);
        add("搜索可能丢失的分区…", () => ReadDisk(source, 0), offline);
        add("磁盘读取测试…", () => ReadDisk(source, 1), offline);
        add("查看扇区（只读）…", () => ReadDisk(source, 2), offline);
        menu.Closed += delegate { BeginInvoke(new Action(menu.Dispose)); };
        menu.Show(toolsButton, new Point(0, toolsButton.Height));
    }

    private void CheckGpt(DesktopDisk source)
    {
        RequireOffline(source);
        Run("检查 GPT 主备表", async delegate
        {
            string report = await Task.Run(() => {
                using (var disk = new PhysicalDisk(source.Number, false, false))
                {
                    DesktopStorage.CheckBackupSource(source, disk);
                    return GptTables.Inspect(disk.Length, disk.Sector, disk.Read);
                }
            });
            Append(source.Key + "  ·  " + report.Split('\n')[0].Trim());
            LayoutCheck.ShowReport(this, "检查 GPT 主备表 · 只读", Describe(source) + "\r\n\r\n" + report);
        });
    }

    private void ReadDisk(DesktopDisk source, int selection)
    {
        RequireOffline(source);
        using (var disk = new PhysicalDisk(source.Number, false, false))
        {
            DesktopStorage.CheckBackupSource(source, disk);
            if (selection == 0) PartitionSearch.ShowFor(this, source, disk);
            else if (selection == 1)
                using (var check = new SurfaceCheck(source, disk)) check.ShowDialog(this);
            else
                using (var viewer = new ImageSectors(source.Key, disk.Length, disk.Sector, disk.Read, 0))
                    viewer.ShowDialog(this);
        }
    }

    private void Clone()
    {
        DesktopDisk source = ActiveDisk();
        RequireOffline(source);
        using (var form = new ChoiceDialog("克隆扇区", "源盘：" + Describe(source)))
        {
            var candidates = inventory.Where(disk => disk.Number != source.Number && disk.Offline
                && !disk.Protected && !disk.ReadOnly).ToArray();
            if (candidates.Length == 0) throw new IOException("需要另一块脱机、可写的目标盘。");
            ComboBox targets = form.Choice("目标磁盘", candidates.Select(Describe).ToArray());
            if (form.ShowDialog(this) != DialogResult.OK) return;
            DesktopDisk target = candidates[targets.SelectedIndex];
            using (var plan = new PartitionSelection(source, null, "选择要克隆的范围"))
            {
                if (plan.ShowDialog(this) != DialogResult.OK) return;
                Backend(new[] { "clone-sectors", DiskNumber(source), DiskNumber(target), plan.Ranges },
                    target, source, plan.Coverage);
            }
        }
    }

    private void ImageTools()
    {
        using (var form = new ChoiceDialog("镜像检查", "选择 IMG 和同名 IMG.XML 所在的目录。"))
        {
            ComboBox mode = form.Choice("操作", "检查 SHA-256", "查看镜像布局和来源", "只读查看镜像扇区", "搜索镜像中的分区");
            if (form.ShowDialog(this) != DialogResult.OK) return;
            string path = ChooseImage(false);
            if (path == null) return;
            if (mode.SelectedIndex == 3) PartitionSearch.ShowFor(this, path);
            else if (mode.SelectedIndex == 2)
            {
                DiskImage image = Imaging.ReadManifest(path);
                using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var viewer = new ImageSectors(path, image, stream))
                    viewer.ShowDialog(this);
            }
            else Backend(new[] { mode.SelectedIndex == 0 ? "verify" : "inspect", path }, null);
        }
    }

    private void Create()
    {
        DesktopDisk disk = ActiveDisk();
        MapRegion region = ActiveRegion();
        if (region.Partition != null || region.Size < 3 * DesktopStorage.MiB)
            throw new IOException("请选择容量足够的未分配区域。");
        long offset = Math.Max(DesktopStorage.MiB,
            ((region.Offset + DesktopStorage.MiB - 1) / DesktopStorage.MiB) * DesktopStorage.MiB);
        long limit = (Math.Min(disk.Size - DesktopStorage.MiB, region.Offset + region.Size) - offset) / DesktopStorage.MiB;
        if (limit < 1) throw new IOException("该区域没有可用的对齐空间。");
        using (var form = new ChoiceDialog("创建分区", Describe(disk) + "\n可分配 " + Capacity(limit * DesktopStorage.MiB)))
        {
            NumericUpDown size = form.SizeField("分区容量 MiB", 1, limit, limit);
            ComboBox format = form.Choice("新分区", "创建并格式化为 NTFS", "只创建分区");
            if (form.ShowDialog(this) != DialogResult.OK) return;
            long bytes = (long)size.Value * DesktopStorage.MiB;
            bool formatNtfs = format.SelectedIndex == 0;
            if (ConfirmChange(disk, "从偏移 " + Capacity(offset) + " 创建 " + Capacity(bytes) +
                (formatNtfs ? " 分区，并格式化为 NTFS。" : " 分区。")))
                Mutate("创建分区", disk, () => DesktopStorage.Create(disk, offset, bytes, formatNtfs));
        }
    }

    private void ResizePartition()
    {
        DesktopDisk disk = ActiveDisk();
        DesktopPartition part = ActiveRegion().Partition;
        if (part == null) throw new IOException("请选择要调整的数据分区。");
        Run("查询可调整容量", async delegate
        {
            ResizeLimits limits = await Task.Run(() => DesktopStorage.Limits(disk, part));
            long unit = DesktopStorage.MiB;
            long low = (limits.Minimum + unit - 1) / unit, high = limits.Maximum / unit;
            if (low >= high) throw new IOException("Windows 没有报告可调整的容量范围。");
            using (var form = new ChoiceDialog("调整大小", Describe(disk) + "\n分区 " + part.Number + " · 当前 " + Capacity(part.Size)))
            {
                NumericUpDown size = form.SizeField("新容量 MiB", low, high, Math.Max(low, Math.Min(high, part.Size / unit)));
                if (form.ShowDialog(this) != DialogResult.OK) return;
                long bytes = (long)size.Value * unit;
                if (bytes == part.Size || !ConfirmChange(disk, "将分区 " + part.Number + " 调整为 " + Capacity(bytes) + "。"))
                    return;
                await Task.Run(() => DesktopStorage.Resize(disk, part, bytes));
                await Reload(disk.Number);
            }
        });
    }

    private void Table()
    {
        DesktopDisk disk = ActiveDisk();
        if (disk.Offline)
        {
            RequireOffline(disk);
            string[] actions = disk.ReadOnly ? new[] { "备份 GPT 分区表" } :
                new[] { "备份 GPT 分区表", "恢复 GPT 分区表" };
            int selection;
            using (var form = new ChoiceDialog("GPT 分区表工具", Describe(disk)))
            {
                var choice = form.Choice("操作", actions);
                form.Note("备份范围包括 GPT 主表、备份表及保护性 MBR。分区数据需另行备份。");
                if (form.ShowDialog(this) != DialogResult.OK) return;
                selection = choice.SelectedIndex;
            }
            string path = ChooseImage(selection == 0);
            if (path == null) return;
            RequireDifferentImageDisk(path, disk);
            if (selection == 0) Backend(new[] { "backup-gpt", DiskNumber(disk), path }, null, disk);
            else Backend(new[] { "restore-gpt", path, DiskNumber(disk) }, disk);
            return;
        }
        if (!disk.LayoutKnown) throw new IOException("无法读取当前布局，请刷新后重试。");
        if (disk.Partitions.Length != 0)
            throw new IOException("此操作用于空盘。有分区的磁盘可以通过扇区备份保存分区表。");
        using (var form = new ChoiceDialog("分区表", Describe(disk) + "\n空盘初始化或转换分区表。"))
        {
            ComboBox kind = form.Choice("目标分区表", "GPT", "MBR");
            if (form.ShowDialog(this) != DialogResult.OK) return;
            string type = (string)kind.SelectedItem;
            if (disk.Style != type && ConfirmChange(disk, "将空盘的分区表类型设置为 " + type + "。"))
                Mutate("设置分区表", disk, () => DesktopStorage.SetTable(disk, type));
        }
    }

    private void ChangeOnline()
    {
        DesktopDisk disk = ActiveDisk();
        if (ConfirmChange(disk, disk.Offline ? "将磁盘联机。" : "将磁盘脱机，关闭该磁盘上的卷。"))
            Mutate("更改磁盘状态", disk, () => DesktopStorage.Online(disk, disk.Offline));
    }

    private void Recover()
    {
        DesktopDisk source = ActiveDisk();
        MapRegion area = partitions.SelectedItems.Count == 0 ? null : (MapRegion)partitions.SelectedItems[0].Tag;
        DesktopPartition active = area == null ? null : area.Partition;
        var destinations = from disk in inventory
            where disk.Number != source.Number && !disk.Offline && !disk.ReadOnly
            from part in disk.Partitions
            where !String.IsNullOrEmpty(part.Letter)
            select new { Disk = disk, Part = part };
        var options = destinations.ToArray();
        if (options.Length == 0) throw new IOException("请选择另一块可写磁盘保存文件。");
        var sourceParts = source.Partitions.OrderBy(part => part.Offset).ToArray();
        using (var form = new ChoiceDialog("文件恢复", "读取来源 · " + Describe(source), "开始恢复"))
        {
            var scopes = new List<string> { "整个磁盘 · 扫描全部扇区" };
            scopes.AddRange(sourceParts.Select(part => "分区 " + part.Number + " · " + part.Label + " · "
                + (String.IsNullOrEmpty(part.Letter) ? "无盘符" : part.Letter + ":") + " · " + Capacity(part.Size)));
            ComboBox scope = form.Choice("扫描范围", scopes.ToArray());
            if (active != null) scope.SelectedIndex = Array.IndexOf(sourceParts, active) + 1;
            ComboBox destination = form.Choice("保存到", options.Select(option => option.Part.Letter + ": · " + option.Disk.Key).ToArray());
            ComboBox mode = form.Choice("恢复方式", "扫描全部扇区");
            CheckBox keep = form.Toggle("保留读取镜像");
            Label note = form.Note("");
            Action describeMethod = delegate
            {
                DesktopPartition part = scope.SelectedIndex <= 0 ? null : sourceParts[scope.SelectedIndex - 1];
                bool metadata = mode.SelectedIndex >= 0 && mode.Text.StartsWith("按文件系统", StringComparison.Ordinal);
                keep.Enabled = !metadata;
                long bytes = part == null ? source.Size : part.Size;
                note.Text = metadata ? "不按文件名筛选。Windows File Recovery 将尽可能保留原文件名。" :
                    "源盘须脱机。保存盘需至少 " + Capacity(bytes) + " 存放读取镜像，另需文件输出空间。";
                if (part == null) note.Text += "\n整盘按文件签名扫描，结果也可能包含仍存在的文件。";
            };
            Action changeScope = delegate
            {
                DesktopPartition part = scope.SelectedIndex <= 0 ? null : sourceParts[scope.SelectedIndex - 1];
                mode.Items.Clear();
                if (part != null && !source.Offline && !String.IsNullOrEmpty(part.Letter))
                {
                    mode.Items.Add("按文件系统恢复");
                    if (part.FileSystem == "NTFS") mode.Items.Add("按文件系统深度恢复");
                }
                if (part != null) mode.Items.Add("扫描分区空闲区");
                mode.Items.Add("扫描全部扇区");
                mode.SelectedIndex = 0;
                describeMethod();
            };
            mode.SelectedIndexChanged += delegate { describeMethod(); };
            scope.SelectedIndexChanged += delegate { changeScope(); };
            changeScope();
            if (form.ShowDialog(this) != DialogResult.OK) return;
            var selected = options[destination.SelectedIndex];
            DesktopPartition input = scope.SelectedIndex <= 0 ? null : sourceParts[scope.SelectedIndex - 1];
            string method = (string)mode.SelectedItem;
            if (method.StartsWith("按文件系统", StringComparison.Ordinal))
            {
                Run("按文件系统恢复", async delegate
                {
                    await Task.Run(() =>
                    {
                        bool deep = method == "按文件系统深度恢复" || input.FileSystem != "NTFS";
                        DesktopStorage.CheckRecoveryVolumes(source, input.Letter, selected.Disk, selected.Part.Letter, deep);
                        StartRecovery(input.Letter, selected.Part.Letter, input.FileSystem == "NTFS", deep);
                    });
                    ShowResults(selected.Part.Letter + @":\");
                    Append("请查看保存盘根目录中的 Recovery 文件夹。");
                });
                return;
            }
            RequireOffline(source);
            bool preserve = keep.Checked;
            bool freeOnly = method == "扫描分区空闲区";
            string engine = ChoosePhotoRec();
            if (engine == null) return;
            Run("扫描可恢复文件", async delegate
            {
                using (var stop = new CancellationTokenSource())
                {
                    recoveryStop = stop;
                    stopRecovery.Enabled = stopRecovery.Visible = true;
                    try
                    {
                        string folder = await Task.Run(() => RecoveryScan.AcquireAndScan(source, input, selected.Disk,
                            selected.Part.Letter, engine, freeOnly, preserve, Append, stop.Token));
                        ShowResults(folder);
                        int count = Directory.EnumerateDirectories(folder, "files.*")
                            .Sum(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                            .Count(path => !String.Equals(Path.GetFileName(path), "report.xml", StringComparison.OrdinalIgnoreCase)));
                        Append(String.Format("扫描结束，输出 {0:N0} 个文件。结果位于 {1}", count, folder));
                    }
                    finally
                    {
                        stopRecovery.Visible = false;
                        recoveryStop = null;
                    }
                }
            });
        }
    }

    private void ShowResults(string folder)
    {
        resultsFolder = folder;
        openResults.Visible = true;
    }

    private string ChoosePhotoRec()
    {
        string candidate = RecoveryScan.FindPhotoRec();
        if (candidate != null) return candidate;
        using (var setup = new ChoiceDialog("连接 PhotoRec",
            "第一次使用扇区扫描时，请解压 CGSecurity 的 Windows x64 版 PhotoRec。选择其中的 photorec_win.exe。", "选择工具"))
        {
            setup.Link("打开 CGSecurity 官方下载页", "https://www.cgsecurity.org/wiki/TestDisk_Download");
            if (setup.ShowDialog(this) != DialogResult.OK) return null;
        }
        using (var dialog = new OpenFileDialog
        {
            Title = "选择从 CGSecurity 官方版解压的 photorec_win.exe",
            Filter = "PhotoRec (photorec_win.exe)|photorec_win.exe",
            CheckFileExists = true
        })
        {
            if (dialog.ShowDialog(this) != DialogResult.OK) return null;
            if (!String.Equals(Path.GetFileName(dialog.FileName), "photorec_win.exe", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请选择 CGSecurity 的 photorec_win.exe。");
            return dialog.FileName;
        }
    }

    private static void StartRecovery(string source, string destination, bool ntfs, bool extensive)
    {
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            @"Microsoft\WindowsApps\winfr.exe");
        if (!File.Exists(path))
            throw new IOException("未找到 Windows File Recovery。请从 Microsoft Store 安装微软的 Windows File Recovery。");
        string argument = source + ": " + destination + ": "
            + (ntfs ? (extensive ? "/segment" : "/ntfs") + " /e /k /g" : "/extensive");
        using (var process = Process.Start(new ProcessStartInfo(path, argument) { UseShellExecute = true }))
        {
            if (process == null) throw new IOException("Windows File Recovery 未能启动。");
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException("Windows File Recovery 返回 " + process.ExitCode + "。");
        }
    }

    private bool ConfirmChange(DesktopDisk disk, string action)
    {
        return MessageBox.Show(this, Describe(disk) + "\n\n" + action,
            "确认磁盘变更", MessageBoxButtons.OKCancel, MessageBoxIcon.Warning,
            MessageBoxDefaultButton.Button2) == DialogResult.OK;
    }

    private void Backend(string[] args, DesktopDisk expected, DesktopDisk source = null, string selection = null)
    {
        var names = new Dictionary<string, string>
        {
            { "backup", "备份整盘" }, { "backup-sectors", "备份指定扇区" }, { "verify", "校验镜像" },
            { "inspect", "查看镜像" }, { "restore", "还原整盘" }, { "restore-sectors", "还原指定扇区" },
            { "restore-match", "采集目标盘 ID" }, { "restore-matched", "写入匹配镜像" }, { "clone-sectors", "克隆指定扇区" },
            { "backup-gpt", "备份 GPT 分区表" }, { "restore-gpt", "恢复 GPT 分区表" }
        };
        Run(names[args[0]], async delegate
        {
            await Task.Run(() =>
            {
                TextWriter original = Console.Out;
                using (var writer = new WindowLog(Append))
                {
                    try
                    {
                        Console.SetOut(writer);
                        Program.Run(args, (current, plan) =>
                        {
                            DesktopStorage.CheckBackupSource(expected, current, true);
                            bool approved = (bool)Invoke(new Func<bool>(() => ConfirmRawWrite(current, plan)));
                            if (!approved) throw new OperationCanceledException("已取消写盘。");
                            DesktopStorage.CheckBackupSource(expected, current, true);
                        }, source == null ? (Action<PhysicalDisk>)null :
                            current => DesktopStorage.CheckBackupSource(source, current), selection);
                    }
                    finally { Console.SetOut(original); }
                }
            });
            if (expected != null) await Reload(expected.Number);
        });
    }

    private bool ConfirmRawWrite(PhysicalDisk target, DiskImage plan)
    {
        using (var form = new ChoiceDialog("确认写入目标盘", target.Label + "\n" +
            (plan.WholeDisk ? "此操作会覆盖整块目标磁盘。" : plan.Mode == "gpt" ?
                "此操作会覆盖 GPT 主表、备份表及保护性 MBR。分区位置必须与盘上数据一致。" : "此操作会覆盖以下扇区。"), "确认覆盖"))
        {
            form.ReadOnlyDetails("目标写入范围", Program.WriteCoverage(plan));
            if (plan.Mode == "used") form.Note("已用块镜像还原时，未保存的区域也会清零。");
            string expected = "ERASE " + target.Number.ToString(CultureInfo.InvariantCulture);
            TextBox text = form.Field("输入 " + expected, "");
            return form.ShowDialog(this) == DialogResult.OK && text.Text == expected;
        }
    }

    private static void RequireOffline(DesktopDisk disk)
    {
        if (!disk.Offline || disk.Protected)
            throw new IOException("请选择脱机的磁盘。系统盘须在救援环境中操作。");
    }

    private void RequireDifferentImageDisk(string path, DesktopDisk disk)
    {
        string root = Path.GetPathRoot(path);
        if (root.Length < 2 || root[1] != ':') return;
        if (disk.Partitions.Any(partition => String.Equals(partition.Letter, root.Substring(0, 1),
            StringComparison.OrdinalIgnoreCase)))
            throw new IOException("镜像文件须放在另一块磁盘。");
    }

    private string ChooseImage(bool save)
    {
        using (FileDialog dialog = save ? (FileDialog)new SaveFileDialog { OverwritePrompt = false } : new OpenFileDialog())
        {
            dialog.Title = save ? "选择新镜像保存位置" : "选择 IMG 镜像";
            dialog.Filter = "DiskRescue 镜像 (*.img)|*.img";
            dialog.DefaultExt = "img";
            dialog.AddExtension = true;
            return dialog.ShowDialog(this) == DialogResult.OK ? dialog.FileName : null;
        }
    }

    private void Mutate(string label, DesktopDisk disk, Action action)
    {
        Run(label, async delegate
        {
            Exception failure = null;
            try { await Task.Run(action); }
            catch (Exception error) { failure = error; }
            await Reload(disk.Number);
            if (failure != null) throw failure;
        });
    }

    private async Task Reload(int selected)
    {
        DesktopDisk[] current = await Task.Run(() => DesktopStorage.Scan());
        SetInventory(current, selected);
    }

    private async void Run(string operation, Func<Task> task)
    {
        busy = true;
        disks.Enabled = false;
        foreach (Control command in commands) command.Enabled = false;
        status.Text = "正在执行  ·  " + operation;
        Append(operation);
        try { await task(); status.Text = "已完成  ·  " + operation; }
        catch (OperationCanceledException) { status.Text = "已停止  ·  " + operation; Append(status.Text); }
        catch (Exception error) { ShowError(error); }
        finally
        {
            busy = false;
            disks.Enabled = true;
            foreach (Control command in commands) command.Enabled = true;
            SetCommandAvailability();
        }
    }

    private void Append(string message)
    {
        if (InvokeRequired) { BeginInvoke(new Action<string>(Append), message); return; }
        log.AppendText(message.TrimEnd() + Environment.NewLine);
    }

    private void ShowError(Exception error)
    {
        string message = error.GetBaseException().Message;
        status.Text = message;
        Append(message);
        MessageBox.Show(this, message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    }

    public void ExportPreview(string path)
    {
        status.Text = "预览数据";
        ShowInTaskbar = false;
        Opacity = 0;
        Show();
        Application.DoEvents();
        PerformLayout();
        using (var image = new Bitmap(Width, Height))
        {
            DrawToBitmap(image, new Rectangle(Point.Empty, Size));
            image.Save(path);
        }
        Hide();
    }

    private static string DiskNumber(DesktopDisk disk) { return disk.Number.ToString(CultureInfo.InvariantCulture); }
    private static string Describe(DesktopDisk disk) { return disk.Key + " · " + Capacity(disk.Size) + " · " + disk.Serial; }

    internal static string Capacity(long bytes)
    {
        if (bytes < DesktopStorage.MiB) return bytes.ToString("N0") + " B";
        if (bytes < 1024 * DesktopStorage.MiB) return (bytes / (double)DesktopStorage.MiB).ToString("N1") + " MiB";
        return (bytes / (1024d * DesktopStorage.MiB)).ToString("N1") + " GiB";
    }

    private static DesktopDisk[] PreviewDisks()
    {
        const long unit = DesktopStorage.MiB;
        return new[]
        {
            new DesktopDisk { Number = 0, Name = "NVMe SSD", Style = "GPT", Sector = 512,
                LayoutKnown = true, PhysicalSector = 4096, Bus = "NVMe", Health = "Healthy",
                Size = 524288 * unit, Serial = "NV4-24A891", Protected = true, Partitions = new[] {
                    new DesktopPartition { Number = 1, Label = "EFI", Type = "System", Letter = "", Offset = unit, Size = 300 * unit, FileSystem = "FAT32" },
                    new DesktopPartition { Number = 2, Label = "Windows", Letter = "C", Offset = 301 * unit, Size = 347000 * unit,
                        FileSystem = "NTFS", VolumeSize = 347000 * unit, Available = 102400 * unit, Cluster = 4096 },
                    new DesktopPartition { Number = 3, Label = "资料", Letter = "D", Offset = 347301 * unit, Size = 129300 * unit, FileSystem = "NTFS" },
                    new DesktopPartition { Number = 4, Label = "恢复环境", Type = "Recovery", Letter = "", Offset = 476601 * unit, Size = 940 * unit, FileSystem = "NTFS" }
                }},
            new DesktopDisk { Number = 1, Name = "便携式备份盘", Style = "GPT", Sector = 512, Size = 1048576 * unit,
                LayoutKnown = true, PhysicalSector = 4096, Bus = "USB", Health = "Healthy",
                Serial = "USB-009238", Partitions = new DesktopPartition[0] }
        };
    }
}
