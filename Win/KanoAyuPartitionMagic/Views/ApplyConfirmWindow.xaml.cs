using System.Windows;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class ApplyConfirmWindow : Window
{
    private readonly DiskManagerViewModel _vm;

    public ApplyConfirmWindow(DiskManagerViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        OpsListBox.ItemsSource = _vm.PendingOperations;
        LogListBox.ItemsSource = _vm.ExecutionLogs;
        _vm.ExecutionLogs.CollectionChanged += (_, _) =>
        {
            LogSection.Visibility = _vm.ExecutionLogs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    private void OnConfirmChanged(object sender, RoutedEventArgs e)
    {
        UpdateApplyState();
    }

    private void UpdateApplyState()
    {
        ApplyNowBtn.IsEnabled = ConfirmRiskCheckBox.IsChecked == true && !_vm.IsApplying && _vm.HasPendingChanges;
        CancelBtn.IsEnabled = !_vm.IsApplying;
    }

    private async void OnApplyNowClick(object sender, RoutedEventArgs e)
    {
        ApplyNowBtn.Content = "適用中...";
        ApplyNowBtn.IsEnabled = false;
        CancelBtn.IsEnabled = false;
        LogSection.Visibility = Visibility.Visible;

        BackupOption opt = BackupCheckBox.IsChecked == true
            ? BackupOption.SaveBeforeApply
            : BackupOption.SkipBackup;

        await _vm.ApplyAllPendingAsync(opt);

        if (string.IsNullOrEmpty(_vm.BannerError) && !_vm.HasPendingChanges)
        {
            DialogResult = true;
            Close();
            return;
        }

        ApplyNowBtn.Content = "今すぐディスクへ適用";
        UpdateApplyState();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
