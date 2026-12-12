#!/usr/bin/env python3
"""Prepare a Windows DiskRescue image matched to a captured Linux target."""

import argparse
import contextlib
import hashlib
import json
import os
import re
import shutil
import stat
import struct
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ET
from dataclasses import dataclass
from pathlib import Path, PurePosixPath
from typing import Optional

GUID = r"[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}"
FAT_ID = r"[0-9a-f]{4}-[0-9a-f]{4}"
SHA = r"[0-9a-f]{64}"
EFI_TYPE = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b"
BIOS_TYPE = "21686148-6449-6e6f-744e-656564454649"
EXT_TYPES = {"0fc63daf-8483-4772-8e79-3d69d8477de4", "4f68bce3-e8cd-4db1-96e7-fbcaf984b709"}
SWAP_TYPE = "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f"
DATA_BIND_MOUNTS = {"/data", "/persistent"}
DATA_BIND_TARGETS = {"/home", "/opt", "/root", "/var"}
COMMANDS = (
    "blkid", "chroot", "cp", "e2fsck", "fatlabel", "losetup",
    "mount", "sfdisk", "sgdisk", "swaplabel", "tune2fs", "umount", "unshare",
)


@dataclass(frozen=True)
class Part:
    number: int
    kind: str
    first: int
    last: int
    partuuid: str
    family: str
    uuid: str


@dataclass(frozen=True)
class Profile:
    disk_id: str
    parts: dict


@dataclass(frozen=True)
class Plan:
    digest: str
    size: int
    sector: int
    source: Profile
    target: Profile
    target_fingerprint: str
    manifest: object
    mode: str
    ranges: tuple


@dataclass(frozen=True)
class FstabMounts:
    volumes: dict
    esp: Optional[str]
    binds: dict


def require(condition, message):
    if not condition:
        raise ValueError(message)


def limited_read(path, limit):
    require(path.is_file(), f"需要普通文件: {path}")
    with path.open("rb") as file:
        data = file.read(limit + 1)
    require(len(data) <= limit, f"文件太大: {path}")
    return data


def checked_id(value, pattern):
    require(re.fullmatch(pattern, value) and value.replace("-", "").strip("0"),
            f"无效标识: {value}")
    return value


def read_profile(text, sectors):
    rows = text.splitlines()
    header = rows[0].split("\t") if rows else []
    require(len(header) == 2 and header[0] == "disk", "匹配表缺少磁盘标识")
    disk_id = checked_id(header[1], GUID)
    identifiers = {disk_id}
    parts = {}
    previous_number = 0
    for row in rows[1:]:
        values = row.split("\t")
        require(len(values) == 7, "匹配表分区条目格式无效")
        number, kind, first, last, partuuid, family, uuid = values
        number, first, last = int(number), int(first), int(last)
        require(previous_number < number <= 256 and 2 <= first <= last < sectors,
                "匹配表分区编号或范围无效")
        previous_number = number
        require((family == "vfat" and kind == EFI_TYPE)
                or (family == "swap" and kind == SWAP_TYPE)
                or (family == "bios" and kind == BIOS_TYPE and uuid == "none")
                or (family == "ext" and kind in EXT_TYPES), "匹配表分区类型不受支持")
        checked_id(partuuid, GUID)
        require(partuuid not in identifiers, "匹配表存在重复标识")
        identifiers.add(partuuid)
        if family != "bios":
            checked_id(uuid, FAT_ID if family == "vfat" else GUID)
            require(uuid not in identifiers, "匹配表存在重复标识")
            identifiers.add(uuid)
        parts[number] = Part(number, kind, first, last, partuuid, family, uuid)
    end = 1
    for part in sorted(parts.values(), key=lambda item: item.first):
        require(part.first > end, "匹配表存在重叠分区")
        end = part.last
    families = [part.family for part in parts.values()]
    require(families.count("vfat") == 1 and "ext" in families,
            "只能匹配一个 FAT32 EFI 分区和直接 ext 文件系统的组合")
    return Profile(disk_id, parts)


def read_plan(original):
    sidecar = limited_read(Path(str(original) + ".xml"), 32 * 1024 * 1024)
    require(b"\x00" not in sidecar and b"<!DOCTYPE" not in sidecar and b"<!ENTITY" not in sidecar,
            "不支持此 XML 编码或 DTD 声明")
    xml = ET.fromstring(sidecar)
    mode = xml.findtext("Mode")
    require(xml.tag == "DiskImage" and xml.findtext("Version") == "1"
            and mode in ("disk", "used") and not xml.findtext("TargetProfile"),
            "输入必须是未经匹配的 v1 整盘或已用块镜像")
    size, sector = int(xml.findtext("DiskBytes", "0")), int(xml.findtext("SectorBytes", "0"))
    require(sector in (512, 4096) and 0 < size <= (1 << 63) - 1 and size % sector == 0,
            "仅支持 512 字节或 4096 字节逻辑扇区的整盘镜像")
    ranges = tuple((int(row.findtext("First", "-1")), int(row.findtext("Last", "-1")))
                   for row in xml.findall("./Ranges/SectorRange"))
    require(0 < len(ranges) <= 262144, "镜像范围数无效")
    previous = -2
    for first, last in ranges:
        require(previous + 1 < first <= last < size // sector, "镜像范围越界或顺序错误")
        previous = last
    if mode == "disk":
        require(ranges == ((0, size // sector - 1),), "整盘镜像必须覆盖所有扇区")
    else:
        require(ranges[0][0] == 0 and ranges[-1][1] == size // sector - 1,
                "已用块镜像缺少磁盘头尾扇区")
    payload = sum(last - first + 1 for first, last in ranges) * sector
    require(original.is_file() and original.stat().st_size == payload, "输入镜像容量与清单不符")
    digest = checked_id(xml.findtext("Digest", ""), SHA)

    raw = limited_read(Path(str(original) + ".match"), 128 * 1024).decode("ascii")
    header, separator, profiles = raw.partition("[source]\n")
    source_text, target_separator, target_text = profiles.partition("[target]\n")
    require(separator and target_separator and target_text.endswith("\n") and "\r" not in raw
            and header == f"DiskRescue-match-v1\n{digest}\n{size}\n{sector}\n",
            "匹配方案与输入镜像不符")
    source = read_profile(source_text, size // sector)
    target = read_profile(target_text, size // sector)
    require(source.parts.keys() == target.parts.keys(), "源盘与目标盘分区编号不对应")
    for number, part in source.parts.items():
        other = target.parts[number]
        require((part.kind, part.family) == (other.kind, other.family),
                f"分区 {number} 类型不对应")
    fingerprint = hashlib.sha256(target_text.encode("ascii")).hexdigest()
    return Plan(digest, size, sector, source, target, fingerprint, xml, mode, ranges)


def start_digest(size, sector, mode, ranges, fingerprint=""):
    digest = hashlib.sha256(struct.pack("<iB4sqii", 1, 4, mode.encode("ascii"), size, sector, len(ranges)))
    if fingerprint:
        digest.update(bytes([len(fingerprint)]) + fingerprint.encode("ascii"))
    for first, last in ranges:
        digest.update(struct.pack("<qq", first, last))
    return digest


def digest_image(path, plan, fingerprint=""):
    digest = start_digest(plan.size, plan.sector, "disk", ((0, plan.size // plan.sector - 1),), fingerprint)
    with path.open("rb") as file:
        size = 0
        while chunk := file.read(8 * 1024 * 1024):
            digest.update(chunk)
            size += len(chunk)
        require(size == plan.size, "复制后的镜像容量不符")
    return digest.hexdigest()


def unpack_image(original, staged, plan):
    digest = start_digest(plan.size, plan.sector, "used", plan.ranges)
    with original.open("rb") as source, staged.open("xb") as output:
        output.truncate(plan.size)
        for first, last in plan.ranges:
            output.seek(first * plan.sector)
            left = (last - first + 1) * plan.sector
            while left:
                chunk = source.read(min(left, 8 * 1024 * 1024))
                require(bool(chunk), "已用块镜像数据不完整")
                digest.update(chunk)
                output.write(chunk)
                left -= len(chunk)
        require(not source.read(1) and digest.hexdigest() == plan.digest,
                "已用块镜像与清单 SHA-256 不符")


def run(*args, allowed=(0,), capture=False, quiet=False):
    output = subprocess.PIPE if capture else (subprocess.DEVNULL if quiet else None)
    command = [str(arg) for arg in args]
    result = subprocess.run(command, check=False, text=True, encoding="utf-8",
                            errors="replace", stdin=subprocess.DEVNULL, stdout=output,
                            env={**os.environ, "LC_ALL": "C"})
    if result.returncode not in allowed:
        detail = result.stdout.strip() if capture and result.stdout else ""
        raise RuntimeError(f"{' '.join(command)} 退出码 {result.returncode} {detail}".rstrip())
    return result.stdout if capture else ""


@contextlib.contextmanager
def loop_image(path, sector):
    loop = run("losetup", "--find", "--show", "--partscan", "--sector-size", sector, path,
               capture=True).strip()
    try:
        require(re.fullmatch(r"/dev/loop[0-9]+", loop), f"意外的环回设备路径: {loop}")
        yield loop
    finally:
        run("losetup", "--detach", loop)


def partition_table(loop, plan, profile):
    table = json.loads(run("sfdisk", "--json", loop, capture=True))["partitiontable"]
    require(table["label"] == "gpt" and table["id"].lower() == profile.disk_id
            and table.get("sectorsize", plan.sector) == plan.sector, "镜像 GPT 参数与方案不符")
    nodes = {}
    for row in table["partitions"]:
        found = re.fullmatch(re.escape(loop) + r"p([0-9]+)", row["node"])
        require(found is not None, "GPT 分区设备名异常")
        number = int(found[1])
        require(number in profile.parts and number not in nodes, f"意外的 GPT 分区 {number}")
        part = profile.parts[number]
        original = plan.source.parts[number]
        require(row["start"] == original.first and row["size"] == original.last - original.first + 1
                and row["type"].lower() == part.kind and row["uuid"].lower() == part.partuuid,
                f"镜像 GPT 分区 {number} 与方案不符")
        nodes[number] = row["node"]
    require(nodes.keys() == profile.parts.keys(), "镜像 GPT 分区集合不符")
    return nodes


def blkid(node):
    deadline = time.monotonic() + 8
    while not Path(node).is_block_device() and time.monotonic() < deadline:
        time.sleep(0.1)
    return dict(line.split("=", 1) for line in
                run("blkid", "-p", "-o", "export", node, capture=True).splitlines() if "=" in line)


def verify_filesystems(nodes, profile):
    known = {"ext": {"ext2", "ext3", "ext4"}, "vfat": {"vfat"}, "swap": {"swap"}}
    details = {}
    for number, node in nodes.items():
        part = profile.parts[number]
        if part.family == "bios":
            continue
        detail = blkid(node)
        require(detail.get("TYPE") in known[part.family]
                and detail.get("UUID", "").lower() == part.uuid,
                f"分区 {number} 的文件系统或 UUID 与方案不符")
        details[number] = detail
    return details


def matched_ids(plan):
    mapping = {plan.source.disk_id: plan.target.disk_id}
    for number, part in plan.source.parts.items():
        target = plan.target.parts[number]
        mapping[part.partuuid] = target.partuuid
        if part.family != "bios":
            mapping[part.uuid] = target.uuid
    return {old: new for old, new in mapping.items() if old != new}


def rewrite_text(text, mapping):
    if not mapping:
        return text
    pattern = re.compile(r"(?<![0-9A-Za-z-])(?:" + "|".join(map(re.escape, sorted(mapping, key=len, reverse=True)))
                         + r")(?![0-9A-Za-z-])", flags=re.IGNORECASE)
    def replacement(match):
        token = match.group()
        new = mapping[token.lower()]
        return new.upper() if token.isupper() else new
    return pattern.sub(replacement, text)


@contextlib.contextmanager
def mounted(device, destination, options, fstype=None):
    args = ["mount", "-o", options]
    if fstype:
        args.extend(("-t", fstype))
    run(*args, device, destination)
    try:
        yield
    finally:
        run("umount", destination)


@contextlib.contextmanager
def bind_mount(source, where):
    run("mount", "--bind", source, where)
    try:
        yield
    finally:
        run("umount", where)


def confined(root, relative):
    location = root / relative
    try:
        location.resolve().relative_to(root)
    except ValueError:
        raise ValueError(f"镜像路径逃逸: {relative}") from None
    return location


def read_config(path):
    return limited_read(path, 8 * 1024 * 1024).decode("utf-8")


def pick_root(nodes, profile, scratch, requested):
    ext = [number for number, part in profile.parts.items() if part.family == "ext"]
    if requested is not None:
        require(requested in ext, "指定根分区不是匹配范围内的 ext 分区")
        ext = [requested]
    candidates = []
    for number in ext:
        with mounted(nodes[number], scratch, "ro,noload,nodev,nosuid,noexec", "ext4"):
            fstab = confined(scratch, "etc/fstab")
            grub = confined(scratch, "usr/sbin/update-grub")
            initramfs = confined(scratch, "usr/sbin/update-initramfs")
            if fstab.is_file() and grub.is_file() and initramfs.is_file():
                candidates.append((number, read_config(fstab)))
    require(len(candidates) == 1,
            "找不到唯一受支持的 GRUB 和 initramfs-tools 根分区；可用 --root-partition 指定")
    return candidates[0]


def fstab_plan(fstab, profile, details, root_number):
    canonical = {}
    for number, part in profile.parts.items():
        canonical["partuuid=" + part.partuuid] = number
        canonical["/dev/disk/by-partuuid/" + part.partuuid] = number
        if part.family != "bios":
            canonical["uuid=" + part.uuid] = number
            canonical["/dev/disk/by-uuid/" + part.uuid] = number
    assignments = {}
    eps = {}
    binds = {}
    virtual = {"proc", "sysfs", "tmpfs", "devtmpfs", "devpts", "cgroup", "cgroup2",
               "configfs", "securityfs", "mqueue", "debugfs", "tracefs", "pstore", "ramfs"}
    for line in fstab.splitlines():
        fields = line.split("#", 1)[0].split()
        if not fields:
            continue
        require(len(fields) >= 4, "fstab 条目不完整")
        source, mountpoint, fstype, options = fields[:4]
        flags = set(options.split(","))
        if {"bind", "rbind"} & flags:
            require(fstype == "none" and "bind" in flags and flags <= {"defaults", "bind"}
                    and mountpoint in DATA_BIND_TARGETS and mountpoint not in binds,
                    f"不支持 fstab bind 挂载 {source} → {mountpoint}")
            # Some desktop layouts place same-name directories on a separate data volume.
            expected = {data + mountpoint for data in DATA_BIND_MOUNTS}
            require(source in expected, f"不支持 fstab bind 来源 {source}")
            binds[mountpoint] = source
            continue
        if fstype in virtual:
            continue
        if source == "/swapfile" and fstype == "swap":
            continue
        number = canonical.get(source.lower())
        if source.startswith(("LABEL=", "PARTLABEL=")):
            key, _, name = source.partition("=")
            key = "LABEL" if key == "LABEL" else "PART_ENTRY_NAME"
            choices = [n for n, data in details.items() if data.get(key) == name]
            number = choices[0] if len(choices) == 1 else None
        require(number is not None, f"fstab 引用了无法匹配的设备 {source}")
        part = profile.parts[number]
        require(part.family != "bios", "fstab 不能挂载 BIOS 引导分区")
        if fstype == "swap":
            require(part.family == "swap", f"fstab 交换设备不匹配: {source}")
            continue
        require(mountpoint.startswith("/") and "\\" not in mountpoint
                and ".." not in PurePosixPath(mountpoint).parts
                and PurePosixPath(mountpoint).as_posix() == mountpoint
                and not any(mountpoint == path or mountpoint.startswith(path + "/")
                            for path in ("/dev", "/sys", "/proc", "/run")),
                f"不支持 fstab 挂载点 {mountpoint}")
        require(mountpoint not in assignments and number not in assignments.values(),
                "不支持重复挂载的分区")
        require(fstype == "auto" or (part.family == "vfat" and fstype in ("vfat", "fat", "msdos"))
                or (part.family == "ext" and fstype.startswith("ext")), f"fstab 文件系统类型不匹配: {mountpoint}")
        assignments[mountpoint] = number
        if part.family == "vfat":
            eps[mountpoint] = number
    require(assignments.get("/") == root_number, "fstab 根分区与选定分区不符")
    require(not eps or set(eps) <= {"/boot/efi", "/efi"}, "不支持 EFI 分区的非标准挂载点")
    data_mounts = {str(PurePosixPath(source).parent) for source in binds.values()}
    if binds:
        require(len(data_mounts) == 1, "bind 挂载必须来自同一个数据分区")
        data_mount = next(iter(data_mounts))
        number = assignments.get(data_mount)
        require(number is not None and number != root_number and profile.parts[number].family == "ext",
                f"bind 挂载需要独立的 ext 数据分区 {data_mount}")
        require(not any(volume == target or volume.startswith(target + "/")
                        for volume in assignments for target in binds),
                "bind 目标与其他卷的挂载路径重叠")
        require(not any(volume.startswith(data_mount + "/") for volume in assignments),
                "bind 的数据分区下面存在其他卷")
    return FstabMounts(assignments, next(iter(eps), None), binds)


def mount_data_binds(root, assignments, stack):
    for target, source in assignments.binds.items():
        data_path = confined(root, str(PurePosixPath(source).parent).lstrip("/"))
        origin = confined(root, source.lstrip("/"))
        destination = confined(root, target.lstrip("/"))
        require(all(path.is_dir() and path.resolve() == path
                    for path in (data_path, origin, destination)),
                f"bind 目录缺失或者包含符号链接（{source} → {target}）")
        require(os.path.ismount(data_path) and origin.stat().st_dev == data_path.stat().st_dev
                and origin.stat().st_dev != root.stat().st_dev,
                f"bind 来源 {source} 不在预期的独立数据分区内")
        stack.enter_context(bind_mount(origin, destination))


def edit_config(root, path, mapping):
    path = confined(root, path.relative_to(root))
    with path.open("rb") as file:
        metadata = os.fstat(file.fileno())
        require(stat.S_ISREG(metadata.st_mode), f"需要普通配置文件: {path}")
        original = file.read(8 * 1024 * 1024 + 1)
    require(len(original) <= 8 * 1024 * 1024, f"配置文件太大: {path}")
    text = original.decode("utf-8")
    if re.search(r"(?im)^[^#\n]*(?:root=|resume=)[\"']?(?:/dev/(?:sd|hd|vd|xvd|nvme|mmcblk|mapper)|/dev/disk/by-(?:id|path)/)", text):
        raise ValueError(f"启动配置使用无法重映射的硬件路径: {path.relative_to(root)}")
    changed = rewrite_text(text, mapping)
    if changed == text:
        return
    with path.open("r+b") as file:
        file.write(changed.encode("utf-8"))
        file.truncate()
        file.flush()
        mode = stat.S_IMODE(metadata.st_mode)
        if stat.S_IMODE(os.fstat(file.fileno()).st_mode) != mode:
            os.chmod(path, mode)
        os.utime(path, ns=(metadata.st_atime_ns, metadata.st_mtime_ns))


def regular_files(root, path):
    directory = confined(root, path)
    if directory.is_dir():
        return [item for item in directory.rglob("*") if item.is_file() and not item.is_symlink()]
    return []


def prepare_chroot(root, loop, nodes, profile, stack):
    for relative, fstype in (("dev", "tmpfs"), ("proc", "proc"), ("sys", "sysfs"), ("run", "tmpfs")):
        location = confined(root, relative)
        require(location.is_dir() and not location.is_symlink(), f"缺少 chroot 目录 {relative}")
        if relative in ("proc", "sys"):
            flags = "ro,nosuid,noexec,nodev"
        else:
            flags = "nosuid" if relative == "dev" else "nosuid,noexec,nodev"
        stack.enter_context(mounted(fstype, location, flags, fstype))
    dev = root / "dev"
    chosen = {"null", "zero", "full", "random", "urandom", "tty",
              Path(loop).name, *(Path(node).name for node in nodes.values())}
    for name in chosen:
        info = (Path("/dev") / name).stat()
        os.mknod(dev / name, stat.S_IFMT(info.st_mode) | 0o666, info.st_rdev)
    for path, target in (("fd", "/proc/self/fd"), ("stdin", "/proc/self/fd/0"),
                         ("stdout", "/proc/self/fd/1"), ("stderr", "/proc/self/fd/2")):
        (dev / path).symlink_to(target)
    disk = dev / "disk"
    for kind in ("by-uuid", "by-partuuid"):
        (disk / kind).mkdir(parents=True)
    for number, node in nodes.items():
        part = profile.parts[number]
        (disk / "by-partuuid" / part.partuuid).symlink_to("../../" + Path(node).name)
        if part.family != "bios":
            uuid = part.uuid.upper() if part.family == "vfat" else part.uuid
            (disk / "by-uuid" / uuid).symlink_to("../../" + Path(node).name)


def configure_boot(root, loop, nodes, plan, mappings, root_number, assignments):
    with contextlib.ExitStack() as stack:
        stack.enter_context(mounted(nodes[root_number], root, "rw,nodev,nosuid,noatime", "ext4"))
        for key in sorted(assignments.volumes, key=lambda name: (name.count("/"), name)):
            if key == "/":
                continue
            location = confined(root, key.lstrip("/"))
            require(location.is_dir() and not location.is_symlink(), f"镜像缺少挂载目录 {key}")
            number = assignments.volumes[key]
            fs = "vfat" if plan.target.parts[number].family == "vfat" else "ext4"
            stack.enter_context(mounted(nodes[number], location, "rw,nodev,nosuid,noatime", fs))
        mount_data_binds(root, assignments, stack)
        esp_mount = assignments.esp
        if not esp_mount:
            esp_mount = "/boot/efi"
            location = confined(root, "boot/efi")
            require(location.is_dir() and not location.is_symlink(), "缺少 EFI 挂载目录 /boot/efi")
            esp_number = next(n for n, part in plan.target.parts.items() if part.family == "vfat")
            stack.enter_context(mounted(nodes[esp_number], location, "rw,nodev,nosuid,noatime", "vfat"))

        efi = confined(root, esp_mount.lstrip("/") + "/EFI")
        require(efi.is_dir() and any(path.suffix.lower() == ".efi" for path in efi.rglob("*")),
                "镜像没有可识别的 EFI 引导文件")
        require(not any(path.name.lower() == "microsoft" for path in efi.iterdir()),
                "检测到 Windows EFI 引导目录，当前匹配模式不支持双系统")
        crypttab = confined(root, "etc/crypttab")
        require(not crypttab.is_file() or not any(line.split("#", 1)[0].strip()
                    for line in read_config(crypttab).splitlines()), "加密卷配置不受支持")
        candidates = ["etc/fstab", "etc/default/grub", "etc/kernel/cmdline",
                      "etc/udev/rules.d/80-udisks-installer.rules",
                      "boot/grub/custom.cfg", "boot/grub/grub.cfg"]
        paths = [confined(root, relative) for relative in candidates]
        for directory in ("etc/default/grub.d", "etc/initramfs-tools/conf.d",
                          "boot/loader/entries"):
            paths.extend(regular_files(root, directory))
        paths.extend(path for path in efi.rglob("*") if path.is_file() and
                     path.suffix.lower() in (".cfg", ".conf", ".txt", ".nsh"))
        for path in paths:
            if path.is_file():
                edit_config(root, path, mappings)

        prepare_chroot(root, loop, nodes, plan.target, stack)
        os_prober = confined(root, "etc/grub.d/30_os-prober")
        if os_prober.is_file():
            stack.enter_context(bind_mount("/dev/null", os_prober))
        # Some distro GRUB defaults invoke os-prober themselves, before
        # grub-mkconfig consults GRUB_DISABLE_OS_PROBER.
        os_probe_program = confined(root, "usr/bin/os-prober")
        if os_probe_program.is_file():
            stub = confined(root, "usr/bin/true")
            require(stub.is_file() and stub.stat().st_mode & 0o111,
                    "镜像缺少隔离启动扫描所需的 /usr/bin/true")
            stack.enter_context(bind_mount(stub, os_probe_program))
        # The matched-image jobs only operate on a trusted source installation.
        generated = "update-initramfs -u -k all; GRUB_DISABLE_OS_PROBER=true grub-mkconfig -o /boot/grub/grub.cfg"
        run("chroot", root, "/bin/sh", "-ec", generated)
        grub = confined(root, "boot/grub/grub.cfg")
        require(grub.is_file() and grub.stat().st_size > 0, "GRUB 配置未生成")
        boot = confined(root, "boot")
        require(any(boot.glob("vmlinuz-*")) and any(boot.glob("initrd.img-*")),
                "匹配镜像中未找到 Linux 内核和 initramfs")
        old_root = plan.source.parts[root_number]
        new_root = plan.target.parts[root_number]
        grub_text = read_config(grub).lower()
        accepted = {"uuid=" + new_root.uuid, "partuuid=" + new_root.partuuid,
                    "/dev/disk/by-uuid/" + new_root.uuid,
                    "/dev/disk/by-partuuid/" + new_root.partuuid}
        kernel_entries = re.findall(r"(?m)^[ \t]*linux(?:efi|16)?[ \t]+([^\n]+)", grub_text)
        roots = [re.findall(r"(?:^|\s)root=([^\s]+)", line) for line in kernel_entries]
        require(roots and all(len(options) == 1 and options[0].strip("\"'") in accepted
                              for options in roots), "GRUB 启动项未引用匹配后的根分区 UUID")
        for former, current in ((old_root.uuid, new_root.uuid), (old_root.partuuid, new_root.partuuid)):
            require(former == current or former not in grub_text, "GRUB 配置仍引用旧根分区标识")


def apply_match(staged, scratch, plan, root_partition):
    with loop_image(staged, plan.sector) as loop:
        require("No problems found" in run("sgdisk", "-v", loop, capture=True), "原镜像 GPT 校验失败")
        nodes = partition_table(loop, plan, plan.source)
        details = verify_filesystems(nodes, plan.source)
        root_number, fstab = pick_root(nodes, plan.source, scratch, root_partition)
        assignments = fstab_plan(fstab, plan.source, details, root_number)
        commands = [f"--disk-guid={plan.target.disk_id}"]
        for partition in plan.target.parts.values():
            commands.append(f"--partition-guid={partition.number}:{partition.partuuid}")
        run("sgdisk", *commands, loop)
        require("No problems found" in run("sgdisk", "-v", loop, capture=True),
                "重新写入 GPT 后校验失败")
    with loop_image(staged, plan.sector) as loop:
        nodes = partition_table(loop, plan, plan.target)
        for number, part in plan.target.parts.items():
            if part.uuid == plan.source.parts[number].uuid:
                continue
            node = nodes[number]
            if part.family == "ext":
                run("e2fsck", "-p", "-f", node, allowed=(0, 1))
                run("tune2fs", "-U", part.uuid, node)
                run("e2fsck", "-p", "-f", node, allowed=(0, 1))
            elif part.family == "vfat":
                run("fatlabel", "--volume-id", node, part.uuid.replace("-", ""))
            else:
                run("swaplabel", "-U", part.uuid, node)
        verify_filesystems(nodes, plan.target)
        configure_boot(scratch, loop, nodes, plan, matched_ids(plan), root_number, assignments)
        verify_filesystems(nodes, plan.target)


def publish(staged, staged_meta, output):
    meta = Path(str(output) + ".xml")
    owned = []
    try:
        for path in (output, meta):
            with path.open("xb"):
                owned.append(path)
        os.replace(staged, output)
        os.replace(staged_meta, meta)
    except OSError:
        for path in owned:
            path.unlink(missing_ok=True)
        raise


def prepare(original, output, root_partition):
    require(original.suffix.lower() == ".img" and output.suffix.lower() == ".img", "输入和输出文件名须以 .img 结尾")
    require(not os.path.lexists(output) and not os.path.lexists(Path(str(output) + ".xml")),
            "输出镜像或清单已存在")
    plan = read_plan(original)
    with tempfile.TemporaryDirectory(prefix=".diskrescue-match-", dir=output.parent) as work:
        work = Path(work).resolve()
        staged = work / "matched.img"
        root = work / "root"
        root.mkdir()
        if plan.mode == "disk":
            run("cp", "--reflink=auto", "--sparse=always", "--", original, staged)
            require(digest_image(staged, plan) == plan.digest, "原镜像与清单 SHA-256 不符")
        else:
            unpack_image(original, staged, plan)
        apply_match(staged, root, plan, root_partition)
        with staged.open("r+b") as file:
            os.fsync(file.fileno())
        digest = digest_image(staged, plan, plan.target_fingerprint)
        plan.manifest.find("Digest").text = digest
        plan.manifest.find("Mode").text = "disk"
        ranges = plan.manifest.find("Ranges")
        ranges.clear()
        full = ET.SubElement(ranges, "SectorRange")
        ET.SubElement(full, "First").text = "0"
        ET.SubElement(full, "Last").text = str(plan.size // plan.sector - 1)
        field = plan.manifest.find("TargetProfile")
        if field is None:
            field = ET.SubElement(plan.manifest, "TargetProfile")
        field.text = plan.target_fingerprint
        staged_meta = work / "matched.img.xml"
        with staged_meta.open("wb") as file:
            ET.ElementTree(plan.manifest).write(file, encoding="utf-8", xml_declaration=True)
            file.flush()
            os.fsync(file.fileno())
        publish(staged, staged_meta, output)
    print(f"匹配镜像已生成: {output}")
    print("请使用 DiskRescue.exe restore-matched 写入原选定目标盘，再检查目标机器的 UEFI 启动项并试启动。")


def main():
    parser = argparse.ArgumentParser(description="在 Linux 救援环境为指定目标盘制作匹配镜像")
    parser.add_argument("original", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--root-partition", type=int, help="手动选择镜像根分区编号")
    args = parser.parse_args()
    if not sys.platform.startswith("linux") or os.geteuid():
        raise RuntimeError("请在 Linux 救援环境以 root 权限运行本工具")
    if sys.argv[0] != os.environ.get("DISKRESCUE_MATCH_NAMESPACE"):
        env = {**os.environ, "DISKRESCUE_MATCH_NAMESPACE": sys.argv[0]}
        os.execvpe("unshare", ["unshare", "--mount", "--propagation", "private", "--",
                              sys.executable, *sys.argv], env)
    missing = [name for name in COMMANDS if shutil.which(name) is None]
    require(not missing, "缺少救援工具: " + ", ".join(missing))
    prepare(args.original.resolve(), args.output.absolute(), args.root_partition)


if __name__ == "__main__":
    try:
        main()
    except (OSError, RuntimeError, ValueError, ET.ParseError, KeyError, TypeError) as error:
        print(f"匹配失败: {error}", file=sys.stderr)
        sys.exit(1)
