using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class VolumeCheck : Form
{
    private readonly Label status = new Label();
    private readonly TextBox report = new TextBox();
    private readonly Button stop = new Button();
    private Process process;
    private bool canceled;
    private bool done;

    public static void ShowFor(IWin32Window owner, DesktopDisk disk, DesktopPartition part)
    {
        if (disk == null || disk.Offline || part == null || String.IsNullOrEmpty(part.Letter) ||
            part.Letter.Length != 1 || "ABCDEFGHIJKLMNOPQRSTUVWXYZ".IndexOf(Char.ToUpperInvariant(part.Letter[0])) < 0)
            throw new IOException("请选择带盘符的联机分区。");
        using (var window = new VolumeCheck(disk, part))
            window.ShowDialog(owner);
    }

    private VolumeCheck(DesktopDisk disk, DesktopPartition part)
    {
        Text = "只读文件系统检查 · " + part.Letter + ":  " + part.Label;
        Font = new Font("Microsoft YaHei UI", 9);
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(560, 340);
        Size = new Size(760, 500);
        Padding = new Padding(16);
        status.Dock = DockStyle.Top;
        status.Height = 34;
        status.Text = "正在核对磁盘、分区和盘符…";
        report.Dock = DockStyle.Fill;
        report.Multiline = true;
        report.ReadOnly = true;
        report.BackColor = Color.White;
        report.ScrollBars = ScrollBars.Vertical;
        var footer = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42,
            Padding = new Padding(0, 6, 0, 0), FlowDirection = FlowDirection.RightToLeft };
        stop.Text = "停止检查";
        stop.AutoSize = true;
        stop.Click += delegate { if (done) Close(); else RequestStop(); };
        footer.Controls.Add(stop);
        Controls.Add(report);
        Controls.Add(status);
        Controls.Add(footer);
        FormClosing += delegate(object sender, FormClosingEventArgs args)
        {
            if (done) return;
            args.Cancel = true;
            RequestStop();
        };
        Shown += async delegate { await RunCheck(disk, part); };
    }

    private void RequestStop()
    {
        try
        {
            if (process != null && !process.HasExited) process.Kill();
            canceled = true;
            stop.Enabled = false;
            status.Text = "正在停止检查…";
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception error) { status.Text = "停止失败，" + error.Message; }
    }

    internal static void ValidateVolume(DesktopDisk disk, DesktopPartition part, DesktopDisk[] inventory)
    {
        var current = inventory.SingleOrDefault(item => item.Number == disk.Number);
        var volume = current == null ? null : current.GetPartition(part.Number);
        var same = StringComparer.OrdinalIgnoreCase;
        if (volume == null || current.Offline || current.Size != disk.Size ||
            !same.Equals(current.Id, disk.Id) || !same.Equals(current.Path, disk.Path) ||
            !same.Equals(current.Serial, disk.Serial) || volume.Offset != part.Offset || volume.Size != part.Size ||
            !same.Equals(volume.Guid, part.Guid) || !same.Equals(volume.Letter, part.Letter) ||
            !same.Equals(volume.VolumePath, part.VolumePath))
            throw new IOException("磁盘、分区或盘符已变化，请刷新后重新选择。");
    }

    private async Task RunCheck(DesktopDisk disk, DesktopPartition part)
    {
        try
        {
            var inventory = await Task.Run(() => DesktopStorage.Scan());
            if (canceled) return;
            ValidateVolume(disk, part, inventory);
            var encoding = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "chkdsk.exe"), part.Letter + ":")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = encoding,
                StandardErrorEncoding = encoding
            };
            status.Text = "正在只读检查 " + part.Letter + ":  ·  联机卷的内容变化可能影响结果。";
            process = Process.Start(start);
            process.StandardInput.Close();
            await Task.WhenAll(ReadReport(process.StandardOutput), ReadReport(process.StandardError),
                Task.Run(() => process.WaitForExit()));
            status.Text = process.ExitCode == 0 ? "检查完成，未发现文件系统错误。" :
                "请查看下方检查结果，CHKDSK 返回码 " + process.ExitCode + "。";
        }
        catch (Exception error)
        {
            status.Text = "检查失败";
            report.AppendText(Environment.NewLine + error.GetBaseException().Message);
        }
        finally
        {
            if (process != null) process.Dispose();
            if (canceled) status.Text = "检查已停止，以下结果可能不完整。";
            done = true;
            stop.Enabled = true;
            stop.Text = "关闭";
        }
    }

    private async Task ReadReport(StreamReader reader)
    {
        string line;
        while ((line = await reader.ReadLineAsync()) != null)
            report.AppendText(line + Environment.NewLine);
    }
}
