using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Serialization;

internal delegate void ReadBlock(long offset, byte[] bytes, int count);
internal delegate void WriteBlock(long offset, byte[] bytes, int count);

internal static class Imaging
{
    private static readonly XmlSerializer Serializer = new XmlSerializer(typeof(DiskImage));

    public static SectorRange[] ParseRanges(string text)
    {
        string[] items = text.Split(',');
        if (items.Length > 4096) throw new FormatException("最多输入 4096 个范围。");
        var ranges = new List<SectorRange>();
        foreach (string item in items)
        {
            string[] limits = item.Trim().Split('-');
            long first, last;
            if (limits.Length > 2 || !ParseNumber(limits[0], out first))
                throw new FormatException("无效的 LBA 范围：" + item);
            last = first;
            if (limits.Length == 2 && (!ParseNumber(limits[1], out last) || last < first))
                throw new FormatException("无效的 LBA 范围：" + item);
            ranges.Add(new SectorRange { First = first, Last = last });
        }
        var combined = new List<SectorRange>();
        foreach (SectorRange range in ranges.OrderBy(range => range.First))
        {
            SectorRange prior = combined.LastOrDefault();
            if (prior != null && (range.First <= prior.Last || range.First - prior.Last == 1))
                prior.Last = Math.Max(range.Last, prior.Last);
            else
                combined.Add(range);
        }
        return combined.ToArray();
    }

    private static bool ParseNumber(string text, out long number)
    {
        return long.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out number);
    }

    public static DiskImage Plan(long bytes, int sector, string ranges)
    {
        var plan = new DiskImage { DiskBytes = bytes, SectorBytes = sector };
        plan.Mode = ranges == null ? "disk" : "sectors";
        plan.Ranges = ranges == null ?
            new[] { new SectorRange { First = 0, Last = bytes / sector - 1 } } : ParseRanges(ranges);
        plan.Validate(false);
        return plan;
    }

    public static void RequireFit(DiskImage plan, long targetBytes, int targetSector)
    {
        if (targetSector != plan.SectorBytes ||
            plan.Ranges.Last().Last >= targetBytes / targetSector ||
            (plan.WholeDisk && targetBytes != plan.DiskBytes))
            throw new IOException("目标容量或逻辑扇区大小不匹配。整盘还原要求容量完全相同。");
    }

    public static string Transfer(DiskImage plan, ReadBlock read, WriteBlock write,
        bool packedInput, bool packedOutput, string stage)
    {
        byte[] block = new byte[PhysicalDisk.Chunk];
        long packed = 0;
        long total = plan.PayloadBytes;
        var clock = Stopwatch.StartNew();
        if (stage != null) Console.WriteLine("{0}，共 {1:N0} 字节", stage, total);
        using (var sha = SHA256.Create())
        {
            byte[] header = plan.Layout();
            sha.TransformBlock(header, 0, header.Length, null, 0);
            foreach (SectorRange range in plan.Ranges)
            {
                long offset = range.First * plan.SectorBytes;
                long left = range.Count * plan.SectorBytes;
                while (left != 0)
                {
                    int count = (int)Math.Min(block.Length, left);
                    read(packedInput ? packed : offset, block, count);
                    sha.TransformBlock(block, 0, count, null, 0);
                    if (write != null) write(packedOutput ? packed : offset, block, count);
                    offset += count;
                    packed += count;
                    left -= count;
                    if (stage != null && clock.ElapsedMilliseconds >= 5000)
                    {
                        Console.WriteLine("  {0:P1}，{1:N0} / {2:N0} 字节", (double)packed / total, packed, total);
                        clock.Restart();
                    }
                }
            }
            sha.TransformFinalBlock(new byte[0], 0, 0);
            return BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
        }
    }

    public static ReadBlock Reader(FileStream file)
    {
        return (offset, data, count) =>
        {
            if (file.Position != offset) file.Position = offset;
            int got = 0;
            while (got < count)
            {
                int read = file.Read(data, got, count - got);
                if (read == 0) throw new EndOfStreamException("镜像意外结束。");
                got += read;
            }
        };
    }

    public static ReadBlock LogicalReader(DiskImage plan, FileStream file)
    {
        ReadBlock packed = Reader(file);
        if (plan.Mode == "disk") return packed;
        if (plan.Mode != "used") throw new ArgumentException("此镜像没有整盘布局。");
        var packedStarts = new long[plan.Ranges.Length];
        long length = 0;
        for (int i = 0; i < plan.Ranges.Length; i++)
        {
            packedStarts[i] = length;
            length += plan.Ranges[i].Count * plan.SectorBytes;
        }
        return (offset, data, count) =>
        {
            if (offset < 0 || count < 0 || offset > plan.DiskBytes - count || count > data.Length)
                throw new IOException("镜像读取超出范围。");
            Array.Clear(data, 0, count);
            int low = 0, high = plan.Ranges.Length;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if ((plan.Ranges[middle].Last + 1) * plan.SectorBytes <= offset) low = middle + 1;
                else high = middle;
            }
            long end = offset + count;
            for (int i = low; i < plan.Ranges.Length; i++)
            {
                SectorRange range = plan.Ranges[i];
                long start = range.First * plan.SectorBytes;
                if (start >= end) break;
                long begin = Math.Max(start, offset);
                int bytes = (int)(Math.Min((range.Last + 1) * plan.SectorBytes, end) - begin);
                var part = new byte[bytes];
                packed(packedStarts[i] + begin - start, part, bytes);
                Buffer.BlockCopy(part, 0, data, (int)(begin - offset), bytes);
            }
        };
    }

    private static WriteBlock Writer(FileStream file)
    {
        return (offset, data, count) =>
        {
            if (file.Position != offset) file.Position = offset;
            file.Write(data, 0, count);
        };
    }

    public static void Compare(string actual, string expected, string failure)
    {
        if (!String.Equals(actual, expected, StringComparison.Ordinal)) throw new IOException(failure);
    }

    public static DiskImage ReadManifest(string imagePath)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null, MaxCharactersInDocument = 32 * 1024 * 1024 };
        using (var file = File.Open(imagePath + ".xml", FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var xml = XmlReader.Create(file, settings))
        {
            var plan = (DiskImage)Serializer.Deserialize(xml);
            plan.Validate(true);
            return plan;
        }
    }

    public static void WriteBackup(DiskImage plan, ReadBlock source, string imagePath, bool showProgress)
    {
        if (File.Exists(imagePath + ".xml"))
            throw new IOException("清单已存在，请选择新的镜像路径。");
        string partial = imagePath + ".incomplete";
        using (var output = new FileStream(partial, FileMode.CreateNew, FileAccess.ReadWrite,
            FileShare.None, 65536, FileOptions.SequentialScan))
        {
            plan.Digest = Transfer(plan, source, Writer(output), false, true,
                showProgress ? "读取源盘并写镜像" : null);
            output.Flush(true);
            Compare(Transfer(plan, source, null, false, false, showProgress ? "复读源盘" : null),
                plan.Digest, "源数据在备份过程中发生变化，镜像未完成。");
            Compare(Transfer(plan, Reader(output), null, true, false, showProgress ? "校验镜像" : null),
                plan.Digest, "镜像回读校验失败。");
        }
        string manifestPartial = imagePath + ".xml.incomplete";
        using (var manifest = new FileStream(manifestPartial, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            Serializer.Serialize(manifest, plan);
            manifest.Flush(true);
        }
        File.Move(partial, imagePath);
        File.Move(manifestPartial, imagePath + ".xml");
    }

    public static void Verify(DiskImage plan, FileStream image, string stage)
    {
        if (image.Length != plan.PayloadBytes)
            throw new IOException("镜像文件大小和清单不一致。");
        Compare(Transfer(plan, Reader(image), null, true, false, stage),
            plan.Digest, "镜像内容或扇区布局的 SHA-256 不一致。");
    }

    public static void Restore(DiskImage plan, ReadBlock input, bool packed,
        ReadBlock targetReader, WriteBlock targetWriter, Action flush, bool showProgress)
    {
        if (showProgress) Console.WriteLine("开始写盘。断电、中断或写入失败后，目标盘可能只有部分数据。");
        if (plan.Mode == "used")
            VisitGaps(plan, null, targetWriter, showProgress ? "将镜像中省略的目标区段清零" : null);
        Compare(Transfer(plan, input, targetWriter, packed, false, showProgress ? "写入目标盘" : null),
            plan.Digest, "写盘期间输入数据发生变化，目标盘需要重新恢复。");
        flush();
        Compare(Transfer(plan, targetReader, null, false, false, showProgress ? "回读目标盘" : null),
            plan.Digest, "目标盘回读校验失败，目标盘需要重新恢复。");
        if (plan.Mode == "used")
            VisitGaps(plan, targetReader, null, showProgress ? "回读已清零区段" : null);
    }

    private static void VisitGaps(DiskImage plan, ReadBlock read, WriteBlock write, string stage)
    {
        long bytes = plan.DiskBytes - plan.PayloadBytes;
        if (bytes == 0) return;
        if (stage != null) Console.WriteLine("{0}，共 {1:N0} 字节", stage, bytes);
        var data = new byte[PhysicalDisk.Chunk];
        long offset = 0, done = 0;
        var clock = Stopwatch.StartNew();
        foreach (SectorRange range in plan.Ranges)
        {
            long start = range.First * plan.SectorBytes;
            while (offset < start)
            {
                int count = (int)Math.Min(data.Length, start - offset);
                if (read != null)
                {
                    read(offset, data, count);
                    for (int index = 0; index < count; index += sizeof(long))
                        if (BitConverter.ToInt64(data, index) != 0)
                            throw new IOException("目标盘的省略区段回读非零，偏移 " + (offset + index));
                }
                if (write != null) write(offset, data, count);
                offset += count;
                done += count;
                if (stage != null && clock.ElapsedMilliseconds >= 5000)
                {
                    Console.WriteLine("  {0:P1}，{1:N0} / {2:N0} 字节", (double)done / bytes, done, bytes);
                    clock.Restart();
                }
            }
            offset = (range.Last + 1) * plan.SectorBytes;
        }
    }
}

internal static class Detection
{
    public static string FirmwareMode()
    {
        uint type;
        if (!Native.GetFirmwareType(out type)) return "未知";
        return type == 2 ? "UEFI" : type == 1 ? "BIOS" : "未知";
    }

    public static string BootEntries()
    {
        try
        {
            var start = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "bcdedit.exe"), "/enum firmware /v");
            start.UseShellExecute = false;
            start.CreateNoWindow = true;
            start.RedirectStandardOutput = true;
            using (Process bcd = Process.Start(start))
            {
                Task<string> read = bcd.StandardOutput.ReadToEndAsync();
                if (bcd.WaitForExit(4000) && bcd.ExitCode == 0 && read.Wait(1000))
                {
                    string output = read.Result.Trim();
                    return output.Length <= 32768 ? output : output.Substring(0, 32768);
                }
                if (!bcd.HasExited) bcd.Kill();
            }
        }
        catch (System.ComponentModel.Win32Exception) { }
        catch (InvalidOperationException) { }
        catch (AggregateException) { }
        return "未获取。此字段仅记录当前主机公开的固件信息。";
    }

    public static string Probe(PhysicalDisk disk)
    {
        var windows = new List<string>();
        var linux = new List<string>();
        var identifiers = new List<string>();
        var boot = new byte[disk.Sector];
        disk.Read(0, boot, boot.Length);
        bool mbr = boot[510] == 0x55 && boot[511] == 0xaa;
        var gpt = new byte[disk.Sector];
        if (disk.Length >= disk.Sector * 2L) disk.Read(disk.Sector, gpt, gpt.Length);
        string scheme = "未知分区表";
        if (Encoding.ASCII.GetString(gpt, 0, 8) == "EFI PART")
        {
            scheme = "GPT";
            identifiers.Add("磁盘 GUID " + GuidAt(gpt, 56));
            ulong arrayLba = BitConverter.ToUInt64(gpt, 72);
            uint entries = BitConverter.ToUInt32(gpt, 80);
            uint size = BitConverter.ToUInt32(gpt, 84);
            if (size >= 128 && size <= 4096 && disk.Sector % size == 0)
            {
                long sectors = disk.Length / disk.Sector;
                var table = new byte[disk.Sector];
                long cached = -1;
                for (int i = 0; i < Math.Min(entries, 128); i++)
                {
                    ulong lba = arrayLba + (uint)(i * size / disk.Sector);
                    if (lba < arrayLba || lba >= (ulong)sectors) break;
                    if (cached != (long)lba)
                    {
                        disk.Read((long)lba * disk.Sector, table, table.Length);
                        cached = (long)lba;
                    }
                    int index = (int)(i * size % disk.Sector);
                    Guid type = GuidAt(table, index);
                    if (type == Guid.Empty) continue;
                    ulong start = BitConverter.ToUInt64(table, index + 32);
                    ulong end = BitConverter.ToUInt64(table, index + 40);
                    if (end < start || end >= (ulong)sectors) continue;
                    string kind = type.ToString();
                    if (kind == "c12a7328-f81f-11d2-ba4b-00a0c93ec93b")
                        identifiers.Add("ESP 分区 " + (i + 1) + " PARTUUID " + GuidAt(table, index + 16));
                    if (kind == "e3c9e316-0b5c-4db8-817d-f92df00215ae" ||
                        kind == "de94bba4-06d1-4d40-a16a-bfd50179d6ac")
                        windows.Add("Windows 保留或恢复分区");
                    if (kind == "0fc63daf-8483-4772-8e79-3d69d8477de4")
                        linux.Add("Linux 文件系统分区");
                    Signature(disk, (long)start, (long)end, windows, linux);
                }
            }
        }
        else if (mbr)
        {
            scheme = "MBR 或含 MBR 签名";
            identifiers.Add("MBR 签名 " + BitConverter.ToUInt32(boot, 440).ToString("x8"));
            for (int i = 0; i < 4; i++)
            {
                int index = 446 + i * 16;
                byte type = boot[index + 4];
                long start = BitConverter.ToUInt32(boot, index + 8);
                long count = BitConverter.ToUInt32(boot, index + 12);
                if (type == 0 || start == 0 || count == 0 || start + count > disk.Length / disk.Sector) continue;
                if (type == 0x83 || type == 0x82 || type == 0x8e) linux.Add("Linux MBR 分区");
                Signature(disk, start, start + count - 1, windows, linux);
            }
        }
        string guess = linux.Count != 0 && windows.Count != 0 ? "混合特征，可能为双系统或跨平台数据盘" :
            linux.Count != 0 ? "存在 Linux 特征，发行版需人工确认" :
            windows.Count != 0 ? "存在 Windows 相关特征，也可能是数据盘" : "系统未识别";
        var signs = windows.Concat(linux).Distinct();
        return scheme + " | " + guess + " | " + String.Join("、", signs.Concat(identifiers));
    }

    private static void Signature(PhysicalDisk d, long start, long end, List<string> windows, List<string> linux)
    {
        int count = (int)Math.Min((end - start + 1) * d.Sector, Math.Max(d.Sector, 4096));
        var data = new byte[count];
        d.Read(start * d.Sector, data, count);
        string oem = Encoding.ASCII.GetString(data, 3, 8);
        if (oem == "NTFS    ") windows.Add("NTFS");
        if (oem == "-FVE-FS-") windows.Add("可能有 BitLocker");
        if (data[0] == 'L' && data[1] == 'U' && data[2] == 'K' && data[3] == 'S' &&
            data[4] == 0xba && data[5] == 0xbe) linux.Add("LUKS 加密");
        if (Encoding.ASCII.GetString(data, 0, 4) == "XFSB") linux.Add("XFS");
        if (count >= 1082 && data[1080] == 0x53 && data[1081] == 0xef)
            linux.Add("ext 文件系统");
    }

    private static Guid GuidAt(byte[] data, int offset)
    {
        var bytes = new byte[16];
        Array.Copy(data, offset, bytes, 0, 16);
        return new Guid(bytes);
    }
}
