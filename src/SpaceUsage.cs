using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class SpaceUsage : Form
{
    internal sealed class Entry
    {
        internal string Path;
        internal bool Folder;
        internal long Bytes, Files;
    }

    internal sealed class Scan
    {
        internal long Files, Bytes, Skipped, Items;
        internal readonly List<Entry> Largest = new List<Entry>();
        internal readonly List<Entry> BigFiles = new List<Entry>();

        private static bool AccessibleError(Exception ex)
        {
            return ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException;
        }

        internal void Read(string root, CancellationToken stop)
        {
            var stack = new Stack<string>();
            if ((File.GetAttributes(root) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("此目录是链接或挂载点，请选择原始目录。");
            foreach (string path in Directory.EnumerateFileSystemEntries(root))
            {
                stop.ThrowIfCancellationRequested();
                Entry item = new Entry { Path = path };
                stack.Push(path);
                while (stack.Count > 0)
                {
                    stop.ThrowIfCancellationRequested();
                    string current = stack.Pop();
                    try
                    {
                        FileAttributes attr = File.GetAttributes(current);
                        if ((attr & FileAttributes.ReparsePoint) != 0) { Skipped++; continue; }
                        if ((attr & FileAttributes.Directory) != 0)
                        {
                            item.Folder = true;
                            foreach (var child in new DirectoryInfo(current).EnumerateFileSystemInfos())
                            {
                                stop.ThrowIfCancellationRequested();
                                if (child is DirectoryInfo) stack.Push(child.FullName);
                                else Count(child.FullName, item);
                            }
                        }
                        else Count(current, item);
                    }
                    catch (Exception ex) { if (!AccessibleError(ex)) throw; Skipped++; }
                }
                if (!item.Folder && item.Files == 0) continue;
                Items++;
                if (Largest.Count < 200 || item.Bytes > Largest[Largest.Count - 1].Bytes)
                {
                    int i = Largest.FindIndex(e => e.Bytes < item.Bytes);
                    Largest.Insert(i < 0 ? Largest.Count : i, item);
                    if (Largest.Count > 200) Largest.RemoveAt(200);
                }
            }
        }

        private void Count(string path, Entry item)
        {
            try
            {
                FileInfo info = new FileInfo(path);
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { Skipped++; return; }
                long length = info.Length;
                if (BigFiles.Count < 100 || length > BigFiles[99].Bytes)
                {
                    int index = BigFiles.FindIndex(e => e.Bytes < length);
                    BigFiles.Insert(index < 0 ? BigFiles.Count : index, new Entry { Path = path, Bytes = length, Files = 1 });
                    if (BigFiles.Count > 100) BigFiles.RemoveAt(100);
                }
                item.Bytes += length;
                item.Files++;
                Interlocked.Add(ref Bytes, length);
                Interlocked.Increment(ref Files);
            }
            catch (Exception ex) { if (!AccessibleError(ex)) throw; Skipped++; }
        }
    }

    private readonly ListView list = new ListView { Dock = DockStyle.Fill, View = View.Details,
        FullRowSelect = true, MultiSelect = false, HideSelection = false };
    private readonly Button back = new Button { Text = "上一级", AutoSize = true };
    private readonly Button refresh = new Button { Text = "重新扫描", AutoSize = true };
    private readonly Button copy = new Button { Text = "复制路径", AutoSize = true };
    private readonly Label status = new Label { AutoSize = true, Padding = new Padding(6,6,0,0) };
    private readonly Label location = new Label { Dock = DockStyle.Top, Height = 32, AutoEllipsis = true };
    private CancellationTokenSource running;
    private readonly Stack<string> history = new Stack<string>();
    private string directory;
    private Scan result;
    private readonly CheckBox big = new CheckBox { Text = "大文件前 100", AutoSize = true, Padding = new Padding(0,4,0,0) };

    internal SpaceUsage(string root)
    {
        Text = "空间分析 · 只读";
        StartPosition = FormStartPosition.CenterParent;
        Font = SystemFonts.MessageBoxFont;
        AutoScaleMode = AutoScaleMode.Dpi;
        ClientSize = new Size(830, 510);
        MinimumSize = new Size(650, 390);
        Padding = new Padding(12);
        var bar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 40 };
        bar.Controls.AddRange(new Control[] { back, refresh, copy, big, status });
        list.Columns.Add("名称 · 双击进入文件夹", 340);
        list.Columns.Add("文件大小合计", 145, HorizontalAlignment.Right);
        list.Columns.Add("占比", 150);
        list.Columns.Add("文件数", 110, HorizontalAlignment.Right);
        Controls.Add(list);
        Controls.Add(new Label { Dock = DockStyle.Bottom, Height = 48, ForeColor = Color.DarkSlateGray,
            Text = "按文件大小显示前 200 项，百分比以本次已统计的文件为准。跳过链接点和无法访问的项目。\r\n硬链接按路径计数，压缩或稀疏文件按逻辑大小计算。合计不代表实际磁盘占用或可释放空间。" });
        Controls.Add(bar);
        Controls.Add(location);
        list.ShowItemToolTips = true;
        big.CheckedChanged += delegate { DisplayRows(); };
        Shown += delegate { Start(root); };
        FormClosing += delegate { if (running != null) running.Cancel(); };
        back.Click += delegate { if (history.Count > 0) Start(history.Pop()); };
        refresh.Click += delegate { if (running != null) running.Cancel(); else Start(directory); };
        copy.Click += delegate {
            try { Clipboard.SetText(list.SelectedItems.Count == 0 ? directory : ((Entry)list.SelectedItems[0].Tag).Path); }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = "剪贴板正忙，请重试。"; }
        };
        list.ItemActivate += delegate {
            if (running != null || list.SelectedItems.Count == 0) return;
            Entry e = (Entry)list.SelectedItems[0].Tag;
            if (e.Folder) { history.Push(directory); Start(e.Path); }
        };
    }

    private static string SizeOf(long n)
    {
        double v = n;
        int i = 0;
        while (v >= 1024 && i < 5) { v /= 1024; i++; }
        return v.ToString("0.##") + " " + new[] { "B","KiB","MiB","GiB","TiB","PiB" }[i];
    }

    private async void Start(string path)
    {
        result = null;
        directory = path;
        location.Text = path.Replace("&","&&");
        list.Items.Clear();
        back.Enabled = false;
        refresh.Text = "停止扫描";
        status.Text = "正在统计…";
        var scan = new Scan();
        using (var token = new CancellationTokenSource())
        using (var timer = new System.Windows.Forms.Timer { Interval = 250 })
        {
            running = token;
            timer.Tick += delegate { if (!IsDisposed) status.Text = "已统计 " + Interlocked.Read(ref scan.Files).ToString("N0") + " 个文件"; };
            timer.Start();
            try
            {
                await Task.Run(() => scan.Read(path, token.Token));
                if (IsDisposed) return;
                result = scan;
                DisplayRows();
                status.Text = SizeOf(scan.Bytes) + " · " + scan.Files.ToString("N0") + " 个文件 · 跳过 " + scan.Skipped + " 项";
            }
            catch (OperationCanceledException) { if (!IsDisposed) status.Text = "扫描已停止"; }
            catch (Exception ex) { if (!IsDisposed) { status.Text = "统计失败"; MessageBox.Show(this, ex.Message, "无法统计此目录"); } }
            finally
            {
                running = null;
                if (!IsDisposed) { refresh.Text = "重新扫描"; back.Enabled = history.Count > 0; }
            }
        }
    }

    private void DisplayRows()
    {
        list.Columns[0].Text = big.Checked ? "文件路径 · 悬停查看完整路径" : "名称 · 双击进入文件夹";
        var scan = result;
        if (scan == null) return;
        list.BeginUpdate();
        list.Items.Clear();
        try
        {
                foreach (var e in big.Checked ? scan.BigFiles : scan.Largest)
                {
                    double share = scan.Bytes > 0 ? (double)e.Bytes / scan.Bytes : 0;
                    list.Items.Add(new ListViewItem(new[] { big.Checked ? e.Path : Path.GetFileName(e.Path) + (e.Folder ? "\\" : ""),
                        SizeOf(e.Bytes), share.ToString("P1") + "  " + new string('▰', (int)Math.Round(share*8)),
                        e.Files.ToString("N0") }) { Tag = e, ToolTipText = e.Path, ForeColor = e.Folder ? Color.Teal : Color.FromArgb(22,39,57) });
                }
        }
        finally { list.EndUpdate(); }
    }
}
