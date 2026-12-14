using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace KanoAyuPartitionMagic.Models;

public enum ScanDepth
{
    Quick,
    Deep
}

public static class ScanDepthExtensions
{
    public static string ToDisplayName(this ScanDepth depth) => depth switch
    {
        ScanDepth.Quick => "クイックスキャン (推奨・高速)",
        ScanDepth.Deep => "ディープスキャン (精密・全セクタ)",
        _ => "クイックスキャン (推奨・高速)"
    };
}

public enum RecoveryConfidence
{
    LowSignature = 1,
    MediumBootSector = 2,
    HighBackupBoot = 3,
    ExactBackupGpt = 4
}

public static class RecoveryConfidenceExtensions
{
    public static string ToBadgeText(this RecoveryConfidence conf) => conf switch
    {
        RecoveryConfidence.ExactBackupGpt => "バックアップGPT完全一致",
        RecoveryConfidence.HighBackupBoot => "バックアップブートから復元",
        RecoveryConfidence.MediumBootSector => "ブートセクタ検出",
        _ => "署名スキャン検出"
    };
}

public sealed class PreviewFileEntry
{
    [JsonPropertyName("id")]
    public string Id { get; set; } = string.Empty;

    [JsonPropertyName("name")]
    public string Name { get; set; } = string.Empty;

    [JsonPropertyName("isDirectory")]
    public bool IsDirectory { get; set; }

    [JsonPropertyName("sizeBytes")]
    public ulong SizeBytes { get; set; }

    [JsonPropertyName("inodeOrRecord")]
    public ulong InodeOrRecord { get; set; }

    [JsonIgnore]
    public string SizeFormatted => IsDirectory ? "フォルダ" : ByteFormatter.Format(SizeBytes);

    [JsonIgnore]
    public string IconGlyph => IsDirectory ? "📁" : "📄";
}

public sealed class RecoveredCandidate : INotifyPropertyChanged
{
    private bool _isSelected = true;

    public event PropertyChangedEventHandler? PropertyChanged;

    [JsonPropertyName("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [JsonPropertyName("filesystem")]
    public FilesystemKind Filesystem { get; set; } = FilesystemKind.Unknown;

    [JsonPropertyName("label")]
    public string Label { get; set; } = string.Empty;

    [JsonPropertyName("startOffsetBytes")]
    public ulong StartOffsetBytes { get; set; }

    [JsonPropertyName("sizeBytes")]
    public ulong SizeBytes { get; set; }

    [JsonPropertyName("confidence")]
    public RecoveryConfidence Confidence { get; set; } = RecoveryConfidence.LowSignature;

    [JsonPropertyName("typeGuid")]
    public string TypeGuid { get; set; } = string.Empty;

    [JsonPropertyName("mbrTypeCode")]
    public byte MbrTypeCode { get; set; }

    [JsonPropertyName("previewFiles")]
    public List<PreviewFileEntry> PreviewFiles { get; set; } = [];

    [JsonPropertyName("note")]
    public string Note { get; set; } = string.Empty;

    [JsonPropertyName("isSelected")]
    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (_isSelected == value)
            {
                return;
            }

            _isSelected = value;
            NotifyChanged();
        }
    }

    [JsonIgnore]
    public ulong EndOffsetBytes => StartOffsetBytes + SizeBytes;

    [JsonIgnore]
    public string FilesystemRaw => Filesystem.ToRawName();

    [JsonIgnore]
    public string ConfidenceBadge => Confidence.ToBadgeText();

    [JsonIgnore]
    public bool SupportsBrowse => Filesystem.CanBrowseInApp();

    [JsonIgnore]
    public string DetailText =>
        $"開始位置: {ByteFormatter.Format(StartOffsetBytes)} • サイズ: {ByteFormatter.Format(SizeBytes)} • {Note}";

    private void NotifyChanged([CallerMemberName] string? prop = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}

public sealed class ScanProgressInfo
{
    public double FractionCompleted { get; init; }
    public ulong ScannedBytes { get; init; }
    public ulong TotalBytes { get; init; }
    public int FoundCount { get; init; }
    public string StatusText { get; init; } = string.Empty;
}

public enum CorruptScenario
{
    WipePrimaryGpt,
    WipeBothGptAndNtfsBoot
}

public static class CorruptScenarioExtensions
{
    public static string ToDisplayName(this CorruptScenario scenario) => scenario switch
    {
        CorruptScenario.WipePrimaryGpt => "GPT先頭34セクタのみ消去 (バックアップGPT生存)",
        CorruptScenario.WipeBothGptAndNtfsBoot => "GPT前後完全消去 + NTFS先頭ブート破損 (重度障害)",
        _ => "GPT先頭34セクタのみ消去"
    };
}
