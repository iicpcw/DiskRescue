using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length == 0)
            {
                if (Console.IsInputRedirected) Help();
                else Menu();
            }
            else Run(args);
            return 0;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine("失败：{0}", error.GetBaseException().Message);
            return 1;
        }
    }

    private static void Help()
    {
        Console.WriteLine(@"
DiskRescue 0.1  Windows x64
  DiskRescue list
  DiskRescue probe <磁盘编号>
  DiskRescue backup <源盘编号> <镜像.img>
  DiskRescue backup-sectors <源盘编号> <镜像.img> <LBA列表>
  DiskRescue backup-gpt <源盘编号> <镜像.img>
  DiskRescue restore-gpt <镜像.img> <目标盘编号>
  DiskRescue verify <镜像.img>
  DiskRescue inspect <镜像.img>
  DiskRescue restore <镜像.img> <目标盘编号>
  DiskRescue restore-sectors <镜像.img> <目标盘编号>
  DiskRescue restore-match <原始镜像.img> <目标盘编号>
  DiskRescue restore-matched <匹配镜像.img> <目标盘编号>
  DiskRescue clone-sectors <源盘编号> <目标盘编号> <LBA列表>
  DiskRescue self-test

LBA 从 0 开始，例如 0,34-40,100。源盘和目标盘都须脱机。
镜像与同名 .img.xml 清单必须一起保留。写盘前需要交互确认。");
        Console.WriteLine("已用块备份由 Linux 救援环境中的 DiskRescue-Used.py 执行，EXE 可校验和还原其 IMG。");
    }

    private static string Ask(string question)
    {
        Console.Write(question + " ");
        string result = Console.ReadLine();
        if (result == null) throw new OperationCanceledException("输入已结束，操作取消。");
        return result.Trim();
    }

    private static string AskPath()
    {
        return Ask("镜像 .img 路径：").Trim('"');
    }

    private static void Menu()
    {
        while (true)
        {
            Console.WriteLine(@"
DiskRescue 0.1
1  列出磁盘          2  探测磁盘
3  备份整盘          4  备份指定扇区
5  校验镜像          6  查看镜像信息
7  只还原整盘        8  还原指定扇区
9  直接克隆扇区      0  退出
10 还原并匹配，采集目标 ID
11 还原并匹配，写入已准备的匹配镜像
12 查看已用块备份用法");
            try
            {
                string[] args;
                switch (Ask("选择："))
                {
                    case "1": args = new[] { "list" }; break;
                    case "2": args = new[] { "probe", Ask("磁盘编号：") }; break;
                    case "3": args = new[] { "backup", Ask("源盘编号："), AskPath() }; break;
                    case "4": args = new[] { "backup-sectors", Ask("源盘编号："), AskPath(), Ask("LBA：") }; break;
                    case "5": args = new[] { "verify", AskPath() }; break;
                    case "6": args = new[] { "inspect", AskPath() }; break;
                    case "7": args = new[] { "restore", AskPath(), Ask("目标盘编号：") }; break;
                    case "8": args = new[] { "restore-sectors", AskPath(), Ask("目标盘编号：") }; break;
                    case "9": args = new[] { "clone-sectors", Ask("源盘编号："), Ask("目标盘编号："), Ask("LBA：") }; break;
                    case "10": args = new[] { "restore-match", AskPath(), Ask("目标盘编号：") }; break;
                    case "11": args = new[] { "restore-matched", AskPath(), Ask("目标盘编号：") }; break;
                    case "12":
                        Console.WriteLine("在 Linux 救援环境中运行 python3 DiskRescue-Used.py --help。生成的 IMG 可用菜单 5 校验和菜单 7 还原。");
                        continue;
                    case "0": return;
                    default: Console.WriteLine("请输入菜单编号。"); continue;
                }
                Run(args);
            }
            catch (OperationCanceledException error)
            {
                Console.WriteLine(error.Message);
                if (error.Message.StartsWith("输入已结束", StringComparison.Ordinal)) return;
            }
            catch (Exception error)
            {
                Console.Error.WriteLine("失败：{0}", error.GetBaseException().Message);
            }
        }
    }

    internal static void Run(string[] args, Action<PhysicalDisk, DiskImage> confirmWrite = null,
        Action<PhysicalDisk> validateSource = null, string selection = null)
    {
        string command = args[0].ToLowerInvariant();
        switch (command)
        {
            case "--help":
            case "-h": RequireArgs(args, 1); Help(); break;
            case "list": RequireArgs(args, 1); ListDisks(); break;
            case "probe": RequireArgs(args, 2); Probe(DiskNumber(args[1])); break;
            case "backup": RequireArgs(args, 3); Backup(DiskNumber(args[1]), ImagePath(args[2]), null, validateSource, selection); break;
            case "backup-sectors":
                RequireArgs(args, 4); Backup(DiskNumber(args[1]), ImagePath(args[2]), args[3], validateSource, selection); break;
            case "backup-gpt":
                RequireArgs(args, 3); BackupGpt(DiskNumber(args[1]), ImagePath(args[2]), validateSource); break;
            case "restore-gpt":
                RequireArgs(args, 3); RestoreGpt(ImagePath(args[1]), DiskNumber(args[2]), confirmWrite ?? Confirm); break;
            case "inspect":
                RequireArgs(args, 2); ShowManifest(Imaging.ReadManifest(ImagePath(args[1]))); break;
            case "verify": RequireArgs(args, 2); Verify(ImagePath(args[1])); break;
            case "restore-match":
                RequireArgs(args, 3); Matching.Profile(ImagePath(args[1]), DiskNumber(args[2]), validateSource); break;
            case "restore":
            case "restore-sectors":
            case "restore-matched":
                RequireArgs(args, 3);
                Restore(ImagePath(args[1]), DiskNumber(args[2]), command != "restore-sectors",
                    command == "restore-matched", confirmWrite ?? Confirm);
                break;
            case "clone-sectors":
                RequireArgs(args, 4);
                CloneSectors(DiskNumber(args[1]), DiskNumber(args[2]), args[3], confirmWrite ?? Confirm, validateSource);
                break;
            case "self-test": RequireArgs(args, 1); SelfTest.Run(); break;
            default: throw new ArgumentException("未知命令。运行 DiskRescue --help 查看用法。");
        }
    }

    private static void RequireArgs(string[] args, int expected)
    {
        if (args.Length != expected) throw new ArgumentException("参数数量错误。运行 DiskRescue --help 查看用法。");
    }

    private static int DiskNumber(string argument)
    {
        int number;
        if (!Int32.TryParse(argument, NumberStyles.None, CultureInfo.InvariantCulture, out number) || number > 4095)
            throw new ArgumentException("磁盘编号必须是 0 到 4095 的十进制整数。");
        return number;
    }

    private static string ImagePath(string path)
    {
        string full = Path.GetFullPath(path);
        if (!String.Equals(Path.GetExtension(full), ".img", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("镜像文件名应以 .img 结尾。");
        return full;
    }

    private static void ListDisks()
    {
        int found = 0;
        for (int number = 0; number < 128; number++)
        {
            try
            {
                using (var disk = new PhysicalDisk(number, true, false))
                {
                    Console.WriteLine(disk.Label + " | " + disk.Status());
                    found++;
                }
            }
            catch (IOException) { }
        }
        if (found == 0) Console.WriteLine("未找到可访问的物理磁盘。请在管理员命令提示符中运行并检查存储驱动。");
    }

    private static void Probe(int number)
    {
        using (var disk = new PhysicalDisk(number, false, false))
        {
            Console.WriteLine(disk.Label);
            Console.WriteLine(Detection.Probe(disk));
            Console.WriteLine("当前启动模式：" + Detection.FirmwareMode());
        }
    }

    private static void Backup(int source, string path, string ranges, Action<PhysicalDisk> validateSource, string selection)
    {
        if (File.Exists(path)) throw new IOException("镜像已存在，请选择新的文件名。");
        using (var disk = new PhysicalDisk(source, false, false))
        {
            if (validateSource != null) validateSource(disk);
            Console.WriteLine("源盘 " + disk.Label);
            DiskImage plan = Imaging.Plan(disk.Length, disk.Sector, ranges);
            plan.Selection = selection;
            if (!String.IsNullOrWhiteSpace(selection)) Console.WriteLine(selection);
            plan.Source = disk.Label;
            try { plan.DetectedSystem = Detection.Probe(disk); }
            catch (IOException error) { plan.DetectedSystem = "探测未完成：" + error.Message; }
            plan.FirmwareMode = Detection.FirmwareMode();
            plan.FirmwareEntries = Detection.BootEntries();
            plan.CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            Console.WriteLine(plan.DetectedSystem);
            Console.WriteLine(plan.Mode == "disk" ? "使用离线整盘扇区镜像。" : "使用离线指定扇区镜像。");
            if (plan.DetectedSystem.Contains("BitLocker"))
                Console.WriteLine("检测到可能的 BitLocker 卷。请另外保存恢复密钥。");
            disk.RequireOffline(false);
            Imaging.WriteBackup(plan, disk.Read, path, true);
            Console.WriteLine("备份和回读校验完成。请保留镜像和同名 .img.xml。");
        }
    }

    private static void ShowManifest(DiskImage plan)
    {
        Console.WriteLine("类型：{0} | 源盘容量：{1:N0} 字节 | 逻辑扇区：{2} 字节",
            plan.Mode == "disk" ? "完整扇区" : plan.Mode == "used" ? "已用块整盘" :
                plan.Mode == "gpt" ? "GPT 分区表" : "指定扇区",
            plan.DiskBytes, plan.SectorBytes);
        Console.WriteLine("镜像有效载荷：{0:N0} 字节，LBA 范围 {1:N0} 段", plan.PayloadBytes, plan.Ranges.Length);
        if (plan.Ranges.Length <= 40)
            Console.WriteLine("LBA：" + String.Join(",", plan.Ranges.Select(range =>
                range.First == range.Last ? range.First.ToString() : range.First + "-" + range.Last)));
        Console.WriteLine("备份时间 UTC：" + plan.CreatedUtc);
        Console.WriteLine("源盘：" + plan.Source);
        Console.WriteLine("自动探测：" + plan.DetectedSystem);
        if (!String.IsNullOrWhiteSpace(plan.Selection))
            Console.WriteLine("备份时记录的覆盖情况：" + Environment.NewLine + plan.Selection);
        Console.WriteLine("救援环境启动方式：" + plan.FirmwareMode);
        Console.WriteLine("SHA-256（扇区布局与镜像内容）：" + plan.Digest);
        Console.WriteLine("备份时当前主机固件启动项：" + Environment.NewLine + plan.FirmwareEntries);
    }

    private static void Verify(string path)
    {
        DiskImage plan = Imaging.ReadManifest(path);
        using (var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            if (plan.Mode == "gpt") GptTables.Verify(plan, image);
            else Imaging.Verify(plan, image, "读取并校验镜像");
        }
        Console.WriteLine("镜像和扇区布局校验通过。");
    }

    private static void Restore(string path, int target, bool whole, bool matched, Action<PhysicalDisk, DiskImage> confirmWrite)
    {
        DiskImage plan = Imaging.ReadManifest(path);
        if (plan.Mode == "gpt") throw new IOException("GPT 分区表镜像请使用 restore-gpt。");
        if (matched != !String.IsNullOrEmpty(plan.TargetProfile))
            throw new IOException("匹配镜像须用 restore-matched，普通镜像须用对应的普通还原命令。");
        if (plan.WholeDisk != whole)
            throw new IOException("镜像类型与命令不匹配。请使用对应的整盘或扇区还原命令。");
        Console.WriteLine("原源盘 " + plan.Source);
        Console.WriteLine("备份时探测 " + plan.DetectedSystem);
        if (whole) Console.WriteLine(matched ? "标识策略：使用预先采集并校验的目标盘标识。" :
            "标识策略：保留原镜像中的磁盘 GUID、分区 ID 和文件系统 UUID。");
        using (var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Imaging.Verify(plan, image, "在写盘前校验镜像");
            using (var destination = new PhysicalDisk(target, false, true))
            {
                Imaging.RequireFit(plan, destination.Length, destination.Sector);
                if (matched)
                {
                    string profile = Matching.Capture(destination.Length, destination.Sector, destination.Read);
                    Imaging.Compare(Matching.Fingerprint(profile), plan.TargetProfile,
                        "目标盘当前 ID 或分区布局已改变，和选定的匹配方案不一致。");
                }
                confirmWrite(destination, plan);
                destination.RequireOffline(true);
                Imaging.Restore(plan, Imaging.Reader(image), true, destination.Read,
                    destination.Write, destination.Flush, true);
            }
        }
        Console.WriteLine(whole ? "整盘还原和回读校验完成。请断开旧盘，在目标机器实际启动验收。" :
            "指定扇区还原和回读校验完成。");
    }

    private static void BackupGpt(int source, string path, Action<PhysicalDisk> validateSource)
    {
        if (File.Exists(path)) throw new IOException("镜像已存在，请选择新的文件名。");
        using (var disk = new PhysicalDisk(source, false, false))
        {
            if (validateSource != null) validateSource(disk);
            var plan = GptTables.Plan(disk.Length, disk.Sector, disk.Read);
            plan.Source = disk.Label;
            plan.CreatedUtc = DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture);
            Imaging.WriteBackup(plan, disk.Read, path, false);
            using (var image = File.OpenRead(path)) GptTables.Verify(plan, image);
        }
        Console.WriteLine("GPT 主表、备份表和保护性 MBR 已备份。请保留 IMG 和同名 .img.xml。");
    }

    private static void RestoreGpt(string path, int target, Action<PhysicalDisk, DiskImage> confirmWrite)
    {
        var plan = Imaging.ReadManifest(path);
        using (var image = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            GptTables.Verify(plan, image);
            using (var disk = new PhysicalDisk(target, false, true))
            {
                if (disk.Length != plan.DiskBytes || disk.Sector != plan.SectorBytes)
                    throw new IOException("GPT 恢复要求目标盘字节容量和逻辑扇区大小完全一致。");
                Console.WriteLine("分区表来源 " + plan.Source);
                Console.WriteLine("将覆写目标盘 GPT 元数据并保留镜像中的 GUID。分区位置必须与目标数据一致。");
                confirmWrite(disk, plan);
                disk.RequireOffline(true);
                GptTables.Restore(plan, Imaging.Reader(image), disk.Read, disk.Write, disk.Flush);
            }
        }
        Console.WriteLine("GPT 分区表恢复和回读校验完成。");
    }

    private static void CloneSectors(int source, int target, string ranges, Action<PhysicalDisk, DiskImage> confirmWrite,
        Action<PhysicalDisk> validateSource)
    {
        if (source == target) throw new ArgumentException("源盘和目标盘必须是两块不同的磁盘。");
        using (var reader = new PhysicalDisk(source, false, false))
        using (var writer = new PhysicalDisk(target, false, true))
        {
            if (validateSource != null) validateSource(reader);
            if (reader.Serial != "未知" && String.Equals(reader.Serial, writer.Serial, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(reader.Model, writer.Model, StringComparison.OrdinalIgnoreCase))
                throw new IOException("两块磁盘报告相同型号和序列号，无法安全区分。");
            DiskImage plan = Imaging.Plan(reader.Length, reader.Sector, ranges);
            Imaging.RequireFit(plan, writer.Length, writer.Sector);
            Console.WriteLine("源盘 " + reader.Label);
            confirmWrite(writer, plan);
            reader.RequireOffline(false);
            writer.RequireOffline(true);
            plan.Digest = Imaging.Transfer(plan, reader.Read, null, false, false, "预读源盘指定扇区");
            writer.RequireOffline(true);
            Imaging.Restore(plan, reader.Read, false, writer.Read, writer.Write, writer.Flush, true);
        }
        Console.WriteLine("指定扇区克隆和回读校验完成。");
    }

    internal static string WriteCoverage(DiskImage plan)
    {
        long bytes = plan.WholeDisk ? plan.DiskBytes : plan.PayloadBytes;
        string ranges = plan.WholeDisk ? "0-" + (plan.DiskBytes / plan.SectorBytes - 1).ToString(CultureInfo.InvariantCulture) :
            String.Join(", ", plan.Ranges.Select(r => r.First == r.Last ? r.First.ToString(CultureInfo.InvariantCulture) :
                String.Format(CultureInfo.InvariantCulture, "{0}-{1}", r.First, r.Last)));
        return String.Format(CultureInfo.InvariantCulture, "{0:N0} 个扇区 · {1:N0} 字节", bytes / plan.SectorBytes, bytes) +
            Environment.NewLine + "LBA " + ranges;
    }

    private static void Confirm(PhysicalDisk target, DiskImage plan)
    {
        Console.WriteLine("目标盘 " + target.Label);
        Console.WriteLine(WriteCoverage(plan));
        Console.WriteLine(plan.WholeDisk ? "操作将覆盖目标盘全部数据。" : "操作将覆盖指定扇区。若选到分区表或文件系统元数据，目标盘可能无法访问。");
        if (Console.IsInputRedirected)
            throw new OperationCanceledException("写盘确认必须在交互终端输入。");
        string expected = "ERASE " + target.Number.ToString(CultureInfo.InvariantCulture);
        if (!String.Equals(Ask("确认目标盘后输入 " + expected + "："), expected, StringComparison.Ordinal))
            throw new OperationCanceledException("未确认，操作取消。");
    }
}


