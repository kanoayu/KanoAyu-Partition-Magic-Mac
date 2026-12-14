using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.Services;

namespace KanoAyuPartitionMagic.Engine;

public sealed class ExecutionPrivilegeException : Exception
{
    public ExecutionPrivilegeException(string message) : base(message) { }
}

public static class OperationExecutor
{
    public static Task ExecuteBatchAsync(
        ExecutionBatchPlan plan,
        Action<string>? onLog = null)
    {
        return Task.Run(() =>
        {
            if (plan.TargetKind == DiskTargetKind.DiskImage)
            {
                ExecuteInProcess(plan, onLog);
                return;
            }

            AssertNotSystemDisk(plan.RawDevicePath);

            if (Win32PrivilegeHelper.IsElevated())
            {
                ExecuteInProcess(plan, onLog);
                return;
            }

            RunElevatedWorker(plan, onLog);
        });
    }

    public static void ExecuteInProcess(
        ExecutionBatchPlan plan,
        Action<string>? onLog = null)
    {
        if (plan.TargetKind == DiskTargetKind.PhysicalDisk)
        {
            AssertNotSystemDisk(plan.RawDevicePath);
        }

        int? diskNum = ParseDiskNumber(plan.RawDevicePath);
        using Win32VolumeLockSession? lockSession = (plan.TargetKind == DiskTargetKind.PhysicalDisk && diskNum.HasValue)
            ? Win32VolumeLockSession.LockDiskVolumes(diskNum.Value, onLog)
            : null;

        using Win32RawDiskIO io = new(
            plan.RawDevicePath,
            AccessMode.ReadWrite,
            plan.TotalDiskBytes > 0 ? plan.TotalDiskBytes : null,
            plan.LogicalBlockSize);

        if (!string.IsNullOrWhiteSpace(plan.BackupFilePath))
        {
            SaveAutoBackup(io, plan, onLog);
        }

        for (int idx = 0; idx < plan.Operations.Count; idx++)
        {
            PendingDiskOperation op = plan.Operations[idx];
            string stepMsg = $"[{idx + 1}/{plan.Operations.Count}] {op.SummaryText}";
            onLog?.Invoke(stepMsg);
            SettingsService.AppendLogFile(stepMsg);
            ApplySingleOp(io, plan, op, diskNum, onLog);
        }

        io.Flush();
        if (plan.TargetKind == DiskTargetKind.PhysicalDisk)
        {
            io.UpdateDiskProperties();
        }

        string doneMsg = "ディスクへの変更適用とフラッシュが完了しました。";
        onLog?.Invoke(doneMsg);
        SettingsService.AppendLogFile(doneMsg);
    }

    private static void SaveAutoBackup(IRandomAccessDiskIO io, ExecutionBatchPlan plan, Action<string>? onLog)
    {
        string backupPath = plan.BackupFilePath!;
        string? dir = Path.GetDirectoryName(backupPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        PtBackupArchive archive = PartitionTableEngine.ExportBackup(io, plan.DiskId);
        string json = JsonSerializer.Serialize(archive, KapmJsonOptions.Indented);
        File.WriteAllText(backupPath, json);
        onLog?.Invoke($"パーティションテーブルの自動バックアップを保存しました: {backupPath}");
    }

    private static void ApplySingleOp(
        Win32RawDiskIO io,
        ExecutionBatchPlan plan,
        PendingDiskOperation op,
        int? diskNum,
        Action<string>? onLog)
    {
        switch (op.Kind)
        {
            case OperationKind.InitTable:
                ApplyInitTable(io, op);
                break;

            case OperationKind.CreatePartition:
                ApplyCreatePartition(io, op);
                break;

            case OperationKind.DeletePartition:
                ApplyDeletePartition(io, op);
                break;

            case OperationKind.FormatPartition:
                ApplyFormatPartition(io, op);
                break;

            case OperationKind.RenameLabel:
                ApplyRenameLabel(io, op);
                break;

            case OperationKind.MovePartition:
                ApplyMovePartition(io, op);
                break;

            case OperationKind.ResizePartition:
                ApplyResizePartition(io, plan, op, diskNum, onLog);
                break;

            case OperationKind.RecoverTable:
                ApplyRecoverTable(io, op);
                break;
        }
    }

    private static void ApplyInitTable(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        TableScheme scheme = op.NewTableScheme ?? TableScheme.Gpt;
        if (scheme == TableScheme.Mbr)
        {
            uint sig = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4), 0);
            PartitionTableEngine.WriteMbrTable(io, sig == 0 ? 1u : sig, []);
            return;
        }

        PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), []);
    }

    private static void ApplyCreatePartition(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        if (!op.NewStartBytes.HasValue || !op.NewSizeBytes.HasValue)
        {
            return;
        }

        ulong startBytes = op.NewStartBytes.Value;
        ulong sizeBytes = op.NewSizeBytes.Value;
        FilesystemKind fs = op.NewFilesystem ?? FilesystemKind.Ntfs;
        string label = string.IsNullOrWhiteSpace(op.NewLabel) ? fs.ToRawName() : op.NewLabel;
        ulong blk = io.LogicalBlockSize;
        ulong startLBA = startBytes / blk;
        ulong endLBA = startLBA + (sizeBytes / blk) - 1;

        RawPartitionRecord newRec = new()
        {
            TypeGuid = GptGuid.TypeGuid(fs),
            PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
            StartLBA = startLBA,
            EndLBA = endLBA,
            Attributes = 0,
            Name = label,
            MbrTypeCode = GptGuid.MbrCode(fs),
            IsBootable = false
        };

        List<RawPartitionRecord> records = LoadExistingRecords(io);
        records.Add(newRec);
        records.Sort((a, b) => a.StartLBA.CompareTo(b.StartLBA));
        WriteRecordsPreservingScheme(io, records);

        FormatRegion(io, startBytes, sizeBytes, fs, label);
    }

    private static void ApplyDeletePartition(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        if (!op.TargetStartBytes.HasValue)
        {
            return;
        }

        ulong blk = io.LogicalBlockSize;
        ulong targetLBA = op.TargetStartBytes.Value / blk;

        List<RawPartitionRecord> records = LoadExistingRecords(io);
        records.RemoveAll(r => r.StartLBA == targetLBA);
        WriteRecordsPreservingScheme(io, records);
    }

    private static void ApplyFormatPartition(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        if (!op.TargetStartBytes.HasValue || !op.TargetSizeBytes.HasValue || !op.NewFilesystem.HasValue)
        {
            return;
        }

        ulong startBytes = op.TargetStartBytes.Value;
        ulong sizeBytes = op.TargetSizeBytes.Value;
        FilesystemKind fs = op.NewFilesystem.Value;
        string label = string.IsNullOrWhiteSpace(op.NewLabel) ? fs.ToRawName() : op.NewLabel;
        ulong blk = io.LogicalBlockSize;
        ulong targetLBA = startBytes / blk;

        List<RawPartitionRecord> records = LoadExistingRecords(io);
        for (int idx = 0; idx < records.Count; idx++)
        {
            if (records[idx].StartLBA != targetLBA)
            {
                continue;
            }

            RawPartitionRecord old = records[idx];
            records[idx] = new RawPartitionRecord
            {
                TypeGuid = GptGuid.TypeGuid(fs),
                PartGuid = old.PartGuid,
                StartLBA = old.StartLBA,
                EndLBA = old.EndLBA,
                Attributes = old.Attributes,
                Name = label,
                MbrTypeCode = GptGuid.MbrCode(fs),
                IsBootable = old.IsBootable
            };
        }

        WriteRecordsPreservingScheme(io, records);
        FormatRegion(io, startBytes, sizeBytes, fs, label);
    }

    private static void ApplyRenameLabel(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        if (!op.TargetStartBytes.HasValue || !op.TargetSizeBytes.HasValue || string.IsNullOrWhiteSpace(op.NewLabel))
        {
            return;
        }

        ulong startBytes = op.TargetStartBytes.Value;
        ulong sizeBytes = op.TargetSizeBytes.Value;
        string newLabel = op.NewLabel;
        ulong blk = io.LogicalBlockSize;
        ulong targetLBA = startBytes / blk;

        List<RawPartitionRecord> records = LoadExistingRecords(io);
        for (int idx = 0; idx < records.Count; idx++)
        {
            if (records[idx].StartLBA != targetLBA)
            {
                continue;
            }

            RawPartitionRecord old = records[idx];
            records[idx] = new RawPartitionRecord
            {
                TypeGuid = old.TypeGuid,
                PartGuid = old.PartGuid,
                StartLBA = old.StartLBA,
                EndLBA = old.EndLBA,
                Attributes = old.Attributes,
                Name = newLabel,
                MbrTypeCode = old.MbrTypeCode,
                IsBootable = old.IsBootable
            };
        }

        WriteRecordsPreservingScheme(io, records);

        using SliceDiskIO slice = new(io, startBytes, sizeBytes);
        if (NtfsFilesystemEngine.Inspect(slice) != null)
        {
            NtfsFilesystemEngine.UpdateLabel(slice, newLabel);
            return;
        }

        if (ExtFilesystemEngine.Inspect(slice) != null)
        {
            ExtFilesystemEngine.UpdateLabel(slice, newLabel);
            return;
        }

        if (FatExfatEngine.Inspect(slice) != null)
        {
            FatExfatEngine.UpdateLabel(slice, newLabel);
        }
    }

    private static void ApplyMovePartition(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        if (!op.TargetStartBytes.HasValue || !op.TargetSizeBytes.HasValue || !op.NewStartBytes.HasValue)
        {
            return;
        }

        ulong oldStart = op.TargetStartBytes.Value;
        ulong oldSize = op.TargetSizeBytes.Value;
        ulong newStart = op.NewStartBytes.Value;

        BlockMoverService.MoveRange(io, oldStart, newStart, oldSize);

        ulong blk = io.LogicalBlockSize;
        ulong oldLBA = oldStart / blk;
        ulong newLBA = newStart / blk;
        ulong countLBA = oldSize / blk;

        List<RawPartitionRecord> records = LoadExistingRecords(io);
        for (int idx = 0; idx < records.Count; idx++)
        {
            if (records[idx].StartLBA != oldLBA)
            {
                continue;
            }

            RawPartitionRecord old = records[idx];
            records[idx] = new RawPartitionRecord
            {
                TypeGuid = old.TypeGuid,
                PartGuid = old.PartGuid,
                StartLBA = newLBA,
                EndLBA = newLBA + countLBA - 1,
                Attributes = old.Attributes,
                Name = old.Name,
                MbrTypeCode = old.MbrTypeCode,
                IsBootable = old.IsBootable
            };
        }

        records.Sort((a, b) => a.StartLBA.CompareTo(b.StartLBA));
        WriteRecordsPreservingScheme(io, records);
    }

    private static void ApplyResizePartition(
        Win32RawDiskIO io,
        ExecutionBatchPlan plan,
        PendingDiskOperation op,
        int? diskNum,
        Action<string>? onLog)
    {
        if (!op.TargetStartBytes.HasValue || !op.TargetSizeBytes.HasValue || !op.NewSizeBytes.HasValue)
        {
            return;
        }

        ulong targetStart = op.TargetStartBytes.Value;
        ulong oldSize = op.TargetSizeBytes.Value;
        ulong newSize = op.NewSizeBytes.Value;
        ulong newStart = op.NewStartBytes ?? targetStart;

        if (plan.TargetKind == DiskTargetKind.PhysicalDisk
            && diskNum.HasValue
            && op.NewFilesystem == FilesystemKind.Ntfs
            && newStart == targetStart
            && TryResizeOnlineNtfs(diskNum.Value, targetStart, newSize, onLog))
        {
            return;
        }

        if (newStart != targetStart)
        {
            ulong copyBytes = Math.Min(oldSize, newSize);
            BlockMoverService.MoveRange(io, targetStart, newStart, copyBytes);
        }

        ulong blk = io.LogicalBlockSize;
        ulong oldLBA = targetStart / blk;
        ulong newStartLBA = newStart / blk;
        ulong newEndLBA = newStartLBA + (newSize / blk) - 1;

        List<RawPartitionRecord> records = LoadExistingRecords(io);
        for (int idx = 0; idx < records.Count; idx++)
        {
            if (records[idx].StartLBA != oldLBA)
            {
                continue;
            }

            RawPartitionRecord old = records[idx];
            records[idx] = new RawPartitionRecord
            {
                TypeGuid = old.TypeGuid,
                PartGuid = old.PartGuid,
                StartLBA = newStartLBA,
                EndLBA = newEndLBA,
                Attributes = old.Attributes,
                Name = old.Name,
                MbrTypeCode = old.MbrTypeCode,
                IsBootable = old.IsBootable
            };
        }

        records.Sort((a, b) => a.StartLBA.CompareTo(b.StartLBA));
        WriteRecordsPreservingScheme(io, records);

        if (op.NewFilesystem == FilesystemKind.Ntfs && newStart + newSize <= io.TotalSizeBytes)
        {
            using SliceDiskIO slice = new(io, newStart, newSize);
            NtfsFilesystemEngine.ResizeMetadata(slice, newSize);
        }
    }

    private static bool TryResizeOnlineNtfs(int diskNumber, ulong offsetBytes, ulong newSizeBytes, Action<string>? onLog)
    {
        try
        {
            string cmd = $"Get-Partition -DiskNumber {diskNumber} | Where-Object {{ $_.Offset -eq {offsetBytes} }} | Resize-Partition -Size {newSizeBytes} -ErrorAction Stop";
            ProcessStartInfo psi = new()
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"{cmd}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };

            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                return false;
            }

            proc.WaitForExit(30_000);
            if (proc.ExitCode == 0)
            {
                onLog?.Invoke("Windows Storage (Resize-Partition) 経由で NTFS ボリュームを安全にリサイズしました。");
                return true;
            }
        }
        catch
        {
            // Fall back to direct partition table + NTFS BPB resize.
        }

        return false;
    }

    private static void ApplyRecoverTable(IRandomAccessDiskIO io, PendingDiskOperation op)
    {
        if (op.RecoveredSpecs == null)
        {
            return;
        }

        TableScheme scheme = op.NewTableScheme ?? TableScheme.Gpt;
        ulong blk = io.LogicalBlockSize;
        List<RawPartitionRecord> records = op.RecoveredSpecs
            .OrderBy(s => s.StartOffsetBytes)
            .Select(spec =>
            {
                ulong startLBA = spec.StartOffsetBytes / blk;
                ulong countLBA = Math.Max(1ul, spec.SizeBytes / blk);
                return new RawPartitionRecord
                {
                    TypeGuid = spec.TypeGuid,
                    PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                    StartLBA = startLBA,
                    EndLBA = startLBA + countLBA - 1,
                    Attributes = 0,
                    Name = spec.Label,
                    MbrTypeCode = spec.MbrTypeCode,
                    IsBootable = false
                };
            })
            .ToList();

        if (scheme == TableScheme.Mbr)
        {
            uint sig = BitConverter.ToUInt32(RandomNumberGenerator.GetBytes(4), 0);
            PartitionTableEngine.WriteMbrTable(io, sig == 0 ? 1u : sig, records);
        }
        else
        {
            PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), records);
        }

        foreach (RecoveryPartitionSpec spec in op.RecoveredSpecs)
        {
            if (spec.Filesystem == FilesystemKind.Ntfs)
            {
                HealNtfsPrimaryBoot(io, spec.StartOffsetBytes, spec.SizeBytes);
            }
        }
    }

    private static void HealNtfsPrimaryBoot(IRandomAccessDiskIO io, ulong startBytes, ulong sizeBytes)
    {
        if (sizeBytes < 1024)
        {
            return;
        }

        byte[] primary = io.ReadBytes(startBytes, 512);
        if (NtfsFilesystemEngine.IsValidBootSector(primary))
        {
            return;
        }

        ulong backupOff = startBytes + sizeBytes - 512;
        if (backupOff + 512 > io.TotalSizeBytes)
        {
            return;
        }

        byte[] backup = io.ReadBytes(backupOff, 512);
        if (NtfsFilesystemEngine.IsValidBootSector(backup))
        {
            io.WriteBytes(startBytes, backup);
        }
    }

    private static void FormatRegion(
        IRandomAccessDiskIO io,
        ulong startBytes,
        ulong sizeBytes,
        FilesystemKind fs,
        string label)
    {
        using SliceDiskIO slice = new(io, startBytes, sizeBytes);

        switch (fs)
        {
            case FilesystemKind.Ntfs:
                NtfsFilesystemEngine.FormatNtfs(slice, label);
                break;

            case FilesystemKind.Ext3:
                ExtFilesystemEngine.FormatExt3(slice, label);
                break;

            case FilesystemKind.Fat32:
            case FilesystemKind.EfiSystem:
                FatExfatEngine.FormatFat32(slice, label);
                break;

            case FilesystemKind.Exfat:
                FatExfatEngine.FormatExfat(slice, label);
                break;
        }
    }

    private static List<RawPartitionRecord> LoadExistingRecords(IRandomAccessDiskIO io)
    {
        ParsedPartitionTable parsed = PartitionTableEngine.ReadTable(io);
        return (parsed.Scheme == TableScheme.Gpt || parsed.Scheme == TableScheme.Mbr)
            ? parsed.Records
            : [];
    }

    private static void WriteRecordsPreservingScheme(IRandomAccessDiskIO io, List<RawPartitionRecord> records)
    {
        ParsedPartitionTable parsed = PartitionTableEngine.ReadTable(io);
        if (parsed.Scheme == TableScheme.Gpt && parsed.GptHeader != null)
        {
            PartitionTableEngine.WriteGptTable(io, parsed.GptHeader.DiskGuid, records);
            return;
        }

        if (parsed.Scheme == TableScheme.Mbr)
        {
            PartitionTableEngine.WriteMbrTable(io, parsed.MbrSignature, records);
            return;
        }

        PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), records);
    }

    private static void AssertNotSystemDisk(string rawDevicePath)
    {
        int? num = ParseDiskNumber(rawDevicePath);
        if (!num.HasValue)
        {
            return;
        }

        HashSet<int> protectedDisks = WmiDiskEnumerator.DetectSystemDiskNumbers();
        if (protectedDisks.Contains(num.Value))
        {
            throw new ExecutionPrivilegeException("安全保護ロック: Windows システム起動ドライブへの破壊的変更はブロックされました。");
        }
    }

    private static int? ParseDiskNumber(string path)
    {
        Match match = Regex.Match(path, @"PhysicalDrive(\d+)", RegexOptions.IgnoreCase);
        if (!match.Success)
        {
            return null;
        }

        return int.TryParse(match.Groups[1].Value, out int num) ? num : null;
    }

    private static void RunElevatedWorker(ExecutionBatchPlan plan, Action<string>? onLog)
    {
        string tempPlan = Path.Combine(Path.GetTempPath(), $"kapm-plan-{Guid.NewGuid():N}.json");
        string json = JsonSerializer.Serialize(plan, KapmJsonOptions.Indented);
        File.WriteAllText(tempPlan, json);

        try
        {
            onLog?.Invoke("管理者権限 (UAC) の承認を待っています...");
            string exePath = Environment.ProcessPath
                ?? throw new ExecutionPrivilegeException("実行ファイルパスを取得できません。");

            ProcessStartInfo psi = new()
            {
                FileName = exePath,
                Arguments = $"--cli-worker \"{tempPlan}\"",
                UseShellExecute = true,
                Verb = "runas"
            };

            using Process? proc = Process.Start(psi);
            if (proc == null)
            {
                throw new ExecutionPrivilegeException("管理者ワーカーの起動に失敗しました。");
            }

            proc.WaitForExit();
            if (proc.ExitCode != 0)
            {
                throw new ExecutionPrivilegeException($"管理者ワーカーがエラー終了しました (exit {proc.ExitCode})。");
            }

            onLog?.Invoke("すべての保留操作が物理ディスクへ正常に適用されました。");
        }
        finally
        {
            try { File.Delete(tempPlan); } catch { }
        }
    }
}

public static class CliWorkerRunner
{
    public static int Run(string planPath)
    {
        try
        {
            string json = File.ReadAllText(planPath);
            ExecutionBatchPlan plan = JsonSerializer.Deserialize<ExecutionBatchPlan>(json, KapmJsonOptions.Compact)
                ?? throw new InvalidDataException("実行プランの JSON が空です。");

            OperationExecutor.ExecuteInProcess(plan, line => Console.WriteLine($"[KanoAyuPartitionMagic] {line}"));
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[KanoAyuPartitionMagic ERROR] {ex.Message}");
            SettingsService.AppendLogFile($"CLI Worker ERROR: {ex.Message}");
            return 1;
        }
    }
}
