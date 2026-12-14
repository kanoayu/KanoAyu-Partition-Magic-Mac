using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Engine;

public static class PartitionRecoveryEngine
{
    public static List<RecoveredCandidate> Scan(
        IRandomAccessDiskIO io,
        ScanDepth depth,
        CancellationToken ct = default,
        Action<ScanProgressInfo>? onProgress = null)
    {
        List<RecoveredCandidate> candidates = [];
        ulong blockSize = io.LogicalBlockSize;

        onProgress?.Invoke(new ScanProgressInfo
        {
            FractionCompleted = 0.01,
            ScannedBytes = 0,
            TotalBytes = io.TotalSizeBytes,
            FoundCount = 0,
            StatusText = "バックアップGPTヘッダを確認中..."
        });

        TryCollectBackupGpt(io, blockSize, candidates);

        if (depth == ScanDepth.Quick)
        {
            RunQuickScan(io, candidates, ct, onProgress);
        }
        else
        {
            RunStreamingDeepScan(io, candidates, ct, onProgress);
        }

        List<RecoveredCandidate> deduped = Deduplicate(candidates);
        List<RecoveredCandidate> resolved = MarkOptimalNonOverlapping(deduped);

        onProgress?.Invoke(new ScanProgressInfo
        {
            FractionCompleted = 1.0,
            ScannedBytes = io.TotalSizeBytes,
            TotalBytes = io.TotalSizeBytes,
            FoundCount = resolved.Count,
            StatusText = $"スキャン完了 ({resolved.Count} 個の候補を検出)"
        });

        return resolved;
    }

    private static void TryCollectBackupGpt(
        IRandomAccessDiskIO io,
        ulong blockSize,
        List<RecoveredCandidate> candidates)
    {
        try
        {
            (GptHeaderInfo Header, List<RawPartitionRecord> Records)? backupGpt = PartitionTableEngine.ReadBackupGpt(io);
            if (!backupGpt.HasValue)
            {
                return;
            }

            foreach (RawPartitionRecord rec in backupGpt.Value.Records)
            {
                ulong startBytes = rec.StartLBA * blockSize;
                ulong sizeBytes = (rec.EndLBA - rec.StartLBA + 1) * blockSize;
                RecoveredCandidate? cand = InspectCandidate(
                    io,
                    startBytes,
                    sizeBytes,
                    rec.Name,
                    rec.TypeGuid,
                    RecoveryConfidence.ExactBackupGpt,
                    "バックアップGPTテーブルから検出");

                if (cand != null)
                {
                    candidates.Add(cand);
                }
            }
        }
        catch
        {
            // Ignore damaged backup GPT and continue signature scanning.
        }
    }

    private static void RunQuickScan(
        IRandomAccessDiskIO io,
        List<RecoveredCandidate> candidates,
        CancellationToken ct,
        Action<ScanProgressInfo>? onProgress)
    {
        HashSet<ulong> visited = [];
        ulong headSpan = Math.Min(io.TotalSizeBytes, 16ul * 1024 * 1024);
        SweepRegion(io, 0, headSpan, candidates, visited, ct);

        ulong tailStart = io.TotalSizeBytes > 16ul * 1024 * 1024 ? (io.TotalSizeBytes - 16ul * 1024 * 1024) : 0;
        if (tailStart >= headSpan)
        {
            SweepRegion(io, tailStart, io.TotalSizeBytes, candidates, visited, ct);
        }

        List<ulong> probeOffsets = BuildQuickBoundaries(io);
        Queue<ulong> extraOffsets = new();

        foreach (RecoveredCandidate item in candidates)
        {
            EnqueueJumpOffsets(item.EndOffsetBytes, io.TotalSizeBytes, extraOffsets);
        }

        int idx = 0;
        int lastReport = 0;

        while (idx < probeOffsets.Count || extraOffsets.Count > 0)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            ulong offset;
            if (extraOffsets.Count > 0)
            {
                offset = extraOffsets.Dequeue();
            }
            else
            {
                offset = probeOffsets[idx++];
                if (ShouldSkipInsideVerified(offset, candidates))
                {
                    continue;
                }
            }

            if (offset + 2048 > io.TotalSizeBytes || !visited.Add(offset))
            {
                continue;
            }

            List<RecoveredCandidate> found = ProbeAtOffset(io, offset);
            foreach (RecoveredCandidate item in found)
            {
                candidates.Add(item);
                EnqueueJumpOffsets(item.EndOffsetBytes, io.TotalSizeBytes, extraOffsets);
            }

            if (idx - lastReport >= 64 || idx == probeOffsets.Count)
            {
                lastReport = idx;
                double frac = probeOffsets.Count == 0 ? 0.99 : (double)idx / probeOffsets.Count;
                onProgress?.Invoke(new ScanProgressInfo
                {
                    FractionCompleted = Math.Min(0.99, Math.Max(0.05, frac)),
                    ScannedBytes = offset,
                    TotalBytes = io.TotalSizeBytes,
                    FoundCount = candidates.Count,
                    StatusText = $"高速スキャン中: {ByteFormatter.Format(offset)} / {ByteFormatter.Format(io.TotalSizeBytes)}"
                });
            }
        }
    }

    private static void RunStreamingDeepScan(
        IRandomAccessDiskIO io,
        List<RecoveredCandidate> candidates,
        CancellationToken ct,
        Action<ScanProgressInfo>? onProgress)
    {
        ulong total = io.TotalSizeBytes;
        const ulong chunkStep = 1024 * 1024;
        HashSet<ulong> visited = [];
        ulong cursor = 0;
        ulong lastReportOffset = 0;

        while (cursor < total)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            ulong span = Math.Min(chunkStep, total - cursor);
            SweepRegion(io, cursor, cursor + span, candidates, visited, ct);

            cursor += span;
            if (cursor - lastReportOffset >= 8 * chunkStep || cursor >= total)
            {
                lastReportOffset = cursor;
                double frac = total == 0 ? 1.0 : (double)cursor / total;
                onProgress?.Invoke(new ScanProgressInfo
                {
                    FractionCompleted = Math.Min(0.99, frac),
                    ScannedBytes = cursor,
                    TotalBytes = total,
                    FoundCount = candidates.Count,
                    StatusText = $"ディープスキャン中: {ByteFormatter.Format(cursor)} / {ByteFormatter.Format(total)}"
                });
            }
        }
    }

    private static void SweepRegion(
        IRandomAccessDiskIO io,
        ulong startOffset,
        ulong endOffset,
        List<RecoveredCandidate> candidates,
        HashSet<ulong> visited,
        CancellationToken ct)
    {
        const ulong chunkStep = 1024 * 1024;
        const ulong overlap = 2048;
        ulong cursor = startOffset;

        while (cursor < endOffset)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            ulong logicalSpan = Math.Min(chunkStep, endOffset - cursor);
            int readLen = (int)Math.Min(logicalSpan + overlap, io.TotalSizeBytes - cursor);
            if (readLen < 512)
            {
                break;
            }

            try
            {
                byte[] buffer = io.ReadBytes(cursor, readLen);
                ScanBufferHints(io, buffer, cursor, (int)logicalSpan, candidates, visited);
            }
            catch
            {
                SweepBadSectors(io, cursor, cursor + logicalSpan, candidates, visited, ct);
            }

            cursor += logicalSpan;
        }
    }

    private static void SweepBadSectors(
        IRandomAccessDiskIO io,
        ulong start,
        ulong end,
        List<RecoveredCandidate> candidates,
        HashSet<ulong> visited,
        CancellationToken ct)
    {
        const ulong smallStep = 4096;
        ulong pos = start;

        while (pos < end)
        {
            if (ct.IsCancellationRequested)
            {
                break;
            }

            int readLen = (int)Math.Min(smallStep + 2048, io.TotalSizeBytes - pos);
            if (readLen >= 512)
            {
                try
                {
                    byte[] buf = io.ReadBytes(pos, readLen);
                    ScanBufferHints(io, buf, pos, (int)Math.Min(smallStep, end - pos), candidates, visited);
                }
                catch
                {
                    // Skip unreadable bad sector block.
                }
            }

            pos += smallStep;
        }
    }

    private static void ScanBufferHints(
        IRandomAccessDiskIO io,
        byte[] buffer,
        ulong baseOffset,
        int logicalSpan,
        List<RecoveredCandidate> candidates,
        HashSet<ulong> visited)
    {
        for (int rel = 0; rel < logicalSpan && rel + 512 <= buffer.Length; rel += 512)
        {
            ulong absOffset = baseOffset + (ulong)rel;
            if (!HasSignatureHint(buffer, rel) || !visited.Add(absOffset))
            {
                continue;
            }

            List<RecoveredCandidate> found = ProbeAtOffset(io, absOffset);
            if (found.Count > 0)
            {
                candidates.AddRange(found);
            }
        }
    }

    private static bool HasSignatureHint(byte[] buffer, int rel)
    {
        if (rel + 512 <= buffer.Length && buffer[rel + 0x1FE] == 0x55 && buffer[rel + 0x1FF] == 0xAA)
        {
            return true;
        }

        if (rel + 1024 + 0x3A <= buffer.Length && buffer.ReadU16LE(rel + 1024 + 0x38) == ExtFilesystemEngine.Magic)
        {
            return true;
        }

        if (rel + 0x24 <= buffer.Length && buffer.ReadU32LE(rel + 0x20) == 0x4253_584Eu)
        {
            return true;
        }

        if (rel + 8 <= buffer.Length && buffer.ReadAscii(rel + 3, 4) == "ReFS")
        {
            return true;
        }

        if (rel + 1026 <= buffer.Length)
        {
            byte b0 = buffer[rel + 1024];
            byte b1 = buffer[rel + 1025];
            if (b0 == 0x48 && (b1 == 0x2B || b1 == 0x58))
            {
                return true;
            }
        }

        return false;
    }

    private static List<ulong> BuildQuickBoundaries(IRandomAccessDiskIO io)
    {
        ulong total = io.TotalSizeBytes;
        const ulong mib = 1024 * 1024;
        ulong block = io.LogicalBlockSize;
        HashSet<ulong> set = [63 * block, 64 * block, 2048 * 512];

        const ulong cylBytes = 255ul * 63 * 512;
        for (ulong c = 1; c <= 128; c++)
        {
            ulong off = c * cylBytes;
            if (off < total)
            {
                set.Add(off);
            }
        }

        ulong headFineLimit = Math.Min(total, 2048 * mib);
        for (ulong pos = mib; pos < headFineLimit; pos += mib)
        {
            set.Add(pos);
            if (pos >= 512)
            {
                set.Add(pos - 512);
            }
        }

        if (total > 2048 * mib)
        {
            ulong tailStart = total - 2048 * mib;
            for (ulong tailPos = ByteFormatter.AlignUp(tailStart, mib); tailPos < total; tailPos += mib)
            {
                set.Add(tailPos);
                if (tailPos >= 512)
                {
                    set.Add(tailPos - 512);
                }
            }

            const ulong midStep = 64 * mib;
            for (ulong midPos = ByteFormatter.AlignUp(headFineLimit, midStep); midPos < tailStart; midPos += midStep)
            {
                set.Add(midPos);
                if (midPos >= 512)
                {
                    set.Add(midPos - 512);
                }
            }
        }

        List<ulong> sorted = [.. set];
        sorted.Sort();
        return sorted;
    }

    private static bool ShouldSkipInsideVerified(ulong offset, List<RecoveredCandidate> candidates)
    {
        const ulong margin = 16ul * 1024 * 1024;

        foreach (RecoveredCandidate cand in candidates)
        {
            if (cand.Confidence < RecoveryConfidence.HighBackupBoot || cand.SizeBytes <= margin * 2)
            {
                continue;
            }

            if (offset > cand.StartOffsetBytes + margin && offset < cand.EndOffsetBytes - margin)
            {
                return true;
            }
        }

        return false;
    }

    private static void EnqueueJumpOffsets(ulong endBytes, ulong total, Queue<ulong> queue)
    {
        const ulong mib = 1024 * 1024;
        List<ulong> points =
        [
            endBytes,
            ByteFormatter.AlignUp(endBytes, 512),
            ByteFormatter.AlignUp(endBytes, 4096),
            ByteFormatter.AlignUp(endBytes, mib)
        ];

        ulong alignedMiB = ByteFormatter.AlignUp(endBytes, mib);
        for (ulong extraMb = 1; extraMb <= 16; extraMb++)
        {
            points.Add(alignedMiB + extraMb * mib);
        }

        foreach (ulong off in points)
        {
            if (off >= total)
            {
                continue;
            }

            queue.Enqueue(off);
            if (off >= 512)
            {
                queue.Enqueue(off - 512);
            }
        }
    }

    private static List<RecoveredCandidate> ProbeAtOffset(IRandomAccessDiskIO io, ulong offset)
    {
        List<RecoveredCandidate> found = [];
        int readLen = (int)Math.Min(2048ul, io.TotalSizeBytes - offset);
        if (readLen < 512)
        {
            return found;
        }

        byte[] head;
        try
        {
            head = io.ReadBytes(offset, readLen);
        }
        catch
        {
            return found;
        }

        if (NtfsFilesystemEngine.IsValidBootSector(head))
        {
            RecoveredCandidate? ntfs = TryProbeNtfs(io, offset, head);
            if (ntfs != null)
            {
                found.Add(ntfs);
            }
        }

        RecoveredCandidate? fat = TryProbeFatOrExfat(io, offset);
        if (fat != null)
        {
            found.Add(fat);
        }

        if (head.Length >= 1200)
        {
            RecoveredCandidate? ext = TryProbeExt(io, offset, head);
            if (ext != null)
            {
                found.Add(ext);
            }
        }

        RecoveredCandidate? other = TryProbeOtherFs(io, offset, head);
        if (other != null)
        {
            found.Add(other);
        }

        return found;
    }

    private static RecoveredCandidate? TryProbeNtfs(IRandomAccessDiskIO io, ulong offset, byte[] boot)
    {
        try
        {
            ulong bps = boot.ReadU16LE(0x0B) ?? 512;
            ulong spc = boot.ReadU8(0x0D) ?? 8;
            ulong clusterSize = bps * spc;
            ulong bpbSectors = boot.ReadU64LE(0x28) ?? 0;
            ulong mftLcn = boot.ReadU64LE(0x30) ?? 4;
            ulong sizeBytes = (bpbSectors + 1) * bps;

            if (sizeBytes < 4ul * 1024 * 1024 || sizeBytes > io.TotalSizeBytes)
            {
                return null;
            }

            if (offset + sizeBytes <= io.TotalSizeBytes)
            {
                ulong mftOff = offset + mftLcn * clusterSize;
                bool hasMft = CheckMagic(io, mftOff, "FILE");
                ulong backupOff = offset + bpbSectors * bps;
                bool hasBackup = CheckMagic(io, backupOff + 3, "NTFS    ");

                if (hasMft || hasBackup)
                {
                    return BuildNtfsCandidate(
                        io,
                        offset,
                        sizeBytes,
                        hasBackup ? RecoveryConfidence.HighBackupBoot : RecoveryConfidence.MediumBootSector,
                        hasBackup ? "プライマリ & バックアップブート一致" : "プライマリブート + $MFT 検出",
                        "NTFS Volume");
                }
            }

            ulong spanToBackup = bpbSectors * bps;
            if (offset >= spanToBackup)
            {
                ulong origin = offset - spanToBackup;
                ulong mftOff = origin + mftLcn * clusterSize;
                bool hasMftAtOrigin = CheckMagic(io, mftOff, "FILE");

                if (hasMftAtOrigin && origin + sizeBytes <= io.TotalSizeBytes)
                {
                    return BuildNtfsCandidate(
                        io,
                        origin,
                        sizeBytes,
                        RecoveryConfidence.HighBackupBoot,
                        "先頭セクタ破損を末尾のNTFSバックアップブートセクタと$MFTから復元",
                        "Restored NTFS");
                }
            }
        }
        catch
        {
            return null;
        }

        return null;
    }

    private static RecoveredCandidate BuildNtfsCandidate(
        IRandomAccessDiskIO io,
        ulong origin,
        ulong sizeBytes,
        RecoveryConfidence confidence,
        string note,
        string fallbackLabel)
    {
        using SliceDiskIO slice = new(io, origin, sizeBytes);
        NtfsInspectionInfo? info = NtfsFilesystemEngine.Inspect(slice);
        List<PreviewFileEntry> files = [];

        try
        {
            files = NtfsFilesystemEngine.ListDirectory(slice);
        }
        catch
        {
            // Keep candidate even if directory index is unreadable.
        }

        string label = !string.IsNullOrWhiteSpace(info?.Label) ? info.Label : fallbackLabel;
        return new RecoveredCandidate
        {
            Id = Guid.NewGuid(),
            Filesystem = FilesystemKind.Ntfs,
            Label = label,
            StartOffsetBytes = origin,
            SizeBytes = sizeBytes,
            Confidence = confidence,
            TypeGuid = GptGuid.MsBasicData,
            MbrTypeCode = 0x07,
            PreviewFiles = files.Take(50).ToList(),
            Note = note,
            IsSelected = true
        };
    }

    private static RecoveredCandidate? TryProbeFatOrExfat(IRandomAccessDiskIO io, ulong offset)
    {
        try
        {
            ulong maxSlice = io.TotalSizeBytes - offset;
            if (maxSlice < 1024 * 1024)
            {
                return null;
            }

            using SliceDiskIO probeSlice = new(io, offset, maxSlice);
            FatInspectionInfo? info = FatExfatEngine.Inspect(probeSlice);
            if (info == null || info.TotalBytes < 1024 * 1024 || offset + info.TotalBytes > io.TotalSizeBytes)
            {
                return null;
            }

            using SliceDiskIO exactSlice = new(io, offset, info.TotalBytes);
            List<PreviewFileEntry> files = [];
            try
            {
                files = FatExfatEngine.ListRoot(exactSlice);
            }
            catch
            {
                // Ignore preview errors.
            }

            return new RecoveredCandidate
            {
                Id = Guid.NewGuid(),
                Filesystem = info.Kind,
                Label = info.Label,
                StartOffsetBytes = offset,
                SizeBytes = info.TotalBytes,
                Confidence = RecoveryConfidence.MediumBootSector,
                TypeGuid = info.IsEfiPartition ? GptGuid.EfiSystem : GptGuid.MsBasicData,
                MbrTypeCode = info.IsEfiPartition ? (byte)0xEF : GptGuid.MbrCode(info.Kind),
                PreviewFiles = files.Take(50).ToList(),
                Note = info.IsEfiPartition ? "EFIシステムパーティションを検出" : $"{info.Kind.ToRawName()} ブートセクタを検出",
                IsSelected = true
            };
        }
        catch
        {
            return null;
        }
    }

    private static RecoveredCandidate? TryProbeExt(IRandomAccessDiskIO io, ulong offset, byte[] block)
    {
        try
        {
            if (block.ReadU16LE(1024 + 0x38) != ExtFilesystemEngine.Magic)
            {
                return null;
            }

            if ((block.ReadU16LE(1024 + 0x5A) ?? 0) != 0)
            {
                return null;
            }

            ulong maxSlice = io.TotalSizeBytes - offset;
            if (maxSlice < 2ul * 1024 * 1024)
            {
                return null;
            }

            using SliceDiskIO probeSlice = new(io, offset, maxSlice);
            ExtInspectionInfo? info = ExtFilesystemEngine.Inspect(probeSlice);
            if (info == null || info.TotalBytes < 2ul * 1024 * 1024 || offset + info.TotalBytes > io.TotalSizeBytes)
            {
                return null;
            }

            using SliceDiskIO exactSlice = new(io, offset, info.TotalBytes);
            List<PreviewFileEntry> files = [];
            try
            {
                files = ExtFilesystemEngine.ListDirectory(exactSlice, 2);
            }
            catch
            {
                // Ignore preview errors.
            }

            string label = string.IsNullOrWhiteSpace(info.Label) ? $"{info.Kind.ToRawName()} Volume" : info.Label;
            string shortUuid = info.UuidString.Length >= 8 ? info.UuidString[..8] : info.UuidString;

            return new RecoveredCandidate
            {
                Id = Guid.NewGuid(),
                Filesystem = info.Kind,
                Label = label,
                StartOffsetBytes = offset,
                SizeBytes = info.TotalBytes,
                Confidence = RecoveryConfidence.MediumBootSector,
                TypeGuid = GptGuid.LinuxFilesystem,
                MbrTypeCode = 0x83,
                PreviewFiles = files.Take(50).ToList(),
                Note = $"EXT スーパーブロック (UUID: {shortUuid}...)",
                IsSelected = true
            };
        }
        catch
        {
            return null;
        }
    }

    private static RecoveredCandidate? TryProbeOtherFs(IRandomAccessDiskIO io, ulong offset, byte[] head)
    {
        if (head.Length < 64)
        {
            return null;
        }

        ulong maxSlice = io.TotalSizeBytes - offset;
        if (maxSlice < 2ul * 1024 * 1024)
        {
            return null;
        }

        try
        {
            using SliceDiskIO slice = new(io, offset, maxSlice);
            OtherFsInspectionInfo? info = OtherFilesystemInspector.Inspect(slice);
            if (info == null || info.TotalBytes < 2ul * 1024 * 1024 || offset + info.TotalBytes > io.TotalSizeBytes)
            {
                return null;
            }

            return new RecoveredCandidate
            {
                Id = Guid.NewGuid(),
                Filesystem = info.Kind,
                Label = info.Label,
                StartOffsetBytes = offset,
                SizeBytes = info.TotalBytes,
                Confidence = RecoveryConfidence.MediumBootSector,
                TypeGuid = GptGuid.TypeGuid(info.Kind),
                MbrTypeCode = GptGuid.MbrCode(info.Kind),
                PreviewFiles = [],
                Note = info.DetailNote,
                IsSelected = true
            };
        }
        catch
        {
            return null;
        }
    }

    private static RecoveredCandidate? InspectCandidate(
        IRandomAccessDiskIO io,
        ulong offset,
        ulong hintSize,
        string hintLabel,
        string hintTypeGuid,
        RecoveryConfidence confidence,
        string note)
    {
        if (offset + hintSize > io.TotalSizeBytes)
        {
            return null;
        }

        try
        {
            using SliceDiskIO slice = new(io, offset, hintSize);

            NtfsInspectionInfo? ntfs = NtfsFilesystemEngine.Inspect(slice);
            if (ntfs != null)
            {
                List<PreviewFileEntry> files = TryListNtfs(slice);
                string label = !string.IsNullOrWhiteSpace(ntfs.Label)
                    ? ntfs.Label
                    : (string.IsNullOrWhiteSpace(hintLabel) ? "NTFS" : hintLabel);

                return new RecoveredCandidate
                {
                    Id = Guid.NewGuid(),
                    Filesystem = FilesystemKind.Ntfs,
                    Label = label,
                    StartOffsetBytes = offset,
                    SizeBytes = hintSize,
                    Confidence = confidence,
                    TypeGuid = GptGuid.MsBasicData,
                    MbrTypeCode = 0x07,
                    PreviewFiles = files.Take(50).ToList(),
                    Note = note,
                    IsSelected = true
                };
            }

            ExtInspectionInfo? ext = ExtFilesystemEngine.Inspect(slice);
            if (ext != null)
            {
                List<PreviewFileEntry> files = TryListExt(slice);
                string label = !string.IsNullOrWhiteSpace(ext.Label)
                    ? ext.Label
                    : (string.IsNullOrWhiteSpace(hintLabel) ? ext.Kind.ToRawName() : hintLabel);

                return new RecoveredCandidate
                {
                    Id = Guid.NewGuid(),
                    Filesystem = ext.Kind,
                    Label = label,
                    StartOffsetBytes = offset,
                    SizeBytes = hintSize,
                    Confidence = confidence,
                    TypeGuid = GptGuid.LinuxFilesystem,
                    MbrTypeCode = 0x83,
                    PreviewFiles = files.Take(50).ToList(),
                    Note = note,
                    IsSelected = true
                };
            }

            FatInspectionInfo? fat = FatExfatEngine.Inspect(slice);
            if (fat != null)
            {
                List<PreviewFileEntry> files = TryListFat(slice);
                string label = string.IsNullOrWhiteSpace(fat.Label) ? hintLabel : fat.Label;

                return new RecoveredCandidate
                {
                    Id = Guid.NewGuid(),
                    Filesystem = fat.Kind,
                    Label = label,
                    StartOffsetBytes = offset,
                    SizeBytes = hintSize,
                    Confidence = confidence,
                    TypeGuid = fat.IsEfiPartition ? GptGuid.EfiSystem : GptGuid.MsBasicData,
                    MbrTypeCode = GptGuid.MbrCode(fat.Kind),
                    PreviewFiles = files.Take(50).ToList(),
                    Note = note,
                    IsSelected = true
                };
            }

            OtherFsInspectionInfo? other = OtherFilesystemInspector.Inspect(slice);
            FilesystemKind fs = other?.Kind ?? InferFilesystem(hintTypeGuid);
            string fallback = other?.Label ?? (string.IsNullOrWhiteSpace(hintLabel) ? fs.ToRawName() : hintLabel);

            return new RecoveredCandidate
            {
                Id = Guid.NewGuid(),
                Filesystem = fs,
                Label = fallback,
                StartOffsetBytes = offset,
                SizeBytes = hintSize,
                Confidence = confidence,
                TypeGuid = hintTypeGuid,
                MbrTypeCode = GptGuid.MbrCode(fs),
                PreviewFiles = [],
                Note = note,
                IsSelected = true
            };
        }
        catch
        {
            return null;
        }
    }

    private static List<PreviewFileEntry> TryListNtfs(IRandomAccessDiskIO slice)
    {
        try { return NtfsFilesystemEngine.ListDirectory(slice); }
        catch { return []; }
    }

    private static List<PreviewFileEntry> TryListExt(IRandomAccessDiskIO slice)
    {
        try { return ExtFilesystemEngine.ListDirectory(slice, 2); }
        catch { return []; }
    }

    private static List<PreviewFileEntry> TryListFat(IRandomAccessDiskIO slice)
    {
        try { return FatExfatEngine.ListRoot(slice); }
        catch { return []; }
    }

    private static FilesystemKind InferFilesystem(string guid) => guid.ToUpperInvariant() switch
    {
        GptGuid.EfiSystem => FilesystemKind.EfiSystem,
        GptGuid.AppleApfs => FilesystemKind.Apfs,
        GptGuid.AppleHfsPlus => FilesystemKind.HfsPlus,
        GptGuid.LinuxFilesystem => FilesystemKind.Ext3,
        _ => FilesystemKind.Unknown
    };

    private static bool CheckMagic(IRandomAccessDiskIO io, ulong offset, string ascii)
    {
        int len = ascii.Length;
        if (offset + (ulong)len > io.TotalSizeBytes)
        {
            return false;
        }

        try
        {
            byte[] data = io.ReadBytes(offset, len);
            return data.ReadAscii(0, len) == ascii;
        }
        catch
        {
            return false;
        }
    }

    private static List<RecoveredCandidate> Deduplicate(List<RecoveredCandidate> list)
    {
        Dictionary<string, RecoveredCandidate> map = [];

        foreach (RecoveredCandidate item in list)
        {
            string key = $"{item.StartOffsetBytes}-{item.SizeBytes}-{item.Filesystem.ToRawName()}";
            if (map.TryGetValue(key, out RecoveredCandidate? existing))
            {
                if (item.Confidence > existing.Confidence)
                {
                    map[key] = item;
                }
            }
            else
            {
                map[key] = item;
            }
        }

        List<RecoveredCandidate> sorted = [.. map.Values];
        sorted.Sort((a, b) =>
        {
            int cmp = a.StartOffsetBytes.CompareTo(b.StartOffsetBytes);
            return cmp != 0 ? cmp : b.Confidence.CompareTo(a.Confidence);
        });
        return sorted;
    }

    private static List<RecoveredCandidate> MarkOptimalNonOverlapping(List<RecoveredCandidate> sorted)
    {
        foreach (RecoveredCandidate item in sorted)
        {
            item.IsSelected = false;
        }

        List<int> ranked = Enumerable.Range(0, sorted.Count).ToList();
        ranked.Sort((lhs, rhs) =>
        {
            int confCmp = sorted[rhs].Confidence.CompareTo(sorted[lhs].Confidence);
            return confCmp != 0 ? confCmp : sorted[rhs].SizeBytes.CompareTo(sorted[lhs].SizeBytes);
        });

        List<(ulong Start, ulong End)> chosen = [];
        foreach (int idx in ranked)
        {
            RecoveredCandidate cand = sorted[idx];
            bool overlaps = chosen.Any(r => cand.StartOffsetBytes < r.End && cand.EndOffsetBytes > r.Start);
            if (!overlaps)
            {
                cand.IsSelected = true;
                chosen.Add((cand.StartOffsetBytes, cand.EndOffsetBytes));
            }
        }

        return sorted;
    }
}
