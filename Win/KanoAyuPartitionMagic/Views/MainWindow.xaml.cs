using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class MainWindow : Window
{
    private readonly DiskManagerViewModel _vm = new();

    public MainWindow()
    {
        InitializeComponent();
        FitToWorkArea();
        DiskListBox.ItemsSource = _vm.Disks;
        PendingQueueList.ItemsSource = _vm.PendingOperations;

        _vm.PropertyChanged += (_, _) => SyncUiState();
        _vm.SelectedProjectedSegments.CollectionChanged += (_, _) => RenderPartitionLayout();
        _vm.PendingOperations.CollectionChanged += (_, _) => SyncUiState();

        Loaded += async (_, _) =>
        {
            UpdatePrivilegeBadge();
            await _vm.RefreshAllDisksAsync();
            SyncUiState();
        };
    }

    private void FitToWorkArea()
    {
        Rect work = SystemParameters.WorkArea;
        if (work.Width <= 0 || work.Height <= 0)
        {
            return;
        }

        double maxW = Math.Max(MinWidth, work.Width - 24);
        double maxH = Math.Max(MinHeight, work.Height - 24);
        Width = Math.Min(maxW, Math.Clamp(Math.Round(work.Width * 0.90), MinWidth, 1360));
        Height = Math.Min(maxH, Math.Clamp(Math.Round(work.Height * 0.90), MinHeight, 840));
        Left = work.Left + Math.Max(0, Math.Round((work.Width - Width) / 2.0));
        Top = work.Top + Math.Max(0, Math.Round((work.Height - Height) / 2.0));
    }

    private void UpdatePrivilegeBadge()
    {
        PrivilegeBadge.ToolTip = _vm.PrivilegeBadgeText;
        if (_vm.IsElevated)
        {
            PrivilegeText.Text = "🛡️ 管理者";
            PrivilegeBadge.Background = new SolidColorBrush(Color.FromRgb(0xDC, 0xFC, 0xE7));
            PrivilegeText.Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
            return;
        }

        PrivilegeText.Text = "🔒 標準権限";
        PrivilegeBadge.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xED, 0xD5));
        PrivilegeText.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x34, 0x12));
    }

    private void SyncUiState()
    {
        ToolbarUndoBtn.IsEnabled = _vm.HasPendingChanges;
        ToolbarApplyBtn.IsEnabled = _vm.CanApplyNow;
        ToolbarApplyBtn.Content = $"✅ {_vm.ApplyButtonText}";
        ToolbarRecoveryBtn.IsEnabled = _vm.CanOpenRecovery;

        SidebarPendingSection.Visibility = _vm.HasPendingChanges ? Visibility.Visible : Visibility.Collapsed;
        SidebarApplyBar.Visibility = _vm.HasPendingChanges ? Visibility.Visible : Visibility.Collapsed;
        SidebarPendingTitle.Text = $"適用待ちキュー ({_vm.PendingCount}件)";

        PendingPillBadge.Visibility = _vm.HasPendingChanges ? Visibility.Visible : Visibility.Collapsed;
        PendingPillText.Text = $"保留中の操作: {_vm.PendingCount}件";

        SyncAlertStrip();
        SyncSelectedDiskHeader();
        SyncActionButtons();

        if (!ReferenceEquals(DiskListBox.SelectedItem, _vm.SelectedDisk))
        {
            DiskListBox.SelectedItem = _vm.SelectedDisk;
        }
    }

    private void SyncAlertStrip()
    {
        if (_vm.HasBannerError)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBanner.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xF2, 0xF2));
            AlertBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0xFC, 0xA5, 0xA5));
            AlertBannerText.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            AlertBannerText.Text = $"⚠️ {_vm.BannerError}";
            return;
        }

        if (_vm.HasBannerInfo)
        {
            AlertBanner.Visibility = Visibility.Visible;
            AlertBanner.Background = new SolidColorBrush(Color.FromRgb(0xF0, 0xFD, 0xF4));
            AlertBanner.BorderBrush = new SolidColorBrush(Color.FromRgb(0x86, 0xEF, 0xAC));
            AlertBannerText.Foreground = new SolidColorBrush(Color.FromRgb(0x16, 0x65, 0x34));
            AlertBannerText.Text = $"✅ {_vm.BannerInfo}";
            return;
        }

        AlertBanner.Visibility = Visibility.Collapsed;
    }

    private void SyncSelectedDiskHeader()
    {
        DiskDevice? disk = _vm.SelectedDisk;
        if (disk == null)
        {
            DiskWorkspacePanel.Visibility = Visibility.Collapsed;
            EmptyStatePanel.Visibility = Visibility.Visible;
            return;
        }

        DiskWorkspacePanel.Visibility = Visibility.Visible;
        EmptyStatePanel.Visibility = Visibility.Collapsed;

        DiskIconText.Text = disk.TargetKind == DiskTargetKind.DiskImage ? "📦" : "💽";
        DiskTitleText.Text = disk.DisplayName;
        DiskMetaText.Text = $"合計容量: {disk.SizeFormatted} • セクタ: {disk.LogicalBlockSize}B • 接続: {disk.BusProtocol}";

        DiskSchemeBadgeText.Text = disk.SchemeLabel;
        if (disk.TableScheme == TableScheme.CorruptedGpt)
        {
            DiskSchemeBadge.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xE2, 0xE2));
            DiskSchemeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
        }
        else
        {
            DiskSchemeBadge.Background = new SolidColorBrush(Color.FromRgb(0xE0, 0xE7, 0xFF));
            DiskSchemeBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x37, 0x30, 0xA3));
        }

        SyncProtectionBadges(disk);

        bool hasDiag = !string.IsNullOrWhiteSpace(disk.DiagnosticMessage);
        DiskDiagnosticText.Visibility = hasDiag ? Visibility.Visible : Visibility.Collapsed;
        DiskDiagnosticText.Text = disk.DiagnosticMessage ?? string.Empty;

        MenuRestoreBackup.IsEnabled = disk.IsWritable;
        MenuInitGpt.IsEnabled = disk.IsWritable;
        MenuInitMbr.IsEnabled = disk.IsWritable;
        MenuToggleManualLock.Visibility = (disk.TargetKind == DiskTargetKind.PhysicalDisk && !disk.IsSystemProtected)
            ? Visibility.Visible
            : Visibility.Collapsed;
        MenuToggleManualLock.Header = disk.IsManualLocked
            ? "🔓 誤操作防止ロック (手動保護) を解除"
            : "🔒 誤操作防止ロック (手動保護) を有効化";
        MenuCorruptTest.Visibility = disk.CanCorruptInTestLab ? Visibility.Visible : Visibility.Collapsed;

        RenderPartitionLayout();
    }

    private void SyncProtectionBadges(DiskDevice disk)
    {
        if (disk.IsSystemProtected)
        {
            DiskProtectionBadge.Visibility = Visibility.Visible;
            DiskProtectionBadge.Background = new SolidColorBrush(Color.FromRgb(0xFE, 0xE2, 0xE2));
            DiskProtectionBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0xB9, 0x1C, 0x1C));
            DiskProtectionBadgeText.Text = "🔒 システム保護ロック";

            LockedNoticeBanner.Visibility = Visibility.Visible;
            LockedNoticeText.Text = "🔒 このドライブは Windows システム起動ドライブ保護のため変更操作がロックされています（読み取り確認・ファイル閲覧・復元スキャンのみ利用可能）。";
            return;
        }

        if (disk.IsManualLocked)
        {
            DiskProtectionBadge.Visibility = Visibility.Visible;
            DiskProtectionBadge.Background = new SolidColorBrush(Color.FromRgb(0xFF, 0xED, 0xD5));
            DiskProtectionBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x9A, 0x34, 0x12));
            DiskProtectionBadgeText.Text = "🔒 手動保護ロック";

            LockedNoticeBanner.Visibility = Visibility.Visible;
            LockedNoticeText.Text = "🔒 このドライブは手動保護ロック中です。変更を行う場合は右上の「ドライブ操作」メニューからロックを解除してください。";
            return;
        }

        LockedNoticeBanner.Visibility = Visibility.Collapsed;
        if (disk.TargetKind == DiskTargetKind.DiskImage)
        {
            DiskProtectionBadge.Visibility = Visibility.Visible;
            DiskProtectionBadge.Background = new SolidColorBrush(Color.FromRgb(0xCC, 0xFB, 0xF1));
            DiskProtectionBadgeText.Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x76, 0x6E));
            DiskProtectionBadgeText.Text = "仮想ディスク";
            return;
        }

        DiskProtectionBadge.Visibility = Visibility.Collapsed;
    }

    private void SyncActionButtons()
    {
        BtnCreatePart.IsEnabled = _vm.CanCreatePartition;
        BtnMoveResize.IsEnabled = _vm.CanModifyPartition;
        BtnFormat.IsEnabled = _vm.CanModifyPartition;
        BtnRename.IsEnabled = _vm.CanModifyPartition;
        BtnDelete.IsEnabled = _vm.CanModifyPartition;
        BtnBrowse.IsEnabled = _vm.CanBrowseSelected;
        BtnRecover.IsEnabled = _vm.CanOpenRecovery;

        PartitionItem? seg = _vm.SelectedPartition;
        SelectedPartStatusText.Text = seg != null ? $"選択中: {seg.Label} ({seg.FilesystemRaw})" : "パーティション未選択";
    }

    private void RenderPartitionLayout()
    {
        PartitionBarGrid.Children.Clear();
        PartitionBarGrid.ColumnDefinitions.Clear();
        PartitionTableList.Items.Clear();

        DiskDevice? disk = _vm.SelectedDisk;
        if (disk == null || _vm.SelectedProjectedSegments.Count == 0)
        {
            return;
        }

        double total = Math.Max(1.0, disk.TotalSizeBytes);

        for (int idx = 0; idx < _vm.SelectedProjectedSegments.Count; idx++)
        {
            PartitionItem seg = _vm.SelectedProjectedSegments[idx];
            double weight = Math.Max(0.06, seg.SizeBytes / total);
            PartitionBarGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });

            Border tile = BuildSegmentTile(seg);
            Grid.SetColumn(tile, idx);
            PartitionBarGrid.Children.Add(tile);

            Border row = BuildSegmentRow(seg);
            PartitionTableList.Items.Add(row);
        }
    }

    private Border BuildSegmentTile(PartitionItem seg)
    {
        bool isSelected = _vm.SelectedPartitionId == seg.Id;
        Color baseColor = ColorForFilesystem(seg.Filesystem);

        Border border = new()
        {
            CornerRadius = new CornerRadius(9),
            Margin = new Thickness(2, 0, 2, 0),
            Padding = new Thickness(9, 7, 9, 7),
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = new SolidColorBrush(seg.IsUnallocated
                ? Color.FromArgb(40, 148, 163, 184)
                : Color.FromArgb(45, baseColor.R, baseColor.G, baseColor.B)),
            BorderBrush = new SolidColorBrush(isSelected
                ? Color.FromRgb(0x25, 0x63, 0xEB)
                : Color.FromArgb(180, baseColor.R, baseColor.G, baseColor.B)),
            BorderThickness = new Thickness(isSelected ? 2.5 : 1)
        };

        DockPanel panel = new() { LastChildFill = true };

        DockPanel topRow = new();
        if (seg.IsPendingSlot)
        {
            Border pill = new()
            {
                Background = new SolidColorBrush(Color.FromRgb(0xEA, 0x58, 0x0C)),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(5, 1, 5, 1),
                Margin = new Thickness(4, 0, 0, 0),
                Child = new TextBlock { Text = "保留", FontSize = 9.5, FontWeight = FontWeights.Bold, Foreground = Brushes.White }
            };
            DockPanel.SetDock(pill, Dock.Right);
            topRow.Children.Add(pill);
        }

        topRow.Children.Add(new TextBlock
        {
            Text = seg.Label,
            FontWeight = FontWeights.Bold,
            FontSize = 12,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        DockPanel.SetDock(topRow, Dock.Top);
        panel.Children.Add(topRow);

        TextBlock bottomSize = new()
        {
            Text = seg.SizeFormatted,
            FontSize = 11,
            Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
        };
        DockPanel.SetDock(bottomSize, Dock.Bottom);
        panel.Children.Add(bottomSize);

        string fsLine = string.IsNullOrWhiteSpace(seg.MountPoint) ? seg.FilesystemRaw : $"{seg.FilesystemRaw} ({seg.MountPoint})";
        panel.Children.Add(new TextBlock
        {
            Text = fsLine,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(baseColor),
            Margin = new Thickness(0, 3, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis
        });

        border.Child = panel;
        border.MouseLeftButtonDown += (_, _) =>
        {
            _vm.SelectedPartitionId = seg.Id;
            RenderPartitionLayout();
        };
        return border;
    }

    private Border BuildSegmentRow(PartitionItem seg)
    {
        bool isSelected = _vm.SelectedPartitionId == seg.Id;
        Color dotColor = ColorForFilesystem(seg.Filesystem);

        Border row = new()
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 2, 0, 2),
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = isSelected
                ? new SolidColorBrush(Color.FromArgb(32, 37, 99, 235))
                : Brushes.Transparent
        };

        Grid grid = new();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(165) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(190) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(95) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        Border dot = new()
        {
            Width = 10,
            Height = 10,
            CornerRadius = new CornerRadius(5),
            Background = new SolidColorBrush(dotColor),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        TextBlock nameTxt = new() { Text = seg.Label, FontWeight = FontWeights.Bold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(nameTxt, 1);
        grid.Children.Add(nameTxt);

        TextBlock fsTxt = new() { Text = seg.FilesystemDisplay, FontSize = 12, Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(fsTxt, 2);
        grid.Children.Add(fsTxt);

        TextBlock sizeTxt = new() { Text = seg.SizeFormatted, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(sizeTxt, 3);
        grid.Children.Add(sizeTxt);

        TextBlock metaTxt = new() { Text = seg.MetadataSummary, FontSize = 11.5, Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(metaTxt, 4);
        grid.Children.Add(metaTxt);

        TextBlock noteTxt = new()
        {
            Text = seg.HealthNote ?? string.Empty,
            FontSize = 11.5,
            FontWeight = seg.IsPendingSlot ? FontWeights.Bold : FontWeights.Normal,
            Foreground = new SolidColorBrush(seg.IsPendingSlot ? Color.FromRgb(0xC2, 0x41, 0x0C) : Color.FromRgb(0x64, 0x74, 0x8B)),
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(noteTxt, 5);
        grid.Children.Add(noteTxt);

        row.Child = grid;
        row.MouseLeftButtonDown += (_, _) =>
        {
            _vm.SelectedPartitionId = seg.Id;
            RenderPartitionLayout();
        };
        return row;
    }

    private static Color ColorForFilesystem(FilesystemKind fs) => fs switch
    {
        FilesystemKind.Apfs => Color.FromRgb(0x25, 0x63, 0xEB),
        FilesystemKind.HfsPlus => Color.FromRgb(0x08, 0x91, 0xB2),
        FilesystemKind.Ntfs => Color.FromRgb(0x4F, 0x46, 0xE5),
        FilesystemKind.Refs => Color.FromRgb(0x02, 0x84, 0xC7),
        FilesystemKind.Ext2 or FilesystemKind.Ext3 or FilesystemKind.Ext4 => Color.FromRgb(0x16, 0xA3, 0x4A),
        FilesystemKind.Exfat => Color.FromRgb(0x0D, 0x94, 0x88),
        FilesystemKind.Fat32 or FilesystemKind.EfiSystem => Color.FromRgb(0x93, 0x33, 0xEA),
        FilesystemKind.FreeSpace => Color.FromRgb(0x64, 0x74, 0x8B),
        _ => Color.FromRgb(0xEA, 0x58, 0x0C)
    };

    private void OnDiskSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (DiskListBox.SelectedItem is DiskDevice disk)
        {
            _vm.SelectedDisk = disk;
        }
    }

    private async void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        await _vm.RefreshAllDisksAsync();
    }

    private async void OnOpenImageClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "仮想ディスクイメージ (.img / .raw / .vhd / .vhdx) を開く",
            Filter = "仮想ディスクイメージ|*.img;*.raw;*.vhd;*.vhdx|すべてのファイル|*.*"
        };

        if (dlg.ShowDialog(this) == true)
        {
            await _vm.OpenImagePathAsync(dlg.FileName);
        }
    }

    private void OnTestLabClick(object sender, RoutedEventArgs e)
    {
        TestLabWindow dlg = new(_vm) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnRecoveryClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDisk == null)
        {
            return;
        }

        RecoveryWizardWindow dlg = new(_vm, _vm.SelectedDisk) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        _vm.UndoLastOperation();
    }

    private void OnClearQueueClick(object sender, RoutedEventArgs e)
    {
        _vm.ClearPendingOperations();
    }

    private void OnApplyClick(object sender, RoutedEventArgs e)
    {
        ApplyConfirmWindow dlg = new(_vm) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnCloseAlertClick(object sender, RoutedEventArgs e)
    {
        _vm.BannerError = null;
        _vm.BannerInfo = null;
    }

    private void OnDriveOpsClick(object sender, RoutedEventArgs e)
    {
        if (DriveOpsButton.ContextMenu != null)
        {
            DriveOpsButton.ContextMenu.PlacementTarget = DriveOpsButton;
            DriveOpsButton.ContextMenu.IsOpen = true;
        }
    }

    private async void OnBackupTableClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDisk == null)
        {
            return;
        }

        SaveFileDialog dlg = new()
        {
            Title = "パーティションテーブルのバックアップを保存",
            Filter = "KanoAyu PT Backup|*.kapm-ptbackup",
            FileName = $"{_vm.SelectedDisk.MediaName}.kapm-ptbackup"
        };

        if (dlg.ShowDialog(this) == true)
        {
            await _vm.BackupTableAsync(dlg.FileName);
        }
    }

    private async void OnRestoreBackupClick(object sender, RoutedEventArgs e)
    {
        OpenFileDialog dlg = new()
        {
            Title = "パーティションテーブルバックアップ (.kapm-ptbackup) を選択",
            Filter = "KanoAyu PT Backup|*.kapm-ptbackup|すべてのファイル|*.*"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        MessageBoxResult confirm = MessageBox.Show(
            this,
            "選択したバックアップでパーティションテーブルを即座に復元しますか？\n（ディスク容量が一致する場合のみ書き込みます）",
            "バックアップ復元確認",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (confirm == MessageBoxResult.Yes)
        {
            await _vm.RestoreTableFromBackupAsync(dlg.FileName);
        }
    }

    private void OnInitGptClick(object sender, RoutedEventArgs e) => _vm.QueueInitTable(TableScheme.Gpt);
    private void OnInitMbrClick(object sender, RoutedEventArgs e) => _vm.QueueInitTable(TableScheme.Mbr);

    private async void OnToggleManualLockClick(object sender, RoutedEventArgs e)
    {
        await _vm.ToggleManualLockAsync();
    }

    private void OnCreatePartitionClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPartition == null || !_vm.SelectedPartition.IsUnallocated)
        {
            return;
        }

        CreatePartitionWindow dlg = new(_vm, _vm.SelectedPartition) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnMoveResizeClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDisk == null || _vm.SelectedPartition == null || _vm.SelectedPartition.IsUnallocated)
        {
            return;
        }

        MoveResizeWindow dlg = new(_vm, _vm.SelectedDisk, _vm.SelectedPartition) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnFormatClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPartition == null || _vm.SelectedPartition.IsUnallocated)
        {
            return;
        }

        FormatPartitionWindow dlg = new(_vm, _vm.SelectedPartition) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnRenameClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPartition == null || _vm.SelectedPartition.IsUnallocated)
        {
            return;
        }

        RenameLabelWindow dlg = new(_vm, _vm.SelectedPartition) { Owner = this };
        dlg.ShowDialog();
    }

    private void OnDeleteClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedPartition == null || _vm.SelectedPartition.IsUnallocated)
        {
            return;
        }

        _vm.QueueDeletePartition(_vm.SelectedPartition);
    }

    private void OnBrowseFilesClick(object sender, RoutedEventArgs e)
    {
        if (_vm.SelectedDisk == null || _vm.SelectedPartition == null)
        {
            return;
        }

        FileBrowserWindow dlg = new(_vm.SelectedDisk, _vm.SelectedPartition) { Owner = this };
        dlg.ShowDialog();
    }
}
