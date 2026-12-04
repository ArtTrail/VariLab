using CommunityToolkit.Mvvm.ComponentModel;
using System;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>One target in the Batch window: its mode (Auto / Manual) and, for Manual, whether its
/// comps and photometry settings have been saved (the two ticks).</summary>
public partial class BatchTargetRow : ObservableObject
{
    public static string[] ModeOptions { get; } = ["Auto", "Manual"];

    public BatchTargetRow(string name, string mode = "Auto")
    {
        _name = name;
        _mode = mode;
    }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string _mode;
    [ObservableProperty] private bool _compsSaved;
    [ObservableProperty] private bool _photometrySaved;
    /// <summary>Progress during a batch run ("running", "done", "failed: …").</summary>
    [ObservableProperty] private string _runStatus = "";

    public BatchSetupService.CompSnapshot? Comps { get; private set; }
    public BatchSetupService.PhotometrySnapshot? Photometry { get; private set; }

    /// <summary>Unticked = left out of the batch (e.g. the target looked unusable in the viewers).</summary>
    [ObservableProperty] private bool _included = true;
    partial void OnIncludedChanged(bool value) => Notify();

    public bool IsManual => Mode == "Manual";
    public bool IsReady => !Included || !IsManual || (CompsSaved && PhotometrySaved);

    /// <summary>What still has to happen for this target, for the State column.</summary>
    public string State =>
        !Included ? "Excluded — skipped by Start"
        : !IsManual ? "Auto — selected and measured automatically"
        : CompsSaved && PhotometrySaved ? "✓ Ready"
        : CompsSaved ? "Needs photometry saved"
        : PhotometrySaved ? "Needs comps saved"
        : "Needs comps and photometry saved";

    public string CompsDetail => Comps is { } c ? $"{c.IncludedCount} comps" : "";
    public string PhotometryDetail => Photometry?.Describe() ?? "";

    /// <summary>Raised when anything that affects Start (mode, ticks) changes.</summary>
    public event Action? Changed;

    public void SetComps(BatchSetupService.CompSnapshot? c)
    {
        Comps = c;
        CompsSaved = c is not null;
        OnPropertyChanged(nameof(CompsDetail));
    }

    public void SetPhotometry(BatchSetupService.PhotometrySnapshot? p)
    {
        Photometry = p;
        PhotometrySaved = p is not null;
        OnPropertyChanged(nameof(PhotometryDetail));
    }

    // Unticking a box in the list clears that saved setup (ticking only happens by saving).
    partial void OnCompsSavedChanged(bool value)
    {
        if (!value && Comps is not null) { Comps = null; OnPropertyChanged(nameof(CompsDetail)); }
        Notify();
    }

    partial void OnPhotometrySavedChanged(bool value)
    {
        if (!value && Photometry is not null) { Photometry = null; OnPropertyChanged(nameof(PhotometryDetail)); }
        Notify();
    }

    partial void OnModeChanged(string value)
    {
        OnPropertyChanged(nameof(IsManual));
        Notify();
    }

    private void Notify()
    {
        OnPropertyChanged(nameof(IsReady));
        OnPropertyChanged(nameof(State));
        Changed?.Invoke();
    }
}
