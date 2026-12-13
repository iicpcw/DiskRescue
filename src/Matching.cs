using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

internal static class Matching
{
    public static string Capture(long length, int sector, ReadBlock read)
    {
        var header = new byte[sector];
        read(sector, header, sector);
        if (Encoding.ASCII.GetString(header, 0, 8) != "EFI PART")
            throw new IOException("匹配模式要求源镜像和目标盘已经采用 GPT。");
        int headerSize = BitConverter.ToInt32(header, 12);
        if (headerSize < 92 || headerSize > sector || BitConverter.ToUInt64(header, 24) != 1)
            throw new IOException("GPT 主头格式不受支持。");
        uint headerCrc = BitConverter.ToUInt32(header, 16);
        Array.Clear(header, 16, 4);
        if (Crc(header, headerSize) != headerCrc)
            throw new IOException("GPT 主头校验失败。");
        ulong tableLba = BitConverter.ToUInt64(header, 72);
        int entries = BitConverter.ToInt32(header, 80);
        int entrySize = BitConverter.ToInt32(header, 84);
        ulong diskSectors = (ulong)(length / sector);
        if (entrySize != 128 || entries <= 0 || entries > 256 || tableLba < 2 || tableLba >= diskSectors)
            throw new IOException("GPT 分区表参数超出匹配模式支持范围。");
        int bytes = entries * entrySize;
        var table = new byte[((bytes + sector - 1) / sector) * sector];
        if (tableLba + (ulong)(table.Length / sector) > diskSectors)
            throw new IOException("GPT 分区表超出磁盘。");
        read((long)tableLba * sector, table, table.Length);
        if (Crc(table, bytes) != BitConverter.ToUInt32(header, 88))
            throw new IOException("GPT 分区表校验失败。");

        var diskId = GptId(header, 56);
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { diskId };
        var filesystemIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rows = new List<string>();
        int efiCount = 0, extCount = 0;
        for (int i = 0; i < entries; i++)
        {
            int offset = i * entrySize;
            if (table.Skip(offset).Take(16).All(value => value == 0))
                continue;
            string type = GptId(table, offset);
            string partitionId = GptId(table, offset + 16);
            ulong first = BitConverter.ToUInt64(table, offset + 32);
            ulong last = BitConverter.ToUInt64(table, offset + 40);
            if (!ids.Add(partitionId) || first < BitConverter.ToUInt64(header, 40) ||
                last > BitConverter.ToUInt64(header, 48) || last >= diskSectors || last < first ||
                (last - first + 1) * (ulong)sector < 4096)
                throw new IOException("GPT 分区边界或标识无效。");

            var boot = new byte[Math.Max(4096, sector)];
            read((long)first * sector, boot, boot.Length);
            string filesystem, uuid;
            if (type == "21686148-6449-6e6f-744e-656564454649")
            {
                filesystem = "bios";
                uuid = "none";
            }
            else if (type == "c12a7328-f81f-11d2-ba4b-00a0c93ec93b" &&
                Encoding.ASCII.GetString(boot, 82, 8) == "FAT32   " && boot[66] == 0x29)
            {
                filesystem = "vfat";
                uuid = BitConverter.ToUInt32(boot, 67).ToString("x8").Insert(4, "-");
                efiCount++;
            }
            else if (boot[1080] == 0x53 && boot[1081] == 0xef &&
                (type == "0fc63daf-8483-4772-8e79-3d69d8477de4" ||
                 type == "4f68bce3-e8cd-4db1-96e7-fbcaf984b709"))
            {
                filesystem = "ext";
                string value = BitConverter.ToString(boot, 1128, 16).Replace("-", "").ToLowerInvariant();
                uuid = Guid.ParseExact(value, "N").ToString();
                extCount++;
            }
            else if (type == "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f" &&
                Encoding.ASCII.GetString(boot, 4086, 10) == "SWAPSPACE2")
            {
                filesystem = "swap";
                string value = BitConverter.ToString(boot, 1036, 16).Replace("-", "").ToLowerInvariant();
                uuid = Guid.ParseExact(value, "N").ToString();
            }
            else
                throw new IOException("匹配仅支持 GPT 上的 FAT32 EFI、直接 ext 文件系统和标准 Linux swap。分区 " + (i + 1));

            if (filesystem != "bios" &&
                (!filesystemIds.Add(uuid) || uuid.Replace("-", "").All(value => value == '0')))
                throw new IOException("发现空白或重复的文件系统标识。");
            rows.Add(String.Join("\t", new[] { (i + 1).ToString(CultureInfo.InvariantCulture), type,
                first.ToString(CultureInfo.InvariantCulture), last.ToString(CultureInfo.InvariantCulture),
                partitionId, filesystem, uuid }));
        }
        if (efiCount != 1 || extCount == 0)
            throw new IOException("匹配模式要求一个 FAT32 EFI 分区和至少一个 ext 分区。");
        return "disk\t" + diskId + "\n" + String.Join("\n", rows) + "\n";
    }

    internal static uint Crc(byte[] bytes, int count)
    {
        uint value = 0xffffffff;
        for (int index = 0; index < count; index++)
        {
            value ^= bytes[index];
            for (int bit = 0; bit < 8; bit++)
                value = (value >> 1) ^ ((value & 1) != 0 ? 0xedb88320U : 0);
        }
        return ~value;
    }

    private static string GptId(byte[] data, int offset)
    {
        var bytes = new byte[16];
        Array.Copy(data, offset, bytes, 0, bytes.Length);
        var id = new Guid(bytes);
        if (id == Guid.Empty) throw new IOException("GPT 标识为空。");
        return id.ToString();
    }

    public static void RequirePair(string source, string target)
    {
        string[] one = source.TrimEnd('\n').Split('\n');
        string[] two = target.TrimEnd('\n').Split('\n');
        if (one.Length != two.Length)
            throw new IOException("源和目标分区数量不匹配。");
        for (int index = 1; index < one.Length; index++)
        {
            var left = one[index].Split('\t');
            var right = two[index].Split('\t');
            if (left[0] != right[0] || left[1] != right[1] || left[5] != right[5])
                throw new IOException("分区编号、类型或文件系统角色无法对应：" + left[0]);
        }
    }

    public static string Fingerprint(string text)
    {
        using (var sha = SHA256.Create())
            return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(text))).Replace("-", "").ToLowerInvariant();
    }

    public static void Profile(string path, int target, Action<PhysicalDisk> validateTarget = null)
    {
        DiskImage imagePlan = Imaging.ReadManifest(path);
        if (!imagePlan.WholeDisk || !String.IsNullOrEmpty(imagePlan.TargetProfile))
            throw new IOException("请选择未经匹配的原始整盘镜像。");
        using (var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        using (var disk = new PhysicalDisk(target, false, false))
        {
            if (validateTarget != null) validateTarget(disk);
            Console.WriteLine("匹配目标 " + disk.Label);
            Imaging.RequireFit(imagePlan, disk.Length, disk.Sector);
            Imaging.Verify(imagePlan, image, "校验原始整盘镜像");
            string sourceProfile = Capture(imagePlan.DiskBytes, imagePlan.SectorBytes, Imaging.LogicalReader(imagePlan, image));
            string targetProfile = Capture(disk.Length, disk.Sector, disk.Read);
            RequirePair(sourceProfile, targetProfile);
            using (var file = new FileStream(path + ".match", FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(file, new UTF8Encoding(false)) { NewLine = "\n" })
            {
                writer.Write("DiskRescue-match-v1\n{0}\n{1}\n{2}\n[source]\n{3}[target]\n{4}",
                    imagePlan.Digest, imagePlan.DiskBytes, imagePlan.SectorBytes, sourceProfile, targetProfile);
                writer.Flush();
                file.Flush(true);
            }
            Console.WriteLine("已保存匹配方案 " + path + ".match");
            Console.WriteLine("目标盘还未写入。请用 Linux 救援环境运行 DiskRescue-Match.py 生成匹配镜像，再用 restore-matched 写回。");
        }
    }
}

