namespace Zyro.Core.Audio;

/// <summary>
/// Generates crisp, short calibration clicks (3 ms windowed 1.8 kHz pulse every 500 ms)
/// so the user can align both earbuds by ear and measure exact offset in Audacity.
/// </summary>
public sealed class CalibrationClickGenerator
{
    private readonly int _sampleRate;
    private readonly int _periodFrames;
    private readonly int _clickFrames;
    private long _frameIndex;

    private const double ClickFrequencyHz = 1800.0;
    private const float Amplitude = 0.55f;

    public CalibrationClickGenerator(int sampleRate, int periodMs = 500, double clickDurationMs = 3.0)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRate, 0);
        _sampleRate = sampleRate;
        _periodFrames = Math.Max(1, (int)(sampleRate * (periodMs / 1000.0)));
        _clickFrames = Math.Max(4, (int)(sampleRate * (clickDurationMs / 1000.0)));
    }

    public void Reset() => _frameIndex = 0;

    public void Generate(Span<float> interleavedStereo)
    {
        int frames = interleavedStereo.Length / 2;
        for (int f = 0; f < frames; f++)
        {
            int posInPeriod = (int)(_frameIndex % _periodFrames);
            float sample = 0f;

            if (posInPeriod < _clickFrames)
            {
                // Hann window prevents DC thump while preserving a razor-sharp transient
                double env = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * posInPeriod / (_clickFrames - 1)));
                double phase = 2.0 * Math.PI * ClickFrequencyHz * posInPeriod / _sampleRate;
                sample = (float)(Math.Sin(phase) * env * Amplitude);
            }

            int idx = f * 2;
            interleavedStereo[idx] = sample;
            interleavedStereo[idx + 1] = sample;
            _frameIndex++;
        }
    }
}