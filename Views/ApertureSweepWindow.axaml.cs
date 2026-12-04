using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.Threading.Tasks;
using VariLab.ViewModels;

namespace VariLab.Views;

/// <summary>Issue #73 — Aperture Sweep window (non-modal).</summary>
public partial class ApertureSweepWindow : Window
{
    public ApertureSweepWindow()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ApertureSweepViewModel vm)
            {
                vm.PickSavePathFunc = PickSavePathAsync;
                vm.CloseRequested += Close;
            }
        };
        Closing += (_, _) => { if (DataContext is ApertureSweepViewModel vm) vm.CancelCommand.Execute(null); };
    }

    private async Task<string?> PickSavePathAsync(string suggestedName)
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title             = "Save Aperture Sweep",
            SuggestedFileName = suggestedName,
            DefaultExtension  = "csv",
            FileTypeChoices   = [new FilePickerFileType("CSV") { Patterns = ["*.csv"] }],
        });
        return file?.TryGetLocalPath();
    }

    public static void Show(Window owner, ApertureSweepViewModel vm)
    {
        var w = new ApertureSweepWindow { DataContext = vm };
        w.Show(owner);
    }
}
