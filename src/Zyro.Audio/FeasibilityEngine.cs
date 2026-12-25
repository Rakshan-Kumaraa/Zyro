using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using Zyro.Core.Audio;

namespace Zyro.Audio;

public sealed record ChannelTelemetry(
    string DeviceName,
    int OutputSampleRate,
    double BufferMs,
    long Underruns,
    long Overruns,
    bool IsPrimed);

public sealed record EngineTelemetry(
    TimeSpan Elapsed,
    long CapturePackets,
    float PeakLevel,
    ChannelTelemetry ChannelA,
    ChannelTelemetry ChannelB);

public sealed class FeasibilityEngine : IAsyncDisposable
{
    public const int InternalSampleRate = 48000;
    private const int Channels = 2;

    private readonly DeviceService _deviceService = new();
    private readonly Stopwatch _stopwatch = new();

    private AudioRingBuffer? _ringA;
    private AudioRingBuffer? _ringB;

    private WasapiPlayer? _playerA;
    private WasapiPlayer? _playerB;
    private WasapiPlayer? _silentKeepAlive;
    private WasapiRecorder? _loopbackRecorder;

    private MMDevice? _deviceA;
    private MMDevice? _deviceB;
    private MMDevice? _vbCableDevice;

    // For Mode 3 (Instant Mode): remember and restore the default speaker's mute state
    private MMDevice? _mutedSpeakerDevice;
    private bool _didMuteSpeaker;
    private bool _wasSpeakerMutedBefore;

    private CancellationTokenSource? _generatorCts;
    private Task? _generatorTask;

    private string _nameA = string.Empty;
    private string _nameB = string.Empty;
    private int _rateA;
    private int _rateB;
    private long _capturePackets;
    private float _recentPeak;

    public void StartTestTone(string deviceIdA, string deviceIdB, int prefillMs = 100)
    {
        ResetCounters();
        SetupOutputsAsync(deviceIdA, deviceIdB, InternalSampleRate, prefillMs).GetAwaiter().GetResult();

        _stopwatch.Restart();
        _playerA!.Play();
        _playerB!.Play();

        _generatorCts = new CancellationTokenSource();
        CancellationToken ct = _generatorCts.Token;

        _generatorTask = Task.Factory.StartNew(
            () => RunTestToneGenerator(ct),
            ct,
            TaskCreationOptions.LongRunning,
            TaskScheduler.Default);
    }

    public void StartLoopback(string vbCableId, string deviceIdA, string deviceIdB, int prefillMs = 100)
    {
        ResetCounters();

        _vbCableDevice = _deviceService.GetDeviceById(vbCableId)
            ?? throw new InvalidOperationException($"Could not open VB-CABLE endpoint: {vbCableId}");

        // Silent keep-alive stream prevents Windows WASAPI loopback from stalling during silence
        using var vbClient = _vbCableDevice.CreateAudioClient();
        WaveFormat keepAliveFormat = vbClient.MixFormat;

        _silentKeepAlive = new WasapiPlayerBuilder()
            .WithDevice(_vbCableDevice)
            .WithEventSync()
            .WithLatency(100)
            .Build();
        _silentKeepAlive.Init(new SilentWaveProvider(keepAliveFormat));
        _silentKeepAlive.Play();

        // Loopback capture from VB-CABLE (polling sync is the most reliable mode for WASAPI loopback)
        var targetCaptureFormat = WaveFormat.CreateIeeeFloatWaveFormat(keepAliveFormat.SampleRate, Channels);
        _loopbackRecorder = new WasapiRecorderBuilder()
            .WithDevice(_vbCableDevice)
            .WithLoopbackCapture()
            .WithPollingSync()
            .WithBufferLength(50)
            .WithFormat(targetCaptureFormat)
            .WithMmcssThreadPriority("Pro Audio")
            .Build();

        int captureRate = _loopbackRecorder.WaveFormat.SampleRate;
        SetupOutputsAsync(deviceIdA, deviceIdB, captureRate, prefillMs).GetAwaiter().GetResult();

        _loopbackRecorder.DataAvailable += OnLoopbackDataAvailable;

        _stopwatch.Restart();
        _loopbackRecorder.StartRecording();
        _playerA!.Play();
        _playerB!.Play();
    }

    /// <summary>
    /// Mode 3 (Instant Mode): Captures all system audio via WASAPI Process Loopback while
    /// excluding Zyro's own process tree, and temporarily mutes the default speakers.
    /// Returns the name of the speaker endpoint that was muted (if any).
    /// </summary>
    public async Task<string?> StartProcessLoopbackAsync(string deviceIdA, string deviceIdB, int prefillMs = 100)
    {
        ResetCounters();

        MMDevice? defaultRender = _deviceService.TryGetDefaultRenderDevice();
        if (defaultRender is null)
        {
            throw new InvalidOperationException(
                "No default Windows playback device found. Switch to Compatibility Mode (VB-CABLE) instead.");
        }

        if (string.Equals(defaultRender.ID, deviceIdA, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(defaultRender.ID, deviceIdB, StringComparison.OrdinalIgnoreCase))
        {
            string conflictName = defaultRender.FriendlyName;
            defaultRender.Dispose();
            throw new InvalidOperationException(
                $"Your Windows default output is currently '{conflictName}', which is one of your selected Bluetooth devices. " +
                "Switch Windows default output back to your laptop's Speakers first, or use Compatibility Mode (VB-CABLE).");
        }

        _mutedSpeakerDevice = defaultRender;
        string mutedName = _mutedSpeakerDevice.FriendlyName;

        try
        {
            var targetCaptureFormat = WaveFormat.CreateIeeeFloatWaveFormat(InternalSampleRate, Channels);
            _loopbackRecorder = await new WasapiRecorderBuilder()
                .WithProcessLoopback((uint)Environment.ProcessId, ProcessLoopbackMode.ExcludeTargetProcessTree)
                .WithBufferLength(50)
                .WithFormat(targetCaptureFormat)
                .WithMmcssThreadPriority("Pro Audio")
                .BuildAsync();

            int captureRate = _loopbackRecorder.WaveFormat.SampleRate;

            // Open and verify both Bluetooth outputs BEFORE muting the physical speakers
            await SetupOutputsAsync(deviceIdA, deviceIdB, captureRate, prefillMs);

            if (!DeviceService.IsVirtualCableName(mutedName))
            {
                _wasSpeakerMutedBefore = _mutedSpeakerDevice.AudioEndpointVolume.Mute;
                _mutedSpeakerDevice.AudioEndpointVolume.Mute = true;
                _didMuteSpeaker = true;
            }

            _loopbackRecorder.DataAvailable += OnLoopbackDataAvailable;

            _stopwatch.Restart();
            _loopbackRecorder.StartRecording();
            _playerA!.Play();
            _playerB!.Play();

            return _didMuteSpeaker ? mutedName : null;
        }
        catch
        {
            RestoreMutedSpeaker();
            throw;
        }
    }

    public EngineTelemetry GetTelemetry()
    {
        float peak = Interlocked.Exchange(ref _recentPeak, 0f);

        var chA = new ChannelTelemetry(
            _nameA,
            _rateA,
            _ringA?.BufferedMilliseconds ?? 0,
            _ringA?.UnderrunCount ?? 0,
            _ringA?.OverrunCount ?? 0,
            _ringA?.IsPrimed ?? false);

        var chB = new ChannelTelemetry(
            _nameB,
            _rateB,
            _ringB?.BufferedMilliseconds ?? 0,
            _ringB?.UnderrunCount ?? 0,
            _ringB?.OverrunCount ?? 0,
            _ringB?.IsPrimed ?? false);

        return new EngineTelemetry(
            _stopwatch.Elapsed,
            Interlocked.Read(ref _capturePackets),
            peak,
            chA,
            chB);
    }

    private void ResetCounters()
    {
        Interlocked.Exchange(ref _capturePackets, 0);
        Interlocked.Exchange(ref _recentPeak, 0f);
    }

    private async Task SetupOutputsAsync(string deviceIdA, string deviceIdB, int inputSampleRate, int prefillMs)
    {
        (_deviceA, _nameA, _rateA, _ringA, _playerA) =
            await InitializeOutputChannelAsync("Device A", deviceIdA, inputSampleRate, prefillMs);

        (_deviceB, _nameB, _rateB, _ringB, _playerB) =
            await InitializeOutputChannelAsync("Device B", deviceIdB, inputSampleRate, prefillMs);
    }

    private async Task<(MMDevice Device, string Name, int SampleRate, AudioRingBuffer Ring, WasapiPlayer Player)>
        InitializeOutputChannelAsync(string label, string deviceId, int inputSampleRate, int prefillMs)
    {
        const int maxAttempts = 3;

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            MMDevice? device = null;
            WasapiPlayer? player = null;

            try
            {
                device = _deviceService.GetDeviceById(deviceId)
                    ?? throw new InvalidOperationException($"Could not find {label} ({deviceId}).");

                if (device.State != DeviceState.Active)
                {
                    throw new InvalidOperationException(
                        $"{label} ('{device.FriendlyName}') is no longer active (State: {device.State}). " +
                        "Reconnect it in Windows Bluetooth settings and try again.");
                }

                string name = device.FriendlyName;
                int outputRate;
                using (var client = device.CreateAudioClient())
                {
                    outputRate = client.MixFormat.SampleRate;
                }

                var ring = new AudioRingBuffer(inputSampleRate, Channels, capacityMs: 1000, prefillMs: prefillMs);
                var provider = new RingBufferWaveProvider(ring, inputSampleRate, outputRate);

                player = new WasapiPlayerBuilder()
                    .WithDevice(device)
                    .WithEventSync()
                    .WithLatency(50)
                    .WithMmcssThreadPriority("Pro Audio")
                    .WithCategory(AudioStreamCategory.Media)
                    .Build();
                player.Init(provider);

                return (device, name, outputRate, ring, player);
            }
            catch (AudioDeviceDisconnectedException) when (attempt < maxAttempts)
            {
                if (player is not null) await player.DisposeAsync();
                device?.Dispose();
                await Task.Delay(300);
            }
            catch (AudioDeviceDisconnectedException ex)
            {
                string failedName = device?.FriendlyName ?? deviceId;
                string failedState = device is not null ? device.State.ToString() : "Unknown";
                if (player is not null) await player.DisposeAsync();
                device?.Dispose();

                throw new InvalidOperationException(
                    $"{label} ('{failedName}', State: {failedState}) failed WASAPI activation with 0x88890004 after {maxAttempts} attempts. " +
                    "Make sure it is awake, still connected in Windows Bluetooth settings, and not claimed by another device (such as your phone).",
                    ex);
            }
            catch
            {
                if (player is not null) await player.DisposeAsync();
                device?.Dispose();
                throw;
            }
        }

        throw new InvalidOperationException($"Failed to initialize {label}.");
    }

    // Real-time audio callback: zero allocations, zero locks, zero logging.
    private void OnLoopbackDataAvailable(
        ReadOnlySpan<byte> buffer,
        AudioClientBufferFlags flags,
        long devicePosition,
        long qpcPosition)
    {
        Interlocked.Increment(ref _capturePackets);
        int sampleCount = buffer.Length / sizeof(float);
        if (sampleCount <= 0) return;

        if ((flags & AudioClientBufferFlags.Silent) != 0)
        {
            _ringA?.WriteSilence(sampleCount);
            _ringB?.WriteSilence(sampleCount);
            return;
        }

        ReadOnlySpan<float> samples = MemoryMarshal.Cast<byte, float>(buffer);
        _ringA?.Write(samples);
        _ringB?.Write(samples);

        // Track block peak for telemetry (lightweight stride-8 scan, zero allocations)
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

    private void RunTestToneGenerator(CancellationToken ct)
    {
        const int chunkFrames = 480; // 10 ms at 48 kHz
        var chunk = new float[chunkFrames * Channels];
        long framesGenerated = 0;
        var genClock = Stopwatch.StartNew();

        // 150 ms 440 Hz tone pulse every 1.0 second (-12 dBFS comfortable earbud level)
        const double freq = 440.0;
        const float amplitude = 0.25f;
        const int periodFrames = InternalSampleRate;           // 1000 ms
        const int pulseFrames = InternalSampleRate * 15 / 100; // 150 ms
        const int fadeFrames = InternalSampleRate / 100;       // 10 ms smooth fade

        while (!ct.IsCancellationRequested)
        {
            long targetFrames = (long)(genClock.Elapsed.TotalSeconds * InternalSampleRate);
            while (framesGenerated + chunkFrames <= targetFrames && !ct.IsCancellationRequested)
            {
                for (int i = 0; i < chunkFrames; i++)
                {
                    long frameIdx = framesGenerated + i;
                    int posInPeriod = (int)(frameIdx % periodFrames);
                    float sample = 0f;

                    if (posInPeriod < pulseFrames)
                    {
                        float env = 1f;
                        if (posInPeriod < fadeFrames)
                            env = posInPeriod / (float)fadeFrames;
                        else if (posInPeriod > pulseFrames - fadeFrames)
                            env = (pulseFrames - posInPeriod) / (float)fadeFrames;

                        double phase = 2.0 * Math.PI * freq * frameIdx / InternalSampleRate;
                        sample = (float)Math.Sin(phase) * amplitude * env;
                    }

                    int idx = i * 2;
                    chunk[idx] = sample;
                    chunk[idx + 1] = sample;
                }

                _ringA?.Write(chunk);
                _ringB?.Write(chunk);
                framesGenerated += chunkFrames;
                Interlocked.Increment(ref _capturePackets);
                Volatile.Write(ref _recentPeak, amplitude);
            }

            Thread.Sleep(4);
        }
    }

    private void RestoreMutedSpeaker()
    {
        if (_didMuteSpeaker && _mutedSpeakerDevice is not null)
        {
            try
            {
                _mutedSpeakerDevice.AudioEndpointVolume.Mute = _wasSpeakerMutedBefore;
            }
            catch
            {
                // Ignore if device was removed while running
            }
            _didMuteSpeaker = false;
        }

        _mutedSpeakerDevice?.Dispose();
        _mutedSpeakerDevice = null;
    }

    public async ValueTask DisposeAsync()
    {
        if (_generatorCts is not null)
        {
            await _generatorCts.CancelAsync();
            if (_generatorTask is not null)
            {
                try { await _generatorTask; } catch (OperationCanceledException) { }
            }
            _generatorCts.Dispose();
        }

        if (_loopbackRecorder is not null)
        {
            _loopbackRecorder.DataAvailable -= OnLoopbackDataAvailable;
            await _loopbackRecorder.DisposeAsync();
        }

        if (_playerA is not null) await _playerA.DisposeAsync();
        if (_playerB is not null) await _playerB.DisposeAsync();
        if (_silentKeepAlive is not null) await _silentKeepAlive.DisposeAsync();

        RestoreMutedSpeaker();

        _deviceA?.Dispose();
        _deviceB?.Dispose();
        _vbCableDevice?.Dispose();
        _deviceService.Dispose();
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

    private sealed class RingBufferWaveProvider : IWaveProvider
    {
        private readonly AudioRingBuffer _ring;
        private readonly double _step;
        private readonly bool _isDirectPassThrough;

        private bool _hasFrames;
        private float _currL, _currR;
        private float _nextL, _nextR;
        private double _frac;

        public WaveFormat WaveFormat { get; }

        public RingBufferWaveProvider(AudioRingBuffer ring, int inputSampleRate, int outputSampleRate)
        {
            _ring = ring;
            _step = inputSampleRate / (double)outputSampleRate;
            _isDirectPassThrough = inputSampleRate == outputSampleRate;
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(outputSampleRate, Channels);
        }

        public int Read(Span<byte> buffer)
        {
            Span<float> dst = MemoryMarshal.Cast<byte, float>(buffer);
            if (_isDirectPassThrough)
            {
                _ring.ReadDirectOrSilence(dst);
                return buffer.Length;
            }

            if (!_ring.TryPeekCursor(out long readPos, out long writePos))
            {
                dst.Clear();
                return buffer.Length;
            }

            bool underran = false;
            if (!_hasFrames)
            {
                if (!_ring.TryReadFrameLocal(ref readPos, writePos, out _currL, out _currR) ||
                    !_ring.TryReadFrameLocal(ref readPos, writePos, out _nextL, out _nextR))
                {
                    dst.Clear();
                    _ring.CommitReadCursor(readPos, hadUnderrun: true);
                    return buffer.Length;
                }
                _hasFrames = true;
            }

            int frames = dst.Length / 2;
            for (int f = 0; f < frames; f++)
            {
                float t = (float)_frac;
                int idx = f * 2;
                dst[idx] = _currL + (_nextL - _currL) * t;
                dst[idx + 1] = _currR + (_nextR - _currR) * t;

                _frac += _step;
                while (_frac >= 1.0)
                {
                    _frac -= 1.0;
                    _currL = _nextL;
                    _currR = _nextR;
                    if (!_ring.TryReadFrameLocal(ref readPos, writePos, out _nextL, out _nextR))
                    {
                        underran = true;
                        _nextL = 0f;
                        _nextR = 0f;
                    }
                }
            }

            _ring.CommitReadCursor(readPos, underran);
            return buffer.Length;
        }
    }
}