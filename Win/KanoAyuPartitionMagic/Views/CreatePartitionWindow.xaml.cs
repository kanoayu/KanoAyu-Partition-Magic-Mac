using System.Windows;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class CreatePartitionWindow : Window
{
    private const ulong MinPartitionBytes = 16ul * 1024 * 1024;

    private readonly DiskManagerViewModel _vm;
    private readonly PartitionItem _gap;
    private readonly List<FilesystemKind> _options = [.. EnumLabelExtensions.CreatableOptions];

    public CreatePartitionWindow(DiskManagerViewModel vm, PartitionItem gap)
    {
        InitializeComponent();
        _vm = vm;
        _gap = gap;

        SubtitleText.Text = $"空き領域 ({ByteFormatter.Format(gap.SizeBytes)}) の中に新しいドライブを作成します。決定後は保留キューに入ります。";
        FsCombo.ItemsSource = _options.Select(fs => fs.ToDisplayName()).ToList();
        FsCombo.SelectedIndex = 0;

        UpdateSizeText();
    }

    private ulong ComputeSelectedBytes()
    {
        ulong raw = (ulong)(_gap.SizeBytes * SizeSlider.Value);
        ulong aligned = ByteFormatter.AlignDown(raw, 1024 * 1024);
        ulong floor = Math.Min(_gap.SizeBytes, MinPartitionBytes);
        return Math.Max(floor, Math.Min(_gap.SizeBytes, aligned));
    }

    private void UpdateSizeText()
    {
        if (SizeValueText == null || _gap == null)
        {
            return;
        }

        SizeValueText.Text = ByteFormatter.Format(ComputeSelectedBytes());
    }

    private void OnSizeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        UpdateSizeText();
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        FilesystemKind fs = FsCombo.SelectedIndex >= 0 ? _options[FsCombo.SelectedIndex] : FilesystemKind.Ntfs;
        _vm.QueueCreatePartition(_gap, LabelBox.Text, fs, _gap.StartOffsetBytes, ComputeSelectedBytes());
        DialogResult = true;
        Close();
    }
}
