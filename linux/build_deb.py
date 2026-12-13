#!/usr/bin/env python3
"""Build the architecture-independent Debian binary package."""

import argparse
import gzip
import hashlib
import io
from pathlib import Path
import tarfile


VERSION = "0.6.0~preview1"
HERE = Path(__file__).resolve().parent
CONTROL = f"""Package: diskrescue
Version: {VERSION}
Section: utils
Priority: optional
Architecture: all
Maintainer: DiskRescue maintainers <iicpcw@users.noreply.github.com>
Depends: python3 (>= 3.9), python3-tk, util-linux, fdisk, mount, partclone, gdisk, e2fsprogs, dosfstools
Recommends: gparted, testdisk, x-terminal-emulator, sudo, xdg-utils, ntfs-3g, xfsprogs, btrfs-progs, exfatprogs
Homepage: https://github.com/iicpcw/DiskRescue
Description: Disk imaging and partition diagnostics for Linux rescue environments
 Provides a desktop interface and terminal commands for verified disk imaging,
 sector cloning, GPT backup and restore, and filesystem and partition inspection.
"""


def archive(files):
    stream = io.BytesIO()
    with tarfile.open(fileobj=stream, mode="w", format=tarfile.USTAR_FORMAT) as tar:
        directories = {Path(path).parent for path in files}
        directories |= {ancestor for path in directories for ancestor in path.parents}
        for folder in sorted(directories, key=lambda path: (len(path.parts), path.as_posix())):
            info = tarfile.TarInfo("./" + folder.as_posix() if folder.parts else ".")
            info.type, info.mode = tarfile.DIRTYPE, 0o755
            info.uname = info.gname = "root"
            tar.addfile(info)
        for path, (data, mode) in sorted(files.items()):
            info = tarfile.TarInfo("./" + path)
            info.size, info.mode = len(data), mode
            info.uname = info.gname = "root"
            tar.addfile(info, io.BytesIO(data))
    return gzip.compress(stream.getvalue(), mtime=0)


def member(name, data):
    header = f"{name + '/':16}{0:<12}{0:<6}{0:<6}{'100644':<8}{len(data):<10}`\n"
    return header.encode("ascii") + data + (b"\n" if len(data) % 2 else b"")


def source(path):
    return path.read_text(encoding="utf-8-sig").encode("utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("directory", nargs="?", type=Path, default=HERE / "dist")
    args = parser.parse_args()
    files = {
        "usr/bin/diskrescue": (
            b"#!/bin/sh\nexec /usr/bin/python3 -IB /usr/lib/diskrescue/entrypoint.py \"$@\"\n", 0o755),
        "usr/lib/diskrescue/entrypoint.py": (b"""import sys
sys.path.insert(0, "/usr/lib/diskrescue")
from diskrescue_linux import main
raise SystemExit(main())
""", 0o644),
        "usr/lib/diskrescue/diskrescue_linux.py": (source(HERE / "diskrescue_linux.py"), 0o644),
        "usr/lib/diskrescue/space_usage.py": (source(HERE / "space_usage.py"), 0o644),
        "usr/lib/diskrescue/diskrescue_gui.py": (source(HERE / "diskrescue_gui.py"), 0o644),
        "usr/lib/diskrescue/diskrescue_used.py": (source(HERE.parent / "DiskRescue-Used.py"), 0o644),
        "usr/lib/diskrescue/diskrescue_match.py": (source(HERE.parent / "DiskRescue-Match.py"), 0o644),
        "usr/share/doc/diskrescue/README.md": (source(HERE / "README.md"), 0o644),
        "usr/share/applications/diskrescue.desktop": (b"""[Desktop Entry]
Type=Application
Name=DiskRescue
Comment=Disk imaging and partition diagnostics
Exec=diskrescue gui
Icon=drive-harddisk
Terminal=false
Categories=System;Utility;
""", 0o644),
    }
    checksums = "".join(
        f"{hashlib.md5(data, usedforsecurity=False).hexdigest()}  {path}\n"
        for path, (data, _) in sorted(files.items()))
    control = {"control": (CONTROL.encode("utf-8"), 0o644),
               "md5sums": (checksums.encode("ascii"), 0o644)}
    args.directory.mkdir(parents=True, exist_ok=True)
    output = args.directory / f"diskrescue_{VERSION}_all.deb"
    package = b"!<arch>\n" + member("debian-binary", b"2.0\n")
    package += member("control.tar.gz", archive(control)) + member("data.tar.gz", archive(files))
    output.write_bytes(package)
    print(output)
    print(hashlib.sha256(package).hexdigest())


if __name__ == "__main__":
    main()
