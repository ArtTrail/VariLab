using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using System;
using System.Threading.Tasks;
using VariLab.ViewModels;

namespace VariLab.Views.Tabs;

public partial class ResultsView : UserControl
{
    // Number of plot viewer windows currently open, so a second one (e.g. the PSF PNG opened right
    // after the Aperture PNG by "View Stellar Variability PNG") cascades instead of landing exactly
    // on top of the first — otherwise the user can't tell there are two.
    private int _openViewers;

    public ResultsView()
    {
        InitializeComponent();
        // The library can change on the Transforms tab: re-read the Setup IDs whenever the list opens.
        TransformSetupBox.DropDownOpened += (_, _) => (DataContext as ResultsViewModel)?.RefreshTransformSetups();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is ResultsViewModel vm)
                vm.ViewImageFunc = ViewImageAsync;
        };
    }

    private Task ViewImageAsync(string path)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;

        Bitmap bitmap;
        try { bitmap = new Bitmap(path); }
        catch (Exception ex)
        {
            Services.SessionLogService.Write($"[Results] Could not open PNG '{path}': {ex}");
            return Task.CompletedTask;
        }

        var image = new Image { Source = bitmap, Stretch = Avalonia.Media.Stretch.Uniform };
        // Issue #24 — pop-up plots open at half the previous size (image is Stretch=Uniform, so it
        // just renders smaller; the window is still resizable to enlarge). Caps halved 1200→600 /
        // 900→450 to match.
        int cascadeIndex = _openViewers;
        var win = new Window
        {
            Title                 = System.IO.Path.GetFileName(path),
            Width                 = Math.Min(bitmap.PixelSize.Width / 2.0 + 40, 600),
            Height                = Math.Min(bitmap.PixelSize.Height / 2.0 + 60, 450),
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new ScrollViewer { Content = image },
        };

        _openViewers++;
        win.Closed += (_, _) => { if (_openViewers > 0) _openViewers--; };

        if (owner is not null) win.Show(owner);
        else win.Show();

        // Offset each subsequent viewer down-right from the centered first one so stacked plots
        // (Aperture + PSF) are both visible and individually grabbable. Done after Show() so the
        // CenterOwner position is already resolved, then nudged.
        if (cascadeIndex > 0)
        {
            int off = cascadeIndex * 36;
            win.Position = new PixelPoint(win.Position.X + off, win.Position.Y + off);
        }

        return Task.CompletedTask;
    }
}
