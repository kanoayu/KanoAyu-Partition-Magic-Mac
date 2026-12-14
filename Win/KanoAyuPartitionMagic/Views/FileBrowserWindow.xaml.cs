using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using KanoAyuPartitionMagic.Engine;
using KanoAyuPartitionMagic.Models;

namespace KanoAyuPartitionMagic.Views;

public partial class FileBrowserWindow : Window
{
    private readonly DiskDevice _disk;
    private readonly PartitionItem _partition;
    private readonly List<DirCrumb> _breadcrumbs = [new("ルート", null)];

    public FileBrowserWindow(DiskDevice disk, PartitionItem partition)
    {
        InitializeComponent();
        _disk = disk;
        _partition = partition;

        TitleText.Text = $"パーティション内ファイルブラウザ: {partition.Label}";
        SubtitleText.Text = $"形式: {partition.FilesystemDisplay} • アプリ内ネイティブパーサーで直接読み取り";

        Loaded += async (_, _) => await LoadEntriesAsync(null);
    }

    private bool CanNavigateFolders =>
        _partition.Filesystem is FilesystemKind.Ntfs or FilesystemKind.Ext2 or FilesystemKind.Ext3 or FilesystemKind.Ext4 or FilesystemKind.Fat32;

    private async Task LoadEntriesAsync(ulong? recordOrInode)
    {
        StatusText.Text = "ディスクからファイル一覧を読み込み中...";
        PathBarText.Text = string.Join("  ›  ", _breadcrumbs.Select(c => c.Title));
        UpButton.Visibility = _breadcrumbs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;

        try
        {
            List<PreviewFileEntry> rawList = await Task.Run(() => ReadDirEntries(recordOrInode));
            List<BrowserRowItem> rows = rawList.Select(e => new BrowserRowItem(e, CanNavigateFolders)).ToList();

            EntriesListView.ItemsSource = rows;
            EmptyHintText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            StatusText.Text = $"{rows.Count} 件の項目を表示中";
        }
        catch (Exception ex)
        {
            EntriesListView.ItemsSource = null;
            EmptyHintText.Visibility = Visibility.Visible;
            EmptyHintText.Text = ex.Message;
            StatusText.Text = $"読み込みエラー: {ex.Message}";
        }
    }

    private List<PreviewFileEntry> ReadDirEntries(ulong? recordOrInode)
    {
        using Win32RawDiskIO io = new(_disk.RawDevicePath, AccessMode.ReadOnly, _disk.TotalSizeBytes, _disk.LogicalBlockSize);
        using SliceDiskIO slice = new(io, _partition.StartOffsetBytes, _partition.SizeBytes);

        return _partition.Filesystem switch
        {
            FilesystemKind.Ntfs => NtfsFilesystemEngine.ListDirectory(slice, recordOrInode ?? 5),
            FilesystemKind.Ext2 or FilesystemKind.Ext3 or FilesystemKind.Ext4 =>
                ExtFilesystemEngine.ListDirectory(slice, (uint)(recordOrInode ?? 2)),
            FilesystemKind.Fat32 => recordOrInode.HasValue
                ? FatExfatEngine.ListFat32Folder(slice, (uint)recordOrInode.Value)
                : FatExfatEngine.ListRoot(slice),
            FilesystemKind.Exfat => FatExfatEngine.ListRoot(slice),
            _ => []
        };
    }

    private async void OnEntryActionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not BrowserRowItem row)
        {
            return;
        }

        if (row.Entry.IsDirectory)
        {
            if (CanNavigateFolders)
            {
                await OpenFolderAsync(row.Entry);
            }

            return;
        }

        await RescueFileAsync(row.Entry);
    }

    private async void OnEntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (EntriesListView.SelectedItem is not BrowserRowItem row)
        {
            return;
        }

        if (row.Entry.IsDirectory && CanNavigateFolders)
        {
            await OpenFolderAsync(row.Entry);
        }
    }

    private async Task OpenFolderAsync(PreviewFileEntry entry)
    {
        _breadcrumbs.Add(new DirCrumb(entry.Name, entry.InodeOrRecord));
        await LoadEntriesAsync(entry.InodeOrRecord);
    }

    private async Task RescueFileAsync(PreviewFileEntry entry)
    {
        SaveFileDialog dlg = new()
        {
            Title = "救出ファイルの保存先",
            FileName = entry.Name
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        StatusText.Text = $"「{entry.Name}」を救出中...";
        try
        {
            await Task.Run(() =>
            {
                using Win32RawDiskIO io = new(_disk.RawDevicePath, AccessMode.ReadOnly, _disk.TotalSizeBytes, _disk.LogicalBlockSize);
                using SliceDiskIO slice = new(io, _partition.StartOffsetBytes, _partition.SizeBytes);

                switch (_partition.Filesystem)
                {
                    case FilesystemKind.Ntfs:
                        NtfsFilesystemEngine.ExportFile(slice, entry.InodeOrRecord, dlg.FileName);
                        break;

                    case FilesystemKind.Ext2:
                    case FilesystemKind.Ext3:
                    case FilesystemKind.Ext4:
                        ExtFilesystemEngine.ExportFile(slice, (uint)entry.InodeOrRecord, dlg.FileName);
                        break;

                    case FilesystemKind.Fat32:
                    case FilesystemKind.Exfat:
                        FatExfatEngine.ExportFile(slice, entry, dlg.FileName);
                        break;
                }
            });

            StatusText.Text = $"ファイルを救出しました: {Path.GetFileName(dlg.FileName)}";
        }
        catch (Exception ex)
        {
            StatusText.Text = $"救出エラー: {ex.Message}";
        }
    }

    private async void OnUpFolderClick(object sender, RoutedEventArgs e)
    {
        if (_breadcrumbs.Count <= 1)
        {
            return;
        }

        _breadcrumbs.RemoveAt(_breadcrumbs.Count - 1);
        await LoadEntriesAsync(_breadcrumbs[^1].RecordOrInode);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private sealed record DirCrumb(string Title, ulong? RecordOrInode);

    private sealed class BrowserRowItem
    {
        public PreviewFileEntry Entry { get; }
        public string IconGlyph => Entry.IconGlyph;
        public string Name => Entry.Name;
        public string SizeFormatted => Entry.SizeFormatted;
        public string ActionLabel { get; }

        public BrowserRowItem(PreviewFileEntry entry, bool canNavigate)
        {
            Entry = entry;
            ActionLabel = entry.IsDirectory ? (canNavigate ? "開く" : "フォルダ") : "取り出し保存...";
        }
    }
}
