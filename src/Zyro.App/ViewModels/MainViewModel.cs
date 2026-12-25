using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;
using Serilog;
using Zyro.App.Services;
using Zyro.Audio;
using Zyro.Core.Audio;
using Zyro.Core.Settings;
using Zyro.Core.State;

namespace Zyro.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private readonly DeviceService _deviceService = new();
    private readonly ZyroAudioEngine _engine = new();
    private readonly SettingsStore _settingsStore = new();
    private readonly ZyroSettings _settings;
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly DispatcherTimer _saveDebounceTimer;
    private readonly string _logDirectory;

    private IReadOnlyList<AudioDeviceInfo> _allDevices = [];
    private AudioDeviceInfo? _virtualCableDevice;
    private bool _suppressSelectionSideEffects;
    private bool _isSwappingDevices;
    private bool _isLoadingPairSettings;

    public ObservableCollection<AudioDeviceInfo> OutputDevices { get; } = [];

    // Theme & Mode
    [ObservableProperty] public partial bool IsDarkTheme { get; set; }
    [ObservableProperty] public partial bool IsInstantMode { get; set; }
    [ObservableProperty] public partial bool IsCompatibilityMode { get; set; }

    // Configurable Buffer Size (80 / 100 / 140 ms)
    [ObservableProperty] public partial bool IsBufferLow { get; set; }
    [ObservableProperty] public partial bool IsBufferBalanced { get; set; }
    [ObservableProperty] public partial bool IsBufferSafe { get; set; }

    // Setup Checklist State
    [ObservableProperty] public partial bool IsVbCableInstalled { get; set; }
    [ObservableProperty] public partial bool IsVbCableDefault { get; set; }
    [ObservableProperty] public partial string VirtualCableLabel { get; set; } = "Virtual Cable";
    [ObservableProperty] public partial bool HasTwoOutputDevices { get; set; }
    [ObservableProperty] public partial bool HasValidInstantSpeaker { get; set; }
    [ObservableProperty] public partial string DefaultOutputSummary { get; set; } = "Checking...";
    [ObservableProperty] public partial bool ShowCompatibilitySetupCard { get; set; }
    [ObservableProperty] public partial bool ShowNeedsBluetoothBanner { get; set; }
    [ObservableProperty] public partial bool ShowInstantSpeakerWarning { get; set; }
    [ObservableProperty] public partial bool CanOfferCompatibilityFallback { get; set; }
    [ObservableProperty] public partial string InstantSpeakerWarningTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string InstantSpeakerWarningText { get; set; } = string.Empty;

    // Selected Devices
    [ObservableProperty] public partial AudioDeviceInfo? SelectedDeviceA { get; set; }
    [ObservableProperty] public partial AudioDeviceInfo? SelectedDeviceB { get; set; }

    // Channel A Controls & Live Telemetry
    [ObservableProperty] public partial int DelayA { get; set; }
    [ObservableProperty] public partial double VolumeAPercent { get; set; } = 100;
    [ObservableProperty] public partial bool IsMutedA { get; set; }
    [ObservableProperty] public partial string StatusBadgeA { get; set; } = "Standby";
    [ObservableProperty] public partial string TelemetryA { get; set; } = "Ready · 0 underruns";

    // Channel B Controls & Live Telemetry
    [ObservableProperty] public partial int DelayB { get; set; }
    [ObservableProperty] public partial double VolumeBPercent { get; set; } = 100;
    [ObservableProperty] public partial bool IsMutedB { get; set; }
    [ObservableProperty] public partial string StatusBadgeB { get; set; } = "Standby";
    [ObservableProperty] public partial string TelemetryB { get; set; } = "Ready · 0 underruns";

    // Engine, Live Capsule & UI State
    [ObservableProperty] public partial bool IsRunning { get; set; }
    [ObservableProperty] public partial bool IsBusy { get; set; }
    [ObservableProperty] public partial bool IsCalibrating { get; set; }
    [ObservableProperty] public partial double PeakLevelPercent { get; set; }
    [ObservableProperty] public partial string LiveCapsuleText { get; set; } = "Ready";
    [ObservableProperty] public partial string StatusHeadline { get; set; } = "Ready";
    [ObservableProperty] public partial string? StatusFixHint { get; set; }
    [ObservableProperty] public partial PipelineState CurrentPipelineState { get; set; } = PipelineState.Stopped;
    [ObservableProperty] public partial string ElapsedText { get; set; } = "00:00:00";
    [ObservableProperty] public partial bool ShowSwitchBackReminder { get; set; }

    // Beginner Walkthrough Overlay (4 Steps + Skip)
    [ObservableProperty] public partial bool ShowOnboarding { get; set; }
    [ObservableProperty] public partial int OnboardingStep { get; set; }
    [ObservableProperty] public partial string OnboardingStepBadge { get; set; } = "STEP 1 OF 4";
    [ObservableProperty] public partial string OnboardingTitle { get; set; } = string.Empty;
    [ObservableProperty] public partial string OnboardingBody { get; set; } = string.Empty;
    [ObservableProperty] public partial string OnboardingTip { get; set; } = string.Empty;

    public bool IsOnboardingStep0 => OnboardingStep == 0;
    public bool IsOnboardingStep1 => OnboardingStep == 1;
    public bool IsOnboardingStep2 => OnboardingStep == 2;
    public bool IsOnboardingStep3 => OnboardingStep == 3;
    public bool CanGoBackOnboarding => OnboardingStep > 0;
    public string OnboardingNextLabel => OnboardingStep >= 3 ? "Get Started" : "Next →";

    public bool MinimizeToTray => _settings.MinimizeToTray;
    public bool HasSeenTrayHint => _settings.HasSeenTrayHint;
    public bool CanChangeSetup => !IsRunning && !IsBusy;

    public bool CanStart =>
        !IsBusy &&
        SelectedDeviceA is not null &&
        SelectedDeviceB is not null &&
        !string.Equals(SelectedDeviceA.Id, SelectedDeviceB.Id, StringComparison.OrdinalIgnoreCase) &&
        (IsInstantMode ? HasValidInstantSpeaker : (IsVbCableInstalled && IsVbCableDefault));

    public string ThemeToggleLabel => IsDarkTheme ? "Light" : "Dark";
    public string PrimaryButtonText => IsBusy ? "Working..." : (IsRunning ? "Stop Dual Audio" : "Start Dual Audio");
    public string CalibrateButtonText => IsCalibrating ? "Stop Clicks" : "Calibrate";

    public event Action<bool>? ThemeChanged;
    public event Action<string>? TrayTooltipChanged;
    public event Action<bool>? PlaybackStateChanged;

    public MainViewModel(string logDirectory)
    {
        _logDirectory = logDirectory;
        _dispatcher = Application.Current.Dispatcher;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _telemetryTimer.Tick += OnTelemetryTick;

        _saveDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(350) };
        _saveDebounceTimer.Tick += (_, _) =>
        {
            _saveDebounceTimer.Stop();
            PersistCurrentPairAndPrefs();
        };

        _settings = _settingsStore.Load();
        if (_settingsStore.WasRecoveredFromCorruption)
        {
            Log.Warning("Corrupted settings.json backed up to {Backup}", _settingsStore.BackupPath);
        }

        IsDarkTheme = _settings.Theme != AppThemePreference.Light;
        IsCompatibilityMode = _settings.PreferredMode == PreferredEngineMode.CompatibilityVbCable;
        IsInstantMode = !IsCompatibilityMode;

        IsBufferLow = _settings.BufferMs <= 80;
        IsBufferSafe = _settings.BufferMs >= 130;
        IsBufferBalanced = !IsBufferLow && !IsBufferSafe;

        ShowOnboarding = !_settings.HasCompletedOnboarding;
        ApplyOnboardingStepContent(0);

        _deviceService.DevicesChanged += OnDevicesChangedBackground;
        _engine.StatusChanged += OnEngineStatusChangedBackground;

        RefreshDevices();
    }

    public void MarkTrayHintSeen()
    {
        _settings.HasSeenTrayHint = true;
        _settingsStore.Save(_settings);
    }

    partial void OnOnboardingStepChanged(int value)
    {
        ApplyOnboardingStepContent(value);
        OnPropertyChanged(nameof(IsOnboardingStep0));
        OnPropertyChanged(nameof(IsOnboardingStep1));
        OnPropertyChanged(nameof(IsOnboardingStep2));
        OnPropertyChanged(nameof(IsOnboardingStep3));
        OnPropertyChanged(nameof(CanGoBackOnboarding));
        OnPropertyChanged(nameof(OnboardingNextLabel));
    }

    partial void OnIsDarkThemeChanged(bool value)
    {
        _settings.Theme = value ? AppThemePreference.Dark : AppThemePreference.Light;
        ScheduleSave();
        OnPropertyChanged(nameof(ThemeToggleLabel));
        ThemeChanged?.Invoke(value);
    }

    partial void OnIsInstantModeChanged(bool value)
    {
        if (value)
        {
            IsCompatibilityMode = false;
            _settings.PreferredMode = PreferredEngineMode.Instant;
            ScheduleSave();
            UpdateChecklistState();
        }
    }

    partial void OnIsCompatibilityModeChanged(bool value)
    {
        if (value)
        {
            IsInstantMode = false;
            _settings.PreferredMode = PreferredEngineMode.CompatibilityVbCable;
            ScheduleSave();
            UpdateChecklistState();
        }
    }

    partial void OnIsBufferLowChanged(bool value)
    {
        if (value) { _settings.BufferMs = 80; ScheduleSave(); }
    }

    partial void OnIsBufferBalancedChanged(bool value)
    {
        if (value) { _settings.BufferMs = 100; ScheduleSave(); }
    }

    partial void OnIsBufferSafeChanged(bool value)
    {
        if (value) { _settings.BufferMs = 140; ScheduleSave(); }
    }

    partial void OnSelectedDeviceAChanged(AudioDeviceInfo? oldValue, AudioDeviceInfo? newValue)
    {
        if (_suppressSelectionSideEffects) return;

        if (!_isSwappingDevices && newValue is not null && SelectedDeviceB is not null &&
            string.Equals(newValue.Id, SelectedDeviceB.Id, StringComparison.OrdinalIgnoreCase))
        {
            _isSwappingDevices = true;
            SelectedDeviceB = oldValue;
            _isSwappingDevices = false;
        }

        LoadSelectedPairSettings();
        UpdateChecklistState();
    }

    partial void OnSelectedDeviceBChanged(AudioDeviceInfo? oldValue, AudioDeviceInfo? newValue)
    {
        if (_suppressSelectionSideEffects) return;

        if (!_isSwappingDevices && newValue is not null && SelectedDeviceA is not null &&
            string.Equals(newValue.Id, SelectedDeviceA.Id, StringComparison.OrdinalIgnoreCase))
        {
            _isSwappingDevices = true;
            SelectedDeviceA = oldValue;
            _isSwappingDevices = false;
        }

        LoadSelectedPairSettings();
        UpdateChecklistState();
    }

    partial void OnDelayAChanged(int value)
    {
        int snapped = Math.Clamp((int)(Math.Round(value / 5.0) * 5), 0, SmoothDelayLine.MaxDelayMs);
        if (snapped != value)
        {
            DelayA = snapped;
            return;
        }
        _engine.SetDelayA(snapped);
        if (!_isLoadingPairSettings) ScheduleSave();
    }

    partial void OnDelayBChanged(int value)
    {
        int snapped = Math.Clamp((int)(Math.Round(value / 5.0) * 5), 0, SmoothDelayLine.MaxDelayMs);
        if (snapped != value)
        {
            DelayB = snapped;
            return;
        }
        _engine.SetDelayB(snapped);
        if (!_isLoadingPairSettings) ScheduleSave();
    }

    partial void OnVolumeAPercentChanged(double value)
    {
        _engine.SetVolumeA((float)(Math.Clamp(value, 0, 100) / 100.0));
        if (!_isLoadingPairSettings) ScheduleSave();
    }

    partial void OnVolumeBPercentChanged(double value)
    {
        _engine.SetVolumeB((float)(Math.Clamp(value, 0, 100) / 100.0));
        if (!_isLoadingPairSettings) ScheduleSave();
    }

    partial void OnIsMutedAChanged(bool value)
    {
        _engine.SetMuteA(value);
        if (!_isLoadingPairSettings) ScheduleSave();
    }

    partial void OnIsMutedBChanged(bool value)
    {
        _engine.SetMuteB(value);
        if (!_isLoadingPairSettings) ScheduleSave();
    }

    partial void OnIsRunningChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChangeSetup));
        OnPropertyChanged(nameof(PrimaryButtonText));
        ToggleStartStopCommand.NotifyCanExecuteChanged();
        ToggleCalibrationCommand.NotifyCanExecuteChanged();
        SwapDevicesCommand.NotifyCanExecuteChanged();
        PlaybackStateChanged?.Invoke(value);
    }

    partial void OnIsBusyChanged(bool value)
    {
        OnPropertyChanged(nameof(CanChangeSetup));
        OnPropertyChanged(nameof(CanStart));
        OnPropertyChanged(nameof(PrimaryButtonText));
        ToggleStartStopCommand.NotifyCanExecuteChanged();
    }

    partial void OnIsCalibratingChanged(bool value)
    {
        OnPropertyChanged(nameof(CalibrateButtonText));
        LiveCapsuleText = value ? "Calibrating Sync Clicks" : (IsRunning ? "Streaming · Dual Audio" : "Ready");
    }

    [RelayCommand]
    private void OpenOnboarding()
    {
        OnboardingStep = 0;
        ShowOnboarding = true;
    }

    [RelayCommand]
    private void NextOnboardingStep()
    {
        if (OnboardingStep < 3)
        {
            OnboardingStep++;
        }
        else
        {
            CompleteOnboarding();
        }
    }

    [RelayCommand]
    private void PreviousOnboardingStep()
    {
        if (OnboardingStep > 0)
        {
            OnboardingStep--;
        }
    }

    [RelayCommand]
    private void SkipOnboarding() => CompleteOnboarding();

    [RelayCommand]
    private void ToggleTheme() => IsDarkTheme = !IsDarkTheme;

    [RelayCommand]
    private void SwitchToCompatibilityMode()
    {
        if (IsRunning) return;
        IsCompatibilityMode = true;
    }

    [RelayCommand]
    private void SwapDevices()
    {
        if (!CanChangeSetup || SelectedDeviceA is null || SelectedDeviceB is null) return;

        _isSwappingDevices = true;
        try
        {
            (SelectedDeviceA, SelectedDeviceB) = (SelectedDeviceB, SelectedDeviceA);
        }
        finally
        {
            _isSwappingDevices = false;
        }

        LoadSelectedPairSettings();
        UpdateChecklistState();
    }

    [RelayCommand]
    private void RefreshDevices()
    {
        _allDevices = _deviceService.GetActiveStereoRenderDevices();
        _virtualCableDevice = _allDevices.FirstOrDefault(d => d.IsVirtualCable);
        List<AudioDeviceInfo> physicalOutputs = _allDevices.Where(d => !d.IsVirtualCable).ToList();

        string? keepA = SelectedDeviceA?.Id ?? _settings.LastDeviceAId;
        string? keepB = SelectedDeviceB?.Id ?? _settings.LastDeviceBId;

        _suppressSelectionSideEffects = true;
        try
        {
            OutputDevices.Clear();
            foreach (AudioDeviceInfo dev in physicalOutputs)
            {
                OutputDevices.Add(dev);
            }

            // Smart ordering: prefer external outputs (USB-C, Bluetooth, wired headsets) over built-in laptop speakers
            List<AudioDeviceInfo> preferredOutputs = physicalOutputs
                .OrderBy(d => IsLikelyBuiltInSpeaker(d) ? 2 : 0)
                .ThenBy(d => d.IsDefaultRender ? 1 : 0)
                .ToList();

            SelectedDeviceA = physicalOutputs.FirstOrDefault(d => string.Equals(d.Id, keepA, StringComparison.OrdinalIgnoreCase))
                              ?? preferredOutputs.ElementAtOrDefault(0);

            SelectedDeviceB = physicalOutputs.FirstOrDefault(d =>
                                  string.Equals(d.Id, keepB, StringComparison.OrdinalIgnoreCase) &&
                                  !string.Equals(d.Id, SelectedDeviceA?.Id, StringComparison.OrdinalIgnoreCase))
                              ?? preferredOutputs.FirstOrDefault(d =>
                                  !string.Equals(d.Id, SelectedDeviceA?.Id, StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            _suppressSelectionSideEffects = false;
        }

        LoadSelectedPairSettings();
        UpdateChecklistState();
    }

    [RelayCommand]
    private async Task ToggleStartStopAsync()
    {
        if (IsBusy) return;

        if (IsRunning)
            await StopEngineAsync();
        else
            await StartEngineAsync();
    }

    [RelayCommand]
    private async Task ToggleCalibrationAsync()
    {
        if (!IsRunning) return;
        bool next = !IsCalibrating;
        await _engine.SetCalibrationModeAsync(next);
        IsCalibrating = next;
    }

    [RelayCommand] private void NudgeDelayA(string delta) => DelayA = Math.Clamp(DelayA + int.Parse(delta), 0, SmoothDelayLine.MaxDelayMs);
    [RelayCommand] private void NudgeDelayB(string delta) => DelayB = Math.Clamp(DelayB + int.Parse(delta), 0, SmoothDelayLine.MaxDelayMs);
    [RelayCommand] private void ResetDelayA() => DelayA = 0;
    [RelayCommand] private void ResetDelayB() => DelayB = 0;

    [RelayCommand]
    private void OpenVbCableDownload() =>
        Process.Start(new ProcessStartInfo("https://vb-audio.com/Cable/") { UseShellExecute = true });

    [RelayCommand]
    private void OpenWindowsSoundSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });

    [RelayCommand]
    private void OpenBluetoothSettings() =>
        Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });

    [RelayCommand]
    private void ExportDiagnostics()
    {
        try
        {
            var dlg = new SaveFileDialog
            {
                Title = "Export Zyro Offline Diagnostics",
                Filter = "Text Report (*.txt)|*.txt",
                FileName = $"Zyro-Diagnostics-{DateTime.Now:yyyyMMdd-HHmmss}.txt",
                InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            };

            if (dlg.ShowDialog() != true) return;

            ZyroEngineSnapshot? snap = IsRunning ? _engine.GetSnapshot() : null;
            string report = DiagnosticsExporter.BuildReport(_allDevices, snap, _logDirectory);
            File.WriteAllText(dlg.FileName, report);

            StatusHeadline = "Diagnostics exported locally";
            StatusFixHint = $"Saved to {dlg.FileName} (nothing transmitted over the network).";
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to export diagnostics");
            StatusHeadline = "Could not export diagnostics";
            StatusFixHint = ex.Message;
        }
    }

    private void CompleteOnboarding()
    {
        ShowOnboarding = false;
        _settings.HasCompletedOnboarding = true;
        _settingsStore.Save(_settings);
    }

    private void ApplyOnboardingStepContent(int step)
    {
        switch (step)
        {
            case 0:
                OnboardingStepBadge = "STEP 1 OF 4 · ANY TWO AUDIO DEVICES";
                OnboardingTitle = "Combine any two audio outputs";
                OnboardingBody = "Zyro streams your PC audio to any two stereo outputs at the same time — two Bluetooth earbuds, a USB-C headphone + TWS earbuds, wired headphones + a speaker, or any mix you like.";
                OnboardingTip = "Tip: You can connect wired/USB-C headphones and Bluetooth earbuds together and align them with Sync Offset.";
                break;

            case 1:
                OnboardingStepBadge = "STEP 2 OF 4 · CONNECT YOUR DEVICES";
                OnboardingTitle = "Plug in or pair both outputs";
                OnboardingBody = "First, connect both audio devices to Windows (plug in USB-C/AUX or pair them in Windows Bluetooth Settings). Then pick them in Channel A and Channel B.";
                OnboardingTip = "Zyro automatically hides low-quality Hands-Free headset profiles so your audio stays in full stereo.";
                break;

            case 2:
                OnboardingStepBadge = "STEP 3 OF 4 · ONE QUICK WINDOWS RULE";
                OnboardingTitle = "Keep Windows Default on a 3rd output";
                OnboardingBody = "For Instant Mode (no driver needed), set your Windows Output to a 3rd device that is NOT Channel A or Channel B — such as your laptop's built-in Speakers, or a virtual cable like Line 1 (Virtual Audio Cable) / CABLE Input.";
                OnboardingTip = "Shortcut: Press Win + Ctrl + V anytime to pick your laptop Speakers or Line 1. Zyro mutes your speakers automatically while playing!";
                break;

            default:
                OnboardingStepBadge = "STEP 4 OF 4 · BALANCE & SYNC";
                OnboardingTitle = "Adjust volume and sync on the fly";
                OnboardingBody = "Click Start Dual Audio and play anything from YouTube, Spotify, or VLC. Drag each Output Gain slider independently, or tap Calibrate to line up wired + Bluetooth devices using Sync Offset.";
                OnboardingTip = "Closing the window keeps Zyro running quietly in your system tray. Reopen this guide anytime via the ? Guide button.";
                break;
        }
    }

    private async Task StartEngineAsync()
    {
        if (!CanStart || SelectedDeviceA is null || SelectedDeviceB is null) return;

        IsBusy = true;
        ShowSwitchBackReminder = false;

        try
        {
            CaptureMode mode = IsInstantMode
                ? CaptureMode.InstantProcessLoopback
                : CaptureMode.VbCableLoopback;

            Log.Information("Starting Zyro in {Mode} (Buffer {Buf}ms): A={A} | B={B}",
                mode, _settings.BufferMs, SelectedDeviceA.FriendlyName, SelectedDeviceB.FriendlyName);

            await _engine.StartAsync(
                mode: mode,
                deviceIdA: SelectedDeviceA.Id,
                deviceIdB: SelectedDeviceB.Id,
                vbCableId: _virtualCableDevice?.Id,
                prefillMs: _settings.BufferMs,
                initialDelayA: DelayA,
                initialVolumeA: (float)(VolumeAPercent / 100.0),
                initialMuteA: IsMutedA,
                initialDelayB: DelayB,
                initialVolumeB: (float)(VolumeBPercent / 100.0),
                initialMuteB: IsMutedB);

            PersistCurrentPairAndPrefs();
            IsRunning = true;
            LiveCapsuleText = "Streaming · Dual Audio";
            _telemetryTimer.Start();
            TrayTooltipChanged?.Invoke($"Zyro — Playing on {SelectedDeviceA.FriendlyName} & {SelectedDeviceB.FriendlyName}");
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Failed to start audio engine");
            IsRunning = false;
            CurrentPipelineState = PipelineState.Error;
            LiveCapsuleText = "Attention Needed";
            StatusHeadline = "Could not start playback";
            StatusFixHint = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task StopEngineAsync()
    {
        IsBusy = true;
        try
        {
            _telemetryTimer.Stop();
            await _engine.StopAsync();
            IsCalibrating = false;
            IsRunning = false;
            PeakLevelPercent = 0;
            ElapsedText = "00:00:00";
            LiveCapsuleText = "Ready";
            StatusBadgeA = "Standby";
            StatusBadgeB = "Standby";
            TelemetryA = "Ready · 0 underruns";
            TelemetryB = "Ready · 0 underruns";
            TrayTooltipChanged?.Invoke("Zyro — Dual Audio Router (Stopped)");

            RefreshDevices();
            ShowSwitchBackReminder = IsVbCableDefault;
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadSelectedPairSettings()
    {
        if (SelectedDeviceA is null || SelectedDeviceB is null) return;

        _isLoadingPairSettings = true;
        try
        {
            ResolvedPairSettings pair = _settings.GetPairSettings(SelectedDeviceA.Id, SelectedDeviceB.Id);
            DelayA = pair.DelayAMs;
            VolumeAPercent = Math.Round(pair.VolumeA * 100.0);
            IsMutedA = pair.MuteA;

            DelayB = pair.DelayBMs;
            VolumeBPercent = Math.Round(pair.VolumeB * 100.0);
            IsMutedB = pair.MuteB;
        }
        finally
        {
            _isLoadingPairSettings = false;
        }
    }

    private void UpdateChecklistState()
    {
        IsVbCableInstalled = _virtualCableDevice is not null;
        IsVbCableDefault = _virtualCableDevice?.IsDefaultRender == true;
        VirtualCableLabel = _virtualCableDevice?.FriendlyName ?? "CABLE Input / Line 1";

        HasTwoOutputDevices = OutputDevices.Count >= 2;

        AudioDeviceInfo? def = _allDevices.FirstOrDefault(d => d.IsDefaultRender);
        DefaultOutputSummary = def is not null ? def.FriendlyName : "None";

        bool defaultConflictsWithSelection = def is not null &&
            (string.Equals(def.Id, SelectedDeviceA?.Id, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(def.Id, SelectedDeviceB?.Id, StringComparison.OrdinalIgnoreCase));

        HasValidInstantSpeaker = def is not null && !defaultConflictsWithSelection;

        ShowCompatibilitySetupCard = IsCompatibilityMode && (!IsVbCableInstalled || !IsVbCableDefault);
        ShowNeedsBluetoothBanner = !HasTwoOutputDevices && !ShowCompatibilitySetupCard;

        if (IsInstantMode && HasTwoOutputDevices && !HasValidInstantSpeaker)
        {
            ShowInstantSpeakerWarning = true;
            AudioDeviceInfo? recommendedThird = FindRecommendedThirdOutput();

            if (recommendedThird is not null)
            {
                CanOfferCompatibilityFallback = false;
                InstantSpeakerWarningTitle = $"Quick 1-step fix: Set Windows output to '{recommendedThird.FriendlyName}'";
                InstantSpeakerWarningText =
                    $"Windows currently sends audio directly to '{def?.FriendlyName}'. " +
                    $"Press Win + Ctrl + V (or click Sound Settings) and select '{recommendedThird.FriendlyName}' — " +
                    "Zyro will mute it automatically so sound plays cleanly through both devices in Instant Mode.";
            }
            else
            {
                CanOfferCompatibilityFallback = true;
                InstantSpeakerWarningTitle = "Only 2 audio outputs found on this PC";
                InstantSpeakerWarningText =
                    "Instant Mode needs a 3rd Windows output (like built-in Speakers or Line 1 Virtual Audio Cable) to capture cleanly. " +
                    "Switch to Compatibility Mode (Virtual Cable) to install a free silent virtual device.";
            }
        }
        else
        {
            ShowInstantSpeakerWarning = false;
            CanOfferCompatibilityFallback = false;
            InstantSpeakerWarningTitle = string.Empty;
            InstantSpeakerWarningText = string.Empty;
        }

        if (!IsRunning && CurrentPipelineState != PipelineState.Error)
        {
            if (!HasTwoOutputDevices)
            {
                LiveCapsuleText = "Connect 2 Devices";
                StatusHeadline = "Connect any two audio outputs (Bluetooth, USB-C, wired, or speakers)";
                StatusFixHint = "Plug in or pair both devices in Windows, then pick them in Channel A and Channel B.";
            }
            else if (!CanStart)
            {
                LiveCapsuleText = "1 Step Left";
                StatusHeadline = IsCompatibilityMode
                    ? $"Set '{VirtualCableLabel}' as your Windows output to start"
                    : "Switch Windows default output to a 3rd device (Speakers or Line 1) using Win + Ctrl + V";
                StatusFixHint = null;
            }
            else
            {
                LiveCapsuleText = IsInstantMode ? "Ready · Instant Mode" : "Ready · Virtual Cable";
                StatusHeadline = "Ready to stream to both audio devices";
                StatusFixHint = null;
            }
        }

        OnPropertyChanged(nameof(CanStart));
        ToggleStartStopCommand.NotifyCanExecuteChanged();
    }

    private AudioDeviceInfo? FindRecommendedThirdOutput()
    {
        List<AudioDeviceInfo> others = _allDevices
            .Where(d =>
                !string.Equals(d.Id, SelectedDeviceA?.Id, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(d.Id, SelectedDeviceB?.Id, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (others.Count == 0) return null;

        // Prefer a virtual cable (Line 1 / CABLE Input) first, then built-in laptop speakers, then any other 3rd device
        return others.FirstOrDefault(d => d.IsVirtualCable)
               ?? others.FirstOrDefault(IsLikelyBuiltInSpeaker)
               ?? others.FirstOrDefault();
    }

    private static bool IsLikelyBuiltInSpeaker(AudioDeviceInfo device)
    {
        string n = device.FriendlyName;
        return n.Contains("Speakers", StringComparison.OrdinalIgnoreCase) &&
               (n.Contains("Realtek", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("High Definition", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Conexant", StringComparison.OrdinalIgnoreCase) ||
                n.Contains("Synaptics", StringComparison.OrdinalIgnoreCase));
    }

    private void OnDevicesChangedBackground()
    {
        _dispatcher.BeginInvoke(() =>
        {
            if (!IsRunning)
            {
                RefreshDevices();
            }
            else
            {
                _allDevices = _deviceService.GetActiveStereoRenderDevices();
                _virtualCableDevice = _allDevices.FirstOrDefault(d => d.IsVirtualCable);
                IsVbCableInstalled = _virtualCableDevice is not null;
                IsVbCableDefault = _virtualCableDevice?.IsDefaultRender == true;
            }
        });
    }

    private void OnEngineStatusChangedBackground(PipelineStatus status)
    {
        _dispatcher.BeginInvoke(() =>
        {
            CurrentPipelineState = status.State;
            StatusHeadline = status.Message;
            StatusFixHint = status.SuggestedFix;
            LiveCapsuleText = status.State switch
            {
                PipelineState.Running => IsCalibrating ? "Calibrating Sync Clicks" : "Streaming · Dual Audio",
                PipelineState.Degraded => "Reconnecting Device...",
                PipelineState.RecoveringFromSleep => "Waking From Sleep...",
                PipelineState.Error => "Attention Needed",
                PipelineState.Starting => "Starting Audio...",
                _ => "Ready"
            };
        });
    }

    private void OnTelemetryTick(object? sender, EventArgs e)
    {
        if (!IsRunning) return;

        ZyroEngineSnapshot s = _engine.GetSnapshot();
        ElapsedText = s.Elapsed.ToString(@"hh\:mm\:ss");

        double targetPeak = Math.Clamp(Math.Sqrt(Math.Max(0, s.PeakLevel)) * 100.0, 0.0, 100.0);
        PeakLevelPercent = targetPeak > PeakLevelPercent
            ? targetPeak
            : Math.Max(targetPeak, PeakLevelPercent * 0.72);

        StatusBadgeA = FormatConnectionBadge(s.ChannelA.ConnectionState, s.ChannelA.OutputSampleRate);
        StatusBadgeB = FormatConnectionBadge(s.ChannelB.ConnectionState, s.ChannelB.OutputSampleRate);

        TelemetryA = $"Buf {s.ChannelA.BufferMs:F0} ms  ·  Drift {s.ChannelA.DriftPpm:+0.0;-0.0;0.0} ppm  ·  U:{s.ChannelA.Underruns}";
        TelemetryB = $"Buf {s.ChannelB.BufferMs:F0} ms  ·  Drift {s.ChannelB.DriftPpm:+0.0;-0.0;0.0} ppm  ·  U:{s.ChannelB.Underruns}";

        if (s.ChannelA.Underruns > 25 || s.ChannelB.Underruns > 25)
        {
            StatusFixHint ??= "Repeated underruns detected — try 140 ms buffer, check wireless range, or use Compatibility Mode.";
        }
    }

    private static string FormatConnectionBadge(ChannelConnectionState state, int sampleRate) => state switch
    {
        ChannelConnectionState.Connected => sampleRate > 0 ? $"Live · {sampleRate / 1000.0:0.#} kHz" : "Live",
        ChannelConnectionState.Reconnecting => "Reconnecting...",
        ChannelConnectionState.Connecting => "Connecting...",
        ChannelConnectionState.Failed => "Error",
        _ => "Standby"
    };

    private void ScheduleSave()
    {
        if (_saveDebounceTimer is null) return;
        _saveDebounceTimer.Stop();
        _saveDebounceTimer.Start();
    }

    private void PersistCurrentPairAndPrefs()
    {
        if (SelectedDeviceA is not null && SelectedDeviceB is not null)
        {
            _settings.SavePairSettings(
                SelectedDeviceA.Id, SelectedDeviceA.FriendlyName, DelayA, (float)(VolumeAPercent / 100.0), IsMutedA,
                SelectedDeviceB.Id, SelectedDeviceB.FriendlyName, DelayB, (float)(VolumeBPercent / 100.0), IsMutedB);
        }
        _settingsStore.Save(_settings);
    }

    public async ValueTask DisposeAsync()
    {
        _telemetryTimer.Stop();
        _saveDebounceTimer.Stop();
        PersistCurrentPairAndPrefs();

        _deviceService.DevicesChanged -= OnDevicesChangedBackground;
        _engine.StatusChanged -= OnEngineStatusChangedBackground;

        await _engine.DisposeAsync();
        _deviceService.Dispose();
    }
}