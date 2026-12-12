#!/usr/bin/env python3
"""Create and expand compact DiskRescue disk images in a Linux rescue environment."""

import argparse
import contextlib
import datetime
import fcntl
import hashlib
import os
from pathlib import Path
import re
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET

CHUNK_BYTES = 4 * 1024 * 1024
MAX_RANGES = 262144
MAX_XML_BYTES = 32 * 1024 * 1024
MAX_MAP_BYTES = 48 * 1024 * 1024
EDGE_BYTES = 64 * 1024
CLONERS = {"ext2": "partclone.extfs", "ext3": "partclone.extfs",
           "ext4": "partclone.extfs", "ntfs": "partclone.ntfs"}
HEX_DIGEST = re.compile(r"[0-9a-f]{64}\Z")


class BackupError(Exception):
    """The requested backup could not be safely completed."""


def info(message):
    print(message, flush=True)


def run(command):
    result = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.PIPE,
                            env=dict(os.environ, LC_ALL="C"), check=False)
    if result.returncode:
        detail = result.stderr.decode(errors="replace").strip().replace("\r", "\n")
        last_line = detail.splitlines()[-1] if detail else f"exit {result.returncode}"
        raise BackupError(f"{command[0]}: {last_line[:350]}")
    return result.stdout.decode(errors="strict").strip()


def sidecar(image):
    return image.with_name(image.name + ".xml")


def new_private_file(path, read=False):
    access = os.O_RDWR if read else os.O_WRONLY
    handle = os.open(path, access | os.O_CREAT | os.O_EXCL, 0o600)
    return os.fdopen(handle, "w+b" if read else "wb")


def open_image(path):
    handle = os.open(path, os.O_RDONLY | getattr(os, "O_NONBLOCK", 0))
    image = os.fdopen(handle, "rb")
    if not stat.S_ISREG(os.fstat(handle).st_mode):
        image.close()
        raise BackupError("镜像必须是普通文件。")
    return image


def check_geometry(length, sector):
    if (length <= 0 or length > (2**63 - 1) or sector < 512 or sector > 65536
            or sector & (sector - 1) or length % sector):
        raise BackupError("磁盘容量或逻辑扇区大小不受支持。")


def write_string(value):
    encoded = value.encode("utf-8")
    if not 0 < len(encoded) < 128:
        raise BackupError("不支持的清单布局字段。")
    return bytes([len(encoded)]) + encoded


def layout_digest(mode, length, sector, spans, target_profile=""):
    digest = hashlib.sha256()
    digest.update(struct.pack("<i", 1))
    digest.update(write_string(mode))
    digest.update(struct.pack("<qii", length, sector, len(spans)))
    if target_profile:
        digest.update(write_string(target_profile))
    for first, stop in spans:
        digest.update(struct.pack("<qq", first, stop - 1))
    return digest


def require_manifest(path, mode=None):
    with open_image(sidecar(path)) as file:
        data = file.read(MAX_XML_BYTES + 1)
    if len(data) > MAX_XML_BYTES or b"\x00" in data or re.search(br"<!\s*(?:DOCTYPE|ENTITY)\b", data, re.I):
        raise BackupError("镜像清单过大或包含不支持的 XML。")
    root = ET.fromstring(data)
    actual_mode = root.findtext("Mode")
    if (root.tag != "DiskImage" or root.findtext("Version") != "1"
            or actual_mode not in ("disk", "used", "sectors", "gpt")
            or (mode is not None and mode != actual_mode)):
        raise BackupError("需要受支持的 DiskRescue 整盘或已用块镜像清单。")
    mode = actual_mode
    length = int(root.findtext("DiskBytes", ""))
    sector = int(root.findtext("SectorBytes", ""))
    check_geometry(length, sector)
    target_profile = root.findtext("TargetProfile", "").strip()
    expected = root.findtext("Digest", "").strip()
    if not HEX_DIGEST.fullmatch(expected) or (target_profile and
            (mode not in ("disk", "used") or not HEX_DIGEST.fullmatch(target_profile))):
        raise BackupError("镜像摘要或目标盘指纹无效。")
    spans = [(int(node.findtext("First", "")), int(node.findtext("Last", "")) + 1)
             for node in root.findall("Ranges/SectorRange")]
    if not spans or len(spans) > (MAX_RANGES if mode == "used" else 4096):
        raise BackupError("扇区范围数量无效。")
    capacity = length // sector
    last_stop = -1
    for first, stop in spans:
        if not last_stop < first < stop <= capacity:
            raise BackupError("扇区范围越界、重叠或未排序。")
        last_stop = stop
    if mode in ("disk", "used") and (spans[0][0] != 0 or spans[-1][1] != capacity):
        raise BackupError("镜像清单未保存首尾扇区。")
    if mode == "disk" and spans != [(0, capacity)]:
        raise BackupError("整盘镜像的范围无效。")
    return root, length, sector, spans, expected, target_profile


def verify_raw(image, length, sector, spans, expected, target_profile):
    if os.fstat(image.fileno()).st_size != length:
        raise BackupError("原始镜像字节长度与清单不一致。")
    digest = layout_digest("disk", length, sector, spans, target_profile)
    image.seek(0)
    hash_exact(image, digest, length)
    if digest.hexdigest() != expected:
        raise BackupError("原始镜像的 SHA-256 不匹配。")


def hash_exact(handle, digest, remaining, output=None):
    while remaining:
        wanted = min(remaining, CHUNK_BYTES)
        data = handle.read(wanted)
        if len(data) != wanted:
            raise BackupError("遇到短读，备份没有完成。")
        digest.update(data)
        if output is not None and output.write(data) != len(data):
            raise BackupError("遇到短写，备份没有完成。")
        remaining -= len(data)


def hash_source(mode, handle, length, sector, spans, target_profile, output=None):
    digest = layout_digest(mode, length, sector, spans, target_profile)
    for start, stop in spans:
        handle.seek(start * sector)
        hash_exact(handle, digest, (stop - start) * sector, output)
    return digest.hexdigest()


def generate_manifest(mode, length, sector, spans, digest, metadata, target_profile):
    root = ET.Element("DiskImage")
    values = {"Version": 1, "Mode": mode, "DiskBytes": length, "SectorBytes": sector,
              "Digest": digest}
    for key, value in values.items():
        ET.SubElement(root, key).text = str(value)
    ranges = ET.SubElement(root, "Ranges")
    for start, stop in spans:
        entry = ET.SubElement(ranges, "SectorRange")
        ET.SubElement(entry, "First").text = str(start)
        ET.SubElement(entry, "Last").text = str(stop - 1)
    for key, value in metadata.items():
        ET.SubElement(root, key).text = value
    if target_profile:
        ET.SubElement(root, "TargetProfile").text = target_profile
    return ET.tostring(root, encoding="UTF-8", xml_declaration=True)


@contextlib.contextmanager
def staged_pair(destination):
    """Publish the completed files together, with the XML as the final commit marker."""
    manifest = sidecar(destination)
    with contextlib.ExitStack() as stack:
        reserved = []
        kept = False

        def remove(path):
            if not kept:
                path.unlink(missing_ok=True)

        for path in (destination, manifest):
            try:
                reserve_handle = new_private_file(path)
            except FileExistsError as error:
                raise BackupError(f"输出已存在：{path}") from error
            reserved.append(path)
            stack.callback(remove, path)
            reserve_handle.close()

        with tempfile.TemporaryDirectory(prefix=".diskrescue-", dir=destination.parent) as temp:
            temp_dir = Path(temp)
            staged_image = temp_dir / "data"
            staged_manifest = temp_dir / "manifest"
            yield staged_image, staged_manifest
            os.replace(staged_image, reserved[0])
            os.replace(staged_manifest, reserved[1])
            kept = True


def write_manifest(path, data):
    if len(data) > MAX_XML_BYTES:
        raise BackupError("生成的 XML 超过可读范围。")
    with new_private_file(path) as output:
        output.write(data)
        output.flush()
        os.fsync(output.fileno())


def merge_spans(spans):
    result = []
    for start, stop in sorted(spans):
        if result and start <= result[-1][1]:
            result[-1] = result[-1][0], max(stop, result[-1][1])
        else:
            result.append((start, stop))
    return result


def parse_domain(path, partition_bytes, sector):
    """Return validated included [start, stop) logical sectors within one partition."""
    cursor = None
    next_offset = 0
    spans = []
    maximum_tail = max(EDGE_BYTES, sector)
    if path.stat().st_size > MAX_MAP_BYTES:
        raise BackupError("Partclone 区域图过大。")
    with path.open("r", encoding="ascii", errors="strict") as map_file:
        for line in map_file:
            fields = line.split("#", 1)[0].split()
            if not fields:
                continue
            if cursor is None:
                if len(fields) not in (2, 3) or fields[1] not in ("?", "+", "*", "/", "-"):
                    raise BackupError("Partclone 区域图缺少有效状态行。")
                cursor = int(fields[0], 0)
                if cursor <= 0 or cursor % sector or cursor > partition_bytes + maximum_tail:
                    raise BackupError("Partclone 区域图的文件系统边界无效。")
                continue
            if len(fields) != 3 or fields[2] not in ("?", "+"):
                raise BackupError("Partclone 区域图包含不支持的状态。")
            start, size = (int(field, 0) for field in fields[:2])
            stop = start + size
            if (start != next_offset or size <= 0 or start % sector or size % sector
                    or stop > cursor):
                raise BackupError("Partclone 区域图存在未标明的空洞或越界区间。")
            next_offset = stop
            if fields[2] == "+" and start < partition_bytes:
                spans.append((start // sector, min(stop, partition_bytes) // sector))
                if len(spans) > MAX_RANGES:
                    raise BackupError("Partclone 文件系统过于碎片化。")
    if cursor is None or next_offset != cursor or not spans or spans[0][0] != 0:
        raise BackupError("Partclone 区域图未覆盖完整文件系统或缺少启动扇区。")
    # 保留文件系统外的分区尾部和分区两端。NTFS 的备用引导扇区可能不在位图内。
    total_sectors = partition_bytes // sector
    edge = min(total_sectors, (EDGE_BYTES + sector - 1) // sector)
    spans.extend(((0, edge), (max(0, total_sectors - edge), total_sectors)))
    if cursor < partition_bytes:
        spans.append((cursor // sector, total_sectors))
    return merge_spans(spans)


def sysfs_device(device_stat):
    return Path("/sys/dev/block", f"{os.major(device_stat.st_rdev)}:{os.minor(device_stat.st_rdev)}").resolve(strict=True)


def partition_nodes(device_stat, length, sector):
    parent = sysfs_device(device_stat)
    if (parent / "partition").exists():
        raise BackupError("请选择整个磁盘设备。")
    rows = []
    for child in parent.iterdir():
        if not (child / "partition").is_file():
            continue
        start = int((child / "start").read_text()) * 512
        size = int((child / "size").read_text()) * 512
        if size == 0:
            continue
        if start < 0 or size < 0 or start % sector or size % sector or start + size > length:
            info(f"  {child.name} 的分区边界无法安全换算，整盘保留。")
            return []
        actual = Path("/dev", child.name)
        interface = actual.stat()
        if not stat.S_ISBLK(interface.st_mode) or sysfs_device(interface) != child:
            raise BackupError(f"分区设备与内核记录不匹配：{actual}")
        rows.append((start // sector, (start + size) // sector, actual))
    rows.sort()
    if any(a[1] > b[0] for a, b in zip(rows, rows[1:])):
        info("  检测到重叠或扩展容器分区，整盘保留。")
        return []
    return rows


def partition_plan(device, partition_bytes, sector, temporary, observed):
    probe = subprocess.run(["blkid", "-p", "-s", "TYPE", "-o", "value", str(device)],
                           capture_output=True, env=dict(os.environ, LC_ALL="C"), check=False)
    fs_type = probe.stdout.decode("ascii", errors="replace").strip() if probe.returncode == 0 else ""
    if fs_type:
        observed.add(fs_type)
    cloner = CLONERS.get(fs_type)
    if not cloner or shutil.which(cloner) is None:
        info(f"  {device} ({fs_type or '未知文件系统'})：保留整个分区。")
        return [(0, partition_bytes // sector)]
    map_path = temporary / f"{device.name}.map"
    try:
        run([cloner, "--domain", "--quiet", "--source", str(device), "--output", str(map_path),
             "--logfile", str(temporary / f"{device.name}.log")])
        spans = parse_domain(map_path, partition_bytes, sector)
        included = sum(stop - start for start, stop in spans) * sector
        info(f"  {device} ({fs_type})：保存 {included:,} / {partition_bytes:,} 字节。")
        return spans
    except (BackupError, UnicodeError, ValueError, OSError) as error:
        info(f"  {device} ({fs_type})：{error}，保留整个分区。")
        return [(0, partition_bytes // sector)]


def disk_plan(device, length, sector, temporary, observed):
    partitions = partition_nodes(device.stat(), length, sector)
    spans = [(0, 1), (length // sector - 1, length // sector)]
    previous_stop = 0
    for start, stop, part in partitions:
        if previous_stop < start:
            spans.append((previous_stop, start))
        for first, end in partition_plan(part, (stop - start) * sector, sector, temporary, observed):
            spans.append((start + first, start + end))
        previous_stop = stop
    if previous_stop < length // sector:
        spans.append((previous_stop, length // sector))
    normalized = merge_spans(spans)
    if len(normalized) > MAX_RANGES:
        info("  扇区图过于碎片化，整盘保留。")
        return [(0, length // sector)]
    return normalized


def sysfs_label(node, field):
    for candidate in (node / "device" / field, node / field):
        try:
            text = candidate.read_text(encoding="utf-8", errors="replace").strip()
        except OSError:
            continue
        if text:
            return "".join(character if character.isprintable() else " " for character in text)[:100]
    return "未知"


def metadata_fields(root):
    keys = ("Source", "DetectedSystem", "FirmwareMode", "FirmwareEntries", "CreatedUtc")
    return {key: root.findtext(key, "") or "" for key in keys}


@contextlib.contextmanager
def source_device(source, raw_sector, inspect_partitions=True):
    source = source.resolve(strict=True)
    original = source.stat()
    metadata = {"Source": source.name, "DetectedSystem": (
                    "Linux 救援环境的 Partclone 文件系统探测" if inspect_partitions else "逐扇区整盘备份"),
                "FirmwareMode": "UEFI" if Path("/sys/firmware/efi").is_dir() else "BIOS 或未知",
                "FirmwareEntries": "",
                "CreatedUtc": datetime.datetime.now(datetime.timezone.utc).isoformat()}
    if stat.S_ISBLK(original.st_mode):
        if raw_sector is not None:
            raise BackupError("物理磁盘会自动读取逻辑扇区大小。请省略 --sector-size。")
        with os.fdopen(os.open(source, os.O_RDONLY | os.O_EXCL), "rb") as handle:
            actual = os.fstat(handle.fileno())
            if not stat.S_ISBLK(actual.st_mode) or actual.st_rdev != original.st_rdev:
                raise BackupError("磁盘设备在打开时发生改变。")
            if (sysfs_device(actual) / "partition").exists():
                raise BackupError("请选择整个磁盘设备。")
            pinned = f"/proc/{os.getpid()}/fd/{handle.fileno()}"
            sector = int(run(["blockdev", "--getss", pinned]))
            length = int(run(["blockdev", "--getsize64", pinned]))
            check_geometry(length, sector)
            yield handle, source, length, sector, metadata, ""
        return
    if not stat.S_ISREG(original.st_mode):
        raise BackupError("源必须是整个磁盘设备或一个原始整盘镜像。")
    with open_image(source) as handle:
        fcntl.flock(handle, fcntl.LOCK_SH | fcntl.LOCK_NB)
        initial = os.fstat(handle.fileno())
        target_profile = ""
        if sidecar(source).is_file():
            if raw_sector is not None:
                raise BackupError("DiskRescue 镜像已记录逻辑扇区大小。请省略 --sector-size。")
            root, length, sector, spans, expected, target_profile = require_manifest(source, "disk")
            metadata = metadata_fields(root)
            info("校验原始整盘镜像。")
            verify_raw(handle, length, sector, spans, expected, target_profile)
        else:
            if raw_sector is None:
                raise BackupError("外部原始镜像必须明确指定 --sector-size。")
            length, sector = initial.st_size, raw_sector
            check_geometry(length, sector)
        device = source
        with contextlib.ExitStack() as cleanup:
            if inspect_partitions:
                pinned = f"/proc/{os.getpid()}/fd/{handle.fileno()}"
                name = run(["losetup", "--find", "--show", "--read-only", "--partscan",
                            "--sector-size", str(sector), pinned])
                if not re.fullmatch(r"/dev/loop[0-9]+", name):
                    raise BackupError("losetup 未返回预期的 Linux loop 设备。")
                cleanup.callback(run, ["losetup", "--detach", name])
                if shutil.which("udevadm"):
                    run(["udevadm", "settle", "--timeout=12"])
                device = Path(name)
            yield handle, device, length, sector, metadata, target_profile
        final = os.fstat(handle.fileno())
        if (initial.st_size, initial.st_ctime_ns, initial.st_mtime_ns) != (
                final.st_size, final.st_ctime_ns, final.st_mtime_ns):
            raise BackupError("备份期间原始镜像发生修改。")


def backup(source, destination, raw_sector, full=False):
    if os.geteuid() != 0:
        raise BackupError("请在 Linux 救援环境以 root 运行备份。")
    required_tools = ("blockdev",) if full else ("blkid", "blockdev", "losetup")
    if not all(shutil.which(tool) for tool in required_tools):
        raise BackupError("Linux 救援环境缺少 util-linux 工具。")
    mode = "disk" if full else "used"
    with staged_pair(destination) as (staged_image, staged_manifest):
        with source_device(source, raw_sector, not full) as (handle, device, length, sector, metadata, profile):
            observed = set()
            if full:
                spans = [(0, length // sector)]
            else:
                with tempfile.TemporaryDirectory(prefix="diskrescue-domain-") as temporary:
                    spans = disk_plan(device, length, sector, Path(temporary), observed)
            if observed:
                metadata["DetectedSystem"] = (metadata.get("DetectedSystem", "") + " | 分区签名：" +
                                              "、".join(sorted(observed))).lstrip(" |")
            planned = sum(stop - start for start, stop in spans) * sector
            info(f"写入镜像：{planned:,} / {length:,} 字节。")
            with new_private_file(staged_image, read=True) as image:
                expected = hash_source(mode, handle, length, sector, spans, profile, output=image)
                image.flush()
                os.fsync(image.fileno())
                info("重新读取源数据和镜像，验证 SHA-256。")
                if hash_source(mode, handle, length, sector, spans, profile) != expected:
                    raise BackupError("备份期间源盘数据有变化。")
                image.seek(0)
                digest = layout_digest(mode, length, sector, spans, profile)
                hash_exact(image, digest, planned)
                if digest.hexdigest() != expected or image.read(1):
                    raise BackupError("写出的镜像校验失败。")
            write_manifest(staged_manifest, generate_manifest(
                mode, length, sector, spans, expected, metadata, profile))
    info(f"完成：{destination} 和 {sidecar(destination)}。")


def expand(source, destination):
    with open_image(source) as packed:
        fcntl.flock(packed, fcntl.LOCK_SH | fcntl.LOCK_NB)
        root, length, sector, spans, expected, profile = require_manifest(source, "used")
        planned = sum(stop - start for start, stop in spans) * sector
        if os.fstat(packed.fileno()).st_size != planned:
            raise BackupError("镜像字节长度与清单不一致。")
        with staged_pair(destination) as (staged_image, staged_manifest):
            raw_spans = [(0, length // sector)]
            with new_private_file(staged_image, read=True) as raw:
                packed_digest = layout_digest("used", length, sector, spans, profile)
                for first, stop in spans:
                    raw.seek(first * sector)
                    hash_exact(packed, packed_digest, (stop - first) * sector, raw)
                if packed_digest.hexdigest() != expected or packed.read(1):
                    raise BackupError("压缩镜像的 SHA-256 不匹配。")
                raw.truncate(length)
                raw.flush()
                os.fsync(raw.fileno())
                raw.seek(0)
                info("计算全盘镜像的 SHA-256。空闲区域读取为零。")
                raw_digest = layout_digest("disk", length, sector, raw_spans, profile)
                hash_exact(raw, raw_digest, length)
            write_manifest(staged_manifest, generate_manifest(
                "disk", length, sector, raw_spans, raw_digest.hexdigest(),
                metadata_fields(root), profile))
    info(f"完成：{destination} 和 {sidecar(destination)}。")


@contextlib.contextmanager
def destination_device(destination, image_stat):
    destination = destination.resolve(strict=True)
    original = destination.stat()
    if not stat.S_ISBLK(original.st_mode):
        raise BackupError("还原目标必须是整个离线块设备。")
    with os.fdopen(os.open(destination, os.O_RDWR | os.O_EXCL), "r+b", buffering=0) as device:
        actual = os.fstat(device.fileno())
        if not stat.S_ISBLK(actual.st_mode) or actual.st_rdev != original.st_rdev:
            raise BackupError("目标磁盘设备在打开时发生改变。")
        node = sysfs_device(actual)
        if (node / "partition").exists():
            raise BackupError("请选择整个目标磁盘。")
        pinned = f"/proc/{os.getpid()}/fd/{device.fileno()}"
        backing_file = node / "loop" / "backing_file"
        if backing_file.is_file():
            backing = Path(backing_file.read_text().rstrip("\n"))
            if os.path.samestat(backing.stat(), image_stat):
                raise BackupError("源镜像正被目标 loop 设备使用。")
        elif not (node / "device").exists():
            raise BackupError("目标必须是普通磁盘或专用试验 loop 设备。")
        length = int(run(["blockdev", "--getsize64", pinned]))
        sector = int(run(["blockdev", "--getss", pinned]))
        check_geometry(length, sector)
        if run(["blockdev", "--getro", pinned]) != "0":
            raise BackupError("目标设备处于只读状态。")
        label = f"型号 {sysfs_label(node, 'model')} | 序列号 {sysfs_label(node, 'serial')}"
        yield device, pinned, destination, length, sector, label


def gaps(length, sector, spans):
    previous_stop = 0
    for first, stop in spans:
        if previous_stop < first:
            yield previous_stop * sector, (first - previous_stop) * sector
        previous_stop = stop
    if previous_stop * sector < length:
        yield previous_stop * sector, length - previous_stop * sector


def process_gaps(device, length, sector, spans, verify):
    zero_block = bytes(CHUNK_BYTES)
    for start, remaining in gaps(length, sector, spans):
        device.seek(start)
        while remaining:
            size = min(remaining, CHUNK_BYTES)
            expected = zero_block if size == CHUNK_BYTES else zero_block[:size]
            if verify:
                if device.read(size) != expected:
                    raise BackupError("目标盘空闲区回读时不是预期的零。")
            elif device.write(expected) != size:
                raise BackupError("目标盘空闲区写入不完整。")
            remaining -= size


def restore_blocks(image, device, flush, mode, length, sector, spans, expected):
    image.seek(0)
    digest = layout_digest(mode, length, sector, spans)
    for first, stop in spans:
        device.seek(first * sector)
        hash_exact(image, digest, (stop - first) * sector, device)
    if digest.hexdigest() != expected or image.read(1):
        raise BackupError("写入期间源镜像内容发生变化。")
    if mode == "used":
        process_gaps(device, length, sector, spans, verify=False)
    flush()
    info("回读还原结果与空闲区。")
    result = layout_digest(mode, length, sector, spans)
    for first, stop in spans:
        device.seek(first * sector)
        hash_exact(device, result, (stop - first) * sector)
    if result.hexdigest() != expected:
        raise BackupError("目标盘内容回读校验失败。")
    if mode == "used":
        process_gaps(device, length, sector, spans, verify=True)


def restore(source, destination):
    if os.geteuid() != 0 or not sys.stdin.isatty():
        raise BackupError("Linux 还原需要 root 权限和交互式终端。")
    with open_image(source) as image:
        fcntl.flock(image, fcntl.LOCK_SH | fcntl.LOCK_NB)
        image_stat = os.fstat(image.fileno())
        root, length, sector, spans, expected, profile = require_manifest(source)
        if profile:
            raise BackupError("带目标 ID 绑定的镜像请使用 Windows EXE 的 restore-matched。")
        mode = root.findtext("Mode")
        if mode not in ("disk", "used"):
            raise BackupError("仅可用此命令还原整盘或已用块镜像。")
        packed_length = sum(stop - first for first, stop in spans) * sector
        if image_stat.st_size != packed_length:
            raise BackupError("镜像字节长度与清单不一致。")
        info("预先验证镜像的数据和扇区布局。")
        digest = layout_digest(mode, length, sector, spans)
        hash_exact(image, digest, packed_length)
        if digest.hexdigest() != expected or image.read(1):
            raise BackupError("镜像的 SHA-256 不匹配。")
        with destination_device(destination, image_stat) as target:
            device, pinned, canonical, target_length, target_sector, label = target
            if (length, sector) != (target_length, target_sector):
                raise BackupError("镜像与目标盘的容量或逻辑扇区大小不一致。")
            info(f"将完整覆盖 {canonical} | {label} | {length:,} 字节。")
            confirmation = f"ERASE {canonical.name}"
            if input(f"确认磁盘后输入 {confirmation}： ") != confirmation:
                raise BackupError("操作已取消，尚未写入。")
            if canonical.stat().st_rdev != os.fstat(device.fileno()).st_rdev:
                raise BackupError("确认后目标设备发生改变，尚未写入。")
            info("开始写入。若写入中断，目标可能只恢复了部分数据。")

            def flush():
                device.flush()
                os.fsync(device.fileno())
                run(["blockdev", "--flushbufs", pinned])

            restore_blocks(image, device, flush, mode, length, sector, spans, expected)
    info("目标盘回读验证完成。重启后请核对启动方式并实际启动目标系统。")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="command", required=True)
    compact = commands.add_parser("backup", help="备份整个磁盘，仅省略可识别文件系统的空闲块")
    compact.add_argument("source", type=Path)
    compact.add_argument("destination", type=Path)
    compact.add_argument("--sector-size", type=int, help="无清单的外部原始镜像逻辑扇区大小")
    compact.add_argument("--full", action="store_true", help="保存每个扇区，生成整盘原始镜像")
    unpack = commands.add_parser("expand", help="验证并展开紧凑镜像，生成原始镜像和新清单")
    unpack.add_argument("source", type=Path)
    unpack.add_argument("destination", type=Path)
    deploy = commands.add_parser("restore", help="验证镜像并还原到 Linux 救援环境中的离线磁盘")
    deploy.add_argument("source", type=Path)
    deploy.add_argument("destination", type=Path)
    args = parser.parse_args()
    try:
        if args.command != "restore" and args.destination.suffix.lower() != ".img":
            raise BackupError("目标文件必须使用 .img 扩展名。")
        if args.command == "backup":
            backup(args.source, args.destination, args.sector_size, args.full)
        elif args.command == "expand":
            expand(args.source, args.destination)
        else:
            restore(args.source, args.destination)
        return 0
    except (BackupError, OSError, ValueError, UnicodeError, ET.ParseError, EOFError) as error:
        print(f"失败：{error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
