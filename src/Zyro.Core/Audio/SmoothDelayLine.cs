namespace Zyro.Core.Audio;

/// <summary>
/// Preallocated stereo delay line (0 to 500 ms) with glitch-free 20 ms dual-tap crossfading.
/// Always records incoming audio even at 0 ms so increasing delay never introduces a silence gap.
/// Zero allocations and zero locks on the audio thread.
/// </summary>
public sealed class SmoothDelayLine
{
    public const int MaxDelayMs = 500;

    private readonly float[] _buffer;
    private readonly int _frameCapacity;
    private readonly int _frameMask;
    private readonly int _sampleRate;
    private readonly int _maxDelayFrames;
    private readonly int _crossfadeFrames;

    private int _writeFrame;
    private int _activeDelayFrames;
    private int _requestedDelayFrames;

    private int _fromDelayFrames;
    private int _toDelayFrames;
    private int _crossfadeRemaining;

    public int SampleRate => _sampleRate;
    public int DelayMs => (int)Math.Round(Volatile.Read(ref _requestedDelayFrames) * 1000.0 / _sampleRate);
    public int ActiveDelayFrames => _activeDelayFrames;

    public SmoothDelayLine(int sampleRate, int crossfadeMs = 20)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRate, 0);

        _sampleRate = sampleRate;
        _maxDelayFrames = (int)Math.Ceiling(sampleRate * (MaxDelayMs / 1000.0));
        _crossfadeFrames = Math.Max(1, (int)(sampleRate * (crossfadeMs / 1000.0)));

        _frameCapacity = NextPowerOfTwo(_maxDelayFrames + 1024);
        _frameMask = _frameCapacity - 1;
        _buffer = new float[_frameCapacity * 2]; // Interleaved stereo
    }

    public void SetDelayMs(int delayMs)
    {
        int clampedMs = Math.Clamp(delayMs, 0, MaxDelayMs);
        int targetFrames = (int)Math.Round(_sampleRate * (clampedMs / 1000.0));
        Volatile.Write(ref _requestedDelayFrames, Math.Clamp(targetFrames, 0, _maxDelayFrames));
    }

    public void Reset()
    {
        Array.Clear(_buffer);
        _writeFrame = 0;
        _crossfadeRemaining = 0;
        _activeDelayFrames = Volatile.Read(ref _requestedDelayFrames);
    }

    public void ProcessInPlace(Span<float> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        int requested = Volatile.Read(ref _requestedDelayFrames);

        for (int f = 0; f < frames; f++)
        {
            int idx = f * 2;
            float inL = interleavedStereo[idx];
            float inR = interleavedStereo[idx + 1];

            int wIdx = _writeFrame * 2;
            _buffer[wIdx] = inL;
            _buffer[wIdx + 1] = inR;

            if (_crossfadeRemaining == 0 && requested != _activeDelayFrames)
            {
                _fromDelayFrames = _activeDelayFrames;
                _toDelayFrames = requested;
                _crossfadeRemaining = _crossfadeFrames;
            }

            float outL, outR;
            if (_crossfadeRemaining > 0)
            {
                int fromPos = (_writeFrame - _fromDelayFrames) & _frameMask;
                int toPos = (_writeFrame - _toDelayFrames) & _frameMask;

                float t = 1f - (_crossfadeRemaining / (float)_crossfadeFrames);
                float fromGain = 1f - t;
                float toGain = t;

                outL = _buffer[fromPos * 2] * fromGain + _buffer[toPos * 2] * toGain;
                outR = _buffer[fromPos * 2 + 1] * fromGain + _buffer[toPos * 2 + 1] * toGain;

                _crossfadeRemaining--;
                if (_crossfadeRemaining == 0)
                {
                    _activeDelayFrames = _toDelayFrames;
                }
            }
            else
            {
                int readPos = (_writeFrame - _activeDelayFrames) & _frameMask;
                outL = _buffer[readPos * 2];
                outR = _buffer[readPos * 2 + 1];
            }

            interleavedStereo[idx] = outL;
            interleavedStereo[idx + 1] = outR;

            _writeFrame = (_writeFrame + 1) & _frameMask;
        }
    }

    private static int NextPowerOfTwo(int value)
    {
        int v = 1;
        while (v < value) v <<= 1;
        return v;
    }
}