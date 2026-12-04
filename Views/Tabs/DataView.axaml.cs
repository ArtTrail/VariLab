using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.Threading.Tasks;
using VariLab.ViewModels;
using VariLab.Views;

namespace VariLab.Views.Tabs;

public partial class DataView : UserControl
{
    public DataView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is DataViewModel vm)
            {
                vm.FolderPickerFunc = PickFolderAsync;
                if (vm.Batch is not null) vm.Batch.FilePickerFunc = PickImportFileAsync;
            }
        };
    }

    /// <summary>Batch Process → Import from File: a CSV / XLSX of target names.</summary>
    private async Task<string?> PickImportFileAsync(string? startDir)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return null;
        IStorageFolder? startFolder = string.IsNullOrWhiteSpace(startDir) ? null
            : await topLevel.StorageProvider.TryGetFolderFromPathAsync(startDir);
        var results = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import Target List", AllowMultiple = false, SuggestedStartLocation = startFolder,
            FileTypeFilter =
            [
                new FilePickerFileType("CSV / Excel files") { Patterns = ["*.csv", "*.xlsx"] },
                new FilePickerFileType("All files") { Patterns = ["*"] },
            ],
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    /// <summary>startPath is this specific field's own current/last-used directory, not a
    /// single value shared across every folder picker in the app — without it, the OS's own
    /// "wherever a folder dialog was last closed" memory is shared globally, so Target
    /// Directory's and Output Directory's Browse buttons indistinguishably clobber each
    /// other's starting location.</summary>
    private async Task<string?> PickFolderAsync(string title, string? startPath)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is null) return null;

        IStorageFolder? startFolder = null;
        if (!string.IsNullOrWhiteSpace(startPath))
            startFolder = await topLevel.StorageProvider.TryGetFolderFromPathAsync(startPath);

        var results = await topLevel.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { Title = title, AllowMultiple = false, SuggestedStartLocation = startFolder });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }
}
