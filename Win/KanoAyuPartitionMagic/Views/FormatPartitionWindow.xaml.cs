using System.Windows;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class FormatPartitionWindow : Window
{
    private readonly DiskManagerViewModel _vm;
    private readonly PartitionItem _partition;
    private readonly List<FilesystemKind> _options = [.. EnumLabelExtensions.CreatableOptions];

    public FormatPartitionWindow(DiskManagerViewModel vm, PartitionItem partition)
    {
        InitializeComponent();
        _vm = vm;
        _partition = partition;

        SubtitleText.Text = $"「{partition.Label}」({ByteFormatter.Format(partition.SizeBytes)}) を初期化します。NTFS / ExFAT / 32GB超FAT32 / Linux EXT3 をアプリ内蔵エンジンで直接構築します。";
        LabelBox.Text = partition.Label;
        FsCombo.ItemsSource = _options.Select(fs => fs.ToDisplayName()).ToList();

        int idx = _options.IndexOf(partition.Filesystem);
        FsCombo.SelectedIndex = idx >= 0 ? idx : 0;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        FilesystemKind fs = FsCombo.SelectedIndex >= 0 ? _options[FsCombo.SelectedIndex] : FilesystemKind.Ntfs;
        _vm.QueueFormatPartition(_partition, fs, LabelBox.Text);
        DialogResult = true;
        Close();
    }
}
