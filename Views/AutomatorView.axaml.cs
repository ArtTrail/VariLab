using Avalonia.Controls;
using Avalonia.Platform.Storage;
using System.ComponentModel;
using System.Threading.Tasks;
using VariLab.ViewModels;

namespace VariLab.Views;

public partial class AutomatorView : UserControl
{
    public AutomatorView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is AutomatorViewModel vm)
            {
                vm.BrowseFolderFunc = PickFolderAsync;
                vm.PropertyChanged += OnVmPropertyChanged;
            }
        };
    }

    private void OnVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AutomatorViewModel.Log) && sender is AutomatorViewModel vm)
            LogTextBox.CaretIndex = vm.Log.Length;
    }

    private async Task<string?> PickFolderAsync(string? start)
    {
        var top = TopLevel.GetTopLevel(this);
        if (top is null) return null;
        IStorageFolder? sf = string.IsNullOrWhiteSpace(start) || !System.IO.Directory.Exists(start) ? null
            : await top.StorageProvider.TryGetFolderFromPathAsync(start);
        var r = await top.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            { Title = "Folder that will receive calibrated, plate-solved frames", AllowMultiple = false, SuggestedStartLocation = sf });
        return r.Count > 0 ? r[0].Path.LocalPath : null;
    }
}
