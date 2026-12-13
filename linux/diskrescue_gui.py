"""Tk interface for the installed Linux commands."""

import os
import xml.etree.ElementTree as ET
from pathlib import Path
import queue
import shutil
import subprocess
import tkinter as tk
from tkinter import filedialog, messagebox, simpledialog, ttk
from threading import Thread

from space_usage import show_usage, readable
from diskrescue_linux import inventory, ranges, Error


def size_text(value):
    value = int(value or 0)
    return readable(value)


def disk_key(row):
    return tuple(row.get(key) for key in ("path", "size", "log-sec", "model", "serial", "wwn", "diskseq"))


def target_issue(row, source, sector, minimum, exact):
    if row.get("type") != "disk":
        return "只允许选择物理磁盘"
    if source and row.get("path") == source.get("path"):
        return "这是源盘"
    if str(row.get("ro")).lower() not in ("false", "0"):
        return "只读或状态未知"
    pending = [row]
    while pending:
        item = pending.pop()
        if item.get("mountpoint"):
            return "已挂载或正在使用"
        if item is not row and item["type"] != "part":
            return "存在关联设备"
        pending.extend(item.get("children", []))
    if sector is None:
        return ""
    if int(row.get("log-sec") or 0) != sector:
        return "逻辑扇区大小不同"
    size = int(row.get("size") or 0)
    if size < minimum or (exact and size != minimum):
        return "容量不符"
    return ""


def coverage(parts, spans, sector):
    hits, missing = [], 0
    for part in parts:
        if part.get("start") is None:
            missing += 1
            continue
        start = int(part["start"]) * 512
        end = start + int(part["size"])
        count = sum(max(0, min(end, b * sector) - max(start, a * sector)) for a, b in spans)
        if count:
            hits.append(part["path"] + ("（全部）" if count == end - start else "（部分）"))
    result = "、".join(hits) if hits else "未命中已知分区"
    if missing:
        result += f" · {missing} 个分区位置未知"
    return result


def pick_target(parent, source_name, source, mode, sector, length, spans):
    exact = mode != "sectors"
    minimum = length if exact else spans[-1][1] * sector
    rows = [d for d in inventory() if d.get("type") == "disk"]
    if not rows:
        messagebox.showinfo("选择写入目标", "未发现物理磁盘。请连接目标盘后重试。")
        return
    dialog = tk.Toplevel(parent)
    dialog.title("确认写入范围 · 选择目标磁盘")
    dialog.transient(parent)
    dialog.geometry("890x520")
    dialog.minsize(710, 430)
    frame = ttk.Frame(dialog, padding=16)
    frame.pack(fill="both", expand=True)
    meaning = {"gpt": "仅覆盖 GPT 主备表和保护性 MBR，原有分区可能无法访问。",
               "sectors": "按源盘原始扇区位置覆盖，范围外的数据保持不变。"}
    ttk.Label(frame, text="来源  " + source_name, wraplength=670).pack(anchor="w")
    meaning["private"] = "清单需要管理员权限。可能覆盖整盘，请在终端核对范围后再确认。"
    ttk.Label(frame, text=meaning.get(mode, "覆盖整个目标盘，包括全部分区和文件。"),
              foreground="#a53916").pack(anchor="w", pady=5)
    ttk.Label(frame, text="终端将校验容量、扇区和镜像摘要。" if sector is None else f"目标容量{'必须等于' if exact else '至少为'} {minimum:,} 字节 · 逻辑扇区 {sector} 字节").pack(anchor="w")
    grid = ttk.Treeview(frame, show="headings", selectmode="browse", height=6,
                        columns=("path", "model", "serial", "size", "sector", "status"))
    for key, label, width in zip(grid["columns"], ("设备", "型号", "序列号", "容量", "扇区", "状态"),
                                 (110, 145, 160, 95, 60, 150)):
        grid.heading(key, text=label)
        grid.column(key, width=width)
    grid.tag_configure("blocked", foreground="#737880")
    issues = []
    for i, row in enumerate(rows):
        issue = target_issue(row, source, sector, minimum, exact)
        issues.append(issue)
        grid.insert("", "end", iid=str(i), values=(row["path"], row.get("model") or "未知",
                    row.get("serial") or "未知", size_text(row.get("size")), row.get("log-sec") or "—",
                    issue or "可选择"), tags=("blocked",) if issue else ())
    bar = ttk.Frame(frame)
    bar.pack(side="bottom", fill="x", pady=(8, 0))
    detail = tk.Text(frame, height=6, wrap="word", padx=8, pady=5)
    detail.pack(side="bottom", fill="x")
    scroll = ttk.Scrollbar(frame, command=grid.yview)
    scroll.pack(side="right", fill="y")
    grid.configure(yscrollcommand=scroll.set)
    grid.pack(fill="both", expand=True, pady=8)
    result = []

    def selected():
        return int(grid.selection()[0]) if grid.selection() else None

    def preview(event=None):
        i = selected()
        proceed.configure(state="disabled")
        text = "请单击目标盘。没有预选任何磁盘。"
        if i is not None:
            disk = rows[i]
            text = f"目标  {disk['path']} · {disk.get('model') or '未知型号'} · 序列号 {disk.get('serial') or '未知'}"
            if issues[i]:
                text += "\n不可选择 · " + issues[i]
            else:
                proceed.configure(state="normal")
                if mode == "sectors":
                    parts = [x for x in disk.get("children", []) if x["type"] == "part"]
                    text += "\n涉及目标分区  " + coverage(parts, spans, sector)
                if mode in ("gpt", "sectors"):
                    text += "\n写入 LBA（含首尾）  " + ", ".join(f"{a}–{b-1}" for a,b in spans)
        detail.configure(state="normal")
        detail.delete("1.0", "end")
        detail.insert("end", text)
        detail.configure(state="disabled")

    def accept():
        i = selected()
        if i is None or issues[i]:
            return
        result.append(rows[i])
        dialog.destroy()

    proceed = ttk.Button(bar, text="下一步：在终端确认", command=accept)
    proceed.pack(side="right")
    ttk.Button(bar, text="取消", command=dialog.destroy).pack(side="right", padx=6)
    ttk.Label(bar, text="此处不会写盘。终端会再次核对目标。").pack(side="left")
    grid.bind("<<TreeviewSelect>>", preview)
    dialog.bind("<Escape>", lambda event: dialog.destroy())
    preview()
    dialog.wait_visibility()
    dialog.grab_set()
    dialog.wait_window()
    if not result:
        return
    current = {d["path"]: d for d in inventory()}
    target = result[0]
    now = current.get(target["path"], {})
    if (disk_key(now) != disk_key(target) or target_issue(now, source, sector, minimum, exact)
            or now.get("children") != target.get("children")
            or (source and current.get(source["path"]) != source)):
        raise Error("磁盘或分区在选择期间发生变化，请刷新磁盘后重试。")
    return target


def inspect_layout(disk):
    size = int(disk.get("size") or 0)
    sector = int(disk.get("log-sec") or 0)
    style = (disk.get("pttype") or "未知").upper()
    parts = [item for item in disk.get("children", []) if item["type"] == "part"]
    issues, active, ids = [], [], {}
    if not parts:
        issues.append("未发现可检查的分区。")
    if not size or not sector:
        issues.append("无法确定磁盘容量或逻辑扇区大小。")
    for part in sorted(parts, key=lambda item: int(item.get("start") or 0)):
        name = part["path"]
        ident = (part.get("partuuid") or "").lower()
        if style == "GPT" and (not ident or ident == "00000000-0000-0000-0000-000000000000"):
            issues.append(f"{name} 缺少有效的分区 GUID。")
        elif ident:
            if ident in ids:
                issues.append(f"{name} 与 {ids[ident]} 的分区标识相同。")
            ids[ident] = name
        if part.get("start") is None:
            issues.append(f"{name} 缺少起始位置，无法核对范围。")
            continue
        start = int(part["start"]) * 512
        length = int(part.get("size") or 0)
        if start < 0 or length <= 0 or (size and start + length > size):
            issues.append(f"{name} 的范围无效或超出磁盘容量。")
            continue
        if start == 0:
            issues.append(f"{name} 从磁盘首扇区开始，请核对分区表。")
        if sector and (start % sector or length % sector):
            issues.append(f"{name} 的起点或长度不是逻辑扇区的整数倍。")
        if start % 4096:
            issues.append(f"{name} 起始位置未按 4 KiB 对齐，偏移 {start:,} 字节。")
        active = [(other, end) for other, end in active if end > start]
        for other, end in active:
            issues.append(f"{name} 与 {other} 的范围重叠。")
        active.append((name, start + length))
    return "\n".join([f"{disk['path']}  ·  {style}  ·  {len(parts)} 个分区", "",
                      f"有 {len(issues)} 项需要核对" if issues else "已读取的分区布局未发现异常。",
                      *("• " + item for item in issues), "",
                      "仅检查系统报告的范围、扇区对齐和可用分区标识。MBR 扩展分区与逻辑分区可能正常重叠。",
                      "本次未读取原始分区表、验证 GPT 校验和或检查文件系统。"])


class Window:
    def __init__(self, root):
        self.root = root
        self.disk = {}
        self.part = {}
        self.process = None
        self.messages = queue.Queue()
        root.title("DiskRescue · 磁盘与恢复")
        root.geometry("1120x720")
        root.minsize(820, 550)
        root.columnconfigure(1, weight=1)
        root.rowconfigure(1, weight=1)
        root.rowconfigure(3, weight=1)
        bar = ttk.Frame(root, padding=(14, 10))
        bar.grid(row=0, column=0, columnspan=2, sticky="ew")
        ttk.Label(bar, text="DiskRescue", font=("sans-serif", 16, "bold")).pack(side="left")
        ttk.Button(bar, text="刷新磁盘  F5", command=self.refresh).pack(side="right")
        ttk.Button(bar, text="检查分区布局  F12", command=self.check_layout).pack(side="right", padx=8)
        root.bind("<F5>", lambda event: self.refresh())
        root.bind("<F12>", lambda event: self.check_layout())
        self.disks = tk.Listbox(root, width=24, exportselection=False)
        self.disks.grid(row=1, column=0, rowspan=3, sticky="nsew", padx=12, pady=(0, 12))
        self.disks.bind("<<ListboxSelect>>", lambda event: self.choose_disk())
        main = ttk.Frame(root, padding=(0, 0, 12, 0))
        main.grid(row=1, column=1, sticky="nsew")
        main.columnconfigure(0, weight=1)
        main.rowconfigure(2, weight=1)
        self.detail = tk.StringVar(value="请选择磁盘")
        ttk.Label(main, textvariable=self.detail, wraplength=740).grid(row=0, column=0, sticky="w")
        self.map = tk.Canvas(main, height=48, highlightthickness=0, background="#edf4f6")
        self.map.grid(row=1, column=0, sticky="ew", pady=(6, 6))
        self.map.bind("<Configure>", lambda event: self.draw_map())
        columns = ("path", "label", "fstype", "size", "start", "end", "aligned", "mountpoint")
        self.table = ttk.Treeview(main, columns=columns, show="headings", selectmode="browse", height=6)
        for name, heading, width in zip(columns, ("分区", "卷标", "文件系统", "容量", "起始 LBA", "结束 LBA", "4K 对齐", "挂载点"),
                                        (116, 80, 78, 90, 100, 100, 76, 116)):
            self.table.heading(name, text=heading)
            self.table.column(name, width=width, minwidth=width, anchor="e" if name in ("size", "start", "end") else "w")
        self.table.grid(row=2, column=0, sticky="nsew")
        scroll = ttk.Scrollbar(main, orient="vertical", command=self.table.yview)
        self.table.configure(yscrollcommand=scroll.set)
        scroll.grid(row=2, column=1, sticky="ns")
        horizontal = ttk.Scrollbar(main, orient="horizontal", command=self.table.xview)
        self.table.configure(xscrollcommand=horizontal.set)
        horizontal.grid(row=3, column=0, sticky="ew")
        self.table.bind("<Button-3>", self.context_menu)
        self.table.bind("<Control-c>", lambda event: self.copy_part())
        self.table.bind("<Return>", lambda event: self.action("open"))
        self.table.tag_configure("odd", background="#f0f6fa")
        self.table.bind("<<TreeviewSelect>>", lambda event: self.choose_part())
        self.table.bind("<Double-1>", lambda event: self.action("open") if self.table.identify_row(event.y) else None)
        actions = ttk.Frame(root, padding=(0, 8))
        actions.grid(row=2, column=1, sticky="ew")
        groups = (
            ("备份 / 还原", (("备份整盘（已用块）", "backup"), ("备份整盘（完整）", "backup-full"),
                           ("选择分区或扇区备份", "backup-sectors"), ("还原镜像", "restore-auto"),
                           ("克隆指定扇区", "clone-sectors"), ("读取目标盘标识", "match-profile"),
                           ("制作匹配镜像", "prepare-match"), ("展开已用块镜像", "expand"))),
            ("分区 / 恢复", (("管理分区（GParted）", "partitions"), ("备份 GPT", "backup-gpt"),
                           ("恢复 GPT", "restore-gpt"), ("打开已挂载分区", "open"),
                           ("浏览未挂载 ext 目录", "browse"), ("恢复文件（PhotoRec）", "recover"))),
            ("查看 / 检查", (("分析空间占用", "usage"), ("校验镜像完整性", "verify"), ("查看镜像清单", "inspect"),
                           ("在磁盘中搜索分区", "search"), ("在镜像中搜索分区", "image-search"),
                           ("查看磁盘扇区", "sector"), ("查看镜像扇区", "image-sector"),
                           ("磁盘读取测试", "surface"), ("只读检查文件系统", "check"),
                           ("检查磁盘 GPT 主备表", "check-gpt"), ("检查镜像 GPT 主备表", "image-gpt"),
                           ("导出磁盘报告", "report"))),
        )
        for label, entries in groups:
            button = ttk.Menubutton(actions, text=label)
            menu = tk.Menu(button, tearoff=False)
            for name, command in entries:
                menu.add_command(label=name, command=lambda c=command: self.action(c))
            button.configure(menu=menu)
            button.pack(side="left", padx=(0, 8))
        self.stop = ttk.Button(actions, text="停止读取", state="disabled", command=self.cancel)
        self.stop.pack(side="left")
        logs = ttk.Frame(root, padding=(0, 0, 12, 12))
        logs.grid(row=3, column=1, sticky="nsew")
        logs.rowconfigure(0, weight=1)
        logs.columnconfigure(0, weight=1)
        self.log = tk.Text(logs, wrap="word", height=9, state="disabled")
        self.log.grid(row=0, column=0, sticky="nsew")
        scroll = ttk.Scrollbar(logs, orient="vertical", command=self.log.yview)
        self.log.configure(yscrollcommand=scroll.set)
        scroll.grid(row=0, column=1, sticky="ns")
        self.append("选择磁盘后，单击分区图或表格查看详情。右键打开常用工具，双击浏览已挂载分区。\n")
        self.refresh()
        root.after(100, self.poll)
        root.protocol("WM_DELETE_WINDOW", self.close)

    def refresh(self):
        first_scan = not hasattr(self, "rows")
        selected = disk_key(self.disk)
        try:
            self.rows = [row for row in inventory() if row["type"] in ("disk", "loop") and row.get("size")]
        except (Error, OSError, ValueError) as error:
            self.rows = []
            messagebox.showerror("无法读取磁盘", str(error))
        self.disks.delete(0, "end")
        for row in self.rows:
            self.disks.insert("end", f"{row['path']}  {size_text(row.get('size'))}")
        if self.rows:
            index = next((i for i, row in enumerate(self.rows) if disk_key(row) == selected), 0 if first_scan else None)
            if index is not None:
                self.disks.selection_set(index)
            elif self.disk:
                self.append("原磁盘已断开或身份发生变化，请重新选择。\n")
        self.choose_disk()

    def choose_disk(self):
        selected = self.disks.curselection()
        self.disk = self.rows[selected[0]] if selected else {}
        self.part = {}
        self.parts = [row for row in self.disk.get("children", []) if row["type"] == "part"]
        self.table.delete(*self.table.get_children())
        for index, row in enumerate(self.parts):
            extent = self.extent(row)
            self.table.insert("", "end", iid=str(index), tags=("odd",) if index % 2 else (), values=(
                row["path"], row.get("label") or "", row.get("fstype") or "",
                size_text(row.get("size")), *(extent or ("—", "—")),
                self.alignment(row), row.get("mountpoint") or ""))
        self.choose_part()

    def alignment(self, row):
        if self.extent(row) is None or int(row["start"]) < 0:
            return "未知"
        return "已对齐" if int(row["start"]) * 512 % 4096 == 0 else "未对齐"

    def check_layout(self):
        if not self.disk:
            return messagebox.showinfo("检查分区布局", "请先选择一块磁盘。")
        report = inspect_layout(self.disk)
        window = tk.Toplevel(self.root)
        window.title("检查分区布局 · 只读")
        window.geometry("670x380")
        window.transient(self.root)
        bar = ttk.Frame(window, padding=10)
        bar.pack(side="bottom", fill="x")
        ttk.Button(bar, text="关闭", command=window.destroy).pack(side="right")
        def copy():
            self.root.clipboard_clear()
            self.root.clipboard_append(report)
            button.configure(text="已复制")
        button = ttk.Button(bar, text="复制检查结果", command=copy)
        button.pack(side="right", padx=6)
        view = tk.Text(window, wrap="word", padx=14, pady=12, spacing3=5)
        scroll = ttk.Scrollbar(window, command=view.yview)
        scroll.pack(side="right", fill="y")
        view.configure(yscrollcommand=scroll.set)
        view.pack(fill="both", expand=True)
        view.insert("end", report)
        view.configure(state="disabled")
        window.bind("<Escape>", lambda event: window.destroy())

    def copy_part(self):
        if not self.table.selection():
            return
        row = self.table.selection()[0]
        self.root.clipboard_clear()
        self.root.clipboard_append(self.detail.get() + "\n" + "  ·  ".join(
            self.table.heading(k, "text") + " " + self.table.set(row, k) for k in self.table["columns"]))
        self.append("已复制所选分区的信息。\n")

    def context_menu(self, event, row=None):
        row = row if row is not None else self.table.identify_row(event.y)
        if not row:
            return
        self.select_row(int(row))
        self.choose_part()
        if hasattr(self, "popup"):
            self.popup.destroy()
        self.popup = menu = tk.Menu(self.root, tearoff=False)
        menu.add_command(label="复制分区信息", accelerator="Ctrl+C", command=self.copy_part)
        menu.add_command(label="检查分区布局", accelerator="F12", command=self.check_layout)
        menu.add_command(label="备份所选分区…", command=lambda: self.action("backup-sectors"))
        menu.add_separator()
        for label, command in (("浏览分区文件", "open"), ("分析空间占用", "usage"),
                               ("浏览未挂载的 ext 分区", "browse"), ("检查文件系统（只读）", "check"),
                               ("恢复文件…", "recover")):
            enabled = command not in ("open", "usage") or bool(self.part.get("mountpoint"))
            menu.add_command(label=label, state="normal" if enabled else "disabled",
                             command=lambda c=command: self.action(c))
        try:
            menu.tk_popup(event.x_root, event.y_root)
        finally:
            menu.grab_release()

    def extent(self, row):
        # Linux sysfs reports partition offsets in 512-byte units on every device.
        if row.get("start") is None or not self.disk.get("log-sec"):
            return None
        sector = int(self.disk["log-sec"])
        start = int(row["start"]) * 512
        length = int(row["size"])
        if start % sector or length % sector or length <= 0:
            return None
        return start // sector, (start + length) // sector - 1

    def choose_part(self):
        selected = self.table.selection()
        self.part = self.parts[int(selected[0])] if selected else {}
        if self.disk:
            disk = self.disk
            lines = [f"{disk['path']} · {disk.get('model') or ''} · {size_text(disk['size'])}",
                     f"{(disk.get('pttype') or '未知').upper()} · 逻辑扇区 {disk.get('log-sec')} B · 物理扇区 {disk.get('phy-sec')} B"]
            if self.part:
                lines += [f"{self.part['path']} · UUID {self.part.get('uuid') or '—'} · PARTUUID {self.part.get('partuuid') or '—'}"]
                if self.alignment(self.part) != "未知":
                    offset = int(self.part["start"]) * 512
                    lines.append(f"起始偏移 {offset:,} 字节 · 4K {self.alignment(self.part)}" +
                                 (f" · 超出上一边界 {offset % 4096} 字节" if offset % 4096 else ""))
            self.detail.set("\n".join(lines))
        else:
            self.detail.set("请选择磁盘")
        self.draw_map()

    def draw_map(self):
        self.map.delete("all")
        width = self.map.winfo_width()
        if not self.disk or width <= 1:
            return
        size, sector = int(self.disk["size"]), int(self.disk.get("log-sec") or 512)
        colors = ("#116969", "#23689d", "#695fa6")
        offset = 0
        for index, row in sorted(enumerate(self.parts), key=lambda item: item[1].get("start") or 0):
            extent = self.extent(row)
            if extent is None:
                continue
            first, last = extent
            left = max(offset, first * sector / size * width)
            right = min(width, max(left + 3, (last + 1) * sector / size * width))
            offset = right
            tag = f"part{index}"
            self.map.create_rectangle(left, 4, right, 44, fill=colors[index % len(colors)],
                                      outline="#f2ab38" if self.part is row else "white", width=2, tags=tag)
            if right-left > 86:
                self.map.create_text((left+right)/2, 24, text=Path(row["path"]).name + ("  ·  " + size_text(row["size"]) if right-left > 210 else ""), fill="white", tags=tag)
            self.map.tag_bind(tag, "<Button-1>", lambda event, i=index: self.select_row(i))
            self.map.tag_bind(tag, "<Button-3>", lambda event, i=index: self.context_menu(event, str(i)))

    def select_row(self, index):
        self.table.selection_set(str(index))
        self.table.see(str(index))
        self.table.focus(str(index))

    def open_volume(self):
        mount = (self.part or self.disk).get("mountpoint")
        if not mount or not os.path.isabs(mount) or not Path(mount).is_dir():
            messagebox.showinfo("打开分区", "请选择已挂载的分区。")
        else:
            self.external(["xdg-open", mount])

    def external(self, command):
        try:
            subprocess.Popen(command, start_new_session=True)
        except OSError as error:
            messagebox.showerror("无法打开", str(error))

    def select_ranges(self):
        sector = int(self.disk.get("log-sec") or 0)
        capacity = int(self.disk.get("size") or 0)
        if sector <= 0 or capacity < sector:
            messagebox.showerror("指定 LBA", "无法读取磁盘的逻辑扇区大小。")
            return None
        window = tk.Toplevel(self.root)
        window.title("选择分区或指定扇区")
        window.geometry("735x500")
        window.transient(self.root)
        window.columnconfigure(0, weight=1)
        window.rowconfigure(1, weight=1)
        ttk.Label(window, text=f"{self.disk['path']} · {size_text(capacity)} · 逻辑扇区 {sector} B",
                  padding=10).grid(row=0, column=0, sticky="w")
        entries = tk.Listbox(window, selectmode="multiple", exportselection=False)
        entries.grid(row=1, column=0, sticky="nsew", padx=10)
        scroll = ttk.Scrollbar(window, command=entries.yview)
        entries.configure(yscrollcommand=scroll.set)
        scroll.grid(row=1, column=1, sticky="ns")
        allow = []
        for part in self.parts:
            extent = self.extent(part)
            if extent is not None:
                allow.append((extent, part))
        for index, ((first, last), part) in enumerate(allow):
            name = part.get("label") or ""
            entries.insert("end", f"{part['path']}  {name}  ·  {part.get('fstype') or '未知'}  ·  {size_text(part.get('size'))}  ·  LBA {first}–{last}")
            if part is self.part:
                entries.selection_set(index)
        extra = tk.StringVar()
        footer = ttk.Frame(window, padding=10)
        footer.grid(row=2, column=0, sticky="ew")
        ttk.Label(footer, text="额外扇区（可选），例如 0,34-40").pack(anchor="w")
        ttk.Entry(footer, textvariable=extra).pack(fill="x")
        notice = tk.StringVar()
        summary = tk.Text(footer, height=4, wrap="word")
        summary.pack(fill="x", pady=6)
        def update_summary(*args):
            summary.configure(state="normal")
            summary.delete("1.0", "end")
            summary.insert("end", notice.get())
            summary.configure(state="disabled")
        notice.trace_add("write", update_summary)
        result = []

        def current():
            values = [f"{allow[i][0][0]}-{allow[i][0][1]}" for i in entries.curselection()]
            if extra.get().strip():
                values.append(extra.get().strip())
            if not values:
                notice.set("选择分区或输入 LBA。分区外区域可手动指定。")
                return None
            try:
                spans = ranges(",".join(values), capacity // sector)
            except Error as error:
                notice.set(str(error))
                return None
            count = sum(stop-first for first, stop in spans)
            notice.set(f"已选 {len(entries.curselection())} 个分区 · 合并后 {len(spans)} 个范围 · {count:,} 个扇区 · {size_text(count*sector)}\n涉及源分区  " + coverage(self.parts, spans, sector))
            return ",".join(f"{first}-{stop-1}" for first, stop in spans)

        def use():
            value = current()
            if value:
                result.append(value)
                window.destroy()

        entries.bind("<<ListboxSelect>>", lambda event: current())
        extra.trace_add("write", lambda *args: current())
        current()
        ttk.Button(footer, text="使用选定范围", command=use).pack(side="right")
        ttk.Button(footer, text="取消", command=window.destroy).pack(side="right", padx=6)
        window.wait_visibility()
        window.grab_set()
        window.wait_window()
        return result[0] if result else None

    def action(self, command):
        try:
            return self.dispatch(command)
        except (OSError, ValueError, ET.ParseError, Error) as error:
            messagebox.showerror("未启动操作", str(error))

    def dispatch(self, command):
        if self.process is not None:
            return messagebox.showinfo("操作进行中", "请等待当前任务完成或停止读取。")
        if command not in ("report", "restore-auto", "restore-gpt", "image-gpt", "image-search",
                           "image-sector", "inspect", "expand", "verify", "prepare-match"):
            if not self.disk:
                return messagebox.showinfo("请先选盘", "请在左侧选择一块磁盘。")
            if not any(d == self.disk for d in inventory()):
                self.refresh()
                raise Error("设备或挂载状态已变化，已刷新列表。请重新核对磁盘和分区。")
        if command == "usage":
            mount = (self.part or self.disk).get("mountpoint")
            if not mount or not os.path.isabs(mount) or not Path(mount).is_dir():
                return messagebox.showinfo("分析空间占用", "请先挂载分区，再刷新磁盘并选择该分区。")
            return show_usage(self.root, mount)
        if command == "open":
            return self.open_volume()
        disk = self.disk.get("path")
        part = self.part.get("path")
        path = disk
        private = False
        if command in ("image-search", "image-sector", "image-gpt", "restore-auto", "restore-gpt", "match-profile",
                       "prepare-match", "expand", "verify", "inspect"):
            path = filedialog.askopenfilename(filetypes=[("DiskRescue IMG", "*.img"), ("全部文件", "*")])
            if not path:
                return
            private = not os.access(path, os.R_OK) or (os.path.exists(path + ".xml") and
                                                      not os.access(path + ".xml", os.R_OK))
        if command == "report":
            path = filedialog.asksaveasfilename(defaultextension=".html")
        if command in ("check", "browse", "recover"):
            path = part or disk
        if not path:
            if command != "report":
                messagebox.showinfo("未选择磁盘", "请先选择一块磁盘。")
            return
        flags = []
        if command.startswith("restore"):
            from diskrescue_used import require_manifest
            try:
                root, length, sector, spans, _, bound = require_manifest(Path(path))
                mode = root.findtext("Mode")
                if command == "restore-gpt" and mode != "gpt":
                    raise Error("此处只能还原 GPT 分区表镜像。")
                if command == "restore-auto":
                    command = {"sectors": "restore-sectors", "gpt": "restore-gpt"}.get(
                        mode, "restore-matched" if bound else "restore")
            except PermissionError:
                mode, sector, length, spans = "private", None, 0, []
            chosen = pick_target(self.root, path, None, mode, sector, length, spans)
            if not chosen:
                return
            disk = chosen["path"]
            if chosen.get("diskseq") is not None:
                flags.extend(["--target-diskseq", str(chosen["diskseq"])])
        if command == "image-gpt":
            command = "check-gpt"
            if not os.path.exists(path + ".xml"):
                sector = simpledialog.askinteger("外部原始镜像", "请输入原磁盘逻辑扇区大小（512 或 4096 字节）")
                if sector is None:
                    return
                if sector not in (512, 4096):
                    raise Error("仅支持 512 或 4096 字节逻辑扇区。")
                flags = ["--sector-size", str(sector)]
        if command in ("backup-full", "image-search", "image-sector"):
            command, flags = {"backup-full": ("backup", ["--full"]),
                              "image-search": ("search", []), "image-sector": ("sector", [])}[command]
        args = [command, path]
        if command in ("backup", "backup-sectors", "backup-gpt", "prepare-match", "expand"):
            output = filedialog.asksaveasfilename(defaultextension=".img")
            if not output:
                return
            args.append(output)
        if command.startswith("restore") or command == "match-profile":
            if not disk:
                return
            args.append(disk)
        if command in ("backup-sectors", "clone-sectors"):
            value = self.select_ranges()
            if not value:
                return
            if command == "clone-sectors":
                sector = int(self.disk["log-sec"])
                length = int(self.disk["size"])
                spans = ranges(value, length // sector)
                target = pick_target(self.root, disk, self.disk, "sectors", sector, length, spans)
                if not target:
                    return
                args.append(target["path"])
                if target.get("diskseq") is not None:
                    flags.extend(["--target-diskseq", str(target["diskseq"])])
            args.append(value)
        if command == "sector":
            value = simpledialog.askinteger("查看扇区", "起始 LBA", minvalue=0, initialvalue=0)
            if value is None:
                return
            args.append(str(value))
        if command == "search" and messagebox.askyesno("搜索分区", "是否逐扇区搜索？选择“否”使用每 1 MiB 的快速搜索。"):
            flags.append("--full")
        if command == "browse":
            directory = simpledialog.askstring("查看 ext 目录", "输入卷内目录", initialvalue="/")
            if not directory:
                return
            args.append(directory)
        app = ["/usr/bin/diskrescue", *args, *flags]
        needs_root = private or command in ("prepare-match", "match-profile", "backup", "backup-sectors", "backup-gpt",
                                 "surface", "check", "browse", "partitions", "recover", "clone-sectors") or (
                                     command in ("search", "sector", "check-gpt") and path.startswith("/dev/")) or command.startswith("restore")
        interactive = command.startswith("restore") or command in ("clone-sectors", "recover", "partitions")
        if interactive or (needs_root and os.geteuid() != 0):
            terminal = shutil.which("x-terminal-emulator")
            if not terminal:
                messagebox.showerror("需要终端", "请安装 X Terminal，或在救援终端运行所选命令。")
                return
            # Keep the terminal open so confirmation and diagnostic output remain visible.
            script = '"$@"; result=$?; printf "\n退出码 %s。按回车关闭窗口。" "$result"; read -r pause'
            self.append("已请求在独立终端执行。请在终端核对设备和操作结果。\n")
            self.external([terminal, "-e", "/bin/sh", "-c", script, "diskrescue",
                           *(["sudo"] if os.geteuid() != 0 else []), *app])
        else:
            self.run(app)

    def append(self, line):
        self.log.configure(state="normal")
        self.log.insert("end", line)
        self.log.see("end")
        self.log.configure(state="disabled")

    def run(self, command):
        if self.process is not None:
            messagebox.showinfo("操作进行中", "请等当前操作完成。")
            return
        try:
            self.process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT,
                                            text=True, errors="replace")
        except OSError as error:
            messagebox.showerror("无法启动", str(error))
            return
        # Only read-only commands can be stopped from the main window.
        if command[1] in ("check-gpt", "verify", "inspect", "sector", "search", "surface", "check", "browse"):
            self.stop.configure(state="normal")
        process = self.process

        def collect():
            with process.stdout:
                for line in process.stdout:
                    self.messages.put(line)
            self.messages.put(process.wait())
        Thread(target=collect, daemon=True).start()

    def cancel(self):
        if self.process is not None and self.process.poll() is None:
            self.process.terminate()

    def close(self):
        if self.process is None:
            self.root.destroy()
        else:
            messagebox.showinfo("操作进行中", "完成或停止当前操作后可关闭窗口。")

    def poll(self):
        while True:
            try:
                item = self.messages.get_nowait()
            except queue.Empty:
                break
            if isinstance(item, int):
                self.append("\n操作完成。\n" if item == 0 else f"\n操作未完成（退出码 {item}），请查看上方提示。\n")
                self.process = None
                self.stop.configure(state="disabled")
            else:
                self.append(item)
        self.root.after(100, self.poll)


def launch():
    root = tk.Tk()
    Window(root)
    root.mainloop()
    return 0
