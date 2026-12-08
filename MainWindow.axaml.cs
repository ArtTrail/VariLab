using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VariLab.Services;
using VariLab.ViewModels;
using VariLab.Views;

namespace VariLab;

public partial class MainWindow : Window
{
    // Issue #23 — set once the user has confirmed closing mid-processing, so the second
    // programmatic Close() isn't intercepted again.
    private bool _forceClose;

    public MainWindow()
    {
        InitializeComponent();
        AttributionText.Text = $"© Art Trail 2026  ·  VariLab v{AppVersion.Version}  ·  Comp-star selection via the Stone method (Geoff Stone)";

        Opened += async (_, _) =>
        {
            if (DataContext is MainWindowViewModel vm)
            {
                // Issue #34 — wire the single-run (Photometry tab) pre-run Sensor/Detector popup.
                vm.Photometry.ConfirmSensorSettingsAsync = s => ShowSensorConfirmAsync(this, s);
                // Issue #64 — Field Viewer (non-modal) from the Data / Comp Stars tabs.
                vm.OpenFieldViewerFunc = fv => VariLab.Views.FieldViewerWindow.Show(this, fv);
                // Batch Process: Setup Batch (Data tab) opens the Batch window; Configure Target
                // switches this window to the Comp Stars tab and brings it forward.
                vm.Batch.OpenWindowFunc = OpenBatchWindow;
                vm.Batch.ShowMainTab = i => { vm.SelectedTabIndex = i; Activate(); };
                vm.Batch.SaveBatchFilePicker = PickBatchSaveAsync;
                vm.Batch.OpenBatchFilePicker = PickBatchOpenAsync;
                // Issue #49 — first launch after an update: show What's New before the update
                // check, so the run they just launched is explained before anything about the
                // NEXT update is offered.
                await MaybeShowWhatsNewAsync();
                await vm.RunStartupUpdateCheckAsync();
            }
        };

        // Issue #23 — warn before closing while Comp Stars or Photometry is still running, so an
        // accidental window close doesn't silently abandon a long run. Closing can't be awaited,
        // so cancel it, ask, and re-issue the close if confirmed.
        Closing += async (_, e) =>
        {
            if (_forceClose) return;
            if (DataContext is not MainWindowViewModel vm) return;
            if (!vm.CompStars.IsRunning && !vm.Photometry.IsRunning) return;

            e.Cancel = true;
            bool ok = await ConfirmAsync(
                "Processing in progress",
                "VariLab is still processing (Comp Stars or Photometry is running).\n\n" +
                "Closing now will stop it. Close anyway?");
            if (ok)
            {
                _forceClose = true;
                Close();
            }
        };
    }

    /// <summary>Modal Yes/No confirmation, returns true if the user chose the affirmative button.
    /// Same visual style as ShowInfoAsync.</summary>
    internal async Task<bool> ConfirmAsync(string title, string message,
        string confirmText = "Close anyway", string cancelText = "Keep running")
    {
        var confirmBtn = new Button
        {
            Content = confirmText, MinWidth = 110,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
        };
        var cancelBtn = new Button
        {
            Content = cancelText, MinWidth = 110,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Classes = { "primary" },
        };

        var dialog = new Window
        {
            Title                 = title,
            Width                 = 380,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin  = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text          = message,
                        TextWrapping  = Avalonia.Media.TextWrapping.Wrap,
                        TextAlignment = Avalonia.Media.TextAlignment.Center,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                        Spacing = 12,
                        Children = { cancelBtn, confirmBtn },
                    },
                },
            },
        };

        confirmBtn.Click += (_, _) => dialog.Close(true);
        cancelBtn.Click  += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(this);
    }

    /// <summary>Issue #34 — pre-run Sensor/Detector summary popup. Shows the gain/read noise a run
    /// will use and where each came from, flags any discrepancies, and lets the user opt out of
    /// future popups (persisted). Returns true to proceed, false to abort the run.</summary>
    internal async Task<bool> ShowSensorConfirmAsync(Window owner, SensorSettingsService.RunSummary s)
    {
        string line(string label, SensorSettingsService.ResolvedValue v, string unit) =>
            $"{label}:  {v.Value:0.###} {unit}   ({v.Source})";

        var body = new StackPanel { Spacing = 6 };
        body.Children.Add(new TextBlock { Text = $"Active profile:  {s.ProfileName}", FontWeight = Avalonia.Media.FontWeight.SemiBold });
        body.Children.Add(new TextBlock { Text = line("Gain", s.Gain, "e⁻/ADU") });
        body.Children.Add(new TextBlock { Text = line("Read noise", s.ReadNoise, "e⁻") });

        if (s.HasNotes)
        {
            body.Children.Add(new TextBlock { Text = "Notes:", Margin = new Avalonia.Thickness(0, 8, 0, 0), FontWeight = Avalonia.Media.FontWeight.SemiBold });
            foreach (var note in new[] { s.Problem, s.Gain.Note, s.ReadNoise.Note })
                if (!string.IsNullOrEmpty(note))
                    body.Children.Add(new TextBlock { Text = $"  •  {note}", TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        }

        body.Children.Add(new TextBlock
        {
            Text = "These affect the reported uncertainties (error bars) only — not the magnitudes.",
            TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            Margin = new Avalonia.Thickness(0, 10, 0, 0),
            Opacity = 0.75,
        });

        var dontShow = new CheckBox { Content = "Don't show this before future runs", Margin = new Avalonia.Thickness(0, 8, 0, 0) };
        var proceed  = new Button { Content = "Run", MinWidth = 100, Classes = { "primary" }, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };
        var cancel   = new Button { Content = "Cancel", MinWidth = 100, HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center };

        var dialog = new Window
        {
            Title                 = "Sensor/Detector settings for this run",
            Width                 = 460,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin  = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing = 14,
                Children =
                {
                    body,
                    dontShow,
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                        Spacing = 12,
                        Children = { cancel, proceed },
                    },
                },
            },
        };

        proceed.Click += (_, _) =>
        {
            if (dontShow.IsChecked == true)
            {
                // Issue #42 — mutate the shared instance and save it, rather than a fresh
                // Load()'d copy that a stale view-model's later save could clobber back to true.
                ConfigService.Current.ShowSettingsBeforeRun = false;
                ConfigService.Save();
            }
            dialog.Close(true);
        };
        cancel.Click += (_, _) => dialog.Close(false);
        return await dialog.ShowDialog<bool>(owner);
    }

    internal async Task<string?> BrowseUpdateFolderAsync()
    {
        var defaultPath = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var downloadsPath = System.IO.Path.Combine(defaultPath, "Downloads");
        var startPath = System.IO.Directory.Exists(downloadsPath) ? downloadsPath : defaultPath;

        var folder = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title                  = "Choose download folder",
            AllowMultiple          = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(startPath),
        });
        return folder.Count > 0 ? folder[0].Path.LocalPath : null;
    }

    internal async Task ShowInfoAsync(string title, string message)
    {
        var btn = new Button
        {
            Content                    = "OK",
            HorizontalAlignment        = Avalonia.Layout.HorizontalAlignment.Center,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            MinWidth                   = 70,
            Classes                    = { "primary" },
        };

        var dialog = new Window
        {
            Title                 = title,
            Width                 = 320,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new StackPanel
            {
                Margin  = new Avalonia.Thickness(28, 24, 28, 20),
                Spacing = 18,
                Children =
                {
                    new TextBlock
                    {
                        Text                = message,
                        TextWrapping        = Avalonia.Media.TextWrapping.Wrap,
                        TextAlignment       = Avalonia.Media.TextAlignment.Center,
                        HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                    },
                    btn,
                }
            },
        };

        btn.Click += (_, _) => dialog.Close();
        await dialog.ShowDialog(this);
    }

    private void OnQuickStartClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "Quick Start",
            Width                 = 780,
            Height                = 760,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new QuickStartView(),
        };
        win.Show(this);
    }

    private void OnPreviousVersionsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var vm = new PreviousVersionViewModel
        {
            BrowseFolderFunc = BrowseUpdateFolderAsync,
        };
        vm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Previous Versions",
            Width                 = 620,
            Height                = 460,
            MinWidth              = 480,
            MinHeight             = 360,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new PreviousVersionView { DataContext = vm },
        };
        win.Show(this);
    }

    private void OnUserGuideClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "User Guide",
            Width                 = 900,
            Height                = 700,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new UserGuideView(),
        };
        win.Show(this);
    }

    /// <summary>Help → Save User Guide as PDF: copies the PDF shipped next to the app
    /// (Docs/VariLab_User_Guide.pdf, built from USER_GUIDE.md by tools/build_userguide_pdf.py)
    /// to where the user chooses, then opens it.</summary>
    private async void OnUserGuidePdfClick(object? sender, RoutedEventArgs e)
    {
        var src = System.IO.Path.Combine(AppContext.BaseDirectory, "Docs", "VariLab_User_Guide.pdf");
        if (!System.IO.File.Exists(src))
        {
            await new Window
            {
                Title = "User Guide PDF", Width = 420, Height = 140, CanResize = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
                Content = new TextBlock { Text = "The PDF User Guide is missing from this installation. Help → User Guide shows the same guide inside VariLab.",
                                          TextWrapping = Avalonia.Media.TextWrapping.Wrap, Margin = new Avalonia.Thickness(16) },
            }.ShowDialog(this);
            return;
        }
        try
        {
            var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title             = "Save User Guide as PDF",
                SuggestedFileName = $"VariLab_User_Guide_{AppVersion.Version}.pdf",
                DefaultExtension  = "pdf",
                FileTypeChoices   = new List<FilePickerFileType> { new("PDF files") { Patterns = ["*.pdf"] } },
            });
            var dest = file?.Path.LocalPath;
            if (string.IsNullOrEmpty(dest)) return;
            System.IO.File.Copy(src, dest, overwrite: true);
            SessionLogService.Write($"[Help] User Guide PDF saved to {dest}");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(dest) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SessionLogService.Write($"[Help] saving the User Guide PDF failed: {ex.Message}");
        }
    }

    private void OnRevisionHistoryClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "Revision History",
            Width                 = 800,
            Height                = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new RevisionHistoryView(),
        };
        win.Show(this);
    }

    /// <summary>Issue #49 — on the first launch after a version update, show the Revision History
    /// once as a "What's New" popup (its newest version is at the top). Tracked per version via
    /// AppConfig.LastWhatsNewVersion so it shows exactly once per new version, and never on a
    /// brand-new install (nor on the first run of the version that introduced this — there's no
    /// prior version on record to compare against yet).</summary>
    private async Task MaybeShowWhatsNewAsync()
    {
        var cfg = ConfigService.Current;
        var current = AppVersion.Version;
        // An empty LastWhatsNewVersion with an existing config.json = an upgrade from a version
        // that predates this popup (1.5.5 and earlier never wrote it), so show it then too; a
        // brand-new install (no config.json yet) still gets no popup.
        bool show = cfg.LastWhatsNewVersion != current &&
                    (!string.IsNullOrEmpty(cfg.LastWhatsNewVersion) || ConfigService.ExistedAtStartup);

        if (cfg.LastWhatsNewVersion != current)
        {
            cfg.LastWhatsNewVersion = current;
            ConfigService.Save();
        }
        if (!show) return;

        // Show ONLY this version's entry (not the whole history) — same single source as the
        // Revision History window (Services/RevisionHistoryData). If there's no entry for the
        // current version, there's nothing new to announce.
        var entry = System.Array.Find(RevisionHistoryData.All, e => e.Version == current);
        if (entry is null) return;

        var header = new TextBlock
        {
            Text    = $"What's New in VariLab v{current}",
            Classes = { "h2" },
            Margin  = new Avalonia.Thickness(32, 20, 32, 0),
        };
        DockPanel.SetDock(header, Dock.Top);

        var body = new StackPanel { Spacing = 8, Margin = new Avalonia.Thickness(32, 12, 32, 24) };
        foreach (var bullet in entry.Bullets)
            body.Children.Add(new TextBlock { Text = bullet, TextWrapping = Avalonia.Media.TextWrapping.Wrap });

        var scroller = new ScrollViewer
        {
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility   = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            Content                       = body,
        };

        var ok = new Button
        {
            Content                    = "OK",
            MinWidth                   = 90,
            Classes                    = { "primary" },
            HorizontalAlignment        = Avalonia.Layout.HorizontalAlignment.Right,
            HorizontalContentAlignment = Avalonia.Layout.HorizontalAlignment.Center,
            Margin                     = new Avalonia.Thickness(0, 8, 24, 14),
        };
        DockPanel.SetDock(ok, Dock.Bottom);

        var win = new Window
        {
            Title                 = $"What's New in VariLab v{current}",
            Width                 = 800,
            Height                = 640,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new DockPanel
            {
                LastChildFill = true,
                Children      = { header, ok, scroller },
            },
        };
        ok.Click += (_, _) => win.Close();
        await win.ShowDialog(this);
    }

    private void OnBugReportClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var bugVm = new BugReportViewModel();
        bugVm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Submit Feedback",
            Width                 = 560,
            SizeToContent         = SizeToContent.Height,
            CanResize             = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new BugReportView { DataContext = bugVm },
        };
        win.Show(this);
    }

    private void OnAboutClick(object? sender, RoutedEventArgs e)
    {
        var win = new Window
        {
            Title                 = "About VariLab",
            Width                 = 560,
            Height                = 720,
            MinWidth              = 420,
            MinHeight             = 400,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new AboutView(),
        };
        win.Show(this);
    }

    // ── Automator (Tools menu). One instance for the session, so it stays armed (and keeps
    //    processing) after its window is closed; reopening the window shows its state. ──
    private AutomatorViewModel? _automator;
    private Window? _automatorWindow;
    private int _automatorPlotStep;

    private void OnAutomatorClick(object? sender, RoutedEventArgs e)
    {
        if (_automatorWindow is not null) { _automatorWindow.Activate(); return; }
        _automator ??= new AutomatorViewModel { ShowPlotFunc = ShowAutomatorPlotAsync };
        var win = new Window
        {
            Title = "Automator",
            Width = 760, Height = 860, MinWidth = 680, MinHeight = 600, CanResize = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = new AutomatorView { DataContext = _automator },
        };
        _automator.CloseCallback = () => win.Close();
        win.Closed += (_, _) => _automatorWindow = null;
        _automatorWindow = win;
        win.Show(this);
    }

    /// <summary>Automator "pop up the result plots": a cascaded preview window per plot.</summary>
    private Task ShowAutomatorPlotAsync(string path)
    {
        try
        {
            var bmp = new Avalonia.Media.Imaging.Bitmap(path);
            int step = _automatorPlotStep++ % 10;
            var w = new Window
            {
                Title = System.IO.Path.GetFileName(path),
                Width = Math.Min(bmp.PixelSize.Width / 2.0 + 40, 700),
                Height = Math.Min(bmp.PixelSize.Height / 2.0 + 60, 520),
                Content = new ScrollViewer { Content = new Image { Source = bmp, Stretch = Avalonia.Media.Stretch.Uniform } },
                WindowStartupLocation = WindowStartupLocation.Manual,
                Position = new Avalonia.PixelPoint(Position.X + 60 + step * 32, Position.Y + 60 + step * 32),
            };
            w.Show(this);
        }
        catch (Exception ex) { SessionLogService.Write($"[Automator] Could not open plot '{path}': {ex.Message}"); }
        return Task.CompletedTask;
    }

    private Window? _batchWindow;

    /// <summary>Opens the Batch window (Data tab → Setup Batch), or brings it forward if it's
    /// already open. Non-modal, so the tabs stay usable while targets are configured.</summary>
    private void OpenBatchWindow()
    {
        if (DataContext is not MainWindowViewModel mvm) return;
        if (_batchWindow is not null) { _batchWindow.Activate(); return; }
        var batchVm = mvm.Batch;
        Window? win = null;
        bool batchForceClose = false;
        // Tall enough to show the target list, the Auto-target options and the log without
        // scrolling (at 820 the options sat below the fold), but never taller than the screen.
        double batchHeight = 1180;
        var scr = Screens.ScreenFromWindow(this) ?? Screens.Primary;
        if (scr is not null) batchHeight = Math.Min(batchHeight, scr.WorkingArea.Height / scr.Scaling - 40);
        win = new Window
        {
            Title                 = "Batch Process",
            Width                 = 1000,
            Height                = Math.Max(560, batchHeight),
            // Issue #35: resizable again (the earlier freeze workaround backfired — 950px was too
            // short on macOS, and non-resizable meant Start couldn't be reached). BatchView now
            // keeps the action bar and log in their own always-visible Grid rows and scrolls only
            // the form, so no height causes overlap; MinHeight just stops it being dragged below
            // the point where the form scroller has any room to work.
            CanResize             = true,
            MinWidth              = 720,
            MinHeight             = 560,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new BatchView { DataContext = batchVm },
        };

        // Issue #34 — pre-run Sensor/Detector popup for the batch, owned by the batch window.
        batchVm.ConfirmSensorSettingsAsync = s => ShowSensorConfirmAsync(win!, s);

        // Issue #23 — same close-while-running guard as the main window, for the batch window.
        win.Closing += async (_, ce) =>
        {
            if (batchForceClose) return;
            if (!batchVm.IsRunning) return;

            ce.Cancel = true;
            bool ok = await ConfirmAsync(
                "Batch in progress",
                "A batch run is still processing.\n\nClosing now will stop it. Close anyway?");
            if (ok)
            {
                batchForceClose = true;
                win?.Close();
            }
        };
        win.Closed += (_, _) => { _batchWindow = null; batchVm.EndConfiguring(); };

        _batchWindow = win;
        win.Show(this);
    }

    private async Task<string?> PickBatchSaveAsync(string suggested)
    {
        var f = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Save batch setup", SuggestedFileName = suggested, DefaultExtension = "json",
            FileTypeChoices = [new FilePickerFileType("VariLab batch setup") { Patterns = ["*.json"] }],
        });
        return f?.TryGetLocalPath();
    }

    private async Task<string?> PickBatchOpenAsync()
    {
        var r = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open batch setup", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("VariLab batch setup") { Patterns = ["*.json"] }],
        });
        return r.Count > 0 ? r[0].TryGetLocalPath() : null;
    }

    private void OnSettingsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var settingsVm = new SettingsViewModel();
        settingsVm.CloseCallback = () => win?.Close();

        win = new Window
        {
            Title                 = "Settings",
            Width                 = 620,
            SizeToContent         = SizeToContent.Height,
            CanResize             = true,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new SettingsView { DataContext = settingsVm },
        };
        win.Show(this);
    }

    private void OnDiagnosticsClick(object? sender, RoutedEventArgs e)
    {
        Window? win = null;
        var diagVm = new DiagnosticsViewModel();
        diagVm.SaveFileFunc    = SaveDiagnosticsLogAsync;
        diagVm.OpenLogFileFunc = OpenPreviousLogAsync;
        diagVm.CloseCallback   = () => win?.Close();

        win = new Window
        {
            Title                 = "Diagnostics — Session Log",
            Width                 = 900,
            Height                = 600,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content               = new DiagnosticsView { DataContext = diagVm },
        };
        win.Opened += (_, _) => diagVm.Connect();
        win.Closed  += (_, _) => diagVm.Disconnect();
        win.Show(this);
    }

    private async Task<string?> OpenPreviousLogAsync()
    {
        var logsDir = System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "VariLab", "logs");

        var results = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title          = "Open Previous Session Log",
            AllowMultiple  = false,
            SuggestedStartLocation = await StorageProvider.TryGetFolderFromPathAsync(logsDir),
            FileTypeFilter = new List<FilePickerFileType>
            {
                new("Log files") { Patterns = ["*.log"] },
                new("All files") { Patterns = ["*"]     },
            }
        });
        return results.Count > 0 ? results[0].Path.LocalPath : null;
    }

    private async Task<string?> SaveDiagnosticsLogAsync()
    {
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title             = "Save Session Log",
            SuggestedFileName = $"VariLab_diagnostics_log_{DateTime.Now:yyyyMMdd_HHmmss}.txt",
            FileTypeChoices   = new List<FilePickerFileType>
            {
                new("Text files") { Patterns = ["*.txt"] },
                new("All files")  { Patterns = ["*"]     },
            }
        });
        return file?.Path.LocalPath;
    }
}
