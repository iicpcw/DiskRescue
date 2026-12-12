using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

internal static class RecoveryScan
{
    public static string FindPhotoRec()
    {
        string directory = AppDomain.CurrentDomain.BaseDirectory;
        foreach (string location in new[] { Path.Combine(directory, "PhotoRec"), directory })
        {
            string executable = Path.Combine(location, "photorec_win.exe");
            if (File.Exists(executable)) return executable;
        }
        return null;
    }

    public static string AcquireAndScan(DesktopDisk source, DesktopPartition partition, DesktopDisk destination,
        string destinationLetter, string engine, bool freeOnly, bool keepImage, Action<string> progress,
        CancellationToken cancellation)
    {
        DesktopStorage.CheckRecoveryDisk(source, partition, destination, destinationLetter);
        string outputRoot = destinationLetter + @":\";
        long length = partition == null ? source.Size : partition.Size;
        long offset = partition == null ? 0 : partition.Offset;
        var volume = new DriveInfo(outputRoot);
        if (volume.AvailableFreeSpace < length)
            throw new IOException("保存盘空间不足。需要至少 " + RescueWindow.Capacity(length) + " 存放读取镜像，另需文件输出空间。");
        if (length > UInt32.MaxValue && volume.DriveFormat.StartsWith("FAT", StringComparison.OrdinalIgnoreCase))
            throw new IOException("FAT 保存盘支持的单个文件容量不足。请使用 NTFS 或 exFAT 保存盘。");
        string folder = Path.Combine(outputRoot, "DiskRescue-Recovery-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")
            + "-" + Guid.NewGuid().ToString("N").Substring(0, 6));
        Directory.CreateDirectory(folder);
        progress("恢复目录 " + folder);
        string image = Path.Combine(folder, "source.raw");
        string staged = image + ".incomplete";
        string fileSystem;
        using (var device = new PhysicalDisk(source.Number, false, false))
        {
            if (device.Length != source.Size || device.Sector != source.Sector ||
                (!String.IsNullOrEmpty(source.Serial) && !String.Equals(device.Serial, source.Serial, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("源磁盘身份已改变，请刷新后重选。");
            if (offset < 0 || length <= 0 || offset % device.Sector != 0 || length % device.Sector != 0 ||
                offset > device.Length - length)
                throw new IOException("分区的起始位置或容量超出源盘范围。");
            byte[] bytes = new byte[PhysicalDisk.Chunk];
            int initial = (int)Math.Min(length, Math.Max(device.Sector, 4096));
            device.Read(offset, bytes, initial);
            fileSystem = partition == null ? "" : ProbeType(bytes, initial);
            if (freeOnly && fileSystem.Length == 0)
                throw new IOException("PhotoRec 无法识别此分区的空闲区。可选择扫描该分区的全部扇区。");
            using (var raw = new FileStream(staged, FileMode.CreateNew, FileAccess.Write, FileShare.None, bytes.Length,
                FileOptions.SequentialScan))
            {
                long count = 0;
                var timer = Stopwatch.StartNew();
                while (count < length)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int size = (int)Math.Min(length - count, bytes.Length);
                    device.Read(offset + count, bytes, size);
                    raw.Write(bytes, 0, size);
                    count += size;
                    if (timer.ElapsedMilliseconds >= 2500 || count == length)
                    {
                        progress("已读取 " + RescueWindow.Capacity(count) + " / " + RescueWindow.Capacity(length));
                        timer.Restart();
                    }
                }
                raw.Flush(true);
            }
        }
        File.Move(staged, image);
        cancellation.ThrowIfCancellationRequested();
        DesktopStorage.CheckRecoveryDisk(source, partition, destination, destinationLetter);
        progress("开始扫描读取镜像，源盘没有写入操作。");
        ScanImage(engine, image, folder, fileSystem, freeOnly, cancellation);
        if (!keepImage) File.Delete(image);
        return folder;
    }

    internal static string ProbeType(byte[] bytes, int length)
    {
        if (length >= 1082 && bytes[1080] == 0x53 && bytes[1081] == 0xef)
            return "ext";
        if (length < 512 || bytes[510] != 0x55 || bytes[511] != 0xaa) return "";
        if (Encoding.ASCII.GetString(bytes, 3, 8) == "NTFS    ") return "ntfs";
        string fat = Encoding.ASCII.GetString(bytes, 54, 8);
        return fat == "FAT12   " || fat == "FAT16   " || Encoding.ASCII.GetString(bytes, 82, 8) == "FAT32   "
            ? "fat" : "";
    }

    internal static void ScanImage(string executable, string image, string folder, string fileSystem, bool freeOnly,
        CancellationToken cancellation)
    {
        string format = fileSystem == "ext" ? "options,mode_ext2," : "";
        string script = "partition_none," + format + "fileopt,everything,enable,"
            + (freeOnly ? "freespace" : "wholespace") + ",search";
        string args = "/log /d " + Quote(Path.Combine(folder, "files")) + " /cmd " + Quote(image) + " " + script;
        var start = new ProcessStartInfo(executable, args) { WorkingDirectory = folder, UseShellExecute = false };
        using (var process = Process.Start(start))
        {
            while (!process.WaitForExit(250))
            {
                if (!cancellation.IsCancellationRequested) continue;
                try { process.Kill(); }
                catch (InvalidOperationException) { }
                process.WaitForExit(5000);
                cancellation.ThrowIfCancellationRequested();
            }
            cancellation.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new IOException("PhotoRec 返回错误 " + process.ExitCode + "。读取镜像仍可用于重新扫描。");
        }
    }

    internal static string Quote(string value)
    {
        if (value.IndexOfAny(new[] { '"', '\r', '\n', '\0' }) >= 0)
            throw new ArgumentException("路径中含有不支持的字符。");
        return "\"" + value + new string('\\', value.Length - value.TrimEnd('\\').Length) + "\"";
    }
}
