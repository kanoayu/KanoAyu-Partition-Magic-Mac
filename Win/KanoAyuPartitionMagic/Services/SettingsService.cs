using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Services;

public sealed class AppSettings
{
    [JsonPropertyName("defaultBackupDirectory")]
    public string DefaultBackupDirectory { get; set; } = SettingsService.GetDefaultBackupDir();

    [JsonPropertyName("autoBackupBeforeApply")]
    public bool AutoBackupBeforeApply { get; set; } = true;

    [JsonPropertyName("defaultScanDepth")]
    public string DefaultScanDepth { get; set; } = "Quick";

    [JsonPropertyName("recentImagePaths")]
    public List<string> RecentImagePaths { get; set; } = [];

    [JsonPropertyName("manuallyLockedDiskIds")]
    public List<string> ManuallyLockedDiskIds { get; set; } = [];
}

public static class SettingsService
{
    public const string RegistrySubKeyPath = @"Software\KanoAyu\PartitionMagic";

    public static string ConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "KanoAyuPartitionMagic");

    public static string ConfigFilePath => Path.Combine(ConfigDirectory, "settings.json");

    public static string LogDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "KanoAyuPartitionMagic", "Logs");

    public static string GetDefaultBackupDir()
    {
        string docs = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
        if (string.IsNullOrWhiteSpace(docs))
        {
            docs = Path.GetTempPath();
        }

        return Path.Combine(docs, "KanoAyuPartitionMagic_Backups");
    }

    public static AppSettings Load()
    {
        try
        {
            if (!File.Exists(ConfigFilePath))
            {
                return new AppSettings();
            }

            string json = File.ReadAllText(ConfigFilePath);
            AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, KapmJsonOptions.Indented);
            return loaded ?? new AppSettings();
        }
        catch
        {
            return new AppSettings();
        }
    }

    public static void Save(AppSettings settings)
    {
        try
        {
            Directory.CreateDirectory(ConfigDirectory);
            string json = JsonSerializer.Serialize(settings, KapmJsonOptions.Indented);
            File.WriteAllText(ConfigFilePath, json);
        }
        catch
        {
            // Keep app responsive even if roaming profile is read-only.
        }
    }

    public static void RegisterLaunchInfo()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.CreateSubKey(RegistrySubKeyPath);
            if (key == null)
            {
                return;
            }

            key.SetValue("InstallPath", AppContext.BaseDirectory, RegistryValueKind.String);
            key.SetValue("Version", "1.0.0", RegistryValueKind.String);
            key.SetValue("LastLaunchIso", DateTimeOffset.Now.ToString("O"), RegistryValueKind.String);
        }
        catch
        {
            // Ignore registry permission errors in restricted sandboxes.
        }
    }

    public static void AppendLogFile(string message)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);
            string file = Path.Combine(LogDirectory, $"kapm-{DateTime.Now:yyyyMMdd}.log");
            string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}";
            File.AppendAllText(file, line);
        }
        catch
        {
            // Logging must never crash disk operations.
        }
    }
}
