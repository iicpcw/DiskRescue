using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Serialization;
using Microsoft.Win32.SafeHandles;

public sealed class SectorRange
{
    public long First;
    public long Last;
    [XmlIgnore] public long Count { get { return checked(Last - First + 1); } }
}

public sealed class DiskImage
{
    public int Version = 1;
    public string Mode;
    public long DiskBytes;
    public int SectorBytes;
    public SectorRange[] Ranges;
    public string Digest;
    public string Source;
    public string DetectedSystem;
    public string FirmwareMode;
    public string FirmwareEntries;
    public string CreatedUtc;
    public string TargetProfile;
    public string Selection;

    [XmlIgnore] public bool WholeDisk { get { return Mode == "disk" || Mode == "used"; } }

    [XmlIgnore] public long PayloadBytes
    {
        get
        {
            long sum = 0;
            foreach (SectorRange range in Ranges)
                sum = checked(sum + range.Count * SectorBytes);
            return sum;
        }
    }

    public void Validate(bool requireDigest)
    {
        if (Version != 1 || (!WholeDisk && Mode != "sectors" && Mode != "gpt"))
            throw new InvalidDataException("镜像版本或类型不受支持。");
        if (SectorBytes < 512 || SectorBytes > 65536 ||
            (SectorBytes & (SectorBytes - 1)) != 0 || DiskBytes <= 0 || DiskBytes % SectorBytes != 0)
            throw new InvalidDataException("磁盘参数无效。");
        if (Ranges == null || Ranges.Length == 0 || Ranges.Length > (Mode == "used" ? 262144 : 4096))
            throw new InvalidDataException("扇区范围数量无效。");
        long previous = -2;
        foreach (SectorRange range in Ranges)
        {
            if (range == null || range.First <= previous + 1 || range.Last < range.First ||
                range.Last >= DiskBytes / SectorBytes)
                throw new InvalidDataException("扇区范围越界、重叠或未规范排序。");
            previous = range.Last;
        }
        if (Mode == "disk" && (Ranges.Length != 1 || Ranges[0].First != 0 ||
            Ranges[0].Last != DiskBytes / SectorBytes - 1))
            throw new InvalidDataException("整盘镜像必须覆盖全部逻辑扇区。");
        if (Mode == "used" && (Ranges[0].First != 0 || Ranges[Ranges.Length - 1].Last != DiskBytes / SectorBytes - 1))
            throw new InvalidDataException("已用块镜像须覆盖盘首及盘末。");
        if (!String.IsNullOrEmpty(TargetProfile) && (!WholeDisk || TargetProfile.Length != 64 ||
            TargetProfile.Trim("0123456789abcdef".ToCharArray()).Length != 0))
            throw new InvalidDataException("目标盘匹配指纹无效。");
        if (requireDigest && (Digest == null || Digest.Length != 64 ||
            Digest.Trim("0123456789abcdef".ToCharArray()).Length != 0))
            throw new InvalidDataException("镜像 SHA-256 缺失或无效。");
    }

    public byte[] Layout()
    {
        using (var stream = new MemoryStream())
        {
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                writer.Write(Version);
                writer.Write(Mode);
                writer.Write(DiskBytes);
                writer.Write(SectorBytes);
                writer.Write(Ranges.Length);
                if (!String.IsNullOrEmpty(TargetProfile)) writer.Write(TargetProfile);
                foreach (SectorRange range in Ranges)
                {
                    writer.Write(range.First);
                    writer.Write(range.Last);
                }
            }
            return stream.ToArray();
        }
    }
}

internal sealed class PhysicalDisk : IDisposable
{
    private const uint GetGeometry = 0x000700a0;
    private const uint GetAttributes = 0x000700f0;
    private const uint QueryStorage = 0x002d1400;
    private const uint ReadAccess = 0x80000000;
    private const uint WriteAccess = 0x40000000;
    private const uint NoBuffering = 0x20000000;
    private const uint WriteThrough = 0x80000000;
    private SafeFileHandle handle;
    private IntPtr ioBuffer;
    private IntPtr allocation;
    public readonly int Number;
    public readonly long Length;
    public readonly int Sector;
    public readonly string Model;
    public readonly string Serial;
    public const int Chunk = 4 * 1024 * 1024;

    public string Label
    {
        get { return String.Format("PhysicalDrive{0} | {1:N0} 字节 | 逻辑扇区 {2} 字节 | {3} | S/N {4}",
            Number, Length, Sector, Model, Serial); }
    }

    public static string Name(int number) { return @"\\.\PhysicalDrive" + number; }

    public PhysicalDisk(int number, bool queryOnly, bool writable)
    {
        Number = number;
        string name = Name(number);
        uint access = queryOnly ? 0 : ReadAccess | (writable ? WriteAccess : 0);
        uint flags = queryOnly ? 0 : NoBuffering | (writable ? WriteThrough : 0);
        handle = Native.CreateFile(name, access, 3, IntPtr.Zero, 3, flags, IntPtr.Zero);
        try
        {
            if (handle.IsInvalid) throw Error("打开 " + name);
            byte[] info = Control(GetGeometry, null, 256, 32);
            Sector = BitConverter.ToInt32(info, 20);
            Length = BitConverter.ToInt64(info, 24);
            if (Sector < 512 || Sector > 65536 || (Sector & (Sector - 1)) != 0 ||
                Length <= 0 || Length % Sector != 0)
                throw new IOException("磁盘容量或扇区大小不受支持。");

            Model = "未知";
            Serial = "未知";
            try
            {
                byte[] descriptor = Control(QueryStorage, new byte[12], 4096, 36);
                Model = Field(descriptor, 16);
                Serial = Field(descriptor, 24);
            }
            catch (IOException) { }

            if (!queryOnly)
            {
                RequireOffline(writable);
                allocation = Native.VirtualAlloc(IntPtr.Zero, new UIntPtr(Chunk + 65536), 0x3000, 4);
                if (allocation == IntPtr.Zero) throw Error("申请磁盘 I/O 缓冲区");
                ioBuffer = new IntPtr((allocation.ToInt64() + 65535) & ~65535L);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    private string Field(byte[] bytes, int field)
    {
        int start = BitConverter.ToInt32(bytes, field);
        if (start <= 0 || start >= bytes.Length) return "未知";
        int length = Array.IndexOf(bytes, (byte)0, start);
        if (length <= start) return "未知";
        string value = Encoding.ASCII.GetString(bytes, start, length - start).Trim();
        return value.Length == 0 ? "未知" : value;
    }

    private byte[] Control(uint code, byte[] input, int capacity, int minimum)
    {
        var bytes = new byte[capacity];
        int written;
        if (!Native.DeviceIoControl(handle, code, input, input == null ? 0 : input.Length,
            bytes, bytes.Length, out written, IntPtr.Zero))
            throw Error("读取磁盘信息 0x" + code.ToString("x"));
        if (written < minimum) throw new IOException("磁盘驱动返回的信息不完整。");
        Array.Resize(ref bytes, written);
        return bytes;
    }

    public void RequireOffline(bool writable)
    {
        byte[] info = Control(GetAttributes, null, 16, 16);
        ulong attributes = BitConverter.ToUInt64(info, 8);
        if ((attributes & 1) == 0)
            throw new IOException("磁盘必须在 WinPE 的 DiskPart 中设为脱机。请先核对磁盘编号。");
        if (writable && (attributes & 2) != 0)
            throw new IOException("目标磁盘处于只读状态。");
    }

    public string Status()
    {
        try
        {
            return (BitConverter.ToUInt64(Control(GetAttributes, null, 16, 16), 8) & 1) != 0 ?
                "脱机" : "联机";
        }
        catch (IOException) { return "状态未知"; }
    }

    private void Seek(long offset, int count)
    {
        if (offset < 0 || offset % Sector != 0 || count <= 0 || count > Chunk ||
            count % Sector != 0 || offset > Length - count)
            throw new IOException("块设备 I/O 范围无效。");
        long actual;
        if (!Native.SetFilePointerEx(handle, offset, out actual, 0) || actual != offset)
            throw Error("定位磁盘字节 " + offset);
    }

    public void Read(long offset, byte[] data, int count)
    {
        Seek(offset, count);
        int read;
        if (!Native.ReadFile(handle, ioBuffer, count, out read, IntPtr.Zero))
            throw Error("读取磁盘字节 " + offset);
        if (read != count) throw new IOException("磁盘未返回完整扇区，偏移 " + offset);
        Marshal.Copy(ioBuffer, data, 0, read);
    }

    public void Write(long offset, byte[] data, int count)
    {
        Seek(offset, count);
        Marshal.Copy(data, 0, ioBuffer, count);
        int written;
        if (!Native.WriteFile(handle, ioBuffer, count, out written, IntPtr.Zero))
            throw Error("写入磁盘字节 " + offset);
        if (written != count) throw new IOException("磁盘只写入了部分数据，偏移 " + offset);
    }

    public void Flush()
    {
        if (!Native.FlushFileBuffers(handle)) throw Error("刷新目标磁盘");
    }

    public void Dispose()
    {
        if (allocation != IntPtr.Zero)
        {
            Native.VirtualFree(allocation, UIntPtr.Zero, 0x8000);
            allocation = IntPtr.Zero;
        }
        if (handle != null) handle.Dispose();
    }

    private static IOException Error(string action)
    {
        int code = Marshal.GetLastWin32Error();
        return new IOException(action + "失败 [" + code + "] " + new Win32Exception(code).Message);
    }
}

internal static class Native
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr security, uint mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool DeviceIoControl(SafeFileHandle handle, uint code, byte[] input,
        int inputSize, [Out] byte[] output, int outputSize, out int written, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool SetFilePointerEx(SafeFileHandle handle, long offset, out long actual, uint method);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool ReadFile(SafeFileHandle handle, IntPtr data, int count, out int done, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool WriteFile(SafeFileHandle handle, IntPtr data, int count, out int done, IntPtr overlapped);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool FlushFileBuffers(SafeFileHandle handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern IntPtr VirtualAlloc(IntPtr address, UIntPtr size, uint type, uint protection);
    [DllImport("kernel32.dll", SetLastError = true)]
    internal static extern bool VirtualFree(IntPtr address, UIntPtr size, uint type);
    [DllImport("kernel32.dll")]
    internal static extern bool GetFirmwareType(out uint type);
}

