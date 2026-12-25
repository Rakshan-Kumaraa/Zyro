using Serilog;
using Zyro.Audio;
using Zyro.Core.Audio;
using Zyro.Core.Settings;

string logDir = Path.Combine(
    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
    "Zyro",
    "logs");
Directory.CreateDirectory(logDir);

Log.Logger = new LoggerConfiguration()
    .MinimumLevel.Information()
    .WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {Message:lj}{NewLine}{Exception}")
    .WriteTo.File(
        Path.Combine(logDir, "zyro-m2-.log"),
        rollingInterval: RollingInterval.Day,
        retainedFileCountLimit: 7)
    .CreateLogger();

bool stopRequested = false;
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    stopRequested = true;
};

try
{
    Log.Information("=== ZYRO — Milestone 2 Stability & Drift Engine ===");

    var settingsStore = new SettingsStore();
    ZyroSettings settings = settingsStore.Load();
    if (settingsStore.WasRecoveredFromCorruption)
    {
        Log.Warning("Corrupted settings.json was backed up to {Backup} and reset to defaults.", settingsStore.BackupPath);
    }

    using var deviceService = new DeviceService();
    IReadOnlyList<AudioDeviceInfo> allDevices = deviceService.GetActiveStereoRenderDevices();

    AudioDeviceInfo? vbCable = allDevices.FirstOrDefault(d => d.IsVirtualCable);
    AudioDeviceInfo? currentDefault = allDevices.FirstOrDefault(d => d.IsDefaultRender);
    List<AudioDeviceInfo> outputCandidates = allDevices.Where(d => !d.IsVirtualCable).ToList();

    Console.WriteLine();
    Console.WriteLine("--- Setup Check ---");
    Console.WriteLine($"Current Default   : {(currentDefault is not null ? $"{currentDefault.FriendlyName} ({currentDefault.SampleRate} Hz)" : "NONE")}");
    Console.WriteLine($"VB-CABLE Detected : {(vbCable is not null ? $"YES ({vbCable.FriendlyName}, {vbCable.SampleRate} Hz)" : "NO (optional)")}");
    Console.WriteLine($"Settings File     : {settingsStore.FilePath}");
    Console.WriteLine();

    if (outputCandidates.Count < 2)
    {
        Log.Error("Fewer than 2 active stereo playback devices found ({Count}). Connect two Bluetooth devices and retry.", outputCandidates.Count);
        return;
    }

    Console.WriteLine("Available Stereo Playback Endpoints:");
    for (int i = 0; i < outputCandidates.Count; i++)
    {
        AudioDeviceInfo dev = outputCandidates[i];
        string defTag = dev.IsDefaultRender ? " [CURRENT DEFAULT]" : "";
        Console.WriteLine($"  [{i}] {dev.FriendlyName} ({dev.SampleRate} Hz, {dev.Channels} ch){defTag}");
    }

    Console.WriteLine();
    int idxA = PromptDeviceIndex("Select Device A index: ", outputCandidates.Count, forbiddenIndex: -1);
    int idxB = PromptDeviceIndex("Select Device B index: ", outputCandidates.Count, forbiddenIndex: idxA);

    AudioDeviceInfo devA = outputCandidates[idxA];
    AudioDeviceInfo devB = outputCandidates[idxB];

    // Recall saved profile for this device pair
    ResolvedPairSettings pair = settings.GetPairSettings(devA.Id, devB.Id);
    int delayA = pair.DelayAMs, delayB = pair.DelayBMs;
    float volA = pair.VolumeA, volB = pair.VolumeB;
    bool muteA = pair.MuteA, muteB = pair.MuteB;

    Log.Information(
        "Loaded pair settings -> A: {DlyA}ms {VolA:P0} | B: {DlyB}ms {VolB:P0}",
        delayA, volA, delayB, volB);

    Console.WriteLine();
    Console.WriteLine("Select Engine Mode:");
    Console.WriteLine("  [1] Instant Mode (Zero-Driver Process Loopback — Recommended)");
    Console.WriteLine("  [2] Compatibility Mode (VB-CABLE Loopback)");
    Console.Write("Mode (1 or 2): ");
    string? modeChoice = Console.ReadLine()?.Trim();

    CaptureMode captureMode = modeChoice == "2"
        ? CaptureMode.VbCableLoopback
        : CaptureMode.InstantProcessLoopback;

    if (captureMode == CaptureMode.VbCableLoopback)
    {
        if (vbCable is null)
        {
            Log.Error("VB-CABLE not found. Install VB-CABLE or select Instant Mode (1).");
            return;
        }
        if (!vbCable.IsDefaultRender)
        {
            Log.Warning("VB-CABLE is not the current default playback device.");
            Console.WriteLine("Set 'CABLE Input' as default in Windows Sound Settings, then press ENTER...");
            Console.ReadLine();
        }
    }

    await using var engine = new ZyroAudioEngine();
    engine.StatusChanged += status =>
    {
        Log.Information("[STATE: {State}] {Message}", status.State, status.Message);
        if (!string.IsNullOrWhiteSpace(status.SuggestedFix))
        {
            Log.Warning("  Fix: {Fix}", status.SuggestedFix);
        }
    };

    await engine.StartAsync(
        captureMode,
        devA.Id,
        devB.Id,
        vbCable?.Id,
        prefillMs: settings.BufferMs,
        initialDelayA: delayA,
        initialVolumeA: volA,
        initialMuteA: muteA,
        initialDelayB: delayB,
        initialVolumeB: volB,
        initialMuteB: muteB);

    void SavePair()
    {
        settings.SavePairSettings(
            devA.Id, devA.FriendlyName, delayA, volA, muteA,
            devB.Id, devB.FriendlyName, delayB, volB, muteB);
        settingsStore.Save(settings);
    }

    SavePair();
    PrintControls(devA.FriendlyName, devB.FriendlyName);

    var lastTelemetry = DateTime.UtcNow;

    while (!stopRequested)
    {
        while (Console.KeyAvailable)
        {
            ConsoleKey key = Console.ReadKey(intercept: true).Key;
            bool changed = false;

            switch (key)
            {
                case ConsoleKey.Q:
                    stopRequested = true;
                    break;
                case ConsoleKey.A:
                    delayA = Math.Clamp(delayA + 5, 0, SmoothDelayLine.MaxDelayMs);
                    engine.SetDelayA(delayA);
                    Console.WriteLine($"  -> Device A Delay: {delayA} ms");
                    changed = true;
                    break;
                case ConsoleKey.Z:
                    delayA = Math.Clamp(delayA - 5, 0, SmoothDelayLine.MaxDelayMs);
                    engine.SetDelayA(delayA);
                    Console.WriteLine($"  -> Device A Delay: {delayA} ms");
                    changed = true;
                    break;
                case ConsoleKey.S:
                    delayB = Math.Clamp(delayB + 5, 0, SmoothDelayLine.MaxDelayMs);
                    engine.SetDelayB(delayB);
                    Console.WriteLine($"  -> Device B Delay: {delayB} ms");
                    changed = true;
                    break;
                case ConsoleKey.X:
                    delayB = Math.Clamp(delayB - 5, 0, SmoothDelayLine.MaxDelayMs);
                    engine.SetDelayB(delayB);
                    Console.WriteLine($"  -> Device B Delay: {delayB} ms");
                    changed = true;
                    break;
                case ConsoleKey.D1:
                    volA = MathF.Round(Math.Clamp(volA - 0.05f, 0f, 1f), 2);
                    engine.SetVolumeA(volA);
                    Console.WriteLine($"  -> Device A Volume: {volA:P0}");
                    changed = true;
                    break;
                case ConsoleKey.D2:
                    volA = MathF.Round(Math.Clamp(volA + 0.05f, 0f, 1f), 2);
                    engine.SetVolumeA(volA);
                    Console.WriteLine($"  -> Device A Volume: {volA:P0}");
                    changed = true;
                    break;
                case ConsoleKey.D3:
                    muteA = !muteA;
                    engine.SetMuteA(muteA);
                    Console.WriteLine($"  -> Device A Mute: {(muteA ? "MUTED" : "UNMUTED")}");
                    changed = true;
                    break;
                case ConsoleKey.D4:
                    volB = MathF.Round(Math.Clamp(volB - 0.05f, 0f, 1f), 2);
                    engine.SetVolumeB(volB);
                    Console.WriteLine($"  -> Device B Volume: {volB:P0}");
                    changed = true;
                    break;
                case ConsoleKey.D5:
                    volB = MathF.Round(Math.Clamp(volB + 0.05f, 0f, 1f), 2);
                    engine.SetVolumeB(volB);
                    Console.WriteLine($"  -> Device B Volume: {volB:P0}");
                    changed = true;
                    break;
                case ConsoleKey.D6:
                    muteB = !muteB;
                    engine.SetMuteB(muteB);
                    Console.WriteLine($"  -> Device B Mute: {(muteB ? "MUTED" : "UNMUTED")}");
                    changed = true;
                    break;
                case ConsoleKey.C:
                    bool nextCal = !engine.IsCalibrating;
                    await engine.SetCalibrationModeAsync(nextCal);
                    Console.WriteLine(nextCal
                        ? "  -> CALIBRATION CLICKS ON"
                        : "  -> CALIBRATION CLICKS OFF");
                    break;
            }

            if (changed) SavePair();
        }

        if ((DateTime.UtcNow - lastTelemetry).TotalSeconds >= 5)
        {
            lastTelemetry = DateTime.UtcNow;
            ZyroEngineSnapshot s = engine.GetSnapshot();
            Log.Information(
                "{Elapsed:hh\\:mm\\:ss} [{State}] | A({StA}) Buf:{BufA:F1}ms Drift:{DrA:+0.0;-0.0;0.0}ppm U:{UA} R:{RA} | B({StB}) Buf:{BufB:F1}ms Drift:{DrB:+0.0;-0.0;0.0}ppm U:{UB} R:{RB}",
                s.Elapsed, s.Status.State,
                s.ChannelA.ConnectionState, s.ChannelA.BufferMs, s.ChannelA.DriftPpm, s.ChannelA.Underruns, s.ChannelA.ResyncCount,
                s.ChannelB.ConnectionState, s.ChannelB.BufferMs, s.ChannelB.DriftPpm, s.ChannelB.Underruns, s.ChannelB.ResyncCount);
        }

        await Task.Delay(50);
    }

    ZyroEngineSnapshot finalSnap = engine.GetSnapshot();
    Console.WriteLine();
    Log.Information("=== MILESTONE 2 RUN SUMMARY ===");
    Log.Information("Duration : {Elapsed:hh\\:mm\\:ss} | Final State: {State}", finalSnap.Elapsed, finalSnap.Status.State);
    Log.Information("Device A : {Name} | Drift: {Dr:+0.0;-0.0;0.0} ppm | U:{U} O:{O} Resyncs:{R}",
        finalSnap.ChannelA.DeviceName, finalSnap.ChannelA.DriftPpm, finalSnap.ChannelA.Underruns, finalSnap.ChannelA.Overruns, finalSnap.ChannelA.ResyncCount);
    Log.Information("Device B : {Name} | Drift: {Dr:+0.0;-0.0;0.0} ppm | U:{U} O:{O} Resyncs:{R}",
        finalSnap.ChannelB.DeviceName, finalSnap.ChannelB.DriftPpm, finalSnap.ChannelB.Underruns, finalSnap.ChannelB.Overruns, finalSnap.ChannelB.ResyncCount);
}
catch (Exception ex)
{
    Log.Fatal(ex, "Zyro engine crashed.");
}
finally
{
    await Log.CloseAndFlushAsync();
}

static void PrintControls(string nameA, string nameB)
{
    Console.WriteLine();
    Console.WriteLine("============================================================");
    Console.WriteLine($"  Device A: {nameA}");
    Console.WriteLine($"  Device B: {nameB}");
    Console.WriteLine("------------------------------------------------------------");
    Console.WriteLine("  [C]       Toggle Calibration Clicks");
    Console.WriteLine("  [A] / [Z] Device A Delay +5ms/-5ms | [S] / [X] Device B Delay");
    Console.WriteLine("  [1] / [2] Device A Vol   -5%/+5%   | [3] Mute A");
    Console.WriteLine("  [4] / [5] Device B Vol   -5%/+5%   | [6] Mute B");
    Console.WriteLine("  [Q]       Stop cleanly");
    Console.WriteLine("  TIP: Turn off ONE earbud mid-song to test live auto-rejoin!");
    Console.WriteLine("============================================================");
    Console.WriteLine();
}

static int PromptDeviceIndex(string prompt, int count, int forbiddenIndex)
{
    while (true)
    {
        Console.Write(prompt);
        string? raw = Console.ReadLine()?.Trim();
        if (int.TryParse(raw, out int idx) && idx >= 0 && idx < count)
        {
            if (idx == forbiddenIndex)
            {
                Console.WriteLine("  Cannot select the same device twice.");
                continue;
            }
            return idx;
        }
        Console.WriteLine($"  Enter a number between 0 and {count - 1}.");
    }
}