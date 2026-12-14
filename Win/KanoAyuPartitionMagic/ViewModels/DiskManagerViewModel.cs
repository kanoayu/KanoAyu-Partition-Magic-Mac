using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using KanoAyuPartitionMagic.Engine;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.Services;

namespace KanoAyuPartitionMagic.ViewModels;

public sealed class DiskManagerViewModel : INotifyPropertyChanged
{
    private readonly AppSettings _settings;
    private DiskDevice? _selectedDisk;
    private string? _selectedPartitionId;
    private bool _isScanningDisks;
    private bool _isApplying;
    private string? _bannerError;
    private string? _bannerInfo;

    public event PropertyChangedEventHandler? PropertyChanged;

    public ObservableCollection<DiskDevice> Disks { get; } = [];
    public ObservableCollection<PartitionItem> SelectedProjectedSegments { get; } = [];
    public ObservableCollection<PendingDiskOperation> PendingOperations { get; } = [];
    public ObservableCollection<ExecutionLogEntry> ExecutionLogs { get; } = [];

    public bool IsElevated => Win32PrivilegeHelper.IsElevated();
    public string PrivilegeBadgeText => IsElevated ? "管理者権限: 有効 (Raw I/O 対応)" : "標準権限 (適用時にUAC昇格)";
    public bool HasPendingChanges => PendingOperations.Count > 0;
    public int PendingCount => PendingOperations.Count;
    public string ApplyButtonText => $"適用 ({PendingOperations.Count})";

    public DiskDevice? SelectedDisk
    {
        get => _selectedDisk;
        set
        {
            if (ReferenceEquals(_selectedDisk, value))
            {
                return;
            }

            _selectedDisk = value;
            _selectedPartitionId = null;
            NotifyChanged();
            RebuildProjectedSegments();
            NotifySelectionFlags();
        }
    }

    public string? SelectedPartitionId
    {
        get => _selectedPartitionId;
        set
        {
            if (_selectedPartitionId == value)
            {
                return;
            }

            _selectedPartitionId = value;
            NotifyChanged();
            NotifySelectionFlags();
        }
    }

    public PartitionItem? SelectedPartition =>
        string.IsNullOrEmpty(_selectedPartitionId)
            ? null
            : SelectedProjectedSegments.FirstOrDefault(s => s.Id == _selectedPartitionId);

    public bool IsScanningDisks
    {
        get => _isScanningDisks;
        set { _isScanningDisks = value; NotifyChanged(); }
    }

    public bool IsApplying
    {
        get => _isApplying;
        set { _isApplying = value; NotifyChanged(); NotifyChanged(nameof(CanApplyNow)); }
    }

    public bool CanApplyNow => HasPendingChanges && !IsApplying;

    public string? BannerError
    {
        get => _bannerError;
        set { _bannerError = value; NotifyChanged(); NotifyChanged(nameof(HasBannerError)); }
    }

    public string? BannerInfo
    {
        get => _bannerInfo;
        set { _bannerInfo = value; NotifyChanged(); NotifyChanged(nameof(HasBannerInfo)); }
    }

    public bool HasBannerError => !string.IsNullOrWhiteSpace(_bannerError);
    public bool HasBannerInfo => !string.IsNullOrWhiteSpace(_bannerInfo);

    public bool CanCreatePartition => SelectedDisk?.IsWritable == true && SelectedPartition?.IsUnallocated == true;
    public bool CanModifyPartition => SelectedDisk?.IsWritable == true && SelectedPartition != null && !SelectedPartition.IsUnallocated;
    public bool CanBrowseSelected => SelectedPartition?.Filesystem.CanBrowseInApp() == true;
    public bool CanOpenRecovery => SelectedDisk != null;

    public DiskManagerViewModel()
    {
        _settings = SettingsService.Load();
        PendingOperations.CollectionChanged += (_, _) =>
        {
            NotifyChanged(nameof(HasPendingChanges));
            NotifyChanged(nameof(PendingCount));
            NotifyChanged(nameof(ApplyButtonText));
            NotifyChanged(nameof(CanApplyNow));
            RebuildProjectedSegments();
        };
    }

    public async Task RefreshAllDisksAsync()
    {
        IsScanningDisks = true;
        string? prevDiskId = _selectedDisk?.Id;

        List<DiskDevice> physical = await WmiDiskEnumerator.EnumerateDisksAsync(_settings);
        List<DiskDevice> merged = [.. physical];

        foreach (string imgPath in _settings.RecentImagePaths.ToList())
        {
            if (!File.Exists(imgPath))
            {
                continue;
            }

            try
            {
                DiskDevice imgDisk = await Task.Run(() => WmiDiskEnumerator.InspectDiskImage(imgPath));
                merged.Add(imgDisk);
            }
            catch
            {
                // Ignore inaccessible virtual disk images.
            }
        }

        Disks.Clear();
        foreach (DiskDevice disk in merged)
        {
            Disks.Add(disk);
        }

        DiskDevice? target = merged.FirstOrDefault(d => d.Id == prevDiskId)
            ?? merged.FirstOrDefault(d => d.IsWritable)
            ?? merged.FirstOrDefault();

        _selectedDisk = target;
        NotifyChanged(nameof(SelectedDisk));
        RebuildProjectedSegments();
        NotifySelectionFlags();
        IsScanningDisks = false;
    }

    public async Task OpenImagePathAsync(string path)
    {
        if (!_settings.RecentImagePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
        {
            _settings.RecentImagePaths.Add(path);
            SettingsService.Save(_settings);
        }

        await RefreshAllDisksAsync();
        DiskDevice? found = Disks.FirstOrDefault(d => d.Id.Equals($"img:{path}", StringComparison.OrdinalIgnoreCase));
        if (found != null)
        {
            SelectedDisk = found;
        }

        BannerError = null;
        BannerInfo = $"仮想ディスク「{Path.GetFileName(path)}」を読み込みました。";
    }

    public async Task CreateVirtualDiskAsync(string path, int sizeMiB, TableScheme scheme)
    {
        try
        {
            ulong bytes = (ulong)sizeMiB * 1024 * 1024;
            DiskDevice disk = await Task.Run(() => WmiDiskEnumerator.CreateVirtualImage(path, bytes, scheme));

            if (!_settings.RecentImagePaths.Contains(path, StringComparer.OrdinalIgnoreCase))
            {
                _settings.RecentImagePaths.Add(path);
                SettingsService.Save(_settings);
            }

            await RefreshAllDisksAsync();
            DiskDevice? loaded = Disks.FirstOrDefault(d => d.Id == disk.Id);
            if (loaded != null)
            {
                SelectedDisk = loaded;
            }

            BannerError = null;
            BannerInfo = $"仮想ディスク ({sizeMiB} MiB / {scheme.ToRawName()}) を作成しました。";
        }
        catch (Exception ex)
        {
            BannerError = ex.Message;
        }
    }

    public async Task RunTestLabCorruptionAsync(CorruptScenario scenario)
    {
        if (SelectedDisk == null || !SelectedDisk.CanCorruptInTestLab)
        {
            BannerError = "安全のため、障害シミュレーションは仮想ディスクイメージ (.img / .vhd) 専用です。";
            return;
        }

        DiskDevice disk = SelectedDisk;
        try
        {
            await Task.Run(() =>
            {
                using Win32RawDiskIO io = new(disk.RawDevicePath, AccessMode.ReadWrite, disk.TotalSizeBytes, disk.LogicalBlockSize);
                ulong blk = disk.LogicalBlockSize;
                byte[] zeroHead = new byte[34 * blk];
                io.WriteBytes(0, zeroHead);

                if (scenario == CorruptScenario.WipeBothGptAndNtfsBoot)
                {
                    ulong tailOffset = disk.TotalSizeBytes - 34 * blk;
                    io.WriteBytes(tailOffset, zeroHead);

                    foreach (PartitionItem part in disk.Partitions.Where(p => p.Filesystem == FilesystemKind.Ntfs))
                    {
                        io.WriteBytes(part.StartOffsetBytes, new byte[blk]);
                    }
                }

                io.Flush();
            });

            RemovePendingForDisk(disk.Id);
            await RefreshAllDisksAsync();
            BannerError = null;
            BannerInfo = "障害テストを実行しました。「パーティション復元」ウィザードで復旧をお試しください。";
        }
        catch (Exception ex)
        {
            BannerError = ex.Message;
        }
    }

    public async Task ToggleManualLockAsync()
    {
        if (SelectedDisk == null || SelectedDisk.TargetKind != DiskTargetKind.PhysicalDisk || SelectedDisk.IsSystemProtected)
        {
            return;
        }

        string id = SelectedDisk.Id;
        if (_settings.ManuallyLockedDiskIds.Contains(id, StringComparer.OrdinalIgnoreCase))
        {
            _settings.ManuallyLockedDiskIds.RemoveAll(x => x.Equals(id, StringComparison.OrdinalIgnoreCase));
            BannerInfo = $"{SelectedDisk.MediaName} の手動保護ロックを解除しました。";
        }
        else
        {
            _settings.ManuallyLockedDiskIds.Add(id);
            RemovePendingForDisk(id);
            BannerInfo = $"{SelectedDisk.MediaName} に手動保護ロックを設定しました（誤消去防止）。";
        }

        SettingsService.Save(_settings);
        await RefreshAllDisksAsync();
    }

    public async Task BackupTableAsync(string destPath)
    {
        if (SelectedDisk == null)
        {
            return;
        }

        DiskDevice disk = SelectedDisk;
        try
        {
            await Task.Run(() =>
            {
                using Win32RawDiskIO io = new(disk.RawDevicePath, AccessMode.ReadOnly, disk.TotalSizeBytes, disk.LogicalBlockSize);
                PtBackupArchive archive = PartitionTableEngine.ExportBackup(io, disk.Id);
                string json = JsonSerializer.Serialize(archive, KapmJsonOptions.Indented);
                File.WriteAllText(destPath, json);
            });

            BannerError = null;
            BannerInfo = $"パーティションテーブルをバックアップしました: {Path.GetFileName(destPath)}";
        }
        catch (Exception ex)
        {
            BannerError = ex.Message;
        }
    }

    public async Task RestoreTableFromBackupAsync(string backupFilePath)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null)
        {
            return;
        }

        try
        {
            await Task.Run(() =>
            {
                string json = File.ReadAllText(backupFilePath);
                PtBackupArchive archive = JsonSerializer.Deserialize<PtBackupArchive>(json, KapmJsonOptions.Compact)
                    ?? throw new InvalidDataException("バックアップファイルを読み込めませんでした。");

                using Win32VolumeLockSession? lockSession = (disk.TargetKind == DiskTargetKind.PhysicalDisk && disk.DiskNumber.HasValue)
                    ? Win32VolumeLockSession.LockDiskVolumes(disk.DiskNumber.Value)
                    : null;

                using Win32RawDiskIO io = new(disk.RawDevicePath, AccessMode.ReadWrite, disk.TotalSizeBytes, disk.LogicalBlockSize);
                PartitionTableEngine.RestoreBackup(io, archive);
                if (disk.TargetKind == DiskTargetKind.PhysicalDisk)
                {
                    io.UpdateDiskProperties();
                }
            });

            RemovePendingForDisk(disk.Id);
            await RefreshAllDisksAsync();
            BannerError = null;
            BannerInfo = $"バックアップ「{Path.GetFileName(backupFilePath)}」からパーティションテーブルを復元しました。";
        }
        catch (Exception ex)
        {
            BannerError = ex.Message;
        }
    }

    public List<PartitionItem> ProjectSegments(DiskDevice disk)
    {
        List<PartitionItem> working = disk.Partitions.Select(p => p.Clone()).ToList();
        IEnumerable<PendingDiskOperation> diskOps = PendingOperations.Where(o => o.DiskId == disk.Id);

        foreach (PendingDiskOperation op in diskOps)
        {
            working = ApplyVirtualOp(op, working);
        }

        return FillUnallocatedGaps(working, disk);
    }

    public void QueueInitTable(TableScheme scheme)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null)
        {
            return;
        }

        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = OperationKind.InitTable,
            SummaryText = $"{disk.MediaName} を {scheme.ToRawName()} 形式で初期化",
            NewTableScheme = scheme
        });
    }

    public void QueueCreatePartition(
        PartitionItem gap,
        string label,
        FilesystemKind filesystem,
        ulong startOffsetBytes,
        ulong sizeBytes)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null)
        {
            return;
        }

        string safeLabel = string.IsNullOrWhiteSpace(label) ? filesystem.ToRawName() : label.Trim();
        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = OperationKind.CreatePartition,
            SummaryText = $"新規作成: {safeLabel} ({filesystem.ToRawName()} / {ByteFormatter.Format(sizeBytes)})",
            TargetPartitionId = gap.Id,
            NewStartBytes = startOffsetBytes,
            NewSizeBytes = sizeBytes,
            NewLabel = safeLabel,
            NewFilesystem = filesystem
        });
    }

    public void QueueDeletePartition(PartitionItem part)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null || part.IsUnallocated)
        {
            return;
        }

        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = OperationKind.DeletePartition,
            SummaryText = $"削除: {part.Label} ({ByteFormatter.Format(part.SizeBytes)})",
            TargetPartitionId = part.Id,
            TargetSliceId = part.SliceId,
            TargetStartBytes = part.StartOffsetBytes,
            TargetSizeBytes = part.SizeBytes
        });

        SelectedPartitionId = null;
    }

    public void QueueFormatPartition(PartitionItem part, FilesystemKind fs, string label)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null || part.IsUnallocated)
        {
            return;
        }

        string safeLabel = string.IsNullOrWhiteSpace(label) ? fs.ToRawName() : label.Trim();
        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = OperationKind.FormatPartition,
            SummaryText = $"フォーマット: {part.Label} → {fs.ToRawName()} ({safeLabel})",
            TargetPartitionId = part.Id,
            TargetSliceId = part.SliceId,
            TargetStartBytes = part.StartOffsetBytes,
            TargetSizeBytes = part.SizeBytes,
            NewLabel = safeLabel,
            NewFilesystem = fs
        });
    }

    public void QueueRenameLabel(PartitionItem part, string newLabel)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null || part.IsUnallocated)
        {
            return;
        }

        string safeLabel = newLabel.Trim();
        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = OperationKind.RenameLabel,
            SummaryText = $"ラベル変更: {part.Label} → {safeLabel}",
            TargetPartitionId = part.Id,
            TargetSliceId = part.SliceId,
            TargetStartBytes = part.StartOffsetBytes,
            TargetSizeBytes = part.SizeBytes,
            NewLabel = safeLabel
        });
    }

    public void QueueMoveOrResize(PartitionItem part, ulong newStartBytes, ulong newSizeBytes)
    {
        DiskDevice? disk = WritableSelectedDisk();
        if (disk == null || part.IsUnallocated)
        {
            return;
        }

        bool isMoveOnly = (newSizeBytes == part.SizeBytes) && (newStartBytes != part.StartOffsetBytes);
        OperationKind kind = isMoveOnly ? OperationKind.MovePartition : OperationKind.ResizePartition;
        string verb = isMoveOnly ? "移動" : "サイズ変更/移動";

        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = kind,
            SummaryText = $"{verb}: {part.Label} ({ByteFormatter.Format(newSizeBytes)})",
            TargetPartitionId = part.Id,
            TargetSliceId = part.SliceId,
            TargetStartBytes = part.StartOffsetBytes,
            TargetSizeBytes = part.SizeBytes,
            NewStartBytes = newStartBytes,
            NewSizeBytes = newSizeBytes,
            NewFilesystem = part.Filesystem
        });
    }

    public void QueueRecovery(DiskDevice disk, IEnumerable<RecoveredCandidate> candidates, TableScheme scheme)
    {
        if (!disk.IsWritable)
        {
            BannerError = "安全保護ロック: 保護中のドライブへの変更はブロックされました。";
            return;
        }

        List<RecoveryPartitionSpec> specs = candidates
            .Where(c => c.IsSelected)
            .Select(c => new RecoveryPartitionSpec
            {
                Label = c.Label,
                Filesystem = c.Filesystem,
                StartOffsetBytes = c.StartOffsetBytes,
                SizeBytes = c.SizeBytes,
                TypeGuid = c.TypeGuid,
                MbrTypeCode = c.MbrTypeCode
            })
            .ToList();

        PendingOperations.Add(new PendingDiskOperation
        {
            DiskId = disk.Id,
            TargetKind = disk.TargetKind,
            RawDevicePath = disk.RawDevicePath,
            BsdDiskName = disk.Id,
            LogicalBlockSize = disk.LogicalBlockSize,
            TotalDiskBytes = disk.TotalSizeBytes,
            Kind = OperationKind.RecoverTable,
            SummaryText = $"パーティション復元 ({scheme.ToRawName()} / {specs.Count} 区画)",
            NewTableScheme = scheme,
            RecoveredSpecs = specs
        });
    }

    public void UndoLastOperation()
    {
        if (PendingOperations.Count > 0)
        {
            PendingOperations.RemoveAt(PendingOperations.Count - 1);
        }
    }

    public void ClearPendingOperations()
    {
        PendingOperations.Clear();
    }

    public async Task ApplyAllPendingAsync(BackupOption backupOption)
    {
        if (PendingOperations.Count == 0)
        {
            return;
        }

        IsApplying = true;
        ExecutionLogs.Clear();
        BannerError = null;

        List<IGrouping<string, PendingDiskOperation>> grouped = PendingOperations.GroupBy(o => o.DiskId).ToList();
        HashSet<string> succeededDiskIds = [];

        foreach (IGrouping<string, PendingDiskOperation> group in grouped)
        {
            List<PendingDiskOperation> ops = [.. group];
            PendingDiskOperation first = ops[0];

            DiskDevice? currentDisk = Disks.FirstOrDefault(d => d.Id == group.Key);
            if (currentDisk != null && !currentDisk.IsWritable)
            {
                AppendLog("安全保護ロック: 保護中のドライブへの変更はブロックされました。", LogLevel.Error);
                continue;
            }

            string? backupPath = backupOption == BackupOption.SaveBeforeApply
                ? BuildDefaultBackupPath(first.BsdDiskName)
                : null;

            ExecutionBatchPlan plan = new()
            {
                SchemaVersion = "1.0",
                CreatedAtIso = DateTimeOffset.UtcNow.ToString("O"),
                DiskId = group.Key,
                TargetKind = first.TargetKind,
                RawDevicePath = first.RawDevicePath,
                BsdDiskName = first.BsdDiskName,
                TotalDiskBytes = first.TotalDiskBytes,
                LogicalBlockSize = first.LogicalBlockSize,
                BackupFilePath = backupPath,
                Operations = ops
            };

            try
            {
                await OperationExecutor.ExecuteBatchAsync(plan, msg =>
                {
                    Application.Current?.Dispatcher.Invoke(() => AppendLog(msg, LogLevel.Info));
                });

                succeededDiskIds.Add(group.Key);
            }
            catch (Exception ex)
            {
                AppendLog($"適用失敗 ({first.BsdDiskName}): {ex.Message}", LogLevel.Error);
                BannerError = ex.Message;
            }
        }

        for (int i = PendingOperations.Count - 1; i >= 0; i--)
        {
            if (succeededDiskIds.Contains(PendingOperations[i].DiskId))
            {
                PendingOperations.RemoveAt(i);
            }
        }

        await RefreshAllDisksAsync();
        if (string.IsNullOrEmpty(BannerError))
        {
            BannerInfo = "保留していたすべての変更をディスクへ安全に適用しました。";
        }

        IsApplying = false;
    }

    public void AppendLog(string message, LogLevel level)
    {
        ExecutionLogs.Add(new ExecutionLogEntry
        {
            Timestamp = DateTimeOffset.Now,
            Message = message,
            Level = level
        });
    }

    private DiskDevice? WritableSelectedDisk()
    {
        if (SelectedDisk == null)
        {
            BannerError = "左側のリストから操作対象のディスクを選択してください。";
            return null;
        }

        if (!SelectedDisk.IsWritable)
        {
            BannerError = "安全保護ロック: このドライブは保護されているため変更操作はできません。";
            return null;
        }

        return SelectedDisk;
    }

    private void RemovePendingForDisk(string diskId)
    {
        for (int i = PendingOperations.Count - 1; i >= 0; i--)
        {
            if (PendingOperations[i].DiskId == diskId)
            {
                PendingOperations.RemoveAt(i);
            }
        }
    }

    private string BuildDefaultBackupPath(string diskName)
    {
        string safe = string.Concat(diskName.Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
        string dir = string.IsNullOrWhiteSpace(_settings.DefaultBackupDirectory)
            ? SettingsService.GetDefaultBackupDir()
            : _settings.DefaultBackupDirectory;

        Directory.CreateDirectory(dir);
        long unix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return Path.Combine(dir, $"{safe}_{unix}.kapm-ptbackup");
    }

    private void RebuildProjectedSegments()
    {
        SelectedProjectedSegments.Clear();
        if (_selectedDisk == null)
        {
            return;
        }

        foreach (PartitionItem seg in ProjectSegments(_selectedDisk))
        {
            SelectedProjectedSegments.Add(seg);
        }

        if (_selectedPartitionId != null && !SelectedProjectedSegments.Any(s => s.Id == _selectedPartitionId))
        {
            _selectedPartitionId = null;
            NotifyChanged(nameof(SelectedPartitionId));
        }

        NotifySelectionFlags();
    }

    private void NotifySelectionFlags()
    {
        NotifyChanged(nameof(SelectedPartition));
        NotifyChanged(nameof(CanCreatePartition));
        NotifyChanged(nameof(CanModifyPartition));
        NotifyChanged(nameof(CanBrowseSelected));
        NotifyChanged(nameof(CanOpenRecovery));
    }

    private static List<PartitionItem> ApplyVirtualOp(PendingDiskOperation op, List<PartitionItem> current)
    {
        List<PartitionItem> list = [.. current];

        switch (op.Kind)
        {
            case OperationKind.InitTable:
                return [];

            case OperationKind.CreatePartition:
                if (op.NewStartBytes.HasValue && op.NewSizeBytes.HasValue)
                {
                    FilesystemKind fs = op.NewFilesystem ?? FilesystemKind.Ntfs;
                    list.Add(new PartitionItem
                    {
                        Id = $"pending-{op.Id}",
                        Label = string.IsNullOrWhiteSpace(op.NewLabel) ? fs.ToRawName() : op.NewLabel,
                        Filesystem = fs,
                        StartOffsetBytes = op.NewStartBytes.Value,
                        SizeBytes = op.NewSizeBytes.Value,
                        UsedBytes = 0,
                        TypeGuid = GptGuid.TypeGuid(fs),
                        PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                        MbrTypeCode = GptGuid.MbrCode(fs),
                        SlotStatus = PartitionSlotStatus.PendingCreate,
                        HealthNote = "適用待ち (新規作成)"
                    });
                }
                break;

            case OperationKind.DeletePartition:
                list.RemoveAll(p => p.Id == op.TargetPartitionId || p.StartOffsetBytes == op.TargetStartBytes);
                break;

            case OperationKind.FormatPartition:
                foreach (PartitionItem p in list.Where(x => x.Id == op.TargetPartitionId || x.StartOffsetBytes == op.TargetStartBytes))
                {
                    p.Filesystem = op.NewFilesystem ?? p.Filesystem;
                    p.Label = op.NewLabel ?? p.Label;
                    p.UsedBytes = 0;
                    p.SlotStatus = PartitionSlotStatus.PendingFormat;
                    p.HealthNote = "適用待ち (フォーマット)";
                }
                break;

            case OperationKind.RenameLabel:
                foreach (PartitionItem p in list.Where(x => x.Id == op.TargetPartitionId || x.StartOffsetBytes == op.TargetStartBytes))
                {
                    p.Label = op.NewLabel ?? p.Label;
                    p.HealthNote = "適用待ち (ラベル変更)";
                }
                break;

            case OperationKind.MovePartition:
            case OperationKind.ResizePartition:
                foreach (PartitionItem p in list.Where(x => x.Id == op.TargetPartitionId || x.StartOffsetBytes == op.TargetStartBytes))
                {
                    if (op.NewStartBytes.HasValue) p.StartOffsetBytes = op.NewStartBytes.Value;
                    if (op.NewSizeBytes.HasValue) p.SizeBytes = op.NewSizeBytes.Value;
                    p.SlotStatus = op.Kind == OperationKind.MovePartition ? PartitionSlotStatus.PendingMove : PartitionSlotStatus.PendingResize;
                    p.HealthNote = $"適用待ち ({op.Kind.ToRawName()})";
                }
                break;

            case OperationKind.RecoverTable:
                if (op.RecoveredSpecs != null)
                {
                    list = op.RecoveredSpecs.Select((spec, idx) => new PartitionItem
                    {
                        Id = $"rec-{idx}-{spec.StartOffsetBytes}",
                        Label = spec.Label,
                        Filesystem = spec.Filesystem,
                        StartOffsetBytes = spec.StartOffsetBytes,
                        SizeBytes = spec.SizeBytes,
                        TypeGuid = spec.TypeGuid,
                        PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                        MbrTypeCode = spec.MbrTypeCode,
                        SlotStatus = PartitionSlotStatus.PendingRecover,
                        HealthNote = "適用待ち (復元候補)"
                    }).ToList();
                }
                break;
        }

        list.Sort((a, b) => a.StartOffsetBytes.CompareTo(b.StartOffsetBytes));
        return list;
    }

    private static List<PartitionItem> FillUnallocatedGaps(List<PartitionItem> partitions, DiskDevice disk)
    {
        const ulong minGap = 1024 * 1024;
        ulong usableStart = (ulong)disk.LogicalBlockSize * 34;
        ulong usableEnd = disk.TotalSizeBytes > usableStart ? (disk.TotalSizeBytes - usableStart) : disk.TotalSizeBytes;

        List<PartitionItem> sorted = partitions.OrderBy(p => p.StartOffsetBytes).ToList();
        List<PartitionItem> segments = [];
        ulong cursor = ByteFormatter.AlignUp(usableStart, 1024 * 1024);
        if (cursor >= usableEnd)
        {
            cursor = usableStart;
        }

        foreach (PartitionItem part in sorted)
        {
            if (part.StartOffsetBytes > cursor && (part.StartOffsetBytes - cursor) >= minGap)
            {
                segments.Add(MakeUnallocated(cursor, part.StartOffsetBytes - cursor));
            }

            segments.Add(part);
            cursor = Math.Max(cursor, part.EndOffsetBytes);
        }

        if (usableEnd > cursor && (usableEnd - cursor) >= minGap)
        {
            segments.Add(MakeUnallocated(cursor, usableEnd - cursor));
        }

        return segments;
    }

    private static PartitionItem MakeUnallocated(ulong start, ulong size) => new()
    {
        Id = $"free-{start}",
        Label = "未割り当て領域",
        Filesystem = FilesystemKind.FreeSpace,
        StartOffsetBytes = start,
        SizeBytes = size,
        TypeGuid = GptGuid.ZeroGuid,
        PartGuid = GptGuid.ZeroGuid,
        MbrTypeCode = 0,
        SlotStatus = PartitionSlotStatus.Unallocated,
        HealthNote = "空き領域"
    };

    private void NotifyChanged([CallerMemberName] string? prop = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
