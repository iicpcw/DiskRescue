using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class SurfaceCheck : Form
{
    private const int Limit = 64;
    private CancellationTokenSource stopping;

    public SurfaceCheck(DesktopDisk source, PhysicalDisk disk)
    {
        Text = "磁盘读取测试 · " + source.Key;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Microsoft YaHei UI", 9);
        MinimumSize = new Size(610, 330);
        Size = new Size(740, 465);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16),
            ColumnCount = 1, RowCount = 5 };
        foreach (int height in new[] { 50, 36, 16, 0, 38 })
            layout.RowStyles.Add(height == 0 ? new RowStyle(SizeType.Percent, 100) : new RowStyle(SizeType.Absolute, height));
        Controls.Add(layout);
        layout.Controls.Add(new Label { Dock = DockStyle.Fill,
            Text = "顺序读取整块磁盘。遇到读错时按逻辑扇区复查，最多记录 64 个仍无法读取的扇区。" }, 0, 0);
        var status = new Label { Dock = DockStyle.Fill, Text = "准备读取 " + RescueWindow.Capacity(disk.Length) + "。" };
        var progress = new ProgressBar { Dock = DockStyle.Fill };
        var log = new TextBox { Dock = DockStyle.Fill, ReadOnly = true, Multiline = true,
            ScrollBars = ScrollBars.Vertical };
        var action = new Button { Text = "开始读取", AutoSize = true, Anchor = AnchorStyles.Right };
        layout.Controls.Add(status, 0, 1);
        layout.Controls.Add(progress, 0, 2);
        layout.Controls.Add(log, 0, 3);
        layout.Controls.Add(action, 0, 4);
        action.Click += async delegate
        {
            if (stopping != null) { stopping.Cancel(); return; }
            log.Clear();
            progress.Value = 0;
            status.Text = "正在读取…";
            action.Text = "停止";
            var cancellation = new CancellationTokenSource();
            stopping = cancellation;
            try
            {
                int count = await Task.Run(() => Scan(disk.Length, disk.Sector, disk.Read, cancellation.Token,
                    (lba, message) => Invoke(new Action(() => log.AppendText("LBA " + lba + " · " + message + Environment.NewLine))),
                    percent => Invoke(new Action(() =>
                    {
                        progress.Value = percent;
                        status.Text = "已读取 " + percent + "%";
                    }))));
                if (count < Limit) progress.Value = 100;
                status.Text = count == Limit ? "达到 64 个读取失败扇区，已停止。" :
                    "读取测试完成，无法读取 " + count + " 个逻辑扇区。";
            }
            catch (OperationCanceledException) { status.Text = "已停止，保留当前记录。"; }
            catch (Exception error) { status.Text = error.GetBaseException().Message; }
            finally
            {
                stopping = null;
                cancellation.Dispose();
                action.Text = "重新读取";
            }
        };
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (stopping == null) return;
            stopping.Cancel();
            e.Cancel = true;
        };
    }

    internal static int Scan(long length, int sector, ReadBlock read, CancellationToken token,
        Action<long, string> failure, Action<int> progress)
    {
        var bytes = new byte[PhysicalDisk.Chunk];
        var clock = Stopwatch.StartNew();
        int errors = 0;
        for (long offset = 0; offset < length;)
        {
            token.ThrowIfCancellationRequested();
            int count = (int)Math.Min(bytes.Length, length - offset);
            try { read(offset, bytes, count); }
            catch (IOException)
            {
                for (int position = 0; position < count; position += sector)
                {
                    token.ThrowIfCancellationRequested();
                    try { read(offset + position, bytes, sector); }
                    catch (IOException error)
                    {
                        failure((offset + position) / sector, error.Message);
                        if (++errors == Limit) return errors;
                    }
                }
            }
            offset += count;
            if (clock.ElapsedMilliseconds >= 250)
            {
                progress((int)(100.0 * offset / length));
                clock.Restart();
            }
        }
        return errors;
    }
}
