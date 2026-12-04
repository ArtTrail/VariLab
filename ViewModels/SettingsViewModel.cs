using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using VariLab.Services;

namespace VariLab.ViewModels;

/// <summary>
/// Issue #34 — Tools → Settings. Edits the Sensor/Detector profiles (gain + read noise, each
/// either read from the FITS header or entered manually), saves them under a user-chosen name,
/// picks the active one, and toggles the pre-run settings popup. All persisted to config.json;
/// <see cref="SensorSettingsService.Reload"/> is called after each save so the next run picks it up.
/// </summary>
public partial class SettingsViewModel : ObservableObject
{
    private readonly AppConfig _config;
    private bool _loading;

    public ObservableCollection<string> ProfileNames { get; } = [];

    [ObservableProperty] private string? _selectedProfileName;
    [ObservableProperty] private string  _profileNameInput      = "Default";
    [ObservableProperty] private bool    _gainFromHeader        = true;
    [ObservableProperty] private double  _gainManual            = 1.0;
    [ObservableProperty] private bool    _readNoiseFromHeader   = true;
    [ObservableProperty] private double  _readNoiseManual       = 2.0;
    [ObservableProperty] private bool    _showSettingsBeforeRun = true;
    [ObservableProperty] private int     _epsfRebuildInterval   = 0;
    [ObservableProperty] private int     _maxParallelWorkers    = 4;
    [ObservableProperty] private string  _status                = "";

    /// <summary>Issue #47 — the highest value the Max Parallel Workers control should allow,
    /// i.e. this machine's logical core count. Exposed so the view can bind NumericUpDown's
    /// Maximum without hardcoding a number that wouldn't fit every machine VariLab runs on.</summary>
    public int MaxAvailableCores { get; } = Math.Max(1, Environment.ProcessorCount);

    public Action? CloseCallback { get; set; }

    public SettingsViewModel()
    {
        // Issue #42 — shared process-wide instance, not a private Load()'d copy; see ConfigService.Current.
        _config = ConfigService.Current;
        _loading = true;
        ShowSettingsBeforeRun = _config.ShowSettingsBeforeRun;
        EpsfRebuildInterval   = _config.EpsfRebuildInterval;
        MaxParallelWorkers    = Math.Clamp(_config.MaxParallelWorkers, 1, MaxAvailableCores);
        RefreshProfileNames();
        _loading = false;

        // Select the active profile (loads its fields via OnSelectedProfileNameChanged); if none
        // exist yet, leave the built-in default field values so the user can just name + Save.
        var active = _config.SensorProfiles.FirstOrDefault(p => p.Name == _config.ActiveSensorProfile);
        if (active is not null) SelectedProfileName = active.Name;
        else if (ProfileNames.Count > 0) SelectedProfileName = ProfileNames[0];
    }

    private void RefreshProfileNames()
    {
        ProfileNames.Clear();
        foreach (var p in _config.SensorProfiles) ProfileNames.Add(p.Name);
    }

    partial void OnSelectedProfileNameChanged(string? value)
    {
        var p = _config.SensorProfiles.FirstOrDefault(x => x.Name == value);
        if (p is null) return;
        _loading = true;
        ProfileNameInput    = p.Name;
        GainFromHeader      = p.GainFromHeader;
        GainManual          = p.GainManual;
        ReadNoiseFromHeader = p.ReadNoiseFromHeader;
        ReadNoiseManual     = p.ReadNoiseManual;
        _loading = false;
    }

    partial void OnShowSettingsBeforeRunChanged(bool value)
    {
        if (_loading) return;
        _config.ShowSettingsBeforeRun = value;
        ConfigService.Save(_config);
    }

    partial void OnEpsfRebuildIntervalChanged(int value)
    {
        if (_loading) return;
        _config.EpsfRebuildInterval = Math.Max(0, value);
        ConfigService.Save(_config);
    }

    partial void OnMaxParallelWorkersChanged(int value)
    {
        if (_loading) return;
        _config.MaxParallelWorkers = Math.Clamp(value, 1, MaxAvailableCores);
        ConfigService.Save(_config);
    }

    [RelayCommand]
    private void SaveProfile()
    {
        var name = ProfileNameInput?.Trim();
        if (string.IsNullOrEmpty(name)) { Status = "Enter a profile name first."; return; }
        if (!GainFromHeader && GainManual <= 0)     { Status = "Manual gain must be > 0 e-/ADU."; return; }
        if (!ReadNoiseFromHeader && ReadNoiseManual < 0) { Status = "Manual read noise can't be negative."; return; }

        var prof = new SensorProfile
        {
            Name                = name,
            GainFromHeader      = GainFromHeader,
            GainManual          = GainManual,
            ReadNoiseFromHeader = ReadNoiseFromHeader,
            ReadNoiseManual     = ReadNoiseManual,
        };
        _config.SensorProfiles.RemoveAll(p => string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase));
        _config.SensorProfiles.Add(prof);
        _config.ActiveSensorProfile = name;
        _config.ShowSettingsBeforeRun = ShowSettingsBeforeRun;
        ConfigService.Save(_config);
        SensorSettingsService.Reload();

        RefreshProfileNames();
        SelectedProfileName = name;
        Status = $"✓  Saved and activated \"{name}\".";
    }

    [RelayCommand]
    private void DeleteProfile()
    {
        var name = SelectedProfileName;
        if (string.IsNullOrEmpty(name)) { Status = "Select a profile to delete."; return; }
        _config.SensorProfiles.RemoveAll(p => p.Name == name);
        if (_config.ActiveSensorProfile == name) _config.ActiveSensorProfile = "";
        ConfigService.Save(_config);
        SensorSettingsService.Reload();
        RefreshProfileNames();
        SelectedProfileName = ProfileNames.Count > 0 ? ProfileNames[0] : null;
        Status = $"Deleted \"{name}\". Active profile is now: {(string.IsNullOrEmpty(_config.ActiveSensorProfile) ? "built-in default" : _config.ActiveSensorProfile)}.";
    }

    [RelayCommand]
    private void Close() => CloseCallback?.Invoke();
}
