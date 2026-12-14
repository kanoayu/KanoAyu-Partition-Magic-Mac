# KanoAyu Partition Magic - Windows版 技術仕様・移植ガイド (v1.0)

本書は、Mac版 (`Swift / AppKit / SwiftUI`) の各モジュールを Windows版 (`C# / .NET 8 / WPF`) へ移植するための対応表およびWin32実装指針です。

---

## 1. モジュール対応表

| 機能領域 | Mac版 (Swift) | Windows版 (C# / .NET 8) |
| :--- | :--- | :--- |
| 生ディスクI/O | `FileDiskIO` (`pread` / `pwrite` + バウンスバッファ) | `Win32RawDiskIO` (`CreateFileW("\\\\.\\PhysicalDriveN")` + `FSCTL_LOCK_VOLUME` / `FSCTL_DISMOUNT_VOLUME` + セクタアライン読み書き) |
| スライス保護I/O | `SliceDiskIO` | `SliceStream` (親ストリームへの範囲制限ラッパー) |
| ディスク列挙・ネイティブ操作 | `MacDiskutilService` (`diskutil` / `hdiutil`) | `WmiDiskEnumerator` (`Win32_DiskDrive`, `MSFT_Partition`) + Virtual Disk Service / DiskPart互換エンジン |
| MBR / GPT パーティションテーブル | `PartitionTableEngine.swift` (純Swift) | `PartitionTableEngine.cs` (C#へ1:1移植。CRC32 / Mixed-Endian GUID計算共通) |
| NTFS 内蔵エンジン | `NtfsFilesystemEngine.swift` | `NtfsFilesystemEngine.cs` (MFT / `$Bitmap` / USA Fixup / `mkntfs`相当ロジックを1:1移植 + リサイズ時は `DeviceIoControl` 連携) |
| EXT2/3/4 内蔵エンジン | `ExtFilesystemEngine.swift` | `ExtFilesystemEngine.cs` (スーパーブロック / GDT / JBD2 ジャーナル生成 / inode閲覧を1:1移植) |
| FAT32 / ExFAT プレビュー | `FatExfatPreviewer.swift` | `FatExfatPreviewer.cs` (BPB解析・EFI検出・ルートファイル閲覧を1:1移植) |
| 紛失パーティション復元 | `PartitionRecoveryEngine.swift` | `PartitionRecoveryEngine.cs` (バックアップGPT救出 + クイック/ディープスキャン + 末尾NTFSブート逆算) |
| 重複安全移動エンジン | `BlockMoverService.swift` | `BlockMoverService.cs` (左移動=前方コピー、右移動=後方コピー) |
| 保留キュー & 適用制御 | `DiskManagerViewModel.swift` + `OperationExecutor.swift` | `DiskManagerViewModel.cs` + `OperationExecutor.cs` |

---

## 2. Windows Raw Disk I/O 実装上の重要ポイント
1. **セクタ境界アライメント**:
   - Windows の `\\.\PhysicalDriveN` への `ReadFile` / `WriteFile` は論理セクタサイズ（512B または 4096B）の整数倍のオフセット・サイズである必要があります。
   - Mac版の `FileDiskIO` と同様に、非アライン要求に対してはバウンスバッファによる Read-Modify-Write を実装します。
2. **ロックとアンマウント**:
   - 書き込み対象のボリュームハンドルを開き `FSCTL_LOCK_VOLUME` → `FSCTL_DISMOUNT_VOLUME` を実行した上で、`\\.\PhysicalDriveN` へ直接書き込みます。
   - パーティションテーブル書き換え後は `IOCTL_DISK_UPDATE_PROPERTIES` を発行して Windows カーネルに新しいパーティションレイアウトを即時認識させます。
3. **保護対象ドライブの自動判定**:
   - `GetSystemWindowsDirectory` が存在する物理ドライブ番号 (`PhysicalDriveN`) を自動検出し、`ProtectionMode.ProtectedSystem` に設定して誤消去を防止します。

---

## 3. 共有データスキーマ
`.kapm-ptbackup` および実行バッチ計画 JSON の正確な構造は [Shared_Backup_And_Plan_Schema.json](Shared_Backup_And_Plan_Schema.json) を参照してください。
