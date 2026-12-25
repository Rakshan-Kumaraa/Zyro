using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Zyro.Core.Audio;
using Zyro.Core.State;

namespace Zyro.Audio;

public enum CaptureMode
{
    InstantProcessLoopback,
    VbCableLoopback
}

public sealed record ZyroChannelSnapshot(
    string DeviceId,
    string DeviceName,
    int OutputSampleRate,
    ChannelConnectionState ConnectionState,
    double BufferMs,
    int DelayMs,
    float Volume,
    bool IsMuted,
    double DriftPpm,
    long Underruns,
    long Overruns,
    long ResyncCount,
    bool IsPrimed);

public sealed record ZyroEngineSnapshot(
    CaptureMode Mode,
    PipelineStatus Status,
    TimeSpan Elapsed,
    long CapturePackets,
    float PeakLevel,
    bool IsCalibrating,
    string? MutedSpeakerName,
    ZyroChannelSnapshot ChannelA,
    ZyroChannelSnapshot ChannelB);

public sealed class ZyroAudioEngine : IAsyncDisposable
{
    public const int DefaultSampleRate = 48000;
    private const int Channels = 2;

    private const int VkVolumeDown = 0xAE;
    private const int VkVolumeUp = 0xAF;

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int vKey);

    private readonly DeviceService _deviceService = new();
    private readonly PowerMonitor _powerMonitor = new();
    private readonly PipelineStateMachine _stateMachine = new();
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly Stopwatch _stopwatch = new();

    private readonly ManagedChannel _channelA = new(isChannelA: true);
    private readonly ManagedChannel _channelB = new(isChannelA: false);

    private WasapiPlayer? _silentKeepAlive;
    private WasapiRecorder? _loopbackRecorder;
    private MMDevice? _vbCableDevice;
    private MMDevice? _mutedSpeakerDevice;

    // Live Windows Master Volume & Mute hook (held strongly so COM callback stays alive)
    private AudioEndpointVolume? _masterVolumeEndpoint;
    private bool _didMuteSpeaker;
    private bool _wasSpeakerMutedBefore;
    private string? _mutedSpeakerName;
    private float _masterVolume = 1.0f;
    private int _isMasterMuted;
    private float _lastReportedMasterVolume = 1.0f;
    private int _virtualMasterMuted;
    private int _expectingSelfMute;
    private int _remuteScheduled;

    private CaptureMode _mode;
    private string? _vbCableId;
    private int _prefillMs = 100;
    private int _captureSampleRate = DefaultSampleRate;
    private bool _isRunning;
    private bool _wasRunningBeforeSleep;

    private long _capturePackets;
    private long _lastPacketTimestampTicks;
    private float _recentPeak;

    private CancellationTokenSource? _supervisorCts;
    private Task? _supervisorTask;

    private int _isCalibrating;
    private CancellationTokenSource? _calibrationCts;
    private Task? _calibrationTask;

    public event Action<PipelineStatus>? StatusChanged;

    public bool IsRunning => _isRunning;
    public bool IsCalibrating => Volatile.Read(ref _isCalibrating) != 0;
    public PipelineStatus CurrentStatus => _stateMachine.Current;

    public ZyroAudioEngine()
    {
        _deviceService.DeviceStateChanged += OnSystemDeviceStateChanged;
        _powerMonitor.Suspending += OnSystemSuspending;
        _powerMonitor.Resumed += OnSystemResumed;
    }

    public async Task StartAsync(
        CaptureMode mode,
        string deviceIdA,
        string deviceIdB,
        string? vbCableId = null,
        int prefillMs = 100,
        int initialDelayA = 0,
        float initialVolumeA = 1.0f,
        bool initialMuteA = false,
        int initialDelayB = 0,
        float initialVolumeB = 1.0f,
        bool initialMuteB = false)
    {
        if (string.Equals(deviceIdA, deviceIdB, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("Device A and Device B cannot be the same endpoint.");
        }

        await _lifecycleLock.WaitAsync();
        try
        {
            await StopInternalAsync(notifyStopped: false);

            _mode = mode;
            _vbCableId = vbCableId;
            _prefillMs = Math.Clamp(prefillMs, 40, 250);

            _channelA.Configure(deviceIdA, initialDelayA, initialVolumeA, initialMuteA);
            _channelB.Configure(deviceIdB, initialDelayB, initialVolumeB, initialMuteB);

            PublishStatus(_stateMachine.BeginStarting(deviceIdA, deviceIdB));

            await StartPipelineInternalAsync();

            _isRunning = true;
            StartSupervisorLoop();
            PublishStatus(_stateMachine.MarkRunning());
        }
        catch (Exception ex)
        {
            await StopInternalAsync(notifyStopped: false);
            PublishStatus(_stateMachine.MarkError(ex.Message, "Check your selected devices and audio mode, then try again."));
            throw;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async Task StopAsync()
    {
        await _lifecycleLock.WaitAsync();
        try
        {
            _wasRunningBeforeSleep = false;
            await StopInternalAsync(notifyStopped: true);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public void SetDelayA(int delayMs) => _channelA.SetDelay(delayMs);
    public void SetDelayB(int delayMs) => _channelB.SetDelay(delayMs);

    public void SetVolumeA(float volume01) => _channelA.SetVolume(volume01);
    public void SetVolumeB(float volume01) => _channelB.SetVolume(volume01);

    public void SetMuteA(bool muted) => _channelA.SetMuted(muted);
    public void SetMuteB(bool muted) => _channelB.SetMuted(muted);

    public async Task SetCalibrationModeAsync(bool enabled)
    {
        if (enabled == IsCalibrating) return;

        if (enabled)
        {
            Volatile.Write(ref _isCalibrating, 1);
            _calibrationCts = new CancellationTokenSource();
            CancellationToken ct = _calibrationCts.Token;
            int rate = _captureSampleRate;

            _calibrationTask = Task.Factory.StartNew(
                () => RunCalibrationClickLoop(rate, ct),
                ct,
                TaskCreationOptions.LongRunning,
                TaskScheduler.Default);
        }
        else
        {
            if (_calibrationCts is not null)
            {
                await _calibrationCts.CancelAsync();
                if (_calibrationTask is not null)
                {
                    try { await _calibrationTask; } catch (OperationCanceledException) { }
                }
                _calibrationCts.Dispose();
                _calibrationCts = null;
                _calibrationTask = null;
            }

            Volatile.Write(ref _isCalibrating, 0);
        }
    }

    public ZyroEngineSnapshot GetSnapshot()
    {
        float peak = Interlocked.Exchange(ref _recentPeak, 0f);

        return new ZyroEngineSnapshot(
            _mode,
            _stateMachine.Current,
            _stopwatch.Elapsed,
            Interlocked.Read(ref _capturePackets),
            peak,
            IsCalibrating,
            _mutedSpeakerName,
            _channelA.ToSnapshot(),
            _channelB.ToSnapshot());
    }

    private async Task StartPipelineInternalAsync()
    {
        Interlocked.Exchange(ref _capturePackets, 0);
        Interlocked.Exchange(ref _recentPeak, 0f);
        Interlocked.Exchange(ref _lastPacketTimestampTicks, 0);

        if (_mode == CaptureMode.InstantProcessLoopback)
        {
            await StartInstantCaptureAndOutputsAsync();
        }
        else
        {
            if (string.IsNullOrWhiteSpace(_vbCableId))
                throw new ArgumentException("Virtual Cable endpoint ID is required for Compatibility Mode.");

            await StartVbCableCaptureAndOutputsAsync(_vbCableId);
        }

        _stopwatch.Restart();
    }

    private async Task StartInstantCaptureAndOutputsAsync()
    {
        MMDevice? defaultRender = _deviceService.TryGetDefaultRenderDevice();
        if (defaultRender is null)
        {
            throw new InvalidOperationException(
                "No default Windows playback device found. Switch to Compatibility Mode (Virtual Cable).");
        }

        if (string.Equals(defaultRender.ID, _channelA.DeviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(defaultRender.ID, _channelB.DeviceId, StringComparison.OrdinalIgnoreCase))
        {
            string conflictName = defaultRender.FriendlyName;
            defaultRender.Dispose();
            throw new InvalidOperationException(
                $"Windows default output is currently '{conflictName}', which is one of your selected outputs. " +
                "Press Win + Ctrl + V and switch Windows output to your built-in Speakers or a Virtual Audio Cable (Line 1 / CABLE Input), then click Start.");
        }

        _mutedSpeakerDevice = defaultRender;
        string speakerName = _mutedSpeakerDevice.FriendlyName;
        bool isPhysicalSpeaker = !DeviceService.IsVirtualCableName(speakerName);

        try
        {
            // Read current Windows master volume & mute before opening channels
            PrimeInitialMasterVolume(_mutedSpeakerDevice);

            var targetCaptureFormat = WaveFormat.CreateIeeeFloatWaveFormat(DefaultSampleRate, Channels);
            _loopbackRecorder = await new WasapiRecorderBuilder()
                .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeTargetProcessTree)
                .WithBufferLength(50)
                .WithFormat(targetCaptureFormat)
                .WithMmcssThreadPriority("Pro Audio")
                .BuildAsync();

            _captureSampleRate = _loopbackRecorder.WaveFormat.SampleRate;

            await OpenChannelAsync(_channelA, fadeIn: false);
            await OpenChannelAsync(_channelB, fadeIn: false);

            PublishStatus(_stateMachine.BeginStarting(_channelA.DeviceName, _channelB.DeviceName));

            // Follow Windows Master Volume & Mute live; mute hardware only if this is a physical speaker
            AttachMasterVolumeHook(_mutedSpeakerDevice, mutePhysicalSpeaker: isPhysicalSpeaker, speakerName);

            _loopbackRecorder.DataAvailable += OnLoopbackDataAvailable;
            _loopbackRecorder.StartRecording();
            _channelA.Play();
            _channelB.Play();
        }
        catch
        {
            DetachMasterVolumeHook();
            throw;
        }
    }

    private async Task StartVbCableCaptureAndOutputsAsync(string vbCableId)
    {
        _vbCableDevice = _deviceService.GetDeviceById(vbCableId)
            ?? throw new InvalidOperationException($"Could not open Virtual Cable endpoint: {vbCableId}");

        // Follow the Virtual Cable's Windows Master Volume & Mute directly (never force it to 100%)
        PrimeInitialMasterVolume(_vbCableDevice);

        using var vbClient = _vbCableDevice.CreateAudioClient();
        WaveFormat keepAliveFormat = vbClient.MixFormat;

        _silentKeepAlive = new WasapiPlayerBuilder()
            .WithDevice(_vbCableDevice)
            .WithEventSync()
            .WithLatency(100)
            .Build();
        _silentKeepAlive.Init(new SilentWaveProvider(keepAliveFormat));
        _silentKeepAlive.Play();

        var targetCaptureFormat = WaveFormat.CreateIeeeFloatWaveFormat(keepAliveFormat.SampleRate, Channels);
        _loopbackRecorder = new WasapiRecorderBuilder()
            .WithDevice(_vbCableDevice)
            .WithLoopbackCapture()
            .WithPollingSync()
            .WithBufferLength(50)
            .WithFormat(targetCaptureFormat)
            .WithMmcssThreadPriority("Pro Audio")
            .Build();

        _captureSampleRate = _loopbackRecorder.WaveFormat.SampleRate;

        await OpenChannelAsync(_channelA, fadeIn: false);
        await OpenChannelAsync(_channelB, fadeIn: false);

        PublishStatus(_stateMachine.BeginStarting(_channelA.DeviceName, _channelB.DeviceName));

        AttachMasterVolumeHook(_vbCableDevice, mutePhysicalSpeaker: false, deviceFriendlyName: null);

        _loopbackRecorder.DataAvailable += OnLoopbackDataAvailable;
        _loopbackRecorder.StartRecording();
        _channelA.Play();
        _channelB.Play();
    }

    private void PrimeInitialMasterVolume(MMDevice masterDevice)
    {
        try
        {
            AudioEndpointVolume ep = masterDevice.AudioEndpointVolume;
            float vol = Math.Clamp(ep.MasterVolumeLevelScalar, 0f, 1f);
            bool muted = ep.Mute;
            Volatile.Write(ref _lastReportedMasterVolume, vol);
            Volatile.Write(ref _virtualMasterMuted, muted ? 1 : 0);
            ApplyMasterVolumeToChannels(vol, muted);
        }
        catch
        {
            Volatile.Write(ref _lastReportedMasterVolume, 1.0f);
            Volatile.Write(ref _virtualMasterMuted, 0);
            ApplyMasterVolumeToChannels(1.0f, false);
        }
    }

    private void AttachMasterVolumeHook(MMDevice masterDevice, bool mutePhysicalSpeaker, string? deviceFriendlyName)
    {
        DetachMasterVolumeHook(disposeSpeakerDevice: false);

        try
        {
            AudioEndpointVolume ep = masterDevice.AudioEndpointVolume;
            float initialVol = Math.Clamp(ep.MasterVolumeLevelScalar, 0f, 1f);
            bool initialMuted = ep.Mute;

            _masterVolumeEndpoint = ep;
            Volatile.Write(ref _lastReportedMasterVolume, initialVol);
            Volatile.Write(ref _virtualMasterMuted, initialMuted ? 1 : 0);
            Interlocked.Exchange(ref _expectingSelfMute, 0);
            Interlocked.Exchange(ref _remuteScheduled, 0);

            ApplyMasterVolumeToChannels(initialVol, initialMuted);

            if (mutePhysicalSpeaker)
            {
                _wasSpeakerMutedBefore = initialMuted;
                _didMuteSpeaker = true;
                _mutedSpeakerName = deviceFriendlyName;
            }
            else
            {
                _didMuteSpeaker = false;
                _mutedSpeakerName = null;
            }

            ep.OnVolumeNotification += OnMasterVolumeNotification;

            if (mutePhysicalSpeaker && !ep.Mute)
            {
                Interlocked.Exchange(ref _expectingSelfMute, 1);
                ep.Mute = true;
            }
        }
        catch
        {
            _masterVolumeEndpoint = null;
            _didMuteSpeaker = false;
            _mutedSpeakerName = null;
        }
    }

    private void DetachMasterVolumeHook(bool disposeSpeakerDevice = true)
    {
        AudioEndpointVolume? ep = _masterVolumeEndpoint;
        _masterVolumeEndpoint = null;

        if (ep is not null)
        {
            try { ep.OnVolumeNotification -= OnMasterVolumeNotification; } catch { }

            if (_didMuteSpeaker)
            {
                try { ep.Mute = _wasSpeakerMutedBefore; } catch { }
                _didMuteSpeaker = false;
            }
        }

        _mutedSpeakerName = null;

        if (disposeSpeakerDevice)
        {
            _mutedSpeakerDevice?.Dispose();
            _mutedSpeakerDevice = null;
        }
    }

    private void OnMasterVolumeNotification(AudioVolumeNotificationData data)
    {
        float newVol = Math.Clamp(data.MasterVolume, 0f, 1f);

        // Virtual Cable (Line 1 / CABLE Input): 1-to-1 native Windows master volume & mute
        if (!_didMuteSpeaker)
        {
            Volatile.Write(ref _lastReportedMasterVolume, newVol);
            ApplyMasterVolumeToChannels(newVol, data.Muted);
            return;
        }

        // Physical laptop speakers in Instant Mode (physical speakers stay muted while keyboard controls Zyro)
        if (data.Muted)
        {
            if (Interlocked.Exchange(ref _expectingSelfMute, 0) == 1)
            {
                return;
            }

            Volatile.Write(ref _lastReportedMasterVolume, newVol);
            Volatile.Write(ref _virtualMasterMuted, 1);
            ApplyMasterVolumeToChannels(newVol, muted: true);
            return;
        }

        // Physical speaker became unmuted -> user pressed Volume Up/Down, Mute, or adjusted taskbar sound
        float prevVol = Volatile.Read(ref _lastReportedMasterVolume);
        bool volumeChanged = MathF.Abs(newVol - prevVol) > 0.0005f;
        bool volumeKeyHeld = (GetAsyncKeyState(VkVolumeUp) & 0x8000) != 0 ||
                             (GetAsyncKeyState(VkVolumeDown) & 0x8000) != 0;

        bool nextMuted;
        if (volumeChanged || volumeKeyHeld)
        {
            // Adjusting volume unmutes playback just like standard Windows behavior
            nextMuted = false;
        }
        else
        {
            // Same volume + unmute event -> user pressed Mute key or clicked taskbar speaker icon
            nextMuted = Volatile.Read(ref _virtualMasterMuted) == 0;
        }

        Volatile.Write(ref _lastReportedMasterVolume, newVol);
        Volatile.Write(ref _virtualMasterMuted, nextMuted ? 1 : 0);
        ApplyMasterVolumeToChannels(newVol, nextMuted);

        // Re-mute physical laptop speakers asynchronously (never call COM synchronously inside OnNotify)
        ReMutePhysicalSpeakerAsync();
    }

    private void ReMutePhysicalSpeakerAsync()
    {
        if (Interlocked.Exchange(ref _remuteScheduled, 1) == 1) return;

        _ = Task.Run(() =>
        {
            try
            {
                AudioEndpointVolume? ep = _masterVolumeEndpoint;
                if (_isRunning && _didMuteSpeaker && ep is not null && !ep.Mute)
                {
                    Interlocked.Exchange(ref _expectingSelfMute, 1);
                    ep.Mute = true;
                }
            }
            catch
            {
                Interlocked.Exchange(ref _expectingSelfMute, 0);
            }
            finally
            {
                Interlocked.Exchange(ref _remuteScheduled, 0);
            }
        });
    }

    private void ApplyMasterVolumeToChannels(float volume, bool muted)
    {
        float clamped = Math.Clamp(volume, 0f, 1f);
        Volatile.Write(ref _masterVolume, clamped);
        Volatile.Write(ref _isMasterMuted, muted ? 1 : 0);
        _channelA.SetMasterVolume(clamped, muted);
        _channelB.SetMasterVolume(clamped, muted);
    }

    private async Task OpenChannelAsync(ManagedChannel channel, bool fadeIn)
    {
        const int maxAttempts = 3;
        string label = channel.IsChannelA ? "Device A" : "Device B";

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            MMDevice? device = null;
            WasapiPlayer? player = null;

            try
            {
                device = _deviceService.GetDeviceById(channel.DeviceId)
                    ?? throw new InvalidOperationException($"Could not find {label} ({channel.DeviceId}).");

                if (device.State != DeviceState.Active)
                {
                    throw new InvalidOperationException(
                        $"{label} ('{device.FriendlyName}') is not active (State: {device.State}).");
                }

                string name = device.FriendlyName;
                int outputRate;
                using (var client = device.CreateAudioClient())
                {
                    outputRate = client.MixFormat.SampleRate;
                }

                var dsp = new OutputChannelDsp(_captureSampleRate, outputRate, _prefillMs);
                dsp.SetDelayMs(channel.DelayMs);
                dsp.SetVolume(channel.Volume);
                dsp.SetMuted(channel.IsMuted);
                dsp.SetMasterVolume(Volatile.Read(ref _masterVolume));
                dsp.SetMasterMuted(Volatile.Read(ref _isMasterMuted) != 0);
                if (fadeIn) dsp.ArmFadeIn();

                var drift = new DriftController(targetBufferMs: _prefillMs);
                var provider = new DspWaveProvider(dsp);

                player = new WasapiPlayerBuilder()
                    .WithDevice(device)
                    .WithEventSync()
                    .WithLatency(50)
                    .WithMmcssThreadPriority("Pro Audio")
                    .WithCategory(AudioStreamCategory.Media)
                    .Build();

                player.PlaybackStopped += (_, e) => OnChannelPlaybackStopped(channel, e);
                player.Init(provider);

                // Attach and automatically unlock Windows/Bluetooth endpoint hardware volume to 100%
                channel.Attach(device, name, dsp, drift, player);
                return;
            }
            catch (AudioDeviceDisconnectedException) when (attempt < maxAttempts)
            {
                if (player is not null) await player.DisposeAsync();
                device?.Dispose();
                await Task.Delay(300);
            }
            catch
            {
                if (player is not null) await player.DisposeAsync();
                device?.Dispose();
                throw;
            }
        }
    }

    private void OnChannelPlaybackStopped(ManagedChannel channel, StoppedEventArgs e)
    {
        if (!_isRunning || channel.IsIntentionalStop) return;

        channel.MarkNeedsReconnect();
        string reason = e.Exception is not null
            ? $"{channel.DeviceName} stream interrupted ({e.Exception.GetType().Name})."
            : $"{channel.DeviceName} disconnected.";

        PublishStatus(_stateMachine.UpdateChannelState(
            channel.IsChannelA,
            ChannelConnectionState.Reconnecting,
            reason));
    }

    private void OnSystemDeviceStateChanged(string deviceId, bool isActive)
    {
        if (!_isRunning) return;

        ManagedChannel? match = null;
        if (string.Equals(deviceId, _channelA.DeviceId, StringComparison.OrdinalIgnoreCase))
            match = _channelA;
        else if (string.Equals(deviceId, _channelB.DeviceId, StringComparison.OrdinalIgnoreCase))
            match = _channelB;

        if (match is null) return;

        if (!isActive && match.ConnectionState == ChannelConnectionState.Connected)
        {
            match.MarkNeedsReconnect();
            PublishStatus(_stateMachine.UpdateChannelState(match.IsChannelA, ChannelConnectionState.Reconnecting));
        }
        else if (isActive && match.ConnectionState == ChannelConnectionState.Reconnecting)
        {
            match.SignalImmediateReconnect();
        }
    }

    private void OnSystemSuspending()
    {
        _ = Task.Run(async () =>
        {
            await _lifecycleLock.WaitAsync();
            try
            {
                if (!_isRunning) return;

                _wasRunningBeforeSleep = true;
                PublishStatus(_stateMachine.MarkSuspending());
                await StopInternalAsync(notifyStopped: false);
            }
            finally
            {
                _lifecycleLock.Release();
            }
        });
    }

    private void OnSystemResumed()
    {
        _ = Task.Run(async () =>
        {
            if (!_wasRunningBeforeSleep) return;

            PublishStatus(_stateMachine.MarkResuming());
            await Task.Delay(3500);

            await _lifecycleLock.WaitAsync();
            try
            {
                if (!_wasRunningBeforeSleep) return;

                try
                {
                    await StartPipelineInternalAsync();
                    _isRunning = true;
                    StartSupervisorLoop();
                    PublishStatus(_stateMachine.MarkRunning());
                }
                catch (Exception ex)
                {
                    _isRunning = true;
                    _channelA.MarkNeedsReconnect();
                    _channelB.MarkNeedsReconnect();
                    StartSupervisorLoop();
                    PublishStatus(_stateMachine.UpdateChannelState(
                        isChannelA: true,
                        ChannelConnectionState.Reconnecting,
                        $"Waiting for audio devices after sleep ({ex.Message})"));
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }
        });
    }

    private void StartSupervisorLoop()
    {
        _supervisorCts = new CancellationTokenSource();
        CancellationToken ct = _supervisorCts.Token;
        _supervisorTask = Task.Run(() => RunSupervisorAsync(ct), ct);
    }

    private async Task RunSupervisorAsync(CancellationToken ct)
    {
        var clock = Stopwatch.StartNew();
        double lastTimeSec = 0;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(100, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            double nowSec = clock.Elapsed.TotalSeconds;
            double dt = nowSec - lastTimeSec;
            lastTimeSec = nowSec;

            long lastTicks = Interlocked.Read(ref _lastPacketTimestampTicks);
            bool isAudioFlowing = lastTicks > 0 &&
                Stopwatch.GetElapsedTime(lastTicks).TotalMilliseconds < 300.0;

            // Safety poll for virtual cables (in case a driver skips a COM notification)
            AudioEndpointVolume? masterEp = _masterVolumeEndpoint;
            if (!_didMuteSpeaker && masterEp is not null)
            {
                try
                {
                    float epVol = Math.Clamp(masterEp.MasterVolumeLevelScalar, 0f, 1f);
                    bool epMuted = masterEp.Mute;
                    if (MathF.Abs(epVol - Volatile.Read(ref _masterVolume)) > 0.002f ||
                        epMuted != (Volatile.Read(ref _isMasterMuted) != 0))
                    {
                        Volatile.Write(ref _lastReportedMasterVolume, epVol);
                        ApplyMasterVolumeToChannels(epVol, epMuted);
                    }
                }
                catch
                {
                    // Ignore transient endpoint errors
                }
            }

            await SuperviseChannelAsync(_channelA, dt, isAudioFlowing, ct);
            await SuperviseChannelAsync(_channelB, dt, isAudioFlowing, ct);
        }
    }

    private async Task SuperviseChannelAsync(
        ManagedChannel channel,
        double dt,
        bool isAudioFlowing,
        CancellationToken ct)
    {
        if (channel.NeedsReconnect)
        {
            if (!channel.ShouldAttemptReconnectNow()) return;

            await channel.TearDownAsync(restoreEndpointVolume: false);

            try
            {
                await OpenChannelAsync(channel, fadeIn: true);
                channel.Play();
                PublishStatus(_stateMachine.UpdateChannelState(channel.IsChannelA, ChannelConnectionState.Connected));
            }
            catch
            {
                channel.ScheduleNextReconnectAttempt();
            }

            return;
        }

        // Catch delayed Bluetooth AVRCP volume resets during the first 2.5s after stream start
        channel.EnforceHardwareUnlockIfWithinGuardWindow();

        OutputChannelDsp? dsp = channel.Dsp;
        DriftController? drift = channel.Drift;
        if (dsp is null || drift is null || !dsp.RingBuffer.IsPrimed) return;

        DriftUpdateResult update = drift.Update(dsp.RingBuffer.BufferedMilliseconds, dt, isAudioFlowing);
        dsp.SetDriftRatio(update.Ratio);

        if (update.NeedsHardResync)
        {
            dsp.RequestSmoothResync();
        }
    }

    // Real-time capture callback: zero allocations, zero locks, zero logging.
    private void OnLoopbackDataAvailable(
        ReadOnlySpan<byte> buffer,
        AudioClientBufferFlags flags,
        long devicePosition,
        long qpcPosition)
    {
        if (Volatile.Read(ref _isCalibrating) != 0)
        {
            return;
        }

        Interlocked.Increment(ref _capturePackets);
        Interlocked.Exchange(ref _lastPacketTimestampTicks, Stopwatch.GetTimestamp());

        int sampleCount = buffer.Length / sizeof(float);
        if (sampleCount <= 0) return;

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            _channelA.WriteSilence(sampleCount);
            _channelB.WriteSilence(sampleCount);
            return;
        }

        ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(buffer);
        _channelA.WriteAudio(samples);
        _channelB.WriteAudio(samples);

        float maxAbs = 0f;
        for (int i = 0; i < samples.Length; i += 8)
        {
            float abs = MathF.Abs(samples[i]);
            if (abs > maxAbs) maxAbs = abs;
        }

        if (maxAbs > Volatile.Read(ref _recentPeak))
        {
            Volatile.Write(ref _recentPeak, maxAbs);
        }
    }

    private void RunCalibrationClickLoop(int sampleRate, CancellationToken ct)
    {
        int chunkFrames = sampleRate / 100;
        var chunk = new float[chunkFrames * Channels];
        var clickGen = new CalibrationClickGenerator(sampleRate, periodMs: 500, clickDurationMs: 3.0);

        long framesWritten = 0;
        var clock = Stopwatch.StartNew();

        while (!ct.IsCancellationRequested)
        {
            long targetFrames = (long)(clock.Elapsed.TotalSeconds * sampleRate);
            while (framesWritten + chunkFrames <= targetFrames && !ct.IsCancellationRequested)
            {
                clickGen.Generate(chunk);
                _channelA.WriteAudio(chunk);
                _channelB.WriteAudio(chunk);
                framesWritten += chunkFrames;
                Interlocked.Increment(ref _capturePackets);
                Interlocked.Exchange(ref _lastPacketTimestampTicks, Stopwatch.GetTimestamp());
                Volatile.Write(ref _recentPeak, 0.55f);
            }

            Thread.Sleep(4);
        }
    }

    private async Task StopInternalAsync(bool notifyStopped)
    {
        _isRunning = false;

        await SetCalibrationModeAsync(false);

        if (_supervisorCts is not null)
        {
            await _supervisorCts.CancelAsync();
            if (_supervisorTask is not null)
            {
                try { await _supervisorTask; } catch (OperationCanceledException) { }
            }
            _supervisorCts.Dispose();
            _supervisorCts = null;
            _supervisorTask = null;
        }

        if (_loopbackRecorder is not null)
        {
            _loopbackRecorder.DataAvailable -= OnLoopbackDataAvailable;
            await _loopbackRecorder.DisposeAsync();
            _loopbackRecorder = null;
        }

        await _channelA.TearDownAsync(restoreEndpointVolume: true);
        await _channelB.TearDownAsync(restoreEndpointVolume: true);

        if (_silentKeepAlive is not null)
        {
            await _silentKeepAlive.DisposeAsync();
            _silentKeepAlive = null;
        }

        DetachMasterVolumeHook(disposeSpeakerDevice: true);

        _vbCableDevice?.Dispose();
        _vbCableDevice = null;

        _stopwatch.Stop();

        if (notifyStopped)
        {
            PublishStatus(_stateMachine.MarkStopped());
        }
    }

    private void PublishStatus(PipelineStatus status) => StatusChanged?.Invoke(status);

    public async ValueTask DisposeAsync()
    {
        _deviceService.DeviceStateChanged -= OnSystemDeviceStateChanged;
        _powerMonitor.Suspending -= OnSystemSuspending;
        _powerMonitor.Resumed -= OnSystemResumed;

        await StopAsync();

        _powerMonitor.Dispose();
        _deviceService.Dispose();
        _lifecycleLock.Dispose();
    }

    private sealed class ManagedChannel(bool isChannelA)
    {
        private MMDevice? _device;
        private WasapiPlayer? _player;
        private volatile OutputChannelDsp? _dsp;
        private volatile DriftController? _drift;
        private long _nextReconnectUtcTicks;
        private int _needsReconnect;

        // Hardware/Bluetooth endpoint 100% volume unlock & clean restore state
        private bool _hasSavedEndpointVolume;
        private float _savedEndpointVolume = 1.0f;
        private bool _savedEndpointMute;
        private long _avrcpGuardUntilUtcTicks;

        public bool IsChannelA { get; } = isChannelA;
        public string DeviceId { get; private set; } = string.Empty;
        public string DeviceName { get; private set; } = string.Empty;
        public int DelayMs { get; private set; }
        public float Volume { get; private set; } = 1.0f;
        public bool IsMuted { get; private set; }
        public bool IsIntentionalStop { get; private set; }

        public ChannelConnectionState ConnectionState { get; private set; } = ChannelConnectionState.Disconnected;
        public OutputChannelDsp? Dsp => _dsp;
        public DriftController? Drift => _drift;
        public bool NeedsReconnect => Volatile.Read(ref _needsReconnect) != 0;

        public void Configure(string deviceId, int delayMs, float volume, bool muted)
        {
            DeviceId = deviceId;
            DeviceName = deviceId;
            DelayMs = Math.Clamp(delayMs, 0, SmoothDelayLine.MaxDelayMs);
            Volume = Math.Clamp(volume, 0f, 1f);
            IsMuted = muted;
            _hasSavedEndpointVolume = false;
            Volatile.Write(ref _needsReconnect, 0);
            ConnectionState = ChannelConnectionState.Connecting;
        }

        public void Attach(MMDevice device, string friendlyName, OutputChannelDsp dsp, DriftController drift, WasapiPlayer player)
        {
            IsIntentionalStop = false;
            _device = device;
            DeviceName = friendlyName;
            _dsp = dsp;
            _drift = drift;
            _player = player;
            Volatile.Write(ref _needsReconnect, 0);
            ConnectionState = ChannelConnectionState.Connected;

            UnlockHardwareEndpointVolume(device);
        }

        public void Play()
        {
            Interlocked.Exchange(ref _avrcpGuardUntilUtcTicks, DateTime.UtcNow.AddMilliseconds(2500).Ticks);
            _player?.Play();
            ApplyFullHardwareVolume(_device);
        }

        public void EnforceHardwareUnlockIfWithinGuardWindow()
        {
            if (DateTime.UtcNow.Ticks > Interlocked.Read(ref _avrcpGuardUntilUtcTicks))
                return;

            ApplyFullHardwareVolume(_device);
        }

        private void UnlockHardwareEndpointVolume(MMDevice device)
        {
            try
            {
                if (!_hasSavedEndpointVolume)
                {
                    _savedEndpointVolume = device.AudioEndpointVolume.MasterVolumeLevelScalar;
                    _savedEndpointMute = device.AudioEndpointVolume.Mute;
                    _hasSavedEndpointVolume = true;
                }

                ApplyFullHardwareVolume(device);
            }
            catch
            {
                // Ignore endpoints that do not expose hardware volume control
            }
        }

        private static void ApplyFullHardwareVolume(MMDevice? device)
        {
            if (device is null) return;
            try
            {
                if (device.AudioEndpointVolume.Mute)
                {
                    device.AudioEndpointVolume.Mute = false;
                }

                if (device.AudioEndpointVolume.MasterVolumeLevelScalar < 0.99f)
                {
                    device.AudioEndpointVolume.MasterVolumeLevelScalar = 1.0f;
                }
            }
            catch
            {
                // Ignore transient endpoint errors during Bluetooth handshake
            }
        }

        private void RestoreHardwareEndpointVolume()
        {
            if (!_hasSavedEndpointVolume || _device is null) return;

            try
            {
                _device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(_savedEndpointVolume, 0f, 1f);
                _device.AudioEndpointVolume.Mute = _savedEndpointMute;
            }
            catch
            {
                // Ignore if device was powered off or disconnected before stop
            }

            _hasSavedEndpointVolume = false;
        }

        public void SetDelay(int delayMs)
        {
            DelayMs = Math.Clamp(delayMs, 0, SmoothDelayLine.MaxDelayMs);
            _dsp?.SetDelayMs(DelayMs);
        }

        public void SetVolume(float volume)
        {
            Volume = Math.Clamp(volume, 0f, 1f);
            _dsp?.SetVolume(Volume);
        }

        public void SetMuted(bool muted)
        {
            IsMuted = muted;
            _dsp?.SetMuted(muted);
        }

        public void SetMasterVolume(float volume, bool muted)
        {
            _dsp?.SetMasterVolume(volume);
            _dsp?.SetMasterMuted(muted);
        }

        public void WriteAudio(ReadOnlySpan<float> samples)
        {
            if (Volatile.Read(ref _needsReconnect) != 0) return;
            _dsp?.RingBuffer.Write(samples);
        }

        public void WriteSilence(int sampleCount)
        {
            if (Volatile.Read(ref _needsReconnect) != 0) return;
            _dsp?.RingBuffer.WriteSilence(sampleCount);
        }

        public void MarkNeedsReconnect()
        {
            ConnectionState = ChannelConnectionState.Reconnecting;
            Volatile.Write(ref _needsReconnect, 1);
            ScheduleNextReconnectAttempt(delayMs: 1500);
        }

        public void SignalImmediateReconnect()
        {
            Interlocked.Exchange(ref _nextReconnectUtcTicks, DateTime.UtcNow.AddMilliseconds(400).Ticks);
        }

        public void ScheduleNextReconnectAttempt(int delayMs = 2000)
        {
            Interlocked.Exchange(ref _nextReconnectUtcTicks, DateTime.UtcNow.AddMilliseconds(delayMs).Ticks);
        }

        public bool ShouldAttemptReconnectNow() =>
            DateTime.UtcNow.Ticks >= Interlocked.Read(ref _nextReconnectUtcTicks);

        public async Task TearDownAsync(bool restoreEndpointVolume)
        {
            IsIntentionalStop = true;
            _dsp = null;
            _drift = null;

            if (_player is not null)
            {
                try { await _player.DisposeAsync(); } catch { }
                _player = null;
            }

            if (restoreEndpointVolume)
            {
                RestoreHardwareEndpointVolume();
            }

            _device?.Dispose();
            _device = null;

            if (Volatile.Read(ref _needsReconnect) == 0)
            {
                ConnectionState = ChannelConnectionState.Disconnected;
            }
        }

        public ZyroChannelSnapshot ToSnapshot()
        {
            OutputChannelDsp? dsp = _dsp;
            DriftController? drift = _drift;

            return new ZyroChannelSnapshot(
                DeviceId,
                DeviceName,
                dsp?.OutputSampleRate ?? 0,
                ConnectionState,
                dsp?.RingBuffer.BufferedMilliseconds ?? 0,
                DelayMs,
                Volume,
                IsMuted,
                drift?.DriftPpm ?? 0,
                dsp?.RingBuffer.UnderrunCount ?? 0,
                dsp?.RingBuffer.OverrunCount ?? 0,
                dsp?.ResyncCount ?? 0,
                dsp?.RingBuffer.IsPrimed ?? false);
        }
    }

    private sealed class SilentWaveProvider(WaveFormat waveFormat) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } = waveFormat;

        public int Read(Span<byte> buffer)
        {
            buffer.Clear();
            return buffer.Length;
        }
    }

    private sealed class DspWaveProvider(OutputChannelDsp dsp) : IWaveProvider
    {
        public WaveFormat WaveFormat { get; } =
            WaveFormat.CreateIeeeFloatWaveFormat(dsp.OutputSampleRate, Channels);

        public int Read(Span<byte> buffer)
        {
            Span<float> dst = MemoryMarshal.Cast<byte, float>(buffer);
            dsp.Process(dst);
            return buffer.Length;
        }
    }
}