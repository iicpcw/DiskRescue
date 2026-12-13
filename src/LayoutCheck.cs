using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Forms;
using System.Drawing;

internal static class LayoutCheck
{
    internal static string Inspect(DesktopDisk disk)
    {
        var issues = new List<string>();
        var areas = new List<DesktopPartition>();
        var ids = new Dictionary<Guid, int>();
        if (!disk.LayoutKnown || disk.Partitions == null) issues.Add("分区列表不完整，请刷新磁盘后重试。");
        if (disk.Size <= 0 || disk.Sector <= 0) issues.Add("无法确定磁盘容量或逻辑扇区大小。");
        var rows = disk.Partitions ?? new DesktopPartition[0];
        if (rows.Length == 0) issues.Add("未发现可检查的分区。");
        int missing = 0;
        foreach (var p in rows.OrderBy(x => x.Offset))
        {
            string name = "分区 " + p.Number;
            Guid id;
            if (Guid.TryParse(p.Guid, out id) && id != Guid.Empty)
            {
                if (ids.ContainsKey(id)) issues.Add(name + " 与分区 " + ids[id] + " 的分区 GUID 相同。");
                else ids.Add(id, p.Number);
            }
            else if (disk.Style == "GPT") missing++;
            if (p.Offset < 0 || p.Size <= 0 || (disk.Size > 0 && p.Offset > disk.Size - p.Size))
            {
                issues.Add(name + " 的范围无效或超出磁盘容量。");
                continue;
            }
            if (p.Offset == 0) issues.Add(name + " 从磁盘首扇区开始，请核对分区表。");
            if (disk.Sector > 0 && (p.Offset % disk.Sector != 0 || p.Size % disk.Sector != 0))
                issues.Add(name + " 的起点或长度不是逻辑扇区的整数倍。");
            if (p.Offset % 4096 != 0) issues.Add(name + " 起始位置未按 4 KiB 对齐，偏移 " + p.Offset.ToString("N0") + " 字节。");
            areas.RemoveAll(x => p.Offset - x.Offset >= x.Size);
            foreach (var other in areas)
                issues.Add(name + " 与分区 " + other.Number + " 的范围重叠。");
            areas.Add(p);
        }
        if (missing != 0) issues.Add(missing + " 个 GPT 分区缺少有效 GUID，无法完整检查重复标识。");
        return disk.Key + "  ·  " + disk.Style + "  ·  " + rows.Length + " 个分区\r\n\r\n" +
            (issues.Count == 0 ? "已读取的分区布局未发现异常。" :
            "有 " + issues.Count + " 项需要核对\r\n" + String.Join("\r\n", issues.Select(x => "• " + x))) +
            "\r\n\r\n仅检查系统报告的分区范围、扇区对齐和可用的分区 GUID。MBR 扩展分区包含逻辑分区时可能正常重叠。" +
            "未检查文件系统。要验证 GPT 校验和，请在非系统盘脱机后使用“磁盘工具”中的“检查 GPT 主备表”。";
    }

    internal static void ShowFor(Form owner, DesktopDisk disk)
    {
        ShowReport(owner, "检查分区布局 · 只读", Inspect(disk));
    }

    internal static void ShowReport(Form owner, string title, string report)
    {
        using (var f = new Form { Text = title, StartPosition = FormStartPosition.CenterParent,
            ClientSize = new Size(660,370), MinimumSize = new Size(470,300), Font = owner.Font, Padding = new Padding(14) })
        {
            var box = new TextBox { Text = report, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
                Dock = DockStyle.Fill, BackColor = Color.White };
            var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 42, FlowDirection = FlowDirection.RightToLeft };
            var close = new Button { Text = "关闭", DialogResult = DialogResult.Cancel, AutoSize = true };
            var copy = new Button { Text = "复制检查结果", AutoSize = true };
            copy.Click += delegate {
                try { Clipboard.SetText(box.Text); copy.Text = "已复制"; }
                catch (System.Runtime.InteropServices.ExternalException) { copy.Text = "剪贴板正忙，请重试"; }
            };
            bar.Controls.AddRange(new Control[] { close, copy });
            f.CancelButton = close;
            f.Controls.Add(box);
            f.Controls.Add(bar);
            f.Shown += delegate { box.Select(0,0); };
            f.ShowDialog(owner);
        }
    }
}
