using System.Windows;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class MoveResizeWindow : Window
{
    private const double BytesPerMiB = 1_048_576.0;

    private readonly DiskManagerViewModel _vm;
    private readonly PartitionItem _partition;
    private readonly ulong _minWindowStart;
    private readonly ulong _maxWindowEnd;
    private bool _initializing = true;

    public MoveResizeWindow(DiskManagerViewModel vm, DiskDevice disk, PartitionItem partition)
    {
        InitializeComponent();
        _vm = vm;
        _partition = partition;

        List<PartitionItem> segments = vm.ProjectSegments(disk);
        int idx = segments.FindIndex(s => s.Id == partition.Id);
        _minWindowStart = (idx > 0 && segments[idx - 1].IsUnallocated)
            ? segments[idx - 1].StartOffsetBytes
            : partition.StartOffsetBytes;

        _maxWindowEnd = (idx >= 0 && idx + 1 < segments.Count && segments[idx + 1].IsUnallocated)
            ? segments[idx + 1].EndOffsetBytes
            : partition.EndOffsetBytes;

        double minStartMiB = _minWindowStart / BytesPerMiB;
        double maxEndMiB = _maxWindowEnd / BytesPerMiB;
        double curStartMiB = partition.StartOffsetBytes / BytesPerMiB;
        double curSizeMiB = partition.SizeBytes / BytesPerMiB;

        StartSlider.Minimum = minStartMiB;
        StartSlider.Maximum = Math.Max(minStartMiB + 0.01, maxEndMiB - 16.0);
        StartSlider.Value = Math.Clamp(curStartMiB, StartSlider.Minimum, StartSlider.Maximum);
        StartSlider.IsEnabled = maxEndMiB - minStartMiB > curSizeMiB + 1.0;

        SizeSlider.Minimum = 16.0;
        SizeSlider.Maximum = Math.Max(16.01, maxEndMiB - StartSlider.Value);
        SizeSlider.Value = Math.Clamp(curSizeMiB, SizeSlider.Minimum, SizeSlider.Maximum);
        SizeSlider.IsEnabled = SizeSlider.Maximum > 16.5;

        _initializing = false;
        SyncLabels();
    }

    private void OnSliderChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_initializing)
        {
            return;
        }

        double maxEndMiB = _maxWindowEnd / BytesPerMiB;
        if (ReferenceEquals(sender, StartSlider))
        {
            double maxAllowedSize = Math.Max(16.0, maxEndMiB - StartSlider.Value);
            SizeSlider.Maximum = Math.Max(16.01, maxAllowedSize);
            if (SizeSlider.Value > maxAllowedSize)
            {
                SizeSlider.Value = maxAllowedSize;
            }
        }

        SyncLabels();
    }

    private void SyncLabels()
    {
        StartValueText.Text = $"{(long)StartSlider.Value} MiB";
        SizeValueText.Text = $"{(long)SizeSlider.Value} MiB ({ByteFormatter.Format((ulong)SizeSlider.Value * 1_048_576ul)})";
        RangeHintText.Text = $"移動・拡張可能範囲: {ByteFormatter.Format(_minWindowStart)} ～ {ByteFormatter.Format(_maxWindowEnd)}";
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        ulong rawStart = ByteFormatter.AlignUp((ulong)StartSlider.Value * 1_048_576ul, 1_048_576ul);
        ulong newStart = Math.Max(_minWindowStart, rawStart);
        ulong rawSize = ByteFormatter.AlignDown((ulong)SizeSlider.Value * 1_048_576ul, 1_048_576ul);
        ulong maxSize = _maxWindowEnd > newStart ? (_maxWindowEnd - newStart) : 16ul * 1_048_576ul;
        ulong newSize = Math.Min(maxSize, Math.Max(16ul * 1_048_576ul, rawSize));

        _vm.QueueMoveOrResize(_partition, newStart, newSize);
        DialogResult = true;
        Close();
    }
}
