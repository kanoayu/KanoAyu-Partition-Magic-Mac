using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class TestLabWindow : Window
{
    private readonly DiskManagerViewModel _vm;
    private readonly List<CorruptScenario> _scenarios =
    [
        CorruptScenario.WipePrimaryGpt,
        CorruptScenario.WipeBothGptAndNtfsBoot
    ];

    public TestLabWindow(DiskManagerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;

        if (_vm.SelectedDisk?.CanCorruptInTestLab == true)
        {
            CorruptSection.Visibility = Visibility.Visible;
            ScenarioCombo.ItemsSource = _scenarios.Select(s => s.ToDisplayName()).ToList();
            ScenarioCombo.SelectedIndex = 0;
        }
    }

    private async void OnCreateVirtualDiskClick(object sender, RoutedEventArgs e)
    {
        int sizeMiB = int.Parse(((ComboBoxItem)SizeCombo.SelectedItem).Tag?.ToString() ?? "256");
        string ext = ((ComboBoxItem)FormatCombo.SelectedItem).Tag?.ToString() ?? "img";
        string schemeTag = ((ComboBoxItem)SchemeCombo.SelectedItem).Tag?.ToString() ?? "gpt";
        TableScheme scheme = schemeTag == "mbr" ? TableScheme.Mbr : TableScheme.Gpt;

        SaveFileDialog dlg = new()
        {
            Title = "テスト用仮想ディスクの保存先",
            Filter = ext == "vhd" ? "Fixed VHD|*.vhd" : "Raw Disk Image|*.img;*.raw",
            FileName = $"TestDisk_{sizeMiB}MB.{ext}"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        await _vm.CreateVirtualDiskAsync(dlg.FileName, sizeMiB, scheme);
        Close();
    }

    private async void OnCorruptClick(object sender, RoutedEventArgs e)
    {
        CorruptScenario scenario = ScenarioCombo.SelectedIndex >= 0
            ? _scenarios[ScenarioCombo.SelectedIndex]
            : CorruptScenario.WipePrimaryGpt;

        await _vm.RunTestLabCorruptionAsync(scenario);
        Close();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }
}
