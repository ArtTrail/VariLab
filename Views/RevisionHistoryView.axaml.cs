using Avalonia.Controls;
using VariLab.Services;

namespace VariLab.Views;

public partial class RevisionHistoryView : UserControl
{
    public RevisionHistoryView()
    {
        InitializeComponent();
        // Single source of truth: Services/RevisionHistoryData.All (newest first). The What's New
        // popup reads the same list, so the two can't drift apart.
        VersionsList.ItemsSource = RevisionHistoryData.All;
    }
}
