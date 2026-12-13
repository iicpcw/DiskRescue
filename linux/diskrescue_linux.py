#!/usr/bin/python3
"""Linux entry point for DiskRescue."""

import argparse
from bisect import bisect_right
import contextlib
import fcntl
import hashlib
import html
import json
import os
from pathlib import Path
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import uuid
import xml.etree.ElementTree as ET
import zlib

import diskrescue_used as used
import diskrescue_match as match

Error = used.BackupError
VERSION = "0.6.0"
CHUNK = used.CHUNK_BYTES
COLUMNS = "PATH,TYPE,SIZE,LOG-SEC,PHY-SEC,MODEL,SERIAL,FSTYPE,LABEL,PTTYPE,PARTUUID,UUID,MOUNTPOINT,RO"


def exact(handle, offset, size):
    handle.seek(offset)
    data = handle.read(size)
    if len(data) != size:
        raise Error(f"位于字节 {offset} 的读取不完整。")
    return data


def inventory():
    rows = json.loads(used.run(["lsblk", "--json", "--bytes", "--tree", "--output", COLUMNS]))["blockdevices"]

    def offsets(items):
        for row in items:
            if row["type"] in ("disk", "loop"):
                try:
                    node = Path(row["path"]).resolve().name
                    row["diskseq"] = int((Path("/sys/class/block") / node / "diskseq").read_text())
                except (OSError, ValueError):
                    row["diskseq"] = None
            if row["type"] == "part":
                try:
                    node = Path(row["path"]).resolve().name
                    row["start"] = int((Path("/sys/class/block") / node / "start").read_text())
                except (OSError, ValueError):
                    row["start"] = None
            offsets(row.get("children", []))

    offsets(rows)
    return rows


def ranges(spec, limit):
    parts = []
    for item in spec.split(","):
        ends = item.strip().split("-")
        if not 1 <= len(ends) <= 2 or not all(end.isascii() and end.isdecimal() for end in ends):
            raise Error("范围格式示例为 0,34-40。")
        first, last = int(ends[0]), int(ends[-1])
        if not 0 <= first <= last < limit:
            raise Error("LBA 范围越界。")
        parts.append((first, last + 1))
    if len(parts) > 4096:
        raise Error("最多支持 4096 个选区。")
    return used.merge_spans(parts)


def require_img(path):
    if path.suffix.lower() != ".img":
        raise Error("请选择 .img 文件。")


@contextlib.contextmanager
def image_data(path, verify=False):
    with used.open_image(path) as file:
        fcntl.flock(file, fcntl.LOCK_SH | fcntl.LOCK_NB)
        root, size, sector, spans, digest, profile = used.require_manifest(path)
        mode = root.findtext("Mode")
        total = sum(stop - first for first, stop in spans) * sector
        if os.fstat(file.fileno()).st_size != total:
            raise Error("镜像大小与清单不符。")
        if verify:
            checksum = used.layout_digest(mode, size, sector, spans, profile)
            used.hash_exact(file, checksum, total)
            if checksum.hexdigest() != digest:
                raise Error("镜像 SHA-256 校验失败。")
            file.seek(0)
        yield file, root, size, sector, spans, digest, profile


def packed_reader(file, sector, spans):
    starts = [start * sector for start, _ in spans]
    ends = [stop * sector for _, stop in spans]
    indexes = []
    offset = 0
    for first, stop in zip(starts, ends):
        indexes.append(offset)
        offset += stop - first

    def read(start, count, strict=False):
        result = bytearray(count)
        index = bisect_right(ends, start)
        copied = 0
        while index < len(starts) and starts[index] < start + count:
            first = max(starts[index], start)
            stop = min(ends[index], start + count)
            result[first-start:stop-start] = exact(file, indexes[index] + first - starts[index], stop - first)
            copied += stop - first
            index += 1
        if strict and copied != count:
            raise Error("该范围中有未保存的扇区。")
        return bytes(result)
    return read


@contextlib.contextmanager
def reader(path, raw_sector=None):
    if path.is_file() and used.sidecar(path).exists():
        with image_data(path) as state:
            file, _, size, sector, spans, _, _ = state
            yield size, sector, packed_reader(file, sector, spans)
    else:
        with used.source_device(path, raw_sector, False) as source:
            file, _, size, sector, _, _ = source
            yield size, sector, lambda start, count, strict=False: exact(file, start, count)


def gpt(size, sector, read, report=None):
    last = size // sector - 1
    if last < 5:
        raise Error("磁盘太小，无法容纳 GPT。")

    def protective_mbr():
        mbr = read(0, sector)
        records = [mbr[i:i+16] for i in range(446, 510, 16) if any(mbr[i:i+16])]
        if (mbr[510:512] != b"\x55\xaa" or len(records) != 1 or records[0][0] != 0
                or records[0][4] != 0xee or struct.unpack_from("<II", records[0], 8) != (1, min(last, 0xffffffff))):
            raise Error("未识别到标准保护性 MBR。MBR 磁盘和混合分区表不适用此检查。")

    def header(lba, alternate):
        data = bytearray(read(lba * sector, sector))
        magic, revision, length, crc = struct.unpack_from("<8sIII", data)
        data[16:20] = bytes(4)
        current, other, low, high, identifier, entries, count, entry_size, entries_crc = struct.unpack_from(
            "<QQQQ16sQIII", data, 24)
        amount = count * entry_size
        blocks = (amount + sector - 1) // sector
        valid_position = (2 <= entries <= low - blocks if lba == 1 else high < entries <= lba - blocks)
        if (magic != b"EFI PART" or revision != 65536 or not 92 <= length <= sector
                or zlib.crc32(data[:length]) != crc or (current, other) != (lba, alternate)
                or not 3 <= low <= high < last - 1 or not any(identifier) or not count
                or entry_size < 128 or entry_size & (entry_size - 1) or amount > CHUNK or not valid_position):
            raise Error(f"GPT 头校验失败，LBA {lba}。")
        if report is not None and (data[20:24] != bytes(4) or amount < 16384):
            raise Error(f"GPT 头保留字段非零或分区表小于 16 KiB，LBA {lba}。")
        array = read(entries * sector, blocks * sector)[:amount]
        if zlib.crc32(array) != entries_crc:
            raise Error(f"GPT 条目校验失败，LBA {entries}。")
        return (identifier, low, high, entry_size, array), (entries, entries + blocks)

    if report is None:
        protective_mbr()
        primary, first_range = header(1, last)
        backup, last_range = header(last, 1)
    else:
        # Diagnose both copies even when one is damaged. Backup and restore stay fail-fast.
        copies = []
        failures = []
        for label, check, args in (("保护性 MBR", protective_mbr, ()),
                                   ("GPT 主表", header, (1, last)),
                                   ("GPT 备份表", header, (last, 1))):
            try:
                copies.append(check(*args))
                report(f"{label} · 结构检查通过" if not args else f"{label} · 表头及分区条目 CRC32 通过")
            except (Error, OSError) as exc:
                failures.append(f"{label} · {exc}")
        if failures:
            raise Error("\n".join(failures))
        _, (primary, first_range), (backup, last_range) = copies
    if primary != backup:
        raise Error("GPT 主表与备份表不一致。")
    identifier, low, high, stride, array = primary
    disk_id = uuid.UUID(bytes_le=identifier)
    ids = {disk_id, uuid.UUID(int=0)}
    parts = []
    for index in range(0, len(array), stride):
        kind_bytes, part_bytes, start, stop = struct.unpack_from("<16s16sQQ", array, index)
        if not any(kind_bytes):
            continue
        part_id = uuid.UUID(bytes_le=part_bytes)
        if part_id in ids or not low <= start <= stop <= high:
            raise Error("GPT 条目包含无效 UUID 或超界范围。")
        ids.add(part_id)
        parts.append((index // stride + 1, str(uuid.UUID(bytes_le=kind_bytes)), start, stop, str(part_id)))
    intervals = [(part[2], part[3] + 1) for part in parts]
    if sum(stop - first for first, stop in used.merge_spans(intervals)) != sum(
            stop - first for first, stop in intervals):
        raise Error("GPT 分区范围重叠。")
    return disk_id, parts, used.merge_spans([(0, 2), first_range, last_range, (last, last + 1)])


def check_gpt(source, raw_sector=None):
    if raw_sector is not None and source.is_file() and used.sidecar(source).exists():
        raise Error("带清单的镜像已记录逻辑扇区大小，请省略 --sector-size。")
    with reader(source, raw_sector) as (size, sector, read):
        print(f"只读检查 GPT · {source} · 每扇区 {sector} 字节 · 共 {size // sector:,} 个扇区", flush=True)
        disk_id, parts, _ = gpt(size, sector, lambda offset, count: read(offset, count, True),
                                report=lambda line: print(line, flush=True))
        print(f"主备表一致，分区范围和标识检查通过。共 {len(parts)} 个分区，磁盘 GUID 为 {disk_id}。")
        print("仅检查 GPT 元数据，未校验镜像 SHA-256、文件系统或启动能力。")


def capture(size, sector, read):
    disk_id, parts, _ = gpt(size, sector, read)
    rows = [f"disk\t{disk_id}"]
    for number, kind, first, last, part_id in parts:
        if (last - first + 1) * sector < 4096:
            raise Error("分区太小，无法采集匹配 ID。")
        boot = read(first * sector, max(4096, sector))
        if kind == match.BIOS_TYPE:
            family, fs_id = "bios", "none"
        elif kind == match.EFI_TYPE and boot[82:90] == b"FAT32   " and boot[66] == 0x29:
            value = boot[67:71][::-1].hex()
            family, fs_id = "vfat", value[:4] + "-" + value[4:]
        elif kind in match.EXT_TYPES and boot[1080:1082] == b"\x53\xef":
            family, fs_id = "ext", str(uuid.UUID(bytes=boot[1128:1144]))
        elif kind == match.SWAP_TYPE and boot[4086:4096] == b"SWAPSPACE2":
            family, fs_id = "swap", str(uuid.UUID(bytes=boot[1036:1052]))
        else:
            raise Error(f"分区 {number} 的文件系统不支持匹配模式。")
        rows.append(f"{number}\t{kind}\t{first}\t{last}\t{part_id}\t{family}\t{fs_id}")
    text = "\n".join(rows) + "\n"
    match.read_profile(text, size // sector)
    return text


def backup_ranges(source, output, mode, spec=None, raw_sector=None):
    require_img(output)
    with used.source_device(source, raw_sector, False) as state:
        file, _, size, sector, metadata, bound = state
        if bound:
            raise Error("请先保留已匹配整盘镜像，扇区备份不携带目标匹配。")
        read = lambda offset, count: exact(file, offset, count)
        spans = gpt(size, sector, read)[2] if mode == "gpt" else ranges(spec, size // sector)
        with used.staged_pair(output) as (payload, manifest):
            with used.new_private_file(payload, read=True) as dest:
                digest = used.hash_source(mode, file, size, sector, spans, "", output=dest)
                dest.flush()
                os.fsync(dest.fileno())
                if used.hash_source(mode, file, size, sector, spans, "") != digest:
                    raise Error("备份期间源发生变化。")
                dest.seek(0)
                checksum = used.layout_digest(mode, size, sector, spans)
                used.hash_exact(dest, checksum, sum(stop - first for first, stop in spans) * sector)
                if checksum.hexdigest() != digest:
                    raise Error("镜像回读不一致。")
                if mode == "gpt" and gpt(size, sector, packed_reader(dest, sector, spans))[2] != spans:
                    raise Error("镜像 GPT 范围不一致。")
            used.write_manifest(manifest, used.generate_manifest(mode, size, sector, spans, digest, metadata, ""))
    print("备份及回读完成。")


def verify_gpt(file, size, sector, spans):
    if len(spans) > 4 or sum(stop - first for first, stop in spans) * sector > 2 * CHUNK + 3 * sector:
        raise Error("GPT 分区表镜像超出支持范围。")
    read = packed_reader(file, sector, spans)
    if gpt(size, sector, lambda offset, count: read(offset, count, True))[2] != spans:
        raise Error("GPT 镜像缺少所需扇区或包含额外扇区。")


def confirm(prompt, required):
    if not sys.stdin.isatty() or input(f"{prompt}\n输入 {required}： ") != required:
        raise Error("操作已取消。")


def covered_lbas(spans):
    ranges = ", ".join(str(start) if end == start + 1 else f"{start}-{end-1}" for start, end in spans)
    return f"写入范围（含首尾扇区）· LBA {ranges}"


def check_target_sequence(device, sequence):
    if sequence is None:
        return
    try:
        actual = int((used.sysfs_device(os.fstat(device.fileno())) / "diskseq").read_text())
    except (OSError, ValueError, RuntimeError) as exc:
        raise Error("无法核实目标磁盘的内核序号，已阻止写入。请刷新磁盘并重新选择。") from exc
    if sequence < 1 or actual != sequence:
        raise Error("目标盘的内核序号已改变，已阻止写入。请刷新磁盘并重新选择。")


def authorized_target(device, path, label, size, description, ask, sequence=None):
    check_target_sequence(device, sequence)
    ask(f"{description}\n{path} · {label} · {size:,} 字节", f"ERASE {path.name}")
    if path.stat().st_rdev != os.fstat(device.fileno()).st_rdev:
        raise Error("目标设备在确认后发生改变。")
    check_target_sequence(device, sequence)


def restore(source, target, ask, expected_mode, sequence=None):
    with image_data(source, True) as state:
        file, root, size, sector, spans, digest, bound = state
        mode = root.findtext("Mode")
        if expected_mode == "restore-auto":
            expected_mode = {"gpt": "restore-gpt", "sectors": "restore-sectors"}.get(
                mode, "restore-matched" if bound else "restore")
        allowed = {"restore": ("disk", "used"), "restore-sectors": ("sectors",),
                   "restore-gpt": ("gpt",), "restore-matched": ("disk", "used")}[expected_mode]
        if mode not in allowed or bool(bound) != (expected_mode == "restore-matched"):
            raise Error("镜像类型或目标绑定与所选操作不符。")
        if mode == "gpt":
            verify_gpt(file, size, sector, spans)
        with used.destination_device(target, os.fstat(file.fileno())) as (dest, pinned, path, target_size, target_sector, label):
            if target_sector != sector or spans[-1][1] * sector > target_size or (mode != "sectors" and target_size != size):
                raise Error("目标磁盘的实际容量或逻辑扇区大小不一致。")
            if bound:
                target_profile = capture(target_size, sector, lambda offset, count: exact(dest, offset, count))
                if hashlib.sha256(target_profile.encode("ascii")).hexdigest() != bound:
                    raise Error("目标盘分区布局或 ID 与绑定指纹不一致。")
            description = {"gpt": "覆盖 GPT 主表、备份表和保护性 MBR，分区位置须与盘上数据对应。",
                           "sectors": "覆盖指定 LBA 范围。"}.get(mode, "完整覆盖目标盘。")
            if mode in ("sectors", "gpt"):
                description += "\n" + covered_lbas(spans)
            else:
                description += f" 全盘 LBA 0-{target_size // target_sector - 1}。"
                if mode == "used":
                    description += " 未保存的区域将清零。"
            if bound:
                description += " 已核对目标盘标识和布局。"
            authorized_target(dest, path, label, target_size, f"源镜像 {source}\n{description}", ask, sequence)
            if mode == "gpt":
                read = packed_reader(file, sector, spans)
                for first, stop in reversed(spans):
                    dest.seek(first * sector)
                    data = read(first * sector, (stop - first) * sector, True)
                    if dest.write(data) != len(data):
                        raise Error("GPT 写入不完整。")
                    os.fsync(dest.fileno())
            else:
                file.seek(0)
                checksum = used.layout_digest(mode, size, sector, spans, bound)
                for first, stop in spans:
                    dest.seek(first * sector)
                    used.hash_exact(file, checksum, (stop - first) * sector, dest)
                if checksum.hexdigest() != digest:
                    raise Error("写入期间源镜像发生改变。")
                if mode == "used":
                    used.process_gaps(dest, size, sector, spans, verify=False)
            os.fsync(dest.fileno())
            used.run(["blockdev", "--flushbufs", pinned])
            if used.hash_source(mode, dest, size, sector, spans, bound) != digest:
                raise Error("目标磁盘回读校验失败。")
            if mode == "used":
                used.process_gaps(dest, size, sector, spans, verify=True)
    print("还原及回读校验完成。")


def clone(source, target, spec, ask, sequence=None):
    with used.source_device(source, None, False) as state:
        file, _, size, sector, _, _ = state
        if not stat.S_ISBLK(os.fstat(file.fileno()).st_mode):
            raise Error("直接克隆需要两块不同的磁盘。")
        spans = ranges(spec, size // sector)
        with used.destination_device(target, os.fstat(file.fileno())) as (dest, pinned, path, length, block, label):
            if block != sector or spans[-1][1] * sector > length:
                raise Error("目标扇区大小不匹配或范围越界。")
            authorized_target(dest, path, label, length,
                              f"源磁盘 {source}\n覆盖目标盘指定扇区。\n{covered_lbas(spans)}", ask, sequence)
            expected = used.hash_source("sectors", file, size, sector, spans, "")
            check_target_sequence(dest, sequence)
            for first, stop in spans:
                file.seek(first * sector)
                dest.seek(first * sector)
                used.hash_exact(file, hashlib.sha256(), (stop - first) * sector, dest)
            os.fsync(dest.fileno())
            used.run(["blockdev", "--flushbufs", pinned])
            if used.hash_source("sectors", dest, size, sector, spans, "") != expected:
                raise Error("目标扇区回读与源不符。")
    print("克隆及回读校验完成。")


def capture_plan(source, target):
    with image_data(source, True) as (file, root, size, sector, spans, digest, bound):
        if root.findtext("Mode") not in ("disk", "used") or bound:
            raise Error("请选择未匹配的整盘或已用块镜像。")
        read = packed_reader(file, sector, spans)
        original = capture(size, sector, lambda offset, count: read(offset, count, True))
        with used.source_device(target, None, False) as (device, _, length, ss, _, _):
            if (length, ss) != (size, sector):
                raise Error("目标磁盘容量或逻辑扇区大小不一致。")
            profile = capture(size, sector, lambda offset, count: exact(device, offset, count))
        old, new = (match.read_profile(text, size // sector) for text in (original, profile))
        if ({n: (p.kind, p.family) for n, p in old.parts.items()} !=
                {n: (p.kind, p.family) for n, p in new.parts.items()}):
            raise Error("源和目标分区类型与编号不对应。")
        text = f"DiskRescue-match-v1\n{digest}\n{size}\n{sector}\n[source]\n{original}[target]\n{profile}"
        with used.new_private_file(Path(str(source) + ".match")) as output:
            output.write(text.encode("ascii"))
    print("已生成匹配方案。")


def sector_display(path, lba, raw_sector):
    with reader(path, raw_sector) as (length, sector, read):
        if not 0 <= lba < length // sector:
            raise Error("LBA 越界。")
        start = lba * sector
        data = read(start, sector, True)
        for offset in range(0, sector, 16):
            row = data[offset:offset+16]
            chars = "".join(chr(byte) if 32 <= byte <= 126 else "." for byte in row)
            print(f"{start+offset:016X}  {row.hex(' ').upper():48} |{chars}|")


def candidate(buffer, start, sector, remaining):
    u16 = lambda offset: struct.unpack_from("<H", buffer, start + offset)[0]
    u32 = lambda offset: struct.unpack_from("<I", buffer, start + offset)[0]
    u64 = lambda offset: struct.unpack_from("<Q", buffer, start + offset)[0]

    def power(number):
        return number > 0 and not number & (number-1)

    available = len(buffer) - start
    if available >= 104 and buffer[start:start+4] == b"XFSB":
        block, blocks = struct.unpack_from(">IQ", buffer, start+4)
        group, groups = struct.unpack_from(">II", buffer, start+84)
        version, minimum = struct.unpack_from(">HH", buffer, start+100)
        if (4 <= (version & 15) <= 5 and power(block) and power(minimum)
                and sector <= minimum <= block <= 65536 and groups and
                group * (groups-1) < blocks <= group * groups and blocks * block <= remaining):
            return "XFS", blocks * block // sector
    if (available >= 65536+0x94 and buffer[start+65536+0x40:start+65536+0x48] == b"_BHRfS_M"
            and u64(65536+0x30) == 65536 and u64(65536+0x88) == 1):
        size, minimum = u64(65536+0x70), u32(65536+0x90)
        if (power(minimum) and max(sector, 4096) <= minimum <= 65536 and
                69632 <= size <= remaining and size % minimum == 0 and u64(65536+0x78) <= size):
            return "Btrfs", size // sector
    if available >= 2048 and u16(1080) == 0xef53 and u16(1114) == 0 and u32(1024) and u32(1056):
        log = u32(1048)
        if log <= 6:
            block, blocks = 1024 << log, u32(1028)
            if u32(1120) & 0x80:
                blocks |= u32(1360) << 32
            if block >= sector and 8 <= blocks <= remaining // block:
                return "ext2/3/4", blocks * block // sector
    if available >= 512 and u16(510) == 0xaa55 and u16(11) == sector:
        cluster = buffer[start+13]
        if power(cluster):
            if buffer[start+3:start+11] == b"NTFS    ":
                length, mft = u64(40), u64(48)
                if 16 <= length <= remaining // sector and 0 < mft < length // cluster:
                    return "NTFS", length
            if buffer[start+82:start+90] == b"FAT32   " and u16(17) == 0 and u16(22) == 0:
                length, reserved, copies, fat, root = u32(32), u16(14), buffer[start+16], u32(36), u32(44)
                clusters = (length - reserved - copies * fat) // cluster
                if (length <= remaining // sector and reserved and copies in (1, 2) and
                        65525 <= clusters <= fat * sector // 4 - 2 and 2 <= root < clusters+2):
                    return "FAT32", length
    return None


def partition_search(path, full, raw_sector):
    with reader(path, raw_sector) as (size, sector, read):
        lookahead = (65536 + 256 + sector - 1) // sector * sector
        step = CHUNK - lookahead if full else 1024 * 1024
        interval = sector if full else step
        print("类型\t起始 LBA\t估算末尾 LBA", flush=True)
        observed = 0
        for offset in range(0, size, step):
            buffer = read(offset, min(size-offset, CHUNK if full else lookahead))
            for position in range(0, min(step, size-offset), interval):
                guess = candidate(buffer, position, sector, size-offset-position)
                if guess:
                    first = (offset+position) // sector
                    print(f"{guess[0]}\t{first}\t{first+guess[1]-1}", flush=True)
                    observed += 1
                    if observed == 4096:
                        print("达到 4096 个候选，已停止。")
                        return
        print(f"共 {observed} 个候选，可能包含已有分区或备份结构。")


def surface(path):
    with used.source_device(path, None, False) as (device, _, size, sector, _, _):
        if not stat.S_ISBLK(os.fstat(device.fileno()).st_mode):
            raise Error("请选择物理磁盘。")
        failures = 0
        old_percent = -1
        for offset in range(0, size, CHUNK):
            length = min(CHUNK, size-offset)
            try:
                exact(device, offset, length)
            except (OSError, Error):
                for start in range(offset, offset+length, sector):
                    try:
                        exact(device, start, sector)
                    except (OSError, Error) as error:
                        failures += 1
                        print(f"LBA {start//sector} · {error}", flush=True)
                        if failures == 64:
                            print("达到 64 个读取失败扇区，已停止。")
                            return
            progress = (offset+length)*100//size
            if progress != old_percent:
                print(f"已读取 {progress}%", flush=True)
                old_percent = progress
        print(f"读取测试完成，无法读取 {failures} 个逻辑扇区。")


def report(output):
    def flatten(rows, depth=0):
        for row in rows:
            yield row, depth
            yield from flatten(row.get("children", []), depth+1)

    values = ("path", "type", "size", "log-sec", "phy-sec", "fstype", "label", "partuuid", "uuid", "mountpoint")
    with used.new_private_file(output) as file:
        head = "<!doctype html><html lang='zh-CN'><meta charset='utf-8'><title>DiskRescue 磁盘报告</title>"
        head += "<h1>磁盘报告</h1><table border='1' cellpadding='6'><tr>"
        file.write((head + "".join(f"<th>{name}</th>" for name in values) + "</tr>").encode())
        for row, depth in flatten(inventory()):
            cells = [("　"*depth if name == "path" else "") + str(row.get(name) or "") for name in values]
            file.write(("<tr>" + "".join(f"<td>{html.escape(value)}</td>" for value in cells) + "</tr>").encode())
        file.write(b"</table></html>") 


def existing_device(path):
    resolved = path.resolve(strict=True)
    if not resolved.is_block_device():
        raise Error("请选择块设备。")
    return resolved


@contextlib.contextmanager
def readonly_volume(path):
    path = existing_device(path)
    expected = path.stat()
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_EXCL), "rb", buffering=0) as file:
        if expected.st_rdev != os.fstat(file.fileno()).st_rdev:
            raise Error("设备发生变化。")
        pinned = f"/proc/{os.getpid()}/fd/{file.fileno()}"
        kind = used.run(["blkid", "-p", "-o", "value", "-s", "TYPE", pinned])
        yield pinned, kind


def check_volume(path):
    checks = {
        "ext2": ("e2fsck", "-fn"), "ext3": ("e2fsck", "-fn"), "ext4": ("e2fsck", "-fn"),
        "vfat": ("fsck.fat", "-n"), "ntfs": ("ntfsfix", "-n"),
        "xfs": ("xfs_repair", "-n"), "btrfs": ("btrfs", "check", "--readonly"),
        "exfat": ("fsck.exfat", "-n"),
    }
    with readonly_volume(path) as (pinned, kind):
        if kind not in checks:
            raise Error(f"此文件系统暂无只读检查入口：{kind}")
        command = checks[kind]
        if kind == "ntfs":
            print("NTFS 检查使用 ntfsfix -n，覆盖范围有限。", flush=True)
        return subprocess.call([*command, pinned])


def browse(path, directory):
    if any(char in directory for char in '"\\\n\r') or not directory.startswith("/"):
        raise Error("请输入以 / 开头的目录，目录名不可含双引号、反斜线或换行。")
    with readonly_volume(path) as (pinned, kind):
        if kind not in ("ext2", "ext3", "ext4"):
            raise Error("内置只读目录查看支持 ext2/3/4。已挂载卷可用文件管理器打开。")
        return subprocess.call(["debugfs", "-R", f'ls -l "{directory}"', pinned])


def utility(command, path):
    source = existing_device(path)
    if command == "partitions":
        if not sys.stdin.isatty() or input(f"在 GParted 打开 {source}，输入 OPEN {source.name}： ") != f"OPEN {source.name}":
            raise Error("操作已取消。")
        return subprocess.call(["gparted", str(source)])
    # PhotoRec only reads its source. Choose a different disk for the output in its interface.
    print("请在 PhotoRec 中将恢复文件保存到另一块磁盘。", flush=True)
    return subprocess.call(["photorec", str(source)])


def parser():
    result = argparse.ArgumentParser(description="DiskRescue Linux 图形界面与救援命令")
    result.add_argument("--version", action="version", version=f"DiskRescue {VERSION}")
    commands = result.add_subparsers(dest="command", required=True)
    definitions = (
        ("gui", "打开图形界面", ""),
        ("list", "列出磁盘和分区（JSON）", ""),
        ("backup", "备份整盘，默认仅已用块", "source output"),
        ("backup-sectors", "按 LBA 保存指定扇区", "source output ranges"),
        ("backup-gpt", "保存 GPT 主表、备份表与保护性 MBR", "source output"),
        ("check-gpt", "只读检查磁盘或镜像的保护性 MBR、GPT 主备表及 CRC32", "source"),
        ("expand", "将已用块镜像展开为整盘镜像", "source output"),
        ("verify", "校验镜像", "source"),
        ("inspect", "查看镜像布局", "source"),
        ("restore", "还原完整或已用块整盘镜像", "source target"),
        ("restore-auto", "校验清单并选择还原方式", "source target"),
        ("restore-sectors", "还原指定扇区", "source target"),
        ("restore-gpt", "还原 GPT 分区表", "source target"),
        ("clone-sectors", "直接克隆指定扇区", "source target ranges"),
        ("match-profile", "采集匹配目标盘 ID", "source target"),
        ("prepare-match", "生成与目标 ID 匹配的镜像", "source output"),
        ("restore-matched", "核对目标 ID 并还原匹配镜像", "source target"),
        ("search", "搜索分区候选", "source"),
        ("sector", "只读查看扇区", "source lba"),
        ("surface", "只读读取测试", "source"),
        ("report", "导出 HTML 磁盘报告", "output"),
        ("check", "只读检查未挂载文件系统", "source"),
        ("browse", "只读浏览未挂载 ext 的目录", "source directory"),
        ("partitions", "用 GParted 管理选定磁盘的分区", "source"),
        ("recover", "用 PhotoRec 恢复磁盘或分区里的文件", "source"),
    )
    for name, help_text, fields in definitions:
        item = commands.add_parser(name, help=help_text)
        for key in fields.split():
            kind = Path if key in ("source", "output", "target") else int if key == "lba" else str
            item.add_argument(key, type=kind)
        if name in ("backup", "backup-sectors", "backup-gpt", "check-gpt", "search", "sector"):
            item.add_argument("--sector-size", type=int, help="外部原始镜像的逻辑扇区大小")
        if name in ("backup", "search"):
            item.add_argument("--full", action="store_true")
        if name.startswith("restore") or name == "clone-sectors":
            item.add_argument("--target-diskseq", type=int, help="目标盘的内核序号，无法核对时拒绝写入")
        if name == "prepare-match":
            item.add_argument("--root-partition", type=int)
    return result


def execute(args, ask=confirm):
    command = args.command
    if command == "gui":
        from diskrescue_gui import launch
        return launch()
    if command == "list":
        print(json.dumps(inventory(), ensure_ascii=False, indent=2))
    elif command == "backup":
        require_img(args.output)
        used.backup(args.source, args.output, args.sector_size, args.full)
    elif command in ("backup-sectors", "backup-gpt"):
        backup_ranges(args.source, args.output, "gpt" if command == "backup-gpt" else "sectors",
                      getattr(args, "ranges", None), args.sector_size)
    elif command == "check-gpt":
        check_gpt(args.source, args.sector_size)
    elif command == "expand":
        require_img(args.output)
        used.expand(args.source, args.output)
    elif command in ("verify", "inspect"):
        with image_data(args.source, command == "verify") as (file, root, size, sector, spans, _, _):
            if root.findtext("Mode") == "gpt":
                verify_gpt(file, size, sector, spans)
            if command == "inspect":
                print(ET.tostring(root, encoding="unicode"))
            else:
                print("镜像校验通过。")
    elif command.startswith("restore"):
        restore(args.source, args.target, ask, command, args.target_diskseq)
    elif command == "clone-sectors":
        clone(args.source, args.target, args.ranges, ask, args.target_diskseq)
    elif command == "match-profile":
        capture_plan(args.source, args.target)
    elif command == "prepare-match":
        require_img(args.output)
        # Preserve the matcher's CLI mount namespace and root checks.
        cmd = [sys.executable, "-IB", str(Path(match.__file__)), str(args.source), str(args.output)]
        if args.root_partition is not None:
            cmd += ["--root-partition", str(args.root_partition)]
        return subprocess.call(cmd)
    elif command == "search":
        partition_search(args.source, args.full, args.sector_size)
    elif command == "sector":
        sector_display(args.source, args.lba, args.sector_size)
    elif command == "surface":
        surface(args.source)
    elif command == "report":
        report(args.output)
    elif command == "check":
        return check_volume(args.source)
    elif command == "browse":
        return browse(args.source, args.directory)
    else:
        return utility(command, args.source)
    return 0


def main():
    args = parser().parse_args()
    try:
        return execute(args)
    except KeyboardInterrupt:
        print("已中止。", file=sys.stderr)
        return 130
    except (Error, OSError, ET.ParseError, ValueError, RuntimeError) as error:
        print("失败：" + str(error), file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())


