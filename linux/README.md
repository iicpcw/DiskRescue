# DiskRescue Linux 预览版

在 Debian 或 Ubuntu 图形环境中安装下载的包。

```sh
sudo apt install ./diskrescue_0.5.0~preview1_all.deb
diskrescue gui
diskrescue --help
```

也可以从应用菜单打开 DiskRescue。需要管理员权限或交互确认的操作会在系统终端中进行。桌面菜单中可打开 GParted 创建、调整、移动、格式化分区或管理卷标。文件恢复使用 PhotoRec，输出应保存在另一块磁盘。Linux 卷使用设备路径、UUID 和挂载点。独立目录查看支持未挂载的 ext2/3/4，已挂载卷可通过系统文件管理器打开。

支持完整扇区与已用块整盘备份、指定扇区备份和克隆、镜像校验和展开、GPT 分区表备份还原、只读分区搜索、扇区查看、磁盘读取测试和 HTML 报告。已用块模式通过 Partclone 精简 ext2/3/4 和 NTFS 的空闲区，其他分区按完整扇区保存。搜索支持 ext2/3/4、XFS、单设备 Btrfs、NTFS 和 FAT32。

整盘和 GPT 还原需要未挂载目标盘，实际容量和逻辑扇区大小须与镜像一致。物理设备操作请在救援环境中执行。镜像及同名 IMG.XML 应一起保存。还原并匹配采用 `match-profile`、`prepare-match`、`restore-matched` 三步，适用于带 FAT32 EFI 和直接 ext 文件系统的受支持 GPT 布局。

只读检查依赖相应文件系统工具。NTFS 使用 `ntfsfix -n`，检查范围有限。分区管理和文件恢复功能依赖软件包建议安装的 GParted 与 TestDisk。可通过 `diskrescue --help` 查看终端子命令。
