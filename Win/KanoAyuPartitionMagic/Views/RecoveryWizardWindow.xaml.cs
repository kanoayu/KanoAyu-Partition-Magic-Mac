using System.Windows;
using System.Windows.Controls;
using KanoAyuPartitionMagic.Engine;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class RecoveryWizardWindow : Window
{
    private readonly DiskManagerViewModel _vm;
    private readonly DiskDevice _disk;
    private CancellationTokenSource? _cts;
    private List<RecoveredCandidate> _candidates = [];

    public RecoveryWizardWindow(DiskManagerViewModel vm, DiskDevice disk)
    {
        InitializeComponent();
        _vm = vm;
        _disk = disk;

        TargetDiskTitle.Text = disk.DisplayName;
        TargetDiskMeta.Text = $"容量: {disk.SizeFormatted} • 現在の状態: {disk.SchemeLabel}";

        Closed += (_, _) => _cts?.Cancel();
    }

    private void SetStep(int step)
    {
        StepBadgeText.Text = $"ステップ {step} / 3";
        StepOnePanel.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        StepTwoPanel.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        StepThreePanel.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;

        StartScanBtn.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        RestartBtn.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        QueueRecoverBtn.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        UpdateQueueButtonState();
    }

    private void UpdateQueueButtonState()
    {
        QueueRecoverBtn.IsEnabled = _disk.IsWritable && _candidates.Any(c => c.IsSelected);
    }

    private async void OnStartScanClick(object sender, RoutedEventArgs e)
    {
        SetStep(2);
        ScanErrorText.Visibility = Visibility.Collapsed;
        ScanProgressBar.Value = 2;
        ScanPercentText.Text = "2%";
        ScanFoundText.Text = "検出されたパーティション候補: 0 個";

        ScanDepth depth = DeepScanRadio.IsChecked == true ? ScanDepth.Deep : ScanDepth.Quick;
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        CancellationToken token = _cts.Token;

        try
        {
            List<RecoveredCandidate> found = await Task.Run(() =>
            {
                using Win32RawDiskIO io = new(_disk.RawDevicePath, AccessMode.ReadOnly, _disk.TotalSizeBytes, _disk.LogicalBlockSize);
                return PartitionRecoveryEngine.Scan(io, depth, token, info =>
                {
                    Dispatcher.Invoke(() =>
                    {
                        double pct = Math.Clamp(info.FractionCompleted * 100.0, 0.0, 100.0);
                        ScanStatusText.Text = info.StatusText;
                        ScanProgressBar.Value = pct;
                        ScanPercentText.Text = $"{(int)pct}%";
                        ScanFoundText.Text = $"検出されたパーティション候補: {info.FoundCount} 個";
                    });
                });
            }, token);

            _candidates = found;
            CandidatesListBox.ItemsSource = _candidates;
            NoCandidatesText.Visibility = _candidates.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            if (_candidates.Count > 0)
            {
                ShowPreview(_candidates[0]);
            }
            else
            {
                PreviewPanel.Visibility = Visibility.Collapsed;
            }

            SetStep(3);
        }
        catch (OperationCanceledException)
        {
            SetStep(1);
        }
        catch (Exception ex)
        {
            ScanErrorText.Text = $"スキャンエラー: {ex.Message}";
            ScanErrorText.Visibility = Visibility.Visible;
            RestartBtn.Visibility = Visibility.Visible;
        }
    }

    private void ShowPreview(RecoveredCandidate cand)
    {
        PreviewPanel.Visibility = Visibility.Visible;
        PreviewTitleText.Text = $"「{cand.Label}」の中身プレビュー ({cand.PreviewFiles.Count}件)";
        PreviewFilesList.ItemsSource = cand.PreviewFiles;
        PreviewEmptyText.Visibility = cand.PreviewFiles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnPreviewCandidateClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is RecoveredCandidate cand)
        {
            ShowPreview(cand);
        }
    }

    private void OnRescueCandidateClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not RecoveredCandidate cand)
        {
            return;
        }

        PartitionItem tempPart = new()
        {
            Id = $"rec-browse-{cand.Id}",
            Label = cand.Label,
            Filesystem = cand.Filesystem,
            StartOffsetBytes = cand.StartOffsetBytes,
            SizeBytes = cand.SizeBytes,
            TypeGuid = cand.TypeGuid,
            PartGuid = Guid.NewGuid().ToString("D").ToUpperInvariant(),
            MbrTypeCode = cand.MbrTypeCode,
            SlotStatus = PartitionSlotStatus.PendingRecover,
            HealthNote = cand.Note
        };

        FileBrowserWindow dlg = new(_disk, tempPart) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnCandidateToggle(object sender, RoutedEventArgs e)
    {
        UpdateQueueButtonState();
    }

    private void OnRestartClick(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        SetStep(1);
    }

    private void OnQueueRecoverClick(object sender, RoutedEventArgs e)
    {
        string tag = ((ComboBoxItem)TargetSchemeCombo.SelectedItem).Tag?.ToString() ?? "gpt";
        TableScheme scheme = tag == "mbr" ? TableScheme.Mbr : TableScheme.Gpt;
        _vm.QueueRecovery(_disk, _candidates, scheme);
        DialogResult = true;
        Close();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        DialogResult = false;
        Close();
    }
}
