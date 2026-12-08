using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.Threading.Tasks;
using VariLab.Services;
using VariLab.ViewModels;

namespace VariLab.Views.Tabs;

public partial class TransformsView : UserControl
{
    public TransformsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is TransformsViewModel vm)
            {
                vm.PickFolderFunc = PickFolderAsync;
                vm.PickFitsFilesFunc = PickFitsFilesAsync;
                vm.PickSaveFileFunc = PickSaveAsync;
                vm.PickOpenFileFunc = PickOpenAsync;
            }
        };
    }

    // Load Files and Load Folder each start in the folder where THAT button was last used.
    private static async Task<IStorageFolder?> StartAsync(TopLevel top, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path)) return null;
        try { return await top.StorageProvider.TryGetFolderFromPathAsync(path); } catch { return null; }
    }

    private async Task<string?> PickFolderAsync(string start)
    {
        var top = TopLevel.GetTopLevel(this); if (top is null) return null;
        var cfg = VariLab.Services.ConfigService.Current;
        var r = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Folder of calibration frames (all FITS in it are added)",
            SuggestedStartLocation = await StartAsync(top, string.IsNullOrWhiteSpace(start) ? cfg.LastTransformsLoadFolderDirectory : start),
        });
        if (r.Count == 0) return null;
        var path = r[0].Path.LocalPath;
        cfg.LastTransformsLoadFolderDirectory = path; VariLab.Services.ConfigService.Save();
        return path;
    }

    private async Task<System.Collections.Generic.IReadOnlyList<string>?> PickFitsFilesAsync()
    {
        var top = TopLevel.GetTopLevel(this); if (top is null) return null;
        var cfg = VariLab.Services.ConfigService.Current;
        var r = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Select calibration frames (plate-solved FITS, one filter)",
            AllowMultiple = true,
            SuggestedStartLocation = await StartAsync(top, cfg.LastTransformsLoadFilesDirectory),
            FileTypeFilter =
            [
                new FilePickerFileType("FITS frames") { Patterns = FitsHeaderService.FrameFilePatterns },
                new FilePickerFileType("All files") { Patterns = ["*"] },
            ],
        });
        if (r.Count == 0) return null;
        var paths = new System.Collections.Generic.List<string>();
        foreach (var f in r) { var p = f.TryGetLocalPath(); if (p is not null) paths.Add(p); }
        var dir = paths.Count > 0 ? System.IO.Path.GetDirectoryName(paths[0]) : null;
        if (!string.IsNullOrEmpty(dir)) { cfg.LastTransformsLoadFilesDirectory = dir; VariLab.Services.ConfigService.Save(); }
        return paths;
    }

    private async Task<string?> PickSaveAsync(string name)
    {
        var top = TopLevel.GetTopLevel(this); if (top is null) return null;
        var f = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save calibration file", SuggestedFileName = name, DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("Calibration file") { Patterns = ["*.json"] }],
        });
        return f?.TryGetLocalPath();
    }

    private async Task<string?> PickOpenAsync()
    {
        var top = TopLevel.GetTopLevel(this); if (top is null) return null;
        var r = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Import calibration file", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Calibration file") { Patterns = ["*.json"] }],
        });
        return r.Count > 0 ? r[0].TryGetLocalPath() : null;
    }
}
