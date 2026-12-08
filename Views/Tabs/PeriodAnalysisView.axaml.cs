using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using VariLab.ViewModels;

namespace VariLab.Views.Tabs;

public partial class PeriodAnalysisView : UserControl
{
    public PeriodAnalysisView()
    {
        InitializeComponent();
        // Diagnostic: if the page still jumps up by a large amount, record what had focus so the
        // cause can be found from the session log.
        double lastY = 0;
        PageScroller.ScrollChanged += (_, _) =>
        {
            double y = PageScroller.Offset.Y;
            if (lastY - y > 400)
            {
                var focused = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
                string what = focused is Control c
                    ? $"{c.GetType().Name}{(string.IsNullOrEmpty(c.Name) ? "" : " " + c.Name)}{(c is Button b && b.Content is string s ? $" \"{s}\"" : "")}"
                    : focused?.GetType().Name ?? "nothing";
                VariLab.Services.SessionLogService.Write($"[PeriodAnalysis] page jumped up {lastY - y:0} px (from {lastY:0} to {y:0}); focus: {what}");
            }
            lastY = y;
        };
        DataContextChanged += (_, _) =>
        {
            if (DataContext is PeriodAnalysisViewModel vm)
            {
                vm.PickLightCurveFilesFunc  = PickFilesAsync;
                vm.PickLightCurveFolderFunc = PickFolderAsync;
                vm.PickSaveFolderFunc       = PickSaveFolderAsync;
                vm.PickBatchFolderFunc      = PickBatchFolderAsync;
                vm.ConfirmFunc = (title, msg, yes, no) =>
                    TopLevel.GetTopLevel(this) is VariLab.MainWindow mw2 ? mw2.ConfirmAsync(title, msg, yes, no) : Task.FromResult(false);
                vm.ShowInfoFunc = (title, msg) =>
                    TopLevel.GetTopLevel(this) is VariLab.MainWindow mw ? mw.ShowInfoAsync(title, msg) : Task.CompletedTask;
            }
        };
    }

    // Each browse button (Load Files, Load Folder, Save Results) starts in the folder where THAT
    // button was last used — remembered separately in config.json, not one shared "last folder"
    // (the OS's own memory is shared by every dialog, so they would keep overriding each other).
    private static async Task<IStorageFolder?> StartFolderAsync(TopLevel top, string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path)) return null;
        try { return await top.StorageProvider.TryGetFolderFromPathAsync(path); } catch { return null; }
    }

    private static void Remember(System.Action<VariLab.Services.AppConfig> set)
    {
        set(VariLab.Services.ConfigService.Current);
        VariLab.Services.ConfigService.Save();
    }

    /// <summary>Multi-select AAVSO .txt / Report .xlsx light-curve exports (issue #65 multi-night load).</summary>
    private async Task<IReadOnlyList<string>?> PickFilesAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        var files = await top.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title         = "Select light-curve exports (AAVSO .txt or Report .xlsx)",
            AllowMultiple = true,
            SuggestedStartLocation = await StartFolderAsync(top, VariLab.Services.ConfigService.Current.LastPeriodLoadFilesDirectory),
            FileTypeFilter = new[]
            {
                new FilePickerFileType("Light-curve exports") { Patterns = new[] { "*.txt", "*.xlsx" } },
                new FilePickerFileType("All files")           { Patterns = new[] { "*" } },
            },
        });
        if (files.Count == 0) return null;
        var paths = files.Select(f => f.Path.LocalPath).ToList();
        var dir = System.IO.Path.GetDirectoryName(paths[0]);
        if (!string.IsNullOrEmpty(dir)) Remember(c => c.LastPeriodLoadFilesDirectory = dir);
        return paths;
    }

    /// <summary>Pick a parent folder; the VM gathers every per-night AAVSO export beneath it.</summary>
    private async Task<string?> PickFolderAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title         = "Select a folder to gather per-night AAVSO exports from",
            AllowMultiple = false,
            SuggestedStartLocation = await StartFolderAsync(top, VariLab.Services.ConfigService.Current.LastPeriodLoadFolderDirectory),
        });
        if (dirs.Count == 0) return null;
        var path = dirs[0].Path.LocalPath;
        Remember(c => c.LastPeriodLoadFolderDirectory = path);
        return path;
    }

    /// <summary>#89 — pick the parent folder for a batch run (remembered with Load Folder's).</summary>
    private async Task<string?> PickBatchFolderAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title         = "Batch: select the parent folder (one subfolder per target)",
            AllowMultiple = false,
            SuggestedStartLocation = await StartFolderAsync(top, VariLab.Services.ConfigService.Current.LastPeriodLoadFolderDirectory),
        });
        if (dirs.Count == 0) return null;
        var path = dirs[0].Path.LocalPath;
        Remember(c => c.LastPeriodLoadFolderDirectory = path);
        return path;
    }

    /// <summary>Pick the folder to save the period-analysis results into (each save then makes
    /// its own subfolder inside it).</summary>
    private async Task<string?> PickSaveFolderAsync()
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        var dirs = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title         = "Select a folder to save the period-analysis results into",
            AllowMultiple = false,
            SuggestedStartLocation = await StartFolderAsync(top, VariLab.Services.ConfigService.Current.LastPeriodSaveDirectory),
        });
        if (dirs.Count == 0) return null;
        var path = dirs[0].Path.LocalPath;
        Remember(c => c.LastPeriodSaveDirectory = path);
        return path;
    }
}
