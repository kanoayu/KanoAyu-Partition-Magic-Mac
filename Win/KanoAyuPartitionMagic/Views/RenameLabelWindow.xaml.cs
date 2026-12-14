using System.Windows;
using System.Windows.Controls;
using KanoAyuPartitionMagic.Models;
using KanoAyuPartitionMagic.ViewModels;

namespace KanoAyuPartitionMagic.Views;

public partial class RenameLabelWindow : Window
{
    private readonly DiskManagerViewModel _vm;
    private readonly PartitionItem _partition;

    public RenameLabelWindow(DiskManagerViewModel vm, PartitionItem partition)
    {
        InitializeComponent();
        _vm = vm;
        _partition = partition;
        LabelBox.Text = partition.Label;
        ConfirmBtn.IsEnabled = !string.IsNullOrWhiteSpace(LabelBox.Text);
    }

    private void OnTextChanged(object sender, TextChangedEventArgs e)
    {
        if (ConfirmBtn != null)
        {
            ConfirmBtn.IsEnabled = !string.IsNullOrWhiteSpace(LabelBox.Text);
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnConfirmClick(object sender, RoutedEventArgs e)
    {
        _vm.QueueRenameLabel(_partition, LabelBox.Text);
        DialogResult = true;
        Close();
    }
}
