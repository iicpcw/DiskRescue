using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

internal static class GptTables
{
    private sealed class Header
    {
        public long TableLba, First, Last;
        public int Count, EntrySize;
        public Guid Id;
        public byte[] Entries;
        public int TableSectors;
    }

    public static DiskImage Plan(long length, int sector, ReadBlock read)
    {
        long last = length / sector - 1;
        if (last < 5) throw new IOException("磁盘容量不足以容纳 GPT。");
        CheckMbr(last, sector, read);
        var primary = ReadHeader(1, last, sector, read);
        var backup = ReadHeader(last, 1, sector, read);
        CompareHeaders(primary, backup);
        ValidateEntries(primary);
        string ranges = "0-1," +
            FormatRange(primary.TableLba, primary.TableLba + primary.TableSectors - 1) + "," +
            FormatRange(backup.TableLba, backup.TableLba + backup.TableSectors - 1) + "," +
            last.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var plan = Imaging.Plan(length, sector, ranges);
        plan.Mode = "gpt";
        return plan;
    }

    private static void CheckMbr(long last, int sector, ReadBlock read)
    {
        var mbr = new byte[sector];
        read(0, mbr, sector);
        bool protective = false;
        for (int i = 446; i < 510; i += 16)
        {
            if (mbr.Skip(i).Take(16).All(value => value == 0)) continue;
            if (protective || mbr[i] != 0 || mbr[i + 4] != 0xee ||
                BitConverter.ToUInt32(mbr, i + 8) != 1 ||
                BitConverter.ToUInt32(mbr, i + 12) != Math.Min(last, UInt32.MaxValue))
                throw new IOException("仅支持标准 GPT 保护性 MBR。");
            protective = true;
        }
        if (!protective || mbr[510] != 0x55 || mbr[511] != 0xaa)
            throw new IOException("未读到有效的 GPT 保护性 MBR。");
    }

    private static void CompareHeaders(Header primary, Header backup)
    {
        if (primary.Id != backup.Id || primary.First != backup.First || primary.Last != backup.Last ||
            primary.Count != backup.Count || primary.EntrySize != backup.EntrySize ||
            !primary.Entries.Take(primary.Count * primary.EntrySize)
                .SequenceEqual(backup.Entries.Take(backup.Count * backup.EntrySize)))
            throw new IOException("GPT 主表与备份表内容不一致。");
    }

    // Evaluate each copy independently so a damaged primary does not hide the backup status.
    public static string Inspect(long length, int sector, ReadBlock read)
    {
        if (sector < 512 || sector > 65536 || (sector & (sector - 1)) != 0 ||
            length % sector != 0 || length / sector < 6)
            throw new IOException("磁盘容量或逻辑扇区大小不支持 GPT 检查。");
        long last = length / sector - 1;
        var lines = new List<string>();
        bool passed = true;
        Action<string, Action> check = (name, verify) => {
            try { verify(); lines.Add(name + "  ·  通过"); }
            catch (IOException ex)
            {
                passed = false;
                lines.Add(name + "  ·  未通过  " + ex.Message);
            }
        };
        check("保护性 MBR", () => CheckMbr(last, sector, read));
        Func<long, long, Header> copy = (current, other) => {
            var header = ReadHeader(current, other, sector, read);
            ValidateEntries(header);
            return header;
        };
        Header primary = null, backup = null;
        check("主表（LBA 1）", () => primary = copy(1, last));
        check("备份表（LBA " + last + "）", () => backup = copy(last, 1));
        if (primary != null && backup != null)
            check("主备表一致性", () => CompareHeaders(primary, backup));
        else lines.Add("主备表一致性  ·  无法比较");
        lines.Insert(0, passed ? "标准 GPT 元数据检查通过。" : "未能确认标准 GPT 完整。请先核对分区表类型并保留原盘。");
        lines.Add("");
        lines.Add("检查范围包括保护性 MBR、两份表头和条目数组的 CRC、分区边界及 GUID。未检查文件系统，未写入磁盘。");
        if (!passed) lines.Add("MBR 磁盘和混合分区表也可能无法通过本检查，请勿据此直接重建分区表。");
        return String.Join(Environment.NewLine, lines);
    }

    private static string FormatRange(long first, long last)
    {
        return String.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}-{1}", first, last);
    }

    private static Header ReadHeader(long current, long other, int sector, ReadBlock read)
    {
        var bytes = new byte[sector];
        read(current * sector, bytes, sector);
        int size = BitConverter.ToInt32(bytes, 12);
        uint crc = BitConverter.ToUInt32(bytes, 16);
        Array.Clear(bytes, 16, 4);
        long lastDisk = Math.Max(current, other);
        var header = new Header {
            First = BitConverter.ToInt64(bytes, 40), Last = BitConverter.ToInt64(bytes, 48),
            Id = GuidAt(bytes, 56), TableLba = BitConverter.ToInt64(bytes, 72),
            Count = BitConverter.ToInt32(bytes, 80), EntrySize = BitConverter.ToInt32(bytes, 84)
        };
        if (System.Text.Encoding.ASCII.GetString(bytes, 0, 8) != "EFI PART")
            throw new IOException("未找到 GPT 表头签名，LBA " + current + "。");
        if (size >= 92 && size <= sector && crc != Matching.Crc(bytes, size))
            throw new IOException("GPT 表头 CRC 校验失败，LBA " + current + "。");
        if (BitConverter.ToUInt32(bytes, 8) != 0x00010000 || size < 92 || size > sector ||
            BitConverter.ToInt64(bytes, 24) != current ||
            BitConverter.ToInt64(bytes, 32) != other || header.First < 3 || header.Last < header.First ||
            header.Last >= lastDisk - 1 || header.Id == Guid.Empty || header.Count <= 0 ||
            header.EntrySize < 128 || (header.EntrySize & (header.EntrySize - 1)) != 0 ||
            (long)header.Count * header.EntrySize > PhysicalDisk.Chunk)
            throw new IOException("GPT 头校验失败，LBA " + current + "。");
        int tableBytes = header.Count * header.EntrySize;
        header.TableSectors = (tableBytes + sector - 1) / sector;
        bool validPosition = current == 1 ?
            header.TableLba >= 2 && header.TableLba <= header.First - header.TableSectors :
            header.TableLba > header.Last && header.TableLba <= current - header.TableSectors;
        if (!validPosition) throw new IOException("GPT 条目表超出元数据范围，LBA " + current + "。");
        header.Entries = new byte[header.TableSectors * sector];
        read(header.TableLba * sector, header.Entries, header.Entries.Length);
        if (Matching.Crc(header.Entries, tableBytes) != BitConverter.ToUInt32(bytes, 88))
            throw new IOException("GPT 条目表 CRC 校验失败，LBA " + header.TableLba + "。");
        return header;
    }

    private static void ValidateEntries(Header header)
    {
        var ids = new HashSet<Guid> { Guid.Empty, header.Id };
        var used = new List<SectorRange>();
        for (int i = 0; i < header.Entries.Length && i / header.EntrySize < header.Count; i += header.EntrySize)
        {
            if (GuidAt(header.Entries, i) == Guid.Empty) continue;
            long first = BitConverter.ToInt64(header.Entries, i + 32);
            long last = BitConverter.ToInt64(header.Entries, i + 40);
            if (!ids.Add(GuidAt(header.Entries, i + 16)) || first < header.First || last > header.Last || last < first)
                throw new IOException("GPT 分区边界或 GUID 无效。");
            used.Add(new SectorRange { First = first, Last = last });
        }
        long previous = -1;
        foreach (var part in used.OrderBy(part => part.First))
        {
            if (part.First <= previous) throw new IOException("GPT 分区范围发生重叠。");
            previous = part.Last;
        }
    }

    private static Guid GuidAt(byte[] bytes, int offset)
    {
        var guid = new byte[16];
        Buffer.BlockCopy(bytes, offset, guid, 0, guid.Length);
        return new Guid(guid);
    }

    public static void Verify(DiskImage plan, FileStream image)
    {
        if (plan.Mode != "gpt") throw new IOException("请选择 GPT 分区表镜像。");
        if (plan.Ranges.Length > 4 || plan.PayloadBytes > 2 * PhysicalDisk.Chunk + 3 * plan.SectorBytes)
            throw new IOException("GPT 分区表镜像超出支持范围。");
        Imaging.Verify(plan, image, null);
        ReadBlock packed = Imaging.Reader(image);
        DiskImage actual = Plan(plan.DiskBytes, plan.SectorBytes, (offset, buffer, count) =>
        {
            long position = 0;
            foreach (var range in plan.Ranges)
            {
                long start = range.First * plan.SectorBytes;
                long end = (range.Last + 1) * plan.SectorBytes;
                if (offset >= start && offset <= end - count)
                {
                    packed(position + offset - start, buffer, count);
                    return;
                }
                position += end - start;
            }
            throw new IOException("分区表镜像缺少必需扇区。");
        });
        if (!plan.Layout().SequenceEqual(actual.Layout()))
            throw new IOException("分区表镜像包含额外扇区或布局不一致。");
    }

    public static void Restore(DiskImage plan, ReadBlock packed, ReadBlock read, WriteBlock write, Action flush)
    {
        long position = plan.PayloadBytes;
        // Flush the backup copy before modifying the primary copy.
        foreach (var range in plan.Ranges.Reverse())
        {
            long left = range.Count * plan.SectorBytes;
            long target = (range.Last + 1) * plan.SectorBytes;
            var bytes = new byte[(int)Math.Min(left, PhysicalDisk.Chunk)];
            while (left > 0)
            {
                int count = (int)Math.Min(left, bytes.Length);
                left -= count;
                position -= count;
                target -= count;
                packed(position, bytes, count);
                write(target, bytes, count);
            }
            flush();
        }
        Imaging.Compare(Imaging.Transfer(plan, read, null, false, false, null),
            plan.Digest, "GPT 写回校验失败，请保持目标磁盘脱机。");
    }
}
