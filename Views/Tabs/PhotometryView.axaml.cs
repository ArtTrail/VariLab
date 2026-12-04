using Avalonia.Controls;
using System.Collections.Generic;
using System.Threading.Tasks;
using VariLab.Services;
using VariLab.ViewModels;
using VariLab.Views;

namespace VariLab.Views.Tabs;

public partial class PhotometryView : UserControl
{
    public PhotometryView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is PhotometryViewModel vm)
            {
                vm.ExcludeTransitFunc = ExcludeTransitAsync;
                vm.OpenPsfSetupFunc   = OpenPsfSetupAsync;
                vm.OpenApertureSweepFunc = sweepVm =>
                {
                    if (TopLevel.GetTopLevel(this) is Window owner) ApertureSweepWindow.Show(owner, sweepVm);
                };
                vm.OpenAperturePreviewFunc = previewVm =>
                {
                    if (TopLevel.GetTopLevel(this) is Window owner) AperturePreviewWindow.Show(owner, previewVm);
                };
                vm.PopOutLogFunc = () => PopOutLog(vm);
                vm.LogLines.CollectionChanged += (_, e) =>
                {
                    if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && LogListBox.ItemCount > 0)
                        LogListBox.ScrollIntoView(LogListBox.ItemCount - 1);
                };
            }
        };
    }

    private Window? _logWindow;

    /// <summary>The Run Log in its own (non-modal) window, live, following the newest line. One
    /// window at a time; Pop Out again brings it to the front.</summary>
    private void PopOutLog(PhotometryViewModel vm)
    {
        if (_logWindow is not null) { _logWindow.Activate(); return; }
        if (TopLevel.GetTopLevel(this) is not Window owner) return;
        var list = new ListBox
        {
            ItemsSource = vm.LogLines,
            FontFamily = new Avalonia.Media.FontFamily("Consolas,Courier New,monospace"),
            FontSize = 13,
            Background = Avalonia.Media.Brushes.Transparent,
            ItemTemplate = new Avalonia.Controls.Templates.FuncDataTemplate<string>((s, _) =>
                new SelectableTextBlock { Text = s, TextWrapping = Avalonia.Media.TextWrapping.NoWrap }),
        };
        list.Styles.Add(new Avalonia.Styling.Style(x => Avalonia.Styling.Selectors.OfType<ListBoxItem>(x))
        {
            Setters =
            {
                new Avalonia.Styling.Setter(ListBoxItem.PaddingProperty, new Avalonia.Thickness(4, 0)),
                new Avalonia.Styling.Setter(ListBoxItem.MinHeightProperty, 0.0),
            },
        });
        void Follow(object? _, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
        {
            if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && list.ItemCount > 0)
                list.ScrollIntoView(list.ItemCount - 1);
        }
        vm.LogLines.CollectionChanged += Follow;
        _logWindow = new Window
        {
            Title = "Photometry Run Log",
            Width = 1000, Height = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new Border { Margin = new Avalonia.Thickness(10), Child = list },
        };
        _logWindow.Opened += (_, _) => { if (list.ItemCount > 0) list.ScrollIntoView(list.ItemCount - 1); };
        _logWindow.Closed += (_, _) => { vm.LogLines.CollectionChanged -= Follow; _logWindow = null; };
        _logWindow.Show(owner);
    }

    private Task<bool[]?> ExcludeTransitAsync(IReadOnlyList<PhotometryService.FramePoint> points, string yLabel)
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        return owner is not null
            ? TransitExclusionWindow.ShowAsync(owner, points, yLabel)
            : Task.FromResult<bool[]?>(null);
    }

    private Task OpenPsfSetupAsync()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        return owner is not null ? PsfEngineSetupWindow.ShowAsync(owner) : Task.CompletedTask;
    }
}
