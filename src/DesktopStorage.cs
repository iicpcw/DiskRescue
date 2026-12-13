using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

internal sealed class DesktopDisk
{
    public int Number { get; set; }
    public string Name { get; set; }
    public string Serial { get; set; }
    public string Id { get; set; }
    public string Path { get; set; }
    public string Style { get; set; }
    public long Size { get; set; }
    public int Sector { get; set; }
    public int PhysicalSector { get; set; }
    public string Bus { get; set; }
    public string Health { get; set; }
    public bool LayoutKnown { get; set; }
    public bool Offline { get; set; }
    public bool ReadOnly { get; set; }
    public bool Protected { get; set; }
    public DesktopPartition[] Partitions { get; set; }

    public string Key { get { return Number + " · " + Name; } }

    public DesktopPartition GetPartition(int number)
    {
        return Partitions.FirstOrDefault(partition => partition.Number == number);
    }
}

internal sealed class DesktopPartition
{
    public int Number { get; set; }
    public long Offset { get; set; }
    public long Size { get; set; }
    public string Letter { get; set; }
    public string Type { get; set; }
    public string Label { get; set; }
    public string FileSystem { get; set; }
    public string Guid { get; set; }
    public string TypeGuid { get; set; }
    public string VolumePath { get; set; }
    public long? VolumeSize { get; set; }
    public long? Available { get; set; }
    public long? Cluster { get; set; }
    public bool Protected { get; set; }
}

internal sealed class ResizeLimits
{
    public long Minimum { get; set; }
    public long Maximum { get; set; }
}

internal static class DesktopStorage
{
    public const long MiB = 1024 * 1024;
    private const string ReadInventory = @"
$rows = @(Get-Disk | Sort-Object Number | ForEach-Object {
    $disk = $_
    $parts = @()
    $known = $disk.PartitionStyle -eq 'RAW'
    if ($disk.PartitionStyle -ne 'RAW') {
        $parts = @(Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue |
            Sort-Object Offset | ForEach-Object {
            $part = $_
            $volume = $part | Get-Volume -ErrorAction SilentlyContinue | Select-Object -First 1
            $volumeSize = $null
            $available = $null
            $cluster = $null
            if ($null -ne $volume) {
                $volumeSize = [long]$volume.Size
                $available = [long]$volume.SizeRemaining
                $cluster = [long]$volume.AllocationUnitSize
            }
            [pscustomobject]@{
                Number = [int]$part.PartitionNumber
                Offset = [long]$part.Offset
                Size = [long]$part.Size
                Letter = ([string]$part.DriveLetter).Trim([char]0)
                Type = [string]$part.Type
                Label = [string]$volume.FileSystemLabel
                FileSystem = [string]$volume.FileSystem
                Guid = [string]$part.Guid
                TypeGuid = [string]$part.GptType
                VolumePath = [string]$volume.Path
                VolumeSize = $volumeSize
                Available = $available
                Cluster = $cluster
                Protected = [bool]($part.IsSystem -or $part.IsBoot -or $part.IsHidden -or $part.IsReadOnly)
            }
        })
        $known = $null -ne $disk.NumberOfPartitions -and $parts.Count -eq $disk.NumberOfPartitions
    }
    [pscustomobject]@{
        Number = [int]$disk.Number
        Name = [string]$disk.FriendlyName
        Serial = ([string]$disk.SerialNumber).Trim()
        Id = ([string]$disk.UniqueId).Trim()
        Path = [string]$disk.Path
        Style = [string]$disk.PartitionStyle
        Size = [long]$disk.Size
        Sector = [int]$disk.LogicalSectorSize
        PhysicalSector = [int]$disk.PhysicalSectorSize
        Bus = [string]$disk.BusType
        Health = [string]$disk.HealthStatus
        LayoutKnown = $known
        Offline = [bool]$disk.IsOffline
        ReadOnly = [bool]$disk.IsReadOnly
        Protected = [bool]($disk.IsSystem -or $disk.IsBoot)
        Partitions = $parts
    }
})
ConvertTo-Json -InputObject $rows -Depth 4 -Compress
";

    public static DesktopDisk[] Scan()
    {
        var serializer = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
        return serializer.Deserialize<DesktopDisk[]>(Invoke(ReadInventory));
    }

    internal static bool SameDevice(DesktopDisk selected, DesktopDisk current)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        return selected != null && current != null && selected.Number == current.Number &&
            selected.Size == current.Size && selected.Sector == current.Sector &&
            comparer.Equals(selected.Id, current.Id) && comparer.Equals(selected.Path, current.Path) &&
            comparer.Equals(selected.Serial, current.Serial) && comparer.Equals(selected.Name, current.Name);
    }

    internal static void CheckSelection(DesktopDisk selected, DesktopDisk current, bool write)
    {
        string role = write ? "目标盘" : "源盘";
        if (!SameDevice(selected, current))
            throw new IOException(role + "已断开或设备信息发生变化，请刷新后重新选择。");
        if (write && (selected.Protected || current.Protected || selected.ReadOnly || current.ReadOnly ||
                !selected.Offline || !current.Offline))
            throw new IOException("目标盘必须是已脱机、可写的非系统盘，请刷新后重新选择。");
        if (write && String.IsNullOrWhiteSpace(selected.Id) && String.IsNullOrWhiteSpace(selected.Serial))
            throw new IOException("未获取到目标盘唯一标识或序列号，无法可靠核对设备。已停止写入。");
        var comparer = StringComparer.OrdinalIgnoreCase;
        if ((write && (!comparer.Equals(current.Style, selected.Style) || current.LayoutKnown != selected.LayoutKnown)) ||
            (selected.LayoutKnown &&
            (!current.LayoutKnown || !comparer.Equals(current.Style, selected.Style) ||
                current.Partitions == null || selected.Partitions == null ||
                current.Partitions.Length != selected.Partitions.Length ||
                !current.Partitions.Zip(selected.Partitions, (a, b) => a.Number == b.Number &&
                    a.Offset == b.Offset && a.Size == b.Size && comparer.Equals(a.Guid, b.Guid)).All(match => match))))
            throw new IOException(role + "分区布局已改变或暂时不可读，请刷新后重新选择。");
    }

    public static void CheckBackupSource(DesktopDisk selected, PhysicalDisk raw, bool write = false)
    {
        if (selected == null || raw.Number != selected.Number || raw.Length != selected.Size ||
            raw.Sector != selected.Sector || (!String.IsNullOrWhiteSpace(selected.Serial) &&
            !String.Equals(raw.Serial, selected.Serial, StringComparison.OrdinalIgnoreCase)))
            throw new IOException((write ? "目标盘" : "源盘") + "与选定磁盘不一致，请刷新。");
        var current = Scan().SingleOrDefault(disk => disk.Number == selected.Number);
        CheckSelection(selected, current, write);
        if (write) raw.RequireOffline(true);
    }

    public static void Online(DesktopDisk disk, bool online)
    {
        Invoke(CheckDisk(disk, false) + "$disk | Set-Disk -IsOffline " + (online ? "$false" : "$true"));
    }

    public static void Create(DesktopDisk disk, long offset, long length, bool format)
    {
        string code = CheckDisk(disk, true) + @"
if ($disk.PartitionStyle -notin 'GPT','MBR') { throw '请先初始化分区表。' }
$offset = " + Number(offset) + @"
$length = " + Number(length) + @"
$end = $offset + $length
if ($offset -lt 1048576 -or $length -lt 1048576 -or $end -gt ($disk.Size - 1048576)) {
    throw '创建范围超过可用磁盘区间。'
}
if (Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue |
    Where-Object { $_.Offset -lt $end -and ($_.Offset + $_.Size) -gt $offset }) {
    throw '所选空间已有分区，请刷新磁盘列表。'
}
";
        if (format)
            code += @"$part = New-Partition -DiskId $disk.UniqueId -Size $length -Offset $offset -AssignDriveLetter
Format-Volume -Partition $part -FileSystem NTFS -NewFileSystemLabel 'Data' -Confirm:$false | Out-Null";
        else
            code += "New-Partition -DiskId $disk.UniqueId -Size $length -Offset $offset | Out-Null";
        Invoke(code);
    }

    public static ResizeLimits Limits(DesktopDisk disk, DesktopPartition partition)
    {
        string output = Invoke(CheckDisk(disk, true) + CheckPartition(partition) + @"
$limits = Get-PartitionSupportedSize -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber
[pscustomobject]@{ Minimum = [long]$limits.SizeMin; Maximum = [long]$limits.SizeMax } |
    ConvertTo-Json -Compress
");
        return new JavaScriptSerializer().Deserialize<ResizeLimits>(output);
    }

    public static void Resize(DesktopDisk disk, DesktopPartition partition, long length)
    {
        Invoke(CheckDisk(disk, true) + CheckPartition(partition) + @"
$size = " + Number(length) + @"
$limits = Get-PartitionSupportedSize -DiskNumber $disk.Number -PartitionNumber $part.PartitionNumber
if ($size -lt $limits.SizeMin -or $size -gt $limits.SizeMax) {
    throw '支持的容量范围已变化，请刷新后重试。'
}
Resize-Partition -InputObject $part -Size $size -Confirm:$false
");
    }

    public static void UpdateVolume(DesktopDisk disk, DesktopPartition part, bool letter, string value)
    {
        Invoke(VolumeChangeScript(disk, part, letter, value));
    }

    internal static bool CanEditVolume(DesktopDisk disk, DesktopPartition part)
    {
        return disk != null && part != null && !disk.Protected && !disk.ReadOnly && !disk.Offline && disk.LayoutKnown &&
            !part.Protected && !String.IsNullOrWhiteSpace(part.VolumePath) &&
            (part.FileSystem == "NTFS" || part.FileSystem == "ReFS");
    }

    internal static string VolumeChangeScript(DesktopDisk disk, DesktopPartition part, bool letter, string value)
    {
        if (!CanEditVolume(disk, part))
            throw new IOException("请选择联机、可写的 NTFS 或 ReFS 数据卷。");
        if (letter && !IsDriveLetter(value)) throw new ArgumentException("盘符无效。");
        if (!letter && (String.IsNullOrWhiteSpace(value) || value.Length > 32 ||
            value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new ArgumentException("卷标应为 1 到 32 个字符，且不含文件名禁用字符。");
        string script = CheckDisk(disk, true) + CheckPartition(part) + @"
$volume = $part | Get-Volume
if ($volume.Path -ine " + Literal(part.VolumePath) + @" -or
    ([string]$part.DriveLetter).Trim([char]0) -ine " + Literal(part.Letter ?? "") + @" -or
    ([string]$volume.FileSystemLabel) -cne " + Literal(part.Label ?? "") + @") {
    throw '卷身份、盘符或卷标发生变化，请刷新。'
}
$value = " + Literal(value) + "\n";
        if (!letter) return script + "Set-Volume -InputObject $volume -NewFileSystemLabel $value";
        return script + @"
if ((Get-PSDrive -PSProvider FileSystem).Name -contains $value -or
    (Get-Volume).DriveLetter -contains [char]$value) { throw '盘符已被使用。' }
Set-Partition -InputObject $part -NewDriveLetter $value -Confirm:$false";
    }

    public static void SetTable(DesktopDisk disk, string style)
    {
        if (style != "MBR" && style != "GPT") throw new ArgumentException("请选择 GPT 或 MBR。");
        Invoke(CheckDisk(disk, true) + @"
if ($disk.PartitionStyle -eq 'RAW') {
    $disk | Initialize-Disk -PartitionStyle '" + style + @"'
} else {
    if ($disk.NumberOfPartitions -ne 0 -or (Get-Partition -DiskNumber $disk.Number -ErrorAction SilentlyContinue)) {
        throw '磁盘仍有分区。仅允许在空盘上变更分区表类型。'
    }
    $disk | Set-Disk -PartitionStyle '" + style + @"'
}
");
    }

    public static void CheckRecoveryVolumes(DesktopDisk source, string sourceLetter, DesktopDisk destination,
        string destinationLetter, bool extensive)
    {
        if (!IsDriveLetter(sourceLetter))
            throw new ArgumentException("请选择有盘符的分区。");
        string script = RecoveryDestination(source, destination, destinationLetter) + @"
$input = Get-Partition -DriveLetter '" + sourceLetter + @"'
if ($input.DiskNumber -ne $source.Number) { throw '源盘符归属已改变，请刷新后重选。' }
";
        if (!extensive)
            script += "if (($input | Get-Volume).FileSystem -ne 'NTFS') { throw '常规模式需要 NTFS。' }";
        Invoke(script);
    }

    public static void CheckRecoveryDisk(DesktopDisk source, DesktopPartition partition,
        DesktopDisk destination, string destinationLetter)
    {
        string script = RecoveryDestination(source, destination, destinationLetter) + @"
if (!$source.IsOffline -or $source.IsBoot -or $source.IsSystem) {
    throw '源磁盘须在救援环境中脱机。'
}
";
        if (partition != null)
        {
            script += "$part = Get-Partition -DiskNumber $source.Number -PartitionNumber " + Number(partition.Number)
                + "\nif ($part.Offset -ne " + Number(partition.Offset) + " -or $part.Size -ne " + Number(partition.Size)
                + ") { throw '源分区位置或容量已改变，请刷新后重选。' }";
        }
        Invoke(script);
    }

    private static string RecoveryDestination(DesktopDisk source, DesktopDisk destination, string letter)
    {
        if (source.Number == destination.Number || String.Equals(source.Id, destination.Id, StringComparison.Ordinal))
            throw new IOException("请选择另一块物理盘接收文件。");
        if (!IsDriveLetter(letter)) throw new ArgumentException("请选择有盘符的保存分区。");
        return ReadDisk(source, "$source") + ReadDisk(destination, "$destination") + @"
$output = Get-Partition -DriveLetter '" + letter + @"'
if ($output.DiskNumber -ne $destination.Number) { throw '目标盘符归属已改变，请刷新后重选。' }
if ($destination.IsReadOnly -or $destination.IsOffline) { throw '保存盘须联机且可写。' }
";
    }

    private static string CheckDisk(DesktopDisk disk, bool requireOnline)
    {
        return ReadDisk(disk, "$disk") + @"
if ($disk.IsSystem -or $disk.IsBoot -or $disk.IsReadOnly) { throw '系统盘、启动盘或只读盘不允许执行此操作。' }
if (@(Get-Disk -UniqueId $disk.UniqueId).Count -ne 1) { throw '检测到重复磁盘标识，请只连接要操作的磁盘。' }
" + (requireOnline ? "if ($disk.IsOffline) { throw '请先将所选磁盘联机。' }\n" : "");
    }

    private static string ReadDisk(DesktopDisk disk, string variable)
    {
        if (String.IsNullOrWhiteSpace(disk.Id) || String.IsNullOrWhiteSpace(disk.Path))
            throw new IOException("磁盘缺少可以复核的设备标识。");
        return variable + " = Get-Disk -Number " + Number(disk.Number) + "\n"
            + "if (" + variable + ".Path -cne " + Literal(disk.Path)
            + " -or " + variable + ".UniqueId.Trim() -cne " + Literal(disk.Id)
            + " -or " + variable + ".Size -ne " + Number(disk.Size)
            + ") { throw '磁盘身份改变，请刷新并重新选择。' }\n";
    }

    private static string CheckPartition(DesktopPartition partition)
    {
        return "$part = Get-Partition -DiskNumber $disk.Number -PartitionNumber " + Number(partition.Number) + "\n"
            + "if ($part.Offset -ne " + Number(partition.Offset) + " -or $part.Size -ne " + Number(partition.Size) + @" -or
    $part.IsBoot -or $part.IsSystem -or $part.IsHidden -or $part.IsReadOnly) {
    throw '分区状态已改变，或该分区受到保护。'
}
if (($part | Get-Volume).FileSystem -notin 'NTFS','ReFS') {
    throw '仅支持 Windows 能调整大小的 NTFS 或 ReFS 数据分区。'
}
";
    }

    private static string Number(long value) { return value.ToString(CultureInfo.InvariantCulture); }

    private static bool IsDriveLetter(string value)
    {
        return value != null && value.Length == 1 && value[0] >= 'A' && value[0] <= 'Z';
    }

    private static string Literal(string value)
    {
        return "[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('"
            + Convert.ToBase64String(Encoding.UTF8.GetBytes(value)) + "'))";
    }

    private static string Invoke(string script)
    {
        string preamble = "$ErrorActionPreference = 'Stop'\n$ProgressPreference = 'SilentlyContinue'\n[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)\ntry {\n";
        string errorHandler = "\n} catch { [Console]::Error.WriteLine($_.Exception.Message); exit 1 }";
        string command = Convert.ToBase64String(Encoding.Unicode.GetBytes(preamble + script + errorHandler));
        string executable = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
        if (!File.Exists(executable)) throw new IOException("当前环境缺少 Windows PowerShell。");
        var start = new ProcessStartInfo(executable, "-NoProfile -NonInteractive -OutputFormat Text -EncodedCommand " + command)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        using (var process = Process.Start(start))
        {
            Task<string> text = process.StandardOutput.ReadToEndAsync();
            Task<string> errors = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            if (process.ExitCode != 0) throw new IOException(errors.Result.Trim());
            return text.Result.Trim();
        }
    }
}
