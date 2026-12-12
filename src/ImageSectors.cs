using System;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Forms;

internal sealed class ImageSectors : Form
{
    private readonly int sector;
    private readonly ReadBlock read;
    private readonly Func<long, long?> findOffset;
    private readonly NumericUpDown address = new NumericUpDown();
    private readonly TextBox content = new TextBox();
    private readonly Label status = new Label();

    public ImageSectors(string path, DiskImage image, FileStream stream, long? initialLba = null)
        : this("镜像扇区查看 · " + Path.GetFileName(path), image.DiskBytes, image.SectorBytes,
            Imaging.Reader(stream), PackedLocation(image, stream), initialLba ?? image.Ranges[0].First)
    {
    }

    private static Func<long, long?> PackedLocation(DiskImage image, FileStream stream)
    {
        if (stream.Length != image.PayloadBytes)
            throw new IOException("镜像文件大小和清单不一致。");
        var packedOffsets = new long[image.Ranges.Length];
        for (int i = 1; i < packedOffsets.Length; i++)
            packedOffsets[i] = packedOffsets[i - 1] + image.Ranges[i - 1].Count * image.SectorBytes;
        return lba => FindPackedOffset(image, packedOffsets, lba);
    }

    internal ImageSectors(string name, long length, int sector, ReadBlock read, long initialLba)
        : this("磁盘扇区查看 · " + name, length, sector, read, lba => lba * sector, initialLba)
    {
    }

    private ImageSectors(string title, long length, int sector, ReadBlock read, Func<long, long?> findOffset, long initialLba)
    {
        this.sector = sector;
        this.read = read;
        this.findOffset = findOffset;
        Text = title;
        StartPosition = FormStartPosition.CenterParent;
        MinimumSize = new Size(710, 350);
        Size = new Size(840, 620);
        Font = new Font("Microsoft YaHei UI", 9);
        var layout = new TableLayoutPanel { Dock = DockStyle.Fill, Padding = new Padding(16),
            ColumnCount = 1, RowCount = 3 };
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 42));
        layout.RowStyles.Add(new RowStyle(SizeType.Absolute, 34));
        layout.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
        Controls.Add(layout);

        var toolbar = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
        toolbar.Controls.Add(new Label { Text = "原盘 LBA", AutoSize = true, Margin = new Padding(0, 7, 8, 0) });
        address.Maximum = length / sector - 1;
        address.Value = initialLba;
        address.Width = 155;
        toolbar.Controls.Add(address);
        AddButton(toolbar, "上一扇区", delegate { if (address.Value > 0) address.Value--; ShowSector(); });
        AddButton(toolbar, "下一扇区", delegate { if (address.Value < address.Maximum) address.Value++; ShowSector(); });
        AcceptButton = AddButton(toolbar, "查看", ShowSector);
        layout.Controls.Add(toolbar, 0, 0);
        status.Dock = DockStyle.Fill;
        layout.Controls.Add(status, 0, 1);
        content.Dock = DockStyle.Fill;
        content.Multiline = true;
        content.ReadOnly = true;
        content.WordWrap = false;
        content.ScrollBars = ScrollBars.Both;
        content.Font = new Font(FontFamily.GenericMonospace, 10);
        layout.Controls.Add(content, 0, 2);
        ShowSector();
    }

    private static Button AddButton(FlowLayoutPanel toolbar, string text, Action action)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += delegate { action(); };
        toolbar.Controls.Add(button);
        return button;
    }

    private void ShowSector()
    {
        long lba = (long)address.Value;
        long diskOffset = lba * sector;
        long? packed = findOffset(lba);
        content.Clear();
        if (!packed.HasValue)
        {
            status.Text = "LBA " + lba + " 未保存在此镜像中。";
            return;
        }
        try
        {
            var bytes = new byte[sector];
            read(packed.Value, bytes, bytes.Length);
            content.Text = FormatSector(bytes, diskOffset);
            content.Select(0, 0);
            content.ScrollToCaret();
            status.Text = String.Format("原盘偏移 {0:N0} 字节  ·  逻辑扇区 {1} B  ·  只读预览",
                diskOffset, sector);
        }
        catch (IOException error) { status.Text = error.Message; }
    }

    internal static long? FindPackedOffset(DiskImage image, long[] offsets, long lba)
    {
        int low = 0, high = image.Ranges.Length;
        while (low < high)
        {
            int middle = low + (high - low) / 2;
            SectorRange range = image.Ranges[middle];
            if (lba < range.First) high = middle;
            else if (lba > range.Last) low = middle + 1;
            else return offsets[middle] + (lba - range.First) * image.SectorBytes;
        }
        return null;
    }

    internal static string FormatSector(byte[] sector, long offset)
    {
        if (sector == null || sector.Length == 0) return String.Empty;
        if (offset < 0 || offset > Int64.MaxValue - (sector.Length - 1))
            throw new ArgumentOutOfRangeException("offset");
        var result = new StringBuilder();
        for (int row = 0; row < sector.Length; row += 16)
        {
            if (row != 0) result.AppendLine();
            result.Append((offset + row).ToString("X16", CultureInfo.InvariantCulture)).Append("  ");
            int count = Math.Min(16, sector.Length - row);
            for (int column = 0; column < 16; column++)
            {
                if (column == 8) result.Append(' ');
                result.Append(column < count ?
                    sector[row + column].ToString("X2", CultureInfo.InvariantCulture) + " " : "   ");
            }
            result.Append(" |");
            for (int column = 0; column < count; column++)
            {
                byte value = sector[row + column];
                result.Append(value >= 0x20 && value <= 0x7e ? (char)value : '.');
            }
            result.Append('|');
        }
        return result.ToString();
    }
}
