using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using System.Windows.Forms;

internal static class VolumeTools
{
    public static bool ShowFor(IWin32Window owner, DesktopDisk disk, DesktopPartition part)
    {
        string description = disk.Key + "  ·  分区 " + part.Number + "  ·  " +
            RescueWindow.Capacity(part.Size) + "  ·  " + part.FileSystem;
        string oldLetter = String.IsNullOrEmpty(part.Letter) ? "无盘符" : part.Letter + ":";
        bool letter;
        using (var dialog = new ChoiceDialog("管理数据卷", description))
        {
            var operation = dialog.Choice("操作", "修改卷标", "分配或更改盘符");
            dialog.Note(oldLetter + "  " + part.Label);
            if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
            letter = operation.SelectedIndex == 1;
        }
        string value;
        using (var dialog = new ChoiceDialog(letter ? "分配或更改盘符" : "修改卷标", description, "核对变更"))
        {
            if (letter)
            {
                var used = Environment.GetLogicalDrives().Select(path => Char.ToUpperInvariant(path[0]));
                var free = "DEFGHIJKLMNOPQRSTUVWXYZ".Except(used).Select(c => c.ToString()).ToArray();
                if (free.Length == 0) throw new IOException("没有可用盘符。");
                var choice = dialog.Choice("新盘符", free);
                dialog.Note("当前为 " + oldLetter + "。更改后，使用旧路径的程序和快捷方式可能失效。");
                if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
                value = choice.Text;
            }
            else
            {
                var field = dialog.Field("新卷标", part.Label);
                field.MaxLength = 32;
                if (dialog.ShowDialog(owner) != DialogResult.OK) return false;
                value = field.Text.Trim();
                if (value == part.Label) return false;
            }
        }
        string change = letter ? "盘符  " + oldLetter + " → " + value + ":" :
            "卷标  " + (String.IsNullOrEmpty(part.Label) ? "未命名" : part.Label) + " → " + value;
        if (MessageBox.Show(owner, description + Environment.NewLine + change, "确认修改数据卷",
            MessageBoxButtons.OKCancel, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.OK)
            return false;
        DesktopStorage.UpdateVolume(disk, part, letter, value);
        return true;
    }
}

internal static class DiskReport
{
    public static void Export(IWin32Window owner, DesktopDisk disk)
    {
        using (var dialog = new SaveFileDialog { Filter = "网页报告 (*.html)|*.html",
            FileName = "Disk-" + disk.Number + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".html" })
        {
            if (dialog.ShowDialog(owner) != DialogResult.OK) return;
            File.WriteAllText(dialog.FileName, Build(disk), new UTF8Encoding(true));
        }
    }

    internal static string Build(DesktopDisk disk)
    {
        var html = new StringBuilder(@"<!doctype html><html lang='zh-CN'><meta charset='utf-8'>
<title>DiskRescue 磁盘报告</title><style>body{font:15px 'Microsoft YaHei UI',sans-serif;
margin:4%;color:#162739}table{border-collapse:collapse;width:100%}th,td{padding:10px;text-align:left;
border-bottom:1px solid #dae4ea}th{color:white;background:#116966}tr:nth-child(odd){background:#f3f7fa}
</style><h1>磁盘报告</h1><p>");
        html.Append(WebUtility.HtmlEncode(disk.Key + " · " + disk.Style + " · " + disk.Bus + " · " + disk.Health));
        html.AppendFormat("</p><p>{0:N0} 字节 · 逻辑扇区 {1} B · 物理扇区 {2} B · {3:yyyy-MM-dd HH:mm}</p>",
            disk.Size, disk.Sector, disk.PhysicalSector, DateTime.Now);
        if (!disk.LayoutKnown || disk.Sector <= 0) return html.Append("<p>分区布局未读取</p></html>").ToString();
        html.Append("<table><tr><th>区域</th><th>卷标</th><th>类型</th><th>起始 LBA</th><th>结束 LBA</th><th>容量</th><th>可用</th></tr>");
        foreach (var area in MapRegion.Build(disk, true))
        {
            var part = area.Partition;
            SectorRange range;
            bool valid = PartitionSelection.TryRange(disk, area, out range);
            var fields = new[] {
                part == null ? "分区外区域" : "分区 " + part.Number + (String.IsNullOrEmpty(part.Letter) ? "" : " · " + part.Letter + ":"),
                part == null ? "" : part.Label, part == null ? "" : String.IsNullOrEmpty(part.FileSystem) ? part.Type : part.FileSystem,
                valid ? range.First.ToString() : "未知", valid ? range.Last.ToString() : "未知",
                RescueWindow.Capacity(area.Size), part != null && part.Available.HasValue ? RescueWindow.Capacity(part.Available.Value) : "—"
            };
            html.Append("<tr>");
            foreach (string field in fields) html.Append("<td>").Append(WebUtility.HtmlEncode(field)).Append("</td>");
            html.Append("</tr>");
        }
        return html.Append("</table></html>").ToString();
    }
}
