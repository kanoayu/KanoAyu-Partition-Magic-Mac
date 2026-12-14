using System.IO;
using System.Windows;
using KanoAyuPartitionMagic.Engine;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.Services;
using KanoAyuPartitionMagic.Views;

namespace KanoAyuPartitionMagic;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length >= 2 && e.Args[0].Equals("--cli-worker", StringComparison.OrdinalIgnoreCase))
        {
            int code = CliWorkerRunner.Run(e.Args[1]);
            Shutdown(code);
            return;
        }

        if (e.Args.Length >= 1 && e.Args[0].Equals("--self-test", StringComparison.OrdinalIgnoreCase))
        {
            int code = RunSelfTest();
            Shutdown(code);
            return;
        }

        SettingsService.RegisterLaunchInfo();
        MainWindow window = new();
        MainWindow = window;
        window.Show();
    }

    private int RunSelfTest()
    {
        try
        {
            AppSettings settings = SettingsService.Load();
            List<DiskDevice> disks = WmiDiskEnumerator.EnumeratePhysicalDisks(settings);
            object? style = TryFindResource("FluentWindowStyle");

            string summary = $"[SELF-TEST OK] Elevated={Win32PrivilegeHelper.IsElevated()}, "
                + $"StyleLoaded={style != null}, PhysicalDisks={disks.Count}";

            foreach (DiskDevice disk in disks)
            {
                summary += $"{Environment.NewLine}  - {disk.DisplayName} | {disk.SizeFormatted} | {disk.SchemeLabel} | {disk.ProtectionMode} | Parts={disk.Partitions.Count}";
            }

            Console.WriteLine(summary);
            SettingsService.AppendLogFile(summary);
            string reportFile = Path.Combine(Path.GetTempPath(), "kapm-win-selftest.txt");
            File.WriteAllText(reportFile, summary);
            return style != null && disks.Count > 0 ? 0 : 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"[SELF-TEST FAIL] {ex}");
            return 1;
        }
    }
}
