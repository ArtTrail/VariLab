using System;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;

namespace VariLab.ViewModels;

public abstract class ViewModelBase : ObservableObject
{
    private DispatcherTimer? _elapsedTimer;
    private DateTime _elapsedStartedAt;
    private string _elapsedText = "";

    /// <summary>Live "count up" elapsed-time text (e.g. "00:03:27") while a long-running
    /// operation is in progress (issue #7) — shared here by CompStarsViewModel,
    /// PhotometryViewModel, and BatchViewModel rather than tripling the same
    /// DispatcherTimer logic in each. Empty when nothing has run yet.</summary>
    public string ElapsedText
    {
        get => _elapsedText;
        private set => SetProperty(ref _elapsedText, value);
    }

    /// <summary>Starts the elapsed-time counter, ticking once a second. Call right before
    /// starting the actual work (i.e. alongside setting IsRunning = true).</summary>
    protected void StartElapsedTimer()
    {
        _elapsedStartedAt = DateTime.UtcNow;
        ElapsedText = "00:00:00";
        if (_elapsedTimer is null)
        {
            _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _elapsedTimer.Tick += OnElapsedTimerTick;
        }
        _elapsedTimer.Start();
    }

    /// <summary>Stops the counter but leaves the last value showing (e.g. "finished in
    /// 00:04:12") — call from the same place IsRunning gets set back to false.</summary>
    protected void StopElapsedTimer() => _elapsedTimer?.Stop();

    private void OnElapsedTimerTick(object? sender, EventArgs e) =>
        ElapsedText = FormatElapsed(DateTime.UtcNow - _elapsedStartedAt);

    /// <summary>Issue #39 — formats from TotalHours rather than TimeSpan's "hh" specifier, which
    /// is hours-WITHIN-A-DAY (00-23): past 24h it rolls the day into the unshown "d" component
    /// and restarts at 00, so a long batch's Elapsed display wrongly reset to 00:00:00 at the
    /// 24h mark. This keeps counting (e.g. "25:03:11" for a 25h 3m run) instead of wrapping.
    /// Shared so BatchViewModel's separate per-target timer gets the same fix.</summary>
    internal static string FormatElapsed(TimeSpan ts) =>
        $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}";
}
