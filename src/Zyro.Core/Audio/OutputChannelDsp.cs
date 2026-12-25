namespace Zyro.Core.Audio;

/// <summary>
/// Pure-C# DSP strip for one output channel:
/// SPSC Ring Buffer -> Single-Pass Resampler (base rate + drift ratio) -> Smooth Delay ->
/// Smooth Resync Fade -> Perceptual (Windows Master * Individual Channel) Volume/Mute -> Soft Limiter.
/// Zero allocations and zero locks inside Process().
/// </summary>
public sealed class OutputChannelDsp
{
    private enum ResyncPhase { None, FadingOut, FadingIn }

    private const float LimiterThreshold = 0.90f;
    private const float LimiterHeadroom = 0.095f; // Asymptotic ceiling = 0.995f

    private readonly double _baseStep;
    private readonly float _gainStepPerFrame;
    private readonly int _resyncFadeFrames;

    // Resampler state (audio thread only)
    private bool _hasResamplerFrames;
    private float _currL, _currR;
    private float _nextL, _nextR;
    private double _frac;

    // Thread-safe parameters written by control/UI thread, read by audio thread
    private double _driftRatio = 1.0;
    private float _targetVolume = 1.0f;
    private int _isMuted;
    private float _masterVolume = 1.0f;
    private int _isMasterMuted;
    private int _resyncRequested;
    private long _resyncCount;

    // Audio-thread-owned gain & resync fade state (starts at 0 for a clean 10 ms fade-in)
    private float _currentGain;
    private ResyncPhase _resyncPhase = ResyncPhase.None;
    private int _resyncFramesRemaining;

    public AudioRingBuffer RingBuffer { get; }
    public SmoothDelayLine DelayLine { get; }

    public int InputSampleRate { get; }
    public int OutputSampleRate { get; }

    public int DelayMs => DelayLine.DelayMs;
    public float Volume => Volatile.Read(ref _targetVolume);
    public bool IsMuted => Volatile.Read(ref _isMuted) != 0;
    public float MasterVolume => Volatile.Read(ref _masterVolume);
    public bool IsMasterMuted => Volatile.Read(ref _isMasterMuted) != 0;
    public double DriftRatio => Volatile.Read(ref _driftRatio);
    public long ResyncCount => Interlocked.Read(ref _resyncCount);

    public OutputChannelDsp(int inputSampleRate, int outputSampleRate, int prefillMs = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(inputSampleRate, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(outputSampleRate, 0);

        InputSampleRate = inputSampleRate;
        OutputSampleRate = outputSampleRate;
        _baseStep = inputSampleRate / (double)outputSampleRate;

        _gainStepPerFrame = 1.0f / Math.Max(1f, outputSampleRate * 0.010f);
        _resyncFadeFrames = Math.Max(16, (int)(outputSampleRate * 0.010)); // 10 ms fade

        RingBuffer = new AudioRingBuffer(inputSampleRate, channels: 2, capacityMs: 1000, prefillMs: prefillMs);
        DelayLine = new SmoothDelayLine(outputSampleRate, crossfadeMs: 20);
    }

    public void SetDelayMs(int delayMs) => DelayLine.SetDelayMs(delayMs);

    public void SetVolume(float volume01) =>
        Volatile.Write(ref _targetVolume, Math.Clamp(volume01, 0f, 1f));

    public void SetMuted(bool muted) =>
        Volatile.Write(ref _isMuted, muted ? 1 : 0);

    public void SetMasterVolume(float volume01) =>
        Volatile.Write(ref _masterVolume, Math.Clamp(volume01, 0f, 1f));

    public void SetMasterMuted(bool muted) =>
        Volatile.Write(ref _isMasterMuted, muted ? 1 : 0);

    public void SetDriftRatio(double ratio) =>
        Volatile.Write(ref _driftRatio, Math.Clamp(ratio, 0.995, 1.005));

    /// <summary>
    /// Requests a glitch-free 10 ms fade-out -> ring pointer resync -> 10 ms fade-in.
    /// Used only after a large error or when a disconnected device rejoins.
    /// </summary>
    public void RequestSmoothResync() => Volatile.Write(ref _resyncRequested, 1);

    /// <summary>
    /// Arms a clean 10 ms fade-in when starting a newly reconnected channel.
    /// </summary>
    public void ArmFadeIn()
    {
        _currentGain = 0f;
    }

    public void Process(Span<float> interleavedStereoOutput)
    {
        int sampleCount = interleavedStereoOutput.Length & ~1;
        if (sampleCount == 0) return;
        Span<float> dst = interleavedStereoOutput[..sampleCount];

        // 1. Pull from ring buffer through unified single-pass fractional resampler
        double step = _baseStep * Volatile.Read(ref _driftRatio);
        ReadResampled(dst, step);

        // 2. Smooth 0-500 ms delay
        DelayLine.ProcessInPlace(dst);

        // 3. Check if a fade-out resync was requested
        if (_resyncPhase == ResyncPhase.None && Interlocked.Exchange(ref _resyncRequested, 0) != 0)
        {
            _resyncPhase = ResyncPhase.FadingOut;
            _resyncFramesRemaining = _resyncFadeFrames;
        }

        // 4. Perceptual (Windows Master * Individual Channel) volume + mute ramp + resync fade + soft limiter
        float rawVol = Volatile.Read(ref _targetVolume);
        float rawMaster = Volatile.Read(ref _masterVolume);
        bool effectivelyMuted = Volatile.Read(ref _isMuted) != 0 || Volatile.Read(ref _isMasterMuted) != 0;
        float targetGain = effectivelyMuted ? 0f : (rawVol * rawVol) * (rawMaster * rawMaster);

        int frames = dst.Length / 2;
        bool snappedThisBlock = false;

        for (int f = 0; f < frames; f++)
        {
            if (_currentGain < targetGain)
                _currentGain = MathF.Min(targetGain, _currentGain + _gainStepPerFrame);
            else if (_currentGain > targetGain)
                _currentGain = MathF.Max(targetGain, _currentGain - _gainStepPerFrame);

            float resyncGain = 1.0f;
            if (snappedThisBlock)
            {
                resyncGain = 0f;
            }
            else if (_resyncPhase == ResyncPhase.FadingOut)
            {
                _resyncFramesRemaining--;
                resyncGain = _resyncFramesRemaining / (float)_resyncFadeFrames;

                if (_resyncFramesRemaining <= 0)
                {
                    RingBuffer.ResyncToTarget();
                    _hasResamplerFrames = false;
                    _frac = 0.0;
                    Interlocked.Increment(ref _resyncCount);

                    _resyncPhase = ResyncPhase.FadingIn;
                    _resyncFramesRemaining = _resyncFadeFrames;
                    snappedThisBlock = true;
                    resyncGain = 0f;
                }
            }
            else if (_resyncPhase == ResyncPhase.FadingIn)
            {
                resyncGain = 1.0f - (_resyncFramesRemaining / (float)_resyncFadeFrames);
                _resyncFramesRemaining--;
                if (_resyncFramesRemaining <= 0)
                {
                    _resyncPhase = ResyncPhase.None;
                }
            }

            float totalGain = _currentGain * resyncGain;
            int idx = f * 2;
            dst[idx] = SoftLimit(dst[idx] * totalGain);
            dst[idx + 1] = SoftLimit(dst[idx + 1] * totalGain);
        }
    }

    private void ReadResampled(Span<float> dst, double step)
    {
        if (!RingBuffer.TryPeekCursor(out long readPos, out long writePos))
        {
            dst.Clear();
            return;
        }

        bool underran = false;
        if (!_hasResamplerFrames)
        {
            if (!RingBuffer.TryReadFrameLocal(ref readPos, writePos, out _currL, out _currR) ||
                !RingBuffer.TryReadFrameLocal(ref readPos, writePos, out _nextL, out _nextR))
            {
                dst.Clear();
                RingBuffer.CommitReadCursor(readPos, hadUnderrun: true);
                return;
            }
            _hasResamplerFrames = true;
        }

        int frames = dst.Length / 2;
        for (int f = 0; f < frames; f++)
        {
            float t = (float)_frac;
            int idx = f * 2;
            dst[idx] = _currL + (_nextL - _currL) * t;
            dst[idx + 1] = _currR + (_nextR - _currR) * t;

            _frac += step;
            while (_frac >= 1.0)
            {
                _frac -= 1.0;
                _currL = _nextL;
                _currR = _nextR;
                if (!RingBuffer.TryReadFrameLocal(ref readPos, writePos, out _nextL, out _nextR))
                {
                    underran = true;
                    _nextL = 0f;
                    _nextR = 0f;
                }
            }
        }

        RingBuffer.CommitReadCursor(readPos, underran);
    }

    public static float SoftLimit(float sample)
    {
        float abs = MathF.Abs(sample);
        if (abs <= LimiterThreshold)
            return sample;

        float excess = abs - LimiterThreshold;
        float limited = LimiterThreshold + LimiterHeadroom * MathF.Tanh(excess / LimiterHeadroom);
        return MathF.CopySign(limited, sample);
    }
}