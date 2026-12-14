using System.IO;
using System.Text;
using System.Text.Json;
using KanoAyuPartitionMagic.Engine;
using KanoAyuPartitionMagic.Models;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace KanoAyuPartitionMagic.Tests;

[TestClass]
public sealed class PartitionEngineTests
{
    private readonly List<string> _tempFiles = [];

    [TestCleanup]
    public void Cleanup()
    {
        foreach (string path in _tempFiles)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
                // Ignore temp cleanup race.
            }
        }

        _tempFiles.Clear();
    }

    private (string Path, Win32RawDiskIO Io) MakeTempImage(int sizeMiB)
    {
        string path = Path.Combine(Path.GetTempPath(), $"kapm-win-test-{Guid.NewGuid():N}.img");
        _tempFiles.Add(path);

        ulong bytes = (ulong)sizeMiB * 1024 * 1024;
        VhdImageHelper.CreateRawImage(path, bytes);
        Win32RawDiskIO io = new(path, AccessMode.ReadWrite, bytes, 512);
        return (path, io);
    }

    [TestMethod]
    public void GptGuidMixedEndianAndCrc32MatchSpec()
    {
        uint crc = Crc32.Compute(Encoding.ASCII.GetBytes("123456789"));
        Assert.AreEqual(0xCBF4_3926u, crc);

        byte[] encoded = GptGuid.Encode(GptGuid.EfiSystem);
        Assert.AreEqual(16, encoded.Length);
        CollectionAssert.AreEqual(
            new byte[] { 0x28, 0x73, 0x2A, 0xC1, 0x1F, 0xF8, 0xD2, 0x11 },
            encoded[..8]);
        Assert.AreEqual(GptGuid.EfiSystem, GptGuid.Decode(encoded));
    }

    [TestMethod]
    public void GptMbrRoundTripAndPtBackupSchemaCompat()
    {
        (_, Win32RawDiskIO io) = MakeTempImage(64);
        using (io)
        {
            RawPartitionRecord rec1 = new()
            {
                TypeGuid = GptGuid.MsBasicData,
                PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                StartLBA = 2048,
                EndLBA = 67583,
                Attributes = 0,
                Name = "WinData",
                MbrTypeCode = 0x07,
                IsBootable = false
            };

            PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), [rec1]);

            ParsedPartitionTable parsed = PartitionTableEngine.ReadTable(io);
            Assert.AreEqual(TableScheme.Gpt, parsed.Scheme);
            Assert.AreEqual(1, parsed.Records.Count);
            Assert.AreEqual("WinData", parsed.Records[0].Name);
            Assert.AreEqual(2048ul, parsed.Records[0].StartLBA);

            PtBackupArchive backup = PartitionTableEngine.ExportBackup(io, "test-disk");
            string json = JsonSerializer.Serialize(backup, KapmJsonOptions.Indented);
            Assert.IsTrue(json.Contains("\"schemaVersion\": \"1.0\""));
            Assert.IsTrue(json.Contains("\"headBase64\""));
            Assert.IsTrue(json.Contains("\"tailBase64\""));

            PtBackupArchive? roundTripped = JsonSerializer.Deserialize<PtBackupArchive>(json, KapmJsonOptions.Compact);
            Assert.IsNotNull(roundTripped);

            io.WriteBytes(0, new byte[34 * 512]);
            ParsedPartitionTable wiped = PartitionTableEngine.ReadTable(io);
            Assert.AreNotEqual(TableScheme.Gpt, wiped.Scheme);

            PartitionTableEngine.RestoreBackup(io, roundTripped!);
            ParsedPartitionTable restored = PartitionTableEngine.ReadTable(io);
            Assert.AreEqual(TableScheme.Gpt, restored.Scheme);
            Assert.AreEqual(1, restored.Records.Count);
            Assert.AreEqual("WinData", restored.Records[0].Name);

            PartitionTableEngine.WriteMbrTable(io, 0x1234_5678u, [rec1]);
            ParsedPartitionTable mbr = PartitionTableEngine.ReadTable(io);
            Assert.AreEqual(TableScheme.Mbr, mbr.Scheme);
            Assert.AreEqual(0x1234_5678u, mbr.MbrSignature);
            Assert.AreEqual(1, mbr.Records.Count);
            Assert.AreEqual((byte)0x07, mbr.Records[0].MbrTypeCode);
        }
    }

    [TestMethod]
    public void Ext3FormatInspectRelabelAndBrowse()
    {
        (_, Win32RawDiskIO io) = MakeTempImage(48);
        using (io)
        {
            const ulong partStart = 1024 * 1024;
            const ulong partSize = 32 * 1024 * 1024;
            using SliceDiskIO slice = new(io, partStart, partSize);

            ExtFilesystemEngine.FormatExt3(slice, "LinuxData");

            ExtInspectionInfo? info = ExtFilesystemEngine.Inspect(slice);
            Assert.IsNotNull(info);
            Assert.AreEqual(FilesystemKind.Ext3, info!.Kind);
            Assert.IsTrue(info.HasJournal);
            Assert.AreEqual("LinuxData", info.Label);
            Assert.IsTrue(info.FreeBytes > 16ul * 1024 * 1024);

            ExtFilesystemEngine.UpdateLabel(slice, "RenamedExt3");
            ExtInspectionInfo? updated = ExtFilesystemEngine.Inspect(slice);
            Assert.AreEqual("RenamedExt3", updated?.Label);

            List<PreviewFileEntry> rootFiles = ExtFilesystemEngine.ListDirectory(slice, 2);
            Assert.IsTrue(rootFiles.Any(f => f.Name == "lost+found" && f.IsDirectory));
        }
    }

    [TestMethod]
    public void NtfsFormatInspectRelabelAndBackupBootFallback()
    {
        (_, Win32RawDiskIO io) = MakeTempImage(48);
        using (io)
        {
            const ulong partStart = 1024 * 1024;
            const ulong partSize = 32 * 1024 * 1024;
            using SliceDiskIO slice = new(io, partStart, partSize);

            NtfsFilesystemEngine.FormatNtfs(slice, "WinDrive");

            NtfsInspectionInfo? info = NtfsFilesystemEngine.Inspect(slice);
            Assert.IsNotNull(info);
            Assert.AreEqual("WinDrive", info!.Label);
            Assert.AreEqual("3.1", info.VersionText);
            Assert.IsFalse(info.IsDirty);
            Assert.IsTrue(info.FreeBytes > 16ul * 1024 * 1024);

            NtfsFilesystemEngine.UpdateLabel(slice, "WinBackup");
            NtfsInspectionInfo? relabeled = NtfsFilesystemEngine.Inspect(slice);
            Assert.AreEqual("WinBackup", relabeled?.Label);

            List<PreviewFileEntry> rootFiles = NtfsFilesystemEngine.ListDirectory(slice, 5);
            Assert.AreEqual(0, rootFiles.Count);

            slice.WriteBytes(0, new byte[512]);
            NtfsInspectionInfo? fallbackInfo = NtfsFilesystemEngine.Inspect(slice);
            Assert.IsNotNull(fallbackInfo);
            Assert.AreEqual("WinBackup", fallbackInfo!.Label);
        }
    }

    [TestMethod]
    public void Fat32AndExfatFormatInspectRelabelAndBrowse()
    {
        (_, Win32RawDiskIO io) = MakeTempImage(80);
        using (io)
        {
            const ulong p1Start = 1024 * 1024;
            const ulong p1Size = 32 * 1024 * 1024;
            using SliceDiskIO fatSlice = new(io, p1Start, p1Size);
            FatExfatEngine.FormatFat32(fatSlice, "USBDRIVE");

            FatInspectionInfo? fatInfo = FatExfatEngine.Inspect(fatSlice);
            Assert.IsNotNull(fatInfo);
            Assert.AreEqual(FilesystemKind.Fat32, fatInfo!.Kind);
            Assert.AreEqual("USBDRIVE", fatInfo.Label);

            FatExfatEngine.UpdateLabel(fatSlice, "FAT32OK");
            Assert.AreEqual("FAT32OK", FatExfatEngine.Inspect(fatSlice)?.Label);
            Assert.AreEqual(0, FatExfatEngine.ListRoot(fatSlice).Count);

            const ulong p2Start = 36 * 1024 * 1024;
            const ulong p2Size = 32 * 1024 * 1024;
            using SliceDiskIO exfatSlice = new(io, p2Start, p2Size);
            FatExfatEngine.FormatExfat(exfatSlice, "SharedExFAT");

            FatInspectionInfo? exInfo = FatExfatEngine.Inspect(exfatSlice);
            Assert.IsNotNull(exInfo);
            Assert.AreEqual(FilesystemKind.Exfat, exInfo!.Kind);
            Assert.AreEqual("SharedExFAT", exInfo.Label);

            FatExfatEngine.UpdateLabel(exfatSlice, "NewExFAT");
            Assert.AreEqual("NewExFAT", FatExfatEngine.Inspect(exfatSlice)?.Label);
            Assert.AreEqual(0, FatExfatEngine.ListRoot(exfatSlice).Count);
        }
    }

    [TestMethod]
    public void FixedVhdCreationPreservesFooterThroughRawIo()
    {
        string vhdPath = Path.Combine(Path.GetTempPath(), $"kapm-vhd-{Guid.NewGuid():N}.vhd");
        _tempFiles.Add(vhdPath);

        const ulong diskSize = 32ul * 1024 * 1024;
        DiskDevice created = WmiDiskEnumerator.CreateVirtualImage(vhdPath, diskSize, TableScheme.Gpt);

        Assert.AreEqual(diskSize, created.TotalSizeBytes);
        Assert.AreEqual(TableScheme.Gpt, created.TableScheme);
        Assert.IsTrue(VhdImageHelper.ValidateFixedVhd(vhdPath));
        Assert.AreEqual((long)(diskSize + 512), new FileInfo(vhdPath).Length);
    }

    [TestMethod]
    public void RecoveryFromBackupGptAfterPrimaryWipe()
    {
        (_, Win32RawDiskIO io) = MakeTempImage(96);
        using (io)
        {
            const ulong blk = 512;
            const ulong p1Start = 1024 * 1024;
            const ulong p1Size = 32 * 1024 * 1024;
            const ulong p2Start = 33 * 1024 * 1024;
            const ulong p2Size = 32 * 1024 * 1024;

            RawPartitionRecord rec1 = new()
            {
                TypeGuid = GptGuid.MsBasicData,
                PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                StartLBA = p1Start / blk,
                EndLBA = (p1Start + p1Size) / blk - 1,
                Name = "WinNTFS",
                MbrTypeCode = 0x07
            };
            RawPartitionRecord rec2 = new()
            {
                TypeGuid = GptGuid.LinuxFilesystem,
                PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
                StartLBA = p2Start / blk,
                EndLBA = (p2Start + p2Size) / blk - 1,
                Name = "LinuxExt3",
                MbrTypeCode = 0x83
            };

            PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), [rec1, rec2]);
            using (SliceDiskIO s1 = new(io, p1Start, p1Size)) NtfsFilesystemEngine.FormatNtfs(s1, "WinNTFS");
            using (SliceDiskIO s2 = new(io, p2Start, p2Size)) ExtFilesystemEngine.FormatExt3(s2, "LinuxExt3");

            io.WriteBytes(0, new byte[34 * 512]);

            List<RecoveredCandidate> candidates = PartitionRecoveryEngine.Scan(io, ScanDepth.Quick);
            Assert.IsTrue(candidates.Count >= 2);
            Assert.IsTrue(candidates.Any(c => c.Filesystem == FilesystemKind.Ntfs && c.StartOffsetBytes == p1Start && c.SizeBytes == p1Size && c.Confidence == RecoveryConfidence.ExactBackupGpt));
            Assert.IsTrue(candidates.Any(c => c.Filesystem == FilesystemKind.Ext3 && c.StartOffsetBytes == p2Start && c.SizeBytes == p2Size && c.Confidence == RecoveryConfidence.ExactBackupGpt));
        }
    }

    [TestMethod]
    public void DeepRecoveryWithWipedGptAndDamagedNtfsPrimaryBoot()
    {
        (string imgPath, Win32RawDiskIO io) = MakeTempImage(96);
        const ulong p1Start = 1024 * 1024;
        const ulong p1Size = 32 * 1024 * 1024;
        const ulong p2Start = 33 * 1024 * 1024;
        const ulong p2Size = 32 * 1024 * 1024;

        List<RecoveredCandidate> candidates;
        using (io)
        {
            using (SliceDiskIO s1 = new(io, p1Start, p1Size)) NtfsFilesystemEngine.FormatNtfs(s1, "DamagedBootWin");
            using (SliceDiskIO s2 = new(io, p2Start, p2Size)) ExtFilesystemEngine.FormatExt3(s2, "SurvivingExt3");

            io.WriteBytes(p1Start, new byte[512]);

            candidates = PartitionRecoveryEngine.Scan(io, ScanDepth.Deep);
            RecoveredCandidate? ntfsFound = candidates.FirstOrDefault(c => c.Filesystem == FilesystemKind.Ntfs);
            RecoveredCandidate? extFound = candidates.FirstOrDefault(c => c.Filesystem == FilesystemKind.Ext3);

            Assert.IsNotNull(ntfsFound);
            Assert.AreEqual(p1Start, ntfsFound!.StartOffsetBytes);
            Assert.AreEqual(p1Size, ntfsFound.SizeBytes);
            Assert.AreEqual(RecoveryConfidence.HighBackupBoot, ntfsFound.Confidence);
            Assert.AreEqual("DamagedBootWin", ntfsFound.Label);

            Assert.IsNotNull(extFound);
            Assert.AreEqual(p2Start, extFound!.StartOffsetBytes);
            Assert.AreEqual(p2Size, extFound.SizeBytes);
            Assert.AreEqual("SurvivingExt3", extFound.Label);
        }

        ExecutionBatchPlan recoverPlan = new()
        {
            SchemaVersion = "1.0",
            DiskId = $"img:{imgPath}",
            TargetKind = DiskTargetKind.DiskImage,
            RawDevicePath = imgPath,
            BsdDiskName = Path.GetFileName(imgPath),
            TotalDiskBytes = 96ul * 1024 * 1024,
            LogicalBlockSize = 512,
            Operations =
            [
                new PendingDiskOperation
                {
                    DiskId = $"img:{imgPath}",
                    TargetKind = DiskTargetKind.DiskImage,
                    RawDevicePath = imgPath,
                    BsdDiskName = Path.GetFileName(imgPath),
                    LogicalBlockSize = 512,
                    TotalDiskBytes = 96ul * 1024 * 1024,
                    Kind = OperationKind.RecoverTable,
                    SummaryText = "Recover GPT + heal NTFS primary boot",
                    NewTableScheme = TableScheme.Gpt,
                    RecoveredSpecs = candidates.Where(c => c.IsSelected).Select(c => new RecoveryPartitionSpec
                    {
                        Label = c.Label,
                        Filesystem = c.Filesystem,
                        StartOffsetBytes = c.StartOffsetBytes,
                        SizeBytes = c.SizeBytes,
                        TypeGuid = c.TypeGuid,
                        MbrTypeCode = c.MbrTypeCode
                    }).ToList()
                }
            ]
        };

        OperationExecutor.ExecuteInProcess(recoverPlan);

        using Win32RawDiskIO verifyIo = new(imgPath, AccessMode.ReadOnly, 96ul * 1024 * 1024, 512);
        byte[] healedBoot = verifyIo.ReadBytes(p1Start, 512);
        Assert.IsTrue(NtfsFilesystemEngine.IsValidBootSector(healedBoot));
    }

    [TestMethod]
    public void OverlapSafePartitionMoveForwardAndBackward()
    {
        (_, Win32RawDiskIO io) = MakeTempImage(80);
        using (io)
        {
            const ulong srcStart = 4ul * 1024 * 1024;
            const ulong partSize = 24ul * 1024 * 1024;
            const ulong rightDst = 16ul * 1024 * 1024;
            const ulong leftDst = 8ul * 1024 * 1024;

            using (SliceDiskIO srcSlice = new(io, srcStart, partSize))
            {
                ExtFilesystemEngine.FormatExt3(srcSlice, "MovedExt3");
            }

            BlockMoverService.MoveRange(io, srcStart, rightDst, partSize);
            using (SliceDiskIO rightSlice = new(io, rightDst, partSize))
            {
                ExtInspectionInfo? movedRight = ExtFilesystemEngine.Inspect(rightSlice);
                Assert.AreEqual(FilesystemKind.Ext3, movedRight?.Kind);
                Assert.AreEqual("MovedExt3", movedRight?.Label);
            }

            BlockMoverService.MoveRange(io, rightDst, leftDst, partSize);
            using (SliceDiskIO leftSlice = new(io, leftDst, partSize))
            {
                ExtInspectionInfo? movedLeft = ExtFilesystemEngine.Inspect(leftSlice);
                Assert.AreEqual(FilesystemKind.Ext3, movedLeft?.Kind);
                Assert.AreEqual("MovedExt3", movedLeft?.Label);
                Assert.IsTrue(ExtFilesystemEngine.ListDirectory(leftSlice, 2).Any(f => f.Name == "lost+found"));
            }
        }
    }

    [TestMethod]
    public void CliWorkerBatchExecutionOnVirtualImage()
    {
        (string imgPath, Win32RawDiskIO io) = MakeTempImage(64);
        using (io)
        {
            PartitionTableEngine.WriteGptTable(io, Guid.NewGuid().ToString("D").ToUpperInvariant(), []);
        }

        PendingDiskOperation opCreate = new()
        {
            DiskId = $"img:{imgPath}",
            TargetKind = DiskTargetKind.DiskImage,
            RawDevicePath = imgPath,
            BsdDiskName = Path.GetFileName(imgPath),
            LogicalBlockSize = 512,
            TotalDiskBytes = 64ul * 1024 * 1024,
            Kind = OperationKind.CreatePartition,
            SummaryText = "Create NTFS partition",
            NewStartBytes = 1024 * 1024,
            NewSizeBytes = 32ul * 1024 * 1024,
            NewLabel = "BatchWin",
            NewFilesystem = FilesystemKind.Ntfs
        };

        ExecutionBatchPlan plan = new()
        {
            SchemaVersion = "1.0",
            CreatedAtIso = "2026-12-15T00:00:00Z",
            DiskId = $"img:{imgPath}",
            TargetKind = DiskTargetKind.DiskImage,
            RawDevicePath = imgPath,
            BsdDiskName = Path.GetFileName(imgPath),
            TotalDiskBytes = 64ul * 1024 * 1024,
            LogicalBlockSize = 512,
            BackupFilePath = null,
            Operations = [opCreate]
        };

        string planPath = Path.Combine(Path.GetTempPath(), $"kapm-plan-{Guid.NewGuid():N}.json");
        _tempFiles.Add(planPath);
        File.WriteAllText(planPath, JsonSerializer.Serialize(plan, KapmJsonOptions.Indented));

        int code = CliWorkerRunner.Run(planPath);
        Assert.AreEqual(0, code);

        using Win32RawDiskIO readIo = new(imgPath, AccessMode.ReadOnly, 64ul * 1024 * 1024, 512);
        ParsedPartitionTable parsed = PartitionTableEngine.ReadTable(readIo);
        Assert.AreEqual(TableScheme.Gpt, parsed.Scheme);
        Assert.AreEqual(1, parsed.Records.Count);
        Assert.AreEqual("BatchWin", parsed.Records[0].Name);

        using SliceDiskIO slice = new(readIo, 1024 * 1024, 32ul * 1024 * 1024);
        Assert.AreEqual("BatchWin", NtfsFilesystemEngine.Inspect(slice)?.Label);
    }
}
