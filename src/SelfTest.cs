using System;
using System.IO;
using System.Linq;
using System.Text;

internal static class SelfTest
{
    public static void Run()
    {
        string folder = Path.Combine(Path.GetTempPath(), "DiskRescue-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            Check(PhysicalDisk.Name(12) == @"\\.\PhysicalDrive12", "Win32 物理盘路径");
            Test(folder, 512, null);
            Test(folder, 4096, null);
            Test(folder, 512, "20,4-6,0,6-7,8192");
            Test(folder, 4096, "20,4-6,0,6-7,1024");
            TestUsed(folder, 512);
            TestUsed(folder, 4096);
            TestMatching(512);
            TestMatching(4096);
            Reject(() => Imaging.Plan(4096, 512, "8"), "越界 LBA");
            Reject(() => Imaging.Plan(4096, 512, "4-2"), "倒序 LBA");
            Reject(() => Imaging.RequireFit(Imaging.Plan(4096, 512, null), 8192, 512), "整盘容量不符");
            Reject(() => Imaging.RequireFit(Imaging.Plan(4096, 512, "0"), 8192, 4096), "逻辑扇区不符");
            Reject(() => Imaging.WriteBackup(Imaging.Plan(4096, 512, null), UnstableReader(),
                Path.Combine(folder, "unstable.img"), false), "两次源数据读取不同");
            Check(!File.Exists(Path.Combine(folder, "unstable.img.xml")), "失败镜像不得生成已完成清单");
        }
        finally { Directory.Delete(folder, true); }
        Console.WriteLine("自检通过。覆盖 512/4096 字节逻辑扇区、完整扇区与已用块镜像、离散范围、目标回读、GPT/UUID 采集匹配及损坏检测。");
    }

    private static void Test(string folder, int sector, string selection)
    {
        int bytes = PhysicalDisk.Chunk + 2 * sector;
        var source = new byte[bytes];
        new Random(5).NextBytes(source);
        var target = Enumerable.Repeat((byte)0xa7, bytes).ToArray();
        var expect = (byte[])target.Clone();
        var plan = Imaging.Plan(bytes, sector, selection);
        foreach (SectorRange range in plan.Ranges)
            Buffer.BlockCopy(source, (int)range.First * sector, expect,
                (int)range.First * sector, (int)range.Count * sector);
        string path = Path.Combine(folder, sector + "-" + plan.Mode + ".img");
        string sourcePath = path + ".test-source";
        string targetPath = path + ".test-target";
        File.WriteAllBytes(sourcePath, source);
        File.WriteAllBytes(targetPath, target);
        using (var sourceFile = File.OpenRead(sourcePath))
            Imaging.WriteBackup(plan, Imaging.Reader(sourceFile), path, false);
        plan = Imaging.ReadManifest(path);
        using (var image = File.OpenRead(path))
        using (var device = File.Open(targetPath, FileMode.Open, FileAccess.ReadWrite))
        {
            Imaging.Verify(plan, image, null);
            Imaging.Restore(plan, Imaging.Reader(image), true, Imaging.Reader(device),
                (offset, data, count) =>
                {
                    device.Position = offset;
                    device.Write(data, 0, count);
                }, () => device.Flush(true), false);
            Check(File.ReadAllBytes(sourcePath).SequenceEqual(source), "源数据发生变化");
            if (plan.Mode == "sectors")
            {
                plan.Ranges[0].First++;
                plan.Ranges[0].Last++;
                Reject(() => Imaging.Verify(plan, image, null), "布局与 SHA-256 不符");
                plan.Ranges[0].First--;
                plan.Ranges[0].Last--;
                using (var sourceFile = File.OpenRead(sourcePath))
                {
                    for (int i = 0; i < target.Length; i++) target[i] = 0xa7;
                    Imaging.Restore(plan, Imaging.Reader(sourceFile), false,
                        (offset, data, count) => Buffer.BlockCopy(target, (int)offset, data, 0, count),
                        (offset, data, count) => Buffer.BlockCopy(data, 0, target, (int)offset, count),
                        () => {}, false);
                    Check(target.SequenceEqual(expect), "直接扇区克隆结果不正确");
                }
            }
        }
        Check(File.ReadAllBytes(targetPath).SequenceEqual(expect), "目标数据或未选扇区不同");
        using (var damaged = File.Open(path, FileMode.Open, FileAccess.ReadWrite))
        {
            int first = damaged.ReadByte();
            damaged.Position = 0;
            damaged.WriteByte((byte)(first ^ 0xff));
            Reject(() => Imaging.Verify(plan, damaged, null), "镜像内容被修改");
            damaged.SetLength(damaged.Length - 1);
            Reject(() => Imaging.Verify(plan, damaged, null), "镜像长度不符");
        }
        bool flushed = false;
        using (var sourceFile = File.OpenRead(sourcePath))
        {
            Reject(() => Imaging.Restore(plan, Imaging.Reader(sourceFile), false,
                (offset, data, count) => Array.Clear(data, 0, count),
                (offset, data, count) => {}, () => flushed = true, false), "错误的目标回读");
            Check(flushed, "回读前没有刷新");
        }
    }

    private static ReadBlock UnstableReader()
    {
        byte call = 0;
        return (offset, data, count) =>
        {
            Array.Clear(data, 0, count);
            data[0] = call++;
        };
    }

    private static void TestUsed(string folder, int sector)
    {
        int bytes = sector * 12;
        var plan = Imaging.Plan(bytes, sector, "0-1,4-5,11");
        plan.Mode = "used";
        plan.TargetProfile = new string('a', 64);
        plan.Validate(false);
        var source = new byte[bytes];
        new Random(62).NextBytes(source);
        var target = Enumerable.Repeat((byte)0xa5, bytes).ToArray();
        var expected = new byte[bytes];
        foreach (SectorRange range in plan.Ranges)
            Buffer.BlockCopy(source, (int)range.First * sector, expected,
                (int)range.First * sector, (int)range.Count * sector);

        string path = Path.Combine(folder, "used-" + sector + ".img");
        Imaging.WriteBackup(plan, (offset, data, count) => Buffer.BlockCopy(source, (int)offset, data, 0, count),
            path, false);
        plan = Imaging.ReadManifest(path);
        using (var image = File.OpenRead(path))
        {
            Imaging.Verify(plan, image, null);
            Check(image.Length == 5L * sector, "已用块镜像包含应省略的字节");
            var reconstructed = new byte[bytes];
            Imaging.LogicalReader(plan, image)(0, reconstructed, bytes);
            Check(reconstructed.SequenceEqual(expected), "已用块逻辑扇区读取错误");
            ReadBlock read = (offset, data, count) => Buffer.BlockCopy(target, (int)offset, data, 0, count);
            WriteBlock write = (offset, data, count) => Buffer.BlockCopy(data, 0, target, (int)offset, count);
            Imaging.Restore(plan, Imaging.Reader(image), true, read, write, () => {}, false);
            Check(target.SequenceEqual(expected), "已用块还原结果错误");
            Reject(() => Imaging.Restore(plan, Imaging.Reader(image), true, read, write,
                () => { target[sector * 2] = 1; }, false), "省略区段回读非零");
            plan.TargetProfile = new string('b', 64);
            Reject(() => Imaging.Verify(plan, image, null), "目标匹配指纹被修改");
        }
    }

    private static void TestMatching(int sector)
    {
        var disk = new byte[80 * sector];
        var head = new byte[sector];
        var table = new byte[sector];
        var efi = new Guid("c12a7328-f81f-11d2-ba4b-00a0c93ec93b");
        var ext = new Guid("0fc63daf-8483-4772-8e79-3d69d8477de4");
        Encoding.ASCII.GetBytes("EFI PART").CopyTo(head, 0);
        BitConverter.GetBytes(92).CopyTo(head, 12);
        BitConverter.GetBytes(1L).CopyTo(head, 24);
        BitConverter.GetBytes(4L).CopyTo(head, 40);
        BitConverter.GetBytes(76L).CopyTo(head, 48);
        Guid.NewGuid().ToByteArray().CopyTo(head, 56);
        BitConverter.GetBytes(2L).CopyTo(head, 72);
        BitConverter.GetBytes(2).CopyTo(head, 80);
        BitConverter.GetBytes(128).CopyTo(head, 84);
        efi.ToByteArray().CopyTo(table, 0);
        Guid.NewGuid().ToByteArray().CopyTo(table, 16);
        BitConverter.GetBytes(8L).CopyTo(table, 32);
        BitConverter.GetBytes(23L).CopyTo(table, 40);
        ext.ToByteArray().CopyTo(table, 128);
        Guid.NewGuid().ToByteArray().CopyTo(table, 144);
        BitConverter.GetBytes(24L).CopyTo(table, 160);
        BitConverter.GetBytes(63L).CopyTo(table, 168);
        BitConverter.GetBytes(Matching.Crc(table, 256)).CopyTo(head, 88);
        BitConverter.GetBytes(Matching.Crc(head, 92)).CopyTo(head, 16);
        head.CopyTo(disk, sector);
        table.CopyTo(disk, sector * 2);
        disk[sector * 8 + 66] = 0x29;
        BitConverter.GetBytes(0xa4bc1b2cU).CopyTo(disk, sector * 8 + 67);
        Encoding.ASCII.GetBytes("FAT32   ").CopyTo(disk, sector * 8 + 82);
        disk[sector * 24 + 1080] = 0x53;
        disk[sector * 24 + 1081] = 0xef;
        var extUuid = new byte[] { 0xc3, 0x78, 0x9a, 0xb6, 0x1d, 0x09, 0x4f, 0x77,
            0xab, 0xed, 0x4c, 0x5b, 0xc2, 0x34, 0xaf, 0xc6 };
        extUuid.CopyTo(disk, sector * 24 + 1128);
        ReadBlock reader = (offset, data, count) => Buffer.BlockCopy(disk, (int)offset, data, 0, count);
        string profile = Matching.Capture(disk.Length, sector, reader);
        Check(profile.Contains("a4bc-1b2c") && profile.Contains("c3789ab6-1d09-4f77-abed-4c5bc234afc6"),
            "文件系统 UUID 编码");
        Matching.RequirePair(profile, profile.Replace("a4bc-1b2c", "1234-5678"));
        Reject(() => Matching.RequirePair(profile, profile.Replace("\text\t", "\tswap\t")), "分区文件系统类型不匹配");
        disk[sector * 2 + 23] ^= 1;
        Reject(() => Matching.Capture(disk.Length, sector, reader), "GPT CRC 被修改");
    }

    private static void Reject(Action action, string name)
    {
        try { action(); }
        catch (IOException) { return; }
        catch (FormatException) { return; }
        catch (InvalidDataException) { return; }
        throw new Exception("自检未拒绝：" + name);
    }

    private static void Check(bool passed, string name)
    {
        if (!passed) throw new Exception("自检失败：" + name);
    }
}

