"""Read-only directory statistics for mounted filesystems."""

from contextlib import contextmanager
from dataclasses import dataclass, field
from heapq import heappush, heappushpop
import os
from pathlib import Path
import re
import stat
from threading import Event, Thread
import tkinter as tk
from tkinter import ttk


def mounts():
    # Include bind mounts, which may share the same device number.
    if os.name != "posix":
        return set()
    with open("/proc/self/mountinfo", "rb") as stream:
        return {Path(os.fsdecode(re.sub(rb"\\([0-7]{3})", lambda m: bytes([int(m[1], 8)]),
                                        line.split()[4]))) for line in stream}


@contextmanager
def entries(path):
    if os.scandir in os.supports_fd:
        fd = os.open(path, os.O_DIRECTORY | os.O_NOFOLLOW | os.O_RDONLY)
        try:
            with os.scandir(fd) as items:
                yield items
        finally:
            os.close(fd)
    else:
        with os.scandir(path) as items:
            yield items


def retain(heap, item, limit):
    if len(heap) < limit:
        heappush(heap, item)
    else:
        heappushpop(heap, item)


@dataclass
class Scan:
    path: Path
    stop: Event = field(default_factory=Event)
    total: int = 0
    files: int = 0
    skipped: int = 0
    errors: int = 0
    rows: list = field(default_factory=list)
    largest: list = field(default_factory=list)
    failure: str = ""

    def run(self):
        seen = set()
        try:
            device = self.path.lstat().st_dev
            excluded = mounts()
            with entries(self.path) as roots:
                for root in roots:
                    if self.stop.is_set():
                        return
                    start, count = self.total, self.files
                    pending = []

                    def visit(item, parent):
                        path = parent / item.name
                        try:
                            info = path.lstat() if os.name == "nt" else item.stat(follow_symlinks=False)
                        except OSError:
                            self.errors += 1
                            return
                        if info.st_dev != device or path in excluded:
                            self.skipped += 1
                        elif stat.S_ISDIR(info.st_mode):
                            pending.append(path)
                            return True
                        elif stat.S_ISREG(info.st_mode):
                            if info.st_nlink > 1:
                                if info.st_ino in seen:
                                    self.skipped += 1
                                    return
                                seen.add(info.st_ino)
                            self.total += info.st_size
                            self.files += 1
                            retain(self.largest, (info.st_size, str(path), False, 1), 100)
                            return False
                        else:
                            self.skipped += 1

                    folder = visit(root, self.path)
                    if folder is None:
                        continue
                    while pending:
                        if self.stop.is_set():
                            return
                        parent = pending.pop()
                        try:
                            with entries(parent) as items:
                                for item in items:
                                    if self.stop.is_set():
                                        return
                                    visit(item, parent)
                        except OSError:
                            self.errors += 1
                    retain(self.rows, (self.total - start, root.name, folder, self.files - count), 500)
        except Exception as exc:
            self.failure = str(exc)


def readable(value):
    for unit in ("B", "KiB", "MiB", "GiB", "TiB", "PiB"):
        if value < 1024:
            break
        value /= 1024
    return f"{value:.1f} {unit}"


def show_usage(parent, path):
    base = Path(path).absolute()
    window = tk.Toplevel(parent)
    window.title("分析空间占用 · 只读")
    window.geometry("820x530")
    window.minsize(620, 380)
    frame = ttk.Frame(window, padding=14)
    frame.pack(fill="both", expand=True)
    bar = ttk.Frame(frame)
    bar.pack(fill="x")
    up = ttk.Button(bar, text="上一级", command=lambda: start(scan.path.parent))
    up.pack(side="left")
    location = tk.StringVar()
    ttk.Entry(bar, state="readonly", textvariable=location).pack(side="left", expand=True, fill="x", padx=8)
    stop = ttk.Button(bar, text="停止扫描", command=lambda: scan.stop.set())
    stop.pack(side="right")
    state = tk.StringVar()
    ttk.Label(frame, textvariable=state, wraplength=580).pack(anchor="w", pady=8)
    tabs = ttk.Notebook(frame)
    tabs.pack(fill="both", expand=True)
    tables = []
    for title in ("当前目录 · 前 500 项", "大文件 · 前 100 个"):
        page = ttk.Frame(tabs)
        tabs.add(page, text=title)
        table = ttk.Treeview(page, show="headings", columns=("name", "size", "percent", "count"))
        for key, label, width in zip(table["columns"], ("名称 / 路径", "逻辑大小", "占比", "文件数"),
                                     (415, 106, 80, 100)):
            table.heading(key, text=label)
            table.column(key, width=width, stretch=key == "name", anchor="w" if key == "name" else "e")
        scroll = ttk.Scrollbar(page, command=table.yview)
        scroll.pack(side="right", fill="y")
        table.configure(yscrollcommand=scroll.set)
        table.pack(fill="both", expand=True)
        tables.append(table)
    ttk.Label(frame, text="双击文件夹可进入。占比按本次扫描的文件大小计算，实际占用可能因压缩或稀疏文件而不同。"
              "\n跳过子挂载点、符号链接和特殊文件。硬链接仅在首次遇到时计入。",
              wraplength=570).pack(anchor="w", pady=(8, 0))
    folders = {}
    scan = None

    def descend(event):
        name = folders.get(tables[0].identify_row(event.y))
        if name:
            start(scan.path / name)

    def start(directory):
        nonlocal scan
        folders.clear()
        for table in tables:
            table.delete(*table.get_children())
        location.set(str(directory))
        scan = Scan(directory)
        up.configure(state="disabled")
        stop.configure(state="normal", text="停止扫描", command=lambda: scan.stop.set())
        thread = Thread(target=scan.run, daemon=True)
        thread.start()

        def poll():
            summary = (f"{readable(scan.total)}  ·  {scan.files:,} 个文件  ·  "
                       f"跳过 {scan.skipped:,} 项  ·  无法读取 {scan.errors:,} 项")
            if thread.is_alive():
                state.set("正在扫描  ·  " + summary)
                window.after(120, poll)
                return
            stop.configure(text="重新扫描", command=lambda: start(directory))
            up.configure(state="disabled" if directory == base else "normal")
            if scan.failure or scan.stop.is_set():
                state.set("无法扫描  ·  " + scan.failure if scan.failure else "已停止扫描，未完成的统计已丢弃。")
                return
            state.set(("部分结果" if scan.errors else "扫描完成") + "  ·  " + summary)
            for table, rows in zip(tables, (scan.rows, scan.largest)):
                for size, name, folder, count in sorted(rows, reverse=True):
                    share = f"{size / scan.total:.1%}" if scan.total else "—"
                    label = name + "/" if folder else name
                    item = table.insert("", "end", values=(label, readable(size), share, f"{count:,}"))
                    if folder:
                        folders[item] = name
        poll()

    tables[0].bind("<Double-1>", descend)
    window.bind("<Destroy>", lambda event: scan.stop.set() if event.widget == window else None)
    start(base)
