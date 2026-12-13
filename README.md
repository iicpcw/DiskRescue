# DiskRescue

## 0.6.0 预览版

- F12 用于快速检查系统报告的分区布局。要核对 GPT 主备表，请使用“磁盘工具”或 Linux 的“查看 / 检查”菜单，单独运行只读 GPT 检查。它不会修复分区表，也不能证明文件系统或启动项完好。
- Linux 还原与克隆不预选目标盘。选盘时核对设备、容量和序列号，在终端再次确认实际覆盖范围。清单仅管理员可读时，镜像类型与容量由终端核验。支持磁盘序列计数的系统会复核设备是否已重新连接。
- 原始写入操作会覆盖目标数据。请先在独立介质保存备份，系统盘请使用救援环境操作。

按 **F5** 刷新磁盘，按 **F12** 只读检查当前磁盘的分区范围、重叠、扇区对齐及可获取的分区标识。结果来自系统枚举，不验证原始 GPT 校验和。MBR 扩展分区包含逻辑分区时可能出现正常重叠。选中分区后按 **Ctrl+C** 可复制详情。

[Windows x64 下载](downloads/DiskRescue-0.6.0-preview-win-x64.zip?raw=true) · [Linux DEB 下载](downloads/diskrescue_0.6.0~preview1_all.deb?raw=true) · [SHA-256](downloads/SHA256SUMS-0.6.0.txt)

Linux 版包含图形界面和 `diskrescue` 命令。Debian 系发行版可用 `sudo apt install ./diskrescue_0.6.0~preview1_all.deb` 安装。 [Linux 使用说明](linux/README.md)

DiskRescue 提供 Windows x64 图形版和命令行版。双击 `DiskRescue-GUI.exe` 使用图形界面，或在管理员命令提示符中运行 `DiskRescue.exe`。WinPE 中的命令行版需要 WinPE-NetFX 及其依赖。图形版的磁盘概览和分区操作还需要 Windows PowerShell 和 Storage WMI。基础版 WinPE 可能缺少这些组件。 [微软 WinPE 可选组件](https://learn.microsoft.com/zh-cn/windows-hardware/manufacture/desktop/winpe-add-packages--optional-components-reference?view=windows-11)

## 图形界面

- “4K 对齐”按分区起始字节偏移是否为 4096 的整数倍判定。选中分区可查看偏移。此项只读，不移动分区。
- 在带盘符的联机分区上右键选择“分析空间占用”，双击文件夹进入，勾选“大文件前 100”查看当前目录下所有层级的大文件。扫描只统计文件逻辑大小，跳过重解析点与无法读取的项目。硬链接按路径重复计数。

- 在分区表格或分区图上右键可检查文件系统、复制区域信息和预览备份范围。双击带盘符的联机卷可在资源管理器中打开。只读检查使用系统 CHKDSK，可中途停止。
- “卷标和盘符”可修改联机、可写的 NTFS 或 ReFS 数据卷。系统盘和受保护分区禁用此操作。修改前会显示新旧值，并重新核对卷身份。
- “磁盘工具”可将当前磁盘布局、容量和 LBA 导出为 HTML。对脱机物理盘，还支持只读搜索分区、查看扇区和顺序读取测试。读取测试遇到读错时按逻辑扇区复查，失败记录含 LBA 及 Windows I/O 错误。
- “分区表”支持备份和恢复脱机磁盘的 GPT 主表、备份表和保护性 MBR。请保留 IMG 与同名 IMG.XML。恢复时目标盘的实际字节容量与逻辑扇区大小须完全一致，且分区位置须与盘上数据对应。该镜像仅保存 GPT 元数据。空盘初始化或转换仍支持 GPT 和 MBR。 [UEFI GPT 规范](https://uefi.org/specs/UEFI/2.10/05_GUID_Partition_Table_Format.html)
- 在“镜像工具”中可搜索带清单的整盘 IMG。镜像和脱机磁盘均可快速或逐扇区搜索 NTFS、FAT32、ext2/3/4、XFS 和单设备 Btrfs。双击候选查看起始扇区。候选可能是现有分区或文件系统的备份结构，范围仅供核对。 [XFS 磁盘结构](https://www.kernel.org/pub/linux/utils/fs/xfs/docs/xfs_filesystem_structure.pdf) · [Btrfs 磁盘结构](https://btrfs.readthedocs.io/en/latest/dev/On-disk-format.html)

- 左侧选择物理磁盘，右侧核对序列号、接口、容量、联机状态、分区条和未分配空间。点击分区条或表格即可查看起止 LBA、GUID 和可获取的卷容量信息。
- 指定扇区备份与克隆可在分区图或列表中同时勾选多个分区，也可追加手工 LBA。确认前可查看每个区域的覆盖情况和镜像大小。备份后可在“镜像检查”中查看覆盖摘要，分区外区域需单独选择。
- “镜像检查”可按原盘 LBA 只读查看镜像扇区的十六进制和 ASCII。镜像中缺失的扇区会明确提示，可另行运行 SHA-256 校验。
- “备份磁盘”和“还原镜像”覆盖整盘与指定扇区。已用块备份和生成匹配镜像使用包内的 Linux 救援脚本，图形界面可以采集匹配 ID、校验和写入生成的镜像。
- “创建分区”使用选定的未分配空间，可一起格式化新分区为 NTFS。“调整大小”使用 Windows 报告的容量范围，适用于 Windows 支持调整的 NTFS 和 ReFS 数据分区。“分区表”在空盘上设置 GPT 或 MBR。分区操作对系统盘、启动盘和只读盘禁用。 [微软分区调整文档](https://learn.microsoft.com/powershell/module/storage/resize-partition) · [微软磁盘初始化文档](https://learn.microsoft.com/powershell/module/storage/initialize-disk)
- “文件恢复”可以选单个分区或整个磁盘。按文件系统恢复时，用已安装的 Windows File Recovery 扫描带盘符的 Windows 卷。NTFS 模式会解除默认的扩展名过滤并尝试恢复系统文件和无主数据流的文件。图形界面不要求提供文件名。 [微软文件恢复说明](https://support.microsoft.com/en-us/windows/experience/backup-recovery/windows-file-recovery)
- 扫描分区空闲区或全部扇区时，图形界面使用另行下载的 CGSecurity PhotoRec。将 Windows x64 版完整解压到程序同级的 `PhotoRec` 文件夹，或按提示选择其中的 `photorec_win.exe`。扫描前会把选定分区或磁盘从脱机源盘读到另一块物理盘。保存盘需要能容纳该读取镜像和恢复文件。分区空闲区支持识别到的 ext、FAT 和 NTFS。整盘扫描包含无盘符分区与未分配区，可能输出仍存在的文件。 [PhotoRec 官方下载](https://www.cgsecurity.org/wiki/TestDisk_Download) · [PhotoRec 恢复说明](https://www.cgsecurity.org/testdisk_doc/photorec.html)
- PhotoRec 按文件特征恢复，原文件名和目录不一定保留。覆盖、TRIM、加密和严重碎片化都可能影响成功率。扫描可停止，已写出的结果保留。扫描成功后可直接打开恢复目录。 [PhotoRec 恢复说明](https://www.cgsecurity.org/testdisk_doc/photorec.html)

## 开始试用

1. 从与系统盘分开的 WinPE 介质启动。先完全关闭源系统。备份文件放在第三块保持联机的磁盘，使用能容纳大文件的文件系统，例如 NTFS。整盘镜像不压缩，空间需求约等于源盘容量。
2. 运行 `DiskRescue.exe list`。在 DiskPart 中依次执行 `list disk`、`select disk N`、`detail disk`。核对磁盘编号、容量和型号后执行 `offline disk`，再退出 DiskPart。备份时让源盘脱机，还原时让目标盘脱机，直接克隆时两盘都须脱机。若驱动拒绝脱机或原始读写，程序会停止。 [微软 DiskPart 脱机文档](https://learn.microsoft.com/zh-cn/windows-server/administration/windows-commands/offline-disk)
3. 首次用一块可清空的测试盘。还原与直接克隆会显示目标盘信息，需在交互终端输入 `ERASE N` 才能开始写入。写盘中断后，目标盘可能只写入了一部分，须重新进行还原。

| 操作 | 示例 |
| --- | --- |
| 探测脱机盘 | `DiskRescue.exe probe 1` |
| 备份整盘 | `DiskRescue.exe backup 1 E:\linux-disk.img` |
| 查看来源、探测和固件记录 | `DiskRescue.exe inspect E:\linux-disk.img` |
| 校验镜像 | `DiskRescue.exe verify E:\linux-disk.img` |
| 只还原整盘（完整扇区或已用块） | `DiskRescue.exe restore E:\linux-disk.img 2` |
| 还原并匹配，采集目标盘标识 | `DiskRescue.exe restore-match E:\linux-disk.img 2` |
| 还原并匹配，写回已准备的镜像 | `DiskRescue.exe restore-matched E:\linux-disk-matched.img 2` |
| 备份指定扇区 | `DiskRescue.exe backup-sectors 1 E:\LBA.img 0,34-40,100` |
| 备份 GPT 分区表 | `DiskRescue.exe backup-gpt 1 E:\GPT.img` |
| 恢复 GPT 分区表 | `DiskRescue.exe restore-gpt E:\GPT.img 1` |
| 还原指定扇区 | `DiskRescue.exe restore-sectors E:\LBA.img 2` |
| 直接克隆指定扇区 | `DiskRescue.exe clone-sectors 1 2 0,34-40,100` |
| 文件级自检 | `DiskRescue.exe self-test` |

LBA 从 0 开始，范围包含两端。扇区还原与克隆写回同一个 LBA，要求目标逻辑扇区大小相同且范围在目标盘内。扇区操作应按所选范围理解，例如只复制 GPT 的几个扇区无法重建整个系统盘。

两种整盘还原均要求目标盘与源盘的字节容量和逻辑扇区大小完全相同。两个标称容量相同的型号也可能有不同的实际扇区数。还原前先校验全镜像，写入后刷新并回读。将 `.img` 和同名 `.img.xml` 一起保存。带 `.incomplete` 后缀的文件属于未完成操作。自动探测根据分区类型和文件系统签名报告 Windows、Linux 或混合特征，特征不足时报告未知。

## 两种备份模式

- **完整扇区。** 在 WinPE 中运行 `backup`，或在 Linux 救援环境用 `DiskRescue-Used.py backup --full`。按原始扇区保存并复读源盘，包括空闲区，1 TB 磁盘的镜像约为 1 TB。
- **已用块。** 在 Linux 救援环境中运行 `DiskRescue-Used.py`。根据受支持文件系统的分配信息跳过空闲块，保留文件系统分配的元数据和磁盘引导结构。无法安全判断的分区按原始扇区保留。1 TB 磁盘中若实际用块约 100 GB，且其余主要是可识别的空闲块，镜像大小接近 100 GB 加上其他保留区。WinPE 的 EXE 可校验及还原这类镜像，省略区段会清零并回读检查。

在带 Python 3、util-linux 和 Partclone 的 Linux 救援环境中，确认源盘是整块磁盘，且它的分区均未挂载或用作 swap。将镜像写到独立存储。 [Partclone 使用文档](https://partclone.org/usage/partclone.php)

```bash
sudo python3 DiskRescue-Used.py backup /dev/sdX /mnt/backup/linux-disk-used.img
```

当前使用 Partclone 的 ext2/3/4 与 NTFS 分配映射。EFI 分区、盘首盘末、分区间区域和无法识别的文件系统整段保存。输出由所选原始扇区依次拼接，使用同名清单跟踪磁盘位置。需要在其他工具中使用传统平铺 IMG 时，可在 Linux 中展开。

```bash
python3 DiskRescue-Used.py expand linux-disk-used.img linux-disk-raw.img
```

也可以在 Linux 救援环境还原未绑定目标的完整扇区或已用块镜像。核对目标是可覆盖的整块磁盘，并且所有目标分区处于非活动状态。此命令会先验镜像，核对容量，再要求交互确认。

```bash
sudo python3 DiskRescue-Used.py restore linux-disk-used.img /dev/sdY
```

## UUID、换盘与启动

- **用新盘替换旧盘。** 整盘还原同时恢复 GPT 磁盘 GUID、GPT 分区 PARTUUID、文件系统 UUID、EFI 分区、引导配置和文件属性。因此，原来按 `UUID=` 或 `PARTUUID=` 查找分区的配置，通常仍能找到正确分区。第一次启动目标系统前断开原盘，避免两个同标识的副本同时参与启动或挂载。 [fstab 手册](https://www.man7.org/linux/man-pages/man5/fstab.5.html) · [GNU GRUB 手册](https://www.gnu.org/software/grub/manual/grub/grub.html)
- **系统依赖旧盘硬件 ID。** 新盘有自己的厂商序列号。如果系统使用了包含旧序列号的 `/dev/disk/by-id/…` 等硬件路径，需在目标系统中更新这些引用。 [微软磁盘设备标识文档](https://learn.microsoft.com/en-us/windows-hardware/drivers/storage/device-unique-identifiers--duids--for-storage-devices)
- **需要保留目标盘原有逻辑 ID。** 使用“还原并匹配”。先在 EXE 用 `restore-match` 校验源镜像并采集目标盘 ID，生成 `.match`，这一阶段不写目标盘。然后在 Linux 救援环境用 `DiskRescue-Match.py` 处理镜像副本，更新支持的 Linux 启动和挂载引用。最后在 WinPE 用 `restore-matched`，它会核对当前目标盘 ID 和原有布局，再写入并回读。目标盘须已有能对应的 GPT 分区和文件系统，空白盘用普通还原。写入后采用源镜像的分区位置和容量，以及采集到的目标盘逻辑 ID。这条路径限定为 UEFI/GPT 上的兼容 Linux，包含 FAT32 EFI、ext 和受支持的 swap。Windows、双系统、LUKS 和 LVM 等布局使用普通整盘还原。 [GNU GRUB 手册](https://www.gnu.org/software/grub/manual/grub/grub.html)
- **回读通过后仍无法启动。** 先按原系统的启动模式进入 UEFI 或传统 BIOS。UEFI 启动项保存在主板固件，`inspect` 可查看备份时尝试采集的当前主机固件记录。启动项缺失时，在固件菜单中选择镜像内原有的 EFI 引导文件，或用适用的救援环境重新登记。若已进入 GRUB 但找不到根分区，再检查 UUID、硬件路径、加密卷及存储驱动。Windows 如启用 BitLocker，另行保存恢复密钥。 [UEFI 启动管理器规范](https://uefi.org/specs/UEFI/2.10/03_Boot_Manager.html) · [微软 BitLocker 恢复文档](https://learn.microsoft.com/zh-cn/windows/security/operating-system-security/data-protection/bitlocker/recovery-overview)

“还原并匹配”会重写部分系统配置并重新生成引导文件。这些文件的内容与部分时间戳会变化。需要按备份时的原样恢复时，选“只还原”。

### 补录启动项

Linux 可从 UEFI 模式救援环境用 `efibootmgr -v` 查看现有条目，再以镜像 EFI 分区里实际存在的引导文件重新登记。Windows 的 BCD 或 EFI 启动文件需要重建时，可在 WinPE 核对还原后的 Windows 分区与 EFI 分区盘符，再按微软文档运行 BCDBoot。 [efibootmgr 手册](https://man.archlinux.org/man/efibootmgr.8.en) · [微软 BCDBoot 文档](https://learn.microsoft.com/zh-cn/windows-hardware/manufacture/desktop/bcdboot-command-line-options-techref-di)

生成匹配镜像时，将原始 IMG、XML 和 MATCH 三个文件放在一起。Linux 救援环境须提供 Python 3.8 或更新版本、util-linux、GNU coreutils、gdisk、e2fsprogs 和 dosfstools。脚本只处理镜像副本，适用于可信的源系统镜像，需运行其中的 GRUB 与 initramfs 更新脚本。

```bash
sudo python3 DiskRescue-Match.py linux-disk.img linux-disk-matched.img
```

如有多个候选根分区，可传入 `--root-partition N`。匹配后的镜像按完整扇区格式输出。还原前请确认固件里的启动项指向目标盘镜像内实际存在的 EFI 引导文件。

## 验证范围

Windows 上已通过临时文件自检，包括 512 字节和 4096 字节逻辑扇区、完整扇区与已用块模式、整盘与离散扇区的恢复、直接克隆、GPT 与 UUID 采集、镜像损坏与回读错误检测。也验证了 Python 生成镜像与 Windows EXE 的格式兼容性。QEMU 中的测试磁盘完成了传统 BIOS 引导扇区执行和 UEFI/GPT EFI 应用启动测试。

QEMU 中的 Linux 救援环境已完成真实 ext4 与 NTFS 已用块备份、恢复和回读测试。测试镜像约 34 MB，源虚拟盘约 134 MB；恢复保留了 GPT、文件系统标识、文件内容、ext4 权限与所有权、ACL、扩展属性、时间戳、硬链接和符号链接，以及 NTFS 硬链接与备用数据流。同一虚拟盘的完整扇区备份及还原通过了逐字节对比。

Ubuntu 22.04.5 Minimal x64 已通过目标标识匹配、GRUB 与 initramfs 重建和 UEFI 启动。移除原盘、使用全新的 UEFI 变量启动后，系统用新的 PARTUUID 挂载根分区并进入登录界面。这项测试使用 Linux 写入和独立回读。

Windows 10 Enterprise 22H2 的 32 GiB 测试盘分别通过完整扇区和已用块备份、恢复与回读，并核对了 GPT、NTFS 标识和 Windows 内核文件。已用块恢复盘独立启动时，UEFI 成功调用 Windows 引导程序。该测试源尚在完成首次开机设置，恢复后登录 Windows 桌面仍待验证。

上面的桌面版验证使用隔离的 x64 虚拟机。真实硬盘与 WinPE 下的实际启动恢复仍需验证。

## 从源代码构建

在 Windows 的 PowerShell 中运行 `.\Build.ps1`。程序和救援脚本会输出到 `dist` 目录，构建步骤也会运行命令行自检。

