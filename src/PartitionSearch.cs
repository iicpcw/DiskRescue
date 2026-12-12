using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

internal sealed class PartitionSearch : Form
{
    private const int MiB = 1048576;
    private const int BtrfsSuperblock = 65536;
    private const int ResultLimit = 4096;
    private readonly ListView results = new ListView();
    private readonly Label status = new Label();
    private readonly ComboBox mode = new ComboBox();
    private readonly Button scan = new Button();
    private readonly ProgressBar progress = new ProgressBar();
    private CancellationTokenSource cancellation;

    public static void ShowFor(IWin32Window owner, string path)
    {
        var image = Imaging.ReadManifest(path);
        if (!image.WholeDisk) throw new IOException("搜索分区需要完整整盘或已用块整盘镜像。");
        using (var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (stream.Length != image.PayloadBytes) throw new IOException("镜像大小与清单不符。");
            ReadBlock read = Imaging.LogicalReader(image, stream);
            using (var form = new PartitionSearch(Path.GetFileName(path), image.DiskBytes, image.SectorBytes,
                read, image.Mode == "used", false, (window, lba) =>
                {
                    using (var viewerStream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
                    using (var viewer = new ImageSectors(path, image, viewerStream, lba))
                        viewer.ShowDialog(window);
                }))
                form.ShowDialog(owner);
        }
    }

    internal static void ShowFor(IWin32Window owner, DesktopDisk source, PhysicalDisk disk)
    {
        using (var form = new PartitionSearch(source.Key, disk.Length, disk.Sector, disk.Read, false, true,
            (window, lba) =>
            {
                using (var viewer = new ImageSectors(source.Key, disk.Length, disk.Sector, disk.Read, lba))
                    viewer.ShowDialog(window);
            }))
            form.ShowDialog(owner);
    }

    private PartitionSearch(string name, long length, int sector, ReadBlock read, bool used, bool physical,
        Action<IWin32Window, long> showSector)
    {
        Text = "搜索分区候选 · " + name;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Microsoft YaHei UI", 9);
        MinimumSize = new Size(690, 420);
        Size = new Size(840, 520);
        var panel = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(15), ColumnCount = 1, RowCount = 5 };
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 68));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        panel.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 16));
        panel.RowStyles.Add(new RowStyle(SizeType.Absolute, 32));
        Controls.Add(panel);
        var info = new Label { Dock = DockStyle.Fill, Text = "只读搜索 NTFS、FAT32、ext2/3/4、XFS 和单设备 Btrfs。结果可能包括现有分区、备份结构或误报。"
            + "长度由文件系统推算，仅供核对。快速搜索会跳过未按 1 MiB 对齐的起点。"
            + (used ? "已用块镜像缺少部分原盘数据，可能漏检。" : "") };
        panel.Controls.Add(info, 0, 0);
        var tools = new FlowLayoutPanel { Dock = DockStyle.Fill };
        mode.DropDownStyle = ComboBoxStyle.DropDownList;
        mode.Width = 250;
        mode.Items.AddRange(new[] { "快速搜索 · 每 1 MiB", "完整搜索 · 每 " + sector + " 字节" });
        mode.SelectedIndex = 0;
        scan.Text = "开始搜索";
        scan.AutoSize = true;
        var inspect = new Button { Text = "查看起始扇区", AutoSize = true, Enabled = false };
        scan.Click += async delegate
        {
            if (cancellation == null) await Search(length, sector, read, inspect, physical);
            else cancellation.Cancel();
        };
        results.SelectedIndexChanged += delegate { inspect.Enabled = cancellation == null && results.SelectedItems.Count == 1; };
        inspect.Click += delegate
        {
            if (cancellation != null || results.SelectedItems.Count != 1) return;
            long lba = (long)results.SelectedItems[0].Tag;
            try { showSector(this, lba); }
            catch (IOException error) { MessageBox.Show(this, error.Message, Text); }
            catch (UnauthorizedAccessException error) { MessageBox.Show(this, error.Message, Text); }
        };
        results.DoubleClick += delegate { inspect.PerformClick(); };
        tools.Controls.AddRange(new Control[] { mode, scan, inspect });
        panel.Controls.Add(tools, 0, 1);
        results.View = View.Details;
        results.Dock = DockStyle.Fill;
        results.FullRowSelect = true;
        results.Columns.Add("候选类型", 120);
        results.Columns.Add("起始 LBA", 180);
        results.Columns.Add("估算末尾 LBA", 180);
        results.Columns.Add("估算长度（字节）", 190);
        panel.Controls.Add(results, 0, 2);
        progress.Dock = DockStyle.Fill;
        panel.Controls.Add(progress, 0, 3);
        status.Dock = DockStyle.Fill;
        status.Text = "选择搜索方式后开始。";
        panel.Controls.Add(status, 0, 4);
        FormClosing += delegate(object sender, FormClosingEventArgs e)
        {
            if (cancellation == null) return;
            cancellation.Cancel();
            e.Cancel = true;
        };
    }

    private async Task Search(long length, int sector, ReadBlock read, Button inspect, bool physical)
    {
        bool quick = mode.SelectedIndex == 0;
        mode.Enabled = false;
        inspect.Enabled = false;
        scan.Text = "停止搜索";
        results.Items.Clear();
        progress.Value = 0;
        status.Text = "正在只读搜索…";
        cancellation = new CancellationTokenSource();
        long failures = 0;
        try
        {
            ReadBlock scanRead = physical ?
                WithSectorRetries(read, sector, cancellation.Token, () => failures++) : read;
            int count = await Task.Run(() => Scan(length, sector, scanRead, quick, cancellation.Token,
                (kind, lba, sectors) => Invoke(new Action(() =>
                {
                    results.Items.Add(new ListViewItem(new[] { kind, lba.ToString("N0"),
                        (lba + sectors - 1).ToString("N0"), (sectors * sector).ToString("N0") }) { Tag = lba });
                })),
                percent => Invoke(new Action(() =>
                {
                    progress.Value = percent;
                    status.Text = String.Format("正在搜索 {0}%  ·  已找到 {1} 个候选", percent, results.Items.Count);
                }))));
            if (count == ResultLimit) status.Text = "达到 4,096 个候选上限，已停止搜索。";
            else
            {
                progress.Value = 100;
                status.Text = "搜索完成，共 " + count + " 个候选。";
            }
        }
        catch (OperationCanceledException) { status.Text = "已停止搜索，保留已找到的候选。"; }
        catch (Exception error) { status.Text = error.GetBaseException().Message; }
        finally
        {
            if (failures > 0) status.Text += " 跳过 " + failures + " 次不可读扇区，可能漏检。";
            cancellation.Dispose();
            cancellation = null;
            scan.Text = "重新搜索";
            mode.Enabled = true;
            inspect.Enabled = results.SelectedItems.Count == 1;
        }
    }

    internal static ReadBlock WithSectorRetries(ReadBlock read, int sector, CancellationToken token, Action skipped)
    {
        var single = new byte[sector];
        int consecutive = 0;
        return (offset, data, count) =>
        {
            try
            {
                read(offset, data, count);
                consecutive = 0;
            }
            catch (IOException)
            {
                for (int position = 0; position < count; position += sector)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        read(offset + position, single, sector);
                        Buffer.BlockCopy(single, 0, data, position, sector);
                        consecutive = 0;
                    }
                    catch (IOException error)
                    {
                        Array.Clear(data, position, sector);
                        skipped();
                        if (++consecutive >= 64)
                            throw new IOException("连续 64 次读取扇区失败，搜索已停止。最后一次错误：" + error.Message);
                    }
                }
            }
        };
    }

    internal static int Scan(DiskImage image, FileStream stream, bool quick, CancellationToken token,
        Action<string, long, long> found, Action<int> progress)
    {
        return Scan(image.DiskBytes, image.SectorBytes, Imaging.LogicalReader(image, stream), quick, token, found, progress);
    }

    internal static int Scan(long diskBytes, int sector, ReadBlock read, bool quick, CancellationToken token,
        Action<string, long, long> found, Action<int> progress)
    {
        int stride = quick ? MiB : sector;
        int header = (BtrfsSuperblock + 256 + sector - 1) / sector * sector;
        int chunk = quick ? MiB : PhysicalDisk.Chunk - header;
        var bytes = new byte[quick ? header : PhysicalDisk.Chunk];
        var timer = Stopwatch.StartNew();
        int count = 0;
        long offset = 0;
        while (offset < diskBytes)
        {
            token.ThrowIfCancellationRequested();
            long left = diskBytes - offset;
            int size = (int)Math.Min(left, bytes.Length);
            read(offset, bytes, size);
            int length = (int)Math.Min(left, chunk);
            for (int start = 0; start < length; start += stride)
            {
                long sectors;
                string kind = Identify(bytes, start, size - start, sector, left - start, out sectors);
                if (kind == null) continue;
                token.ThrowIfCancellationRequested();
                found(kind, (offset + start) / sector, sectors);
                if (++count == ResultLimit) return count;
            }
            offset += length;
            if (timer.ElapsedMilliseconds >= 250)
            {
                progress((int)(100.0 * offset / diskBytes));
                timer.Restart();
            }
        }
        return count;
    }

    private static string Identify(byte[] data, int start, int available, int sector, long remaining, out long sectors)
    {
        sectors = 0;
        if (available >= 104 && BitConverter.ToUInt32(data, start) == 0x42534658U)
        {
            uint block = BigEndian32(data, start + 4);
            ulong dataBlocks = ((ulong)BigEndian32(data, start + 8) << 32) | BigEndian32(data, start + 12);
            uint groupSize = BigEndian32(data, start + 84), groups = BigEndian32(data, start + 88);
            int version = data[start + 101] & 0xf;
            uint fsSector = (uint)(data[start + 102] * 256 + data[start + 103]);
            if (version >= 4 && version <= 5 && IsPowerOfTwo(block) && block >= fsSector && block <= 65536 &&
                IsPowerOfTwo(fsSector) && fsSector >= sector && groupSize > 0 && groups > 0 &&
                dataBlocks > (ulong)groupSize * (groups - 1) && dataBlocks <= (ulong)groupSize * groups &&
                dataBlocks <= (ulong)remaining / block)
            {
                sectors = (long)(dataBlocks * block / (ulong)sector);
                return "XFS";
            }
        }
        int btrfs = start + BtrfsSuperblock;
        if (available >= BtrfsSuperblock + 0x94 &&
            BitConverter.ToUInt64(data, btrfs + 0x40) == 0x4d5f53665248425fUL &&
            BitConverter.ToUInt64(data, btrfs + 0x30) == BtrfsSuperblock &&
            BitConverter.ToUInt64(data, btrfs + 0x88) == 1)
        {
            ulong bytes = BitConverter.ToUInt64(data, btrfs + 0x70);
            uint fsSector = BitConverter.ToUInt32(data, btrfs + 0x90);
            if (IsPowerOfTwo(fsSector) && fsSector >= Math.Max(sector, 4096) && fsSector <= 65536 &&
                bytes >= BtrfsSuperblock + 4096 && bytes <= (ulong)remaining && bytes % fsSector == 0 &&
                BitConverter.ToUInt64(data, btrfs + 0x78) <= bytes)
            {
                sectors = (long)(bytes / (ulong)sector);
                return "Btrfs";
            }
        }
        if (available >= 512 && data[start + 510] == 0x55 && data[start + 511] == 0xaa &&
            BitConverter.ToUInt16(data, start + 11) == sector)
        {
            int cluster = data[start + 13];
            if (cluster > 0 && (cluster & (cluster - 1)) == 0)
            {
                if (Encoding.ASCII.GetString(data, start + 3, 8) == "NTFS    ")
                {
                    long total = BitConverter.ToInt64(data, start + 40);
                    long mft = BitConverter.ToInt64(data, start + 48);
                    if (total >= 16 && total <= remaining / sector && mft > 0 && mft < total / cluster)
                    {
                        sectors = total;
                        return "NTFS";
                    }
                }
                if (Encoding.ASCII.GetString(data, start + 82, 8) == "FAT32   " &&
                    BitConverter.ToUInt16(data, start + 17) == 0 && BitConverter.ToUInt16(data, start + 22) == 0)
                {
                    long total = BitConverter.ToUInt32(data, start + 32);
                    long reserved = BitConverter.ToUInt16(data, start + 14);
                    int copies = data[start + 16];
                    long fat = BitConverter.ToUInt32(data, start + 36);
                    long root = BitConverter.ToUInt32(data, start + 44);
                    long clusters = (total - reserved - copies * fat) / cluster;
                    if (total <= remaining / sector && reserved > 0 && (copies == 1 || copies == 2) &&
                        clusters >= 65525 && clusters + 2 <= fat * sector / 4 && root >= 2 && root < clusters + 2)
                    {
                        sectors = total;
                        return "FAT32";
                    }
                }
            }
        }
        int super = start + 1024;
        if (available < 2048 || data[super + 56] != 0x53 || data[super + 57] != 0xef ||
            BitConverter.ToUInt16(data, super + 90) != 0) return null;
        uint log = BitConverter.ToUInt32(data, super + 24);
        if (log > 6 || BitConverter.ToUInt32(data, super) == 0 || BitConverter.ToUInt32(data, super + 32) == 0)
            return null;
        ulong blocks = BitConverter.ToUInt32(data, super + 4);
        if ((BitConverter.ToUInt32(data, super + 96) & 0x80) != 0)
            blocks |= (ulong)BitConverter.ToUInt32(data, super + 336) << 32;
        long blockSize = 1024L << (int)log;
        if (blocks < 8 || blocks > (ulong)(remaining / blockSize) || blockSize < sector) return null;
        sectors = (long)blocks * blockSize / sector;
        return "ext";
    }

    private static bool IsPowerOfTwo(uint value)
    {
        return value != 0 && (value & (value - 1)) == 0;
    }

    private static uint BigEndian32(byte[] data, int offset)
    {
        return (uint)data[offset] << 24 | (uint)data[offset + 1] << 16 |
            (uint)data[offset + 2] << 8 | data[offset + 3];
    }
}
