namespace Zyro.Core.Audio;

public readonly record struct DriftUpdateResult(
    double Ratio,
    double DriftPpm,
    double SmoothedFillMs,
    double ErrorMs,
    bool NeedsHardResync);

/// <summary>
/// Proportional-Integral (PI) clock drift controller for one independent Bluetooth audio clock.
/// Smoothly tracks averaged buffer fill and nudges the resampler ratio within +/- 0.1% (1000 ppm)
/// so two devices stay aligned over a 3-hour movie without ever dropping or duplicating blocks.
/// </summary>
public sealed class DriftController
{
    public const double DefaultMaxAdjustment = 0.001; // +/- 0.1% (1000 ppm)

    private readonly double _maxAdjustment;
    private readonly double _hardResyncThresholdMs;
    private readonly double _emaTauSeconds;
    private readonly double _kp;
    private readonly double _ki;

    private bool _initialized;
    private double _smoothedFillMs;
    private double _integral;
    private double _largeErrorDurationSec;

    public double TargetBufferMs { get; }
    public double CurrentRatio { get; private set; } = 1.0;
    public double DriftPpm => (CurrentRatio - 1.0) * 1_000_000.0;
    public double SmoothedFillMs => _smoothedFillMs;

    public DriftController(
        double targetBufferMs = 100.0,
        double maxAdjustment = DefaultMaxAdjustment,
        double hardResyncThresholdMs = 55.0,
        double emaTauSeconds = 2.0,
        double kp = 0.00006,
        double ki = 0.0000012)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(targetBufferMs, 0);
        TargetBufferMs = targetBufferMs;
        _maxAdjustment = Math.Clamp(maxAdjustment, 0.0001, 0.005);
        _hardResyncThresholdMs = Math.Max(25.0, hardResyncThresholdMs);
        _emaTauSeconds = Math.Max(0.2, emaTauSeconds);
        _kp = kp;
        _ki = ki;
    }

    public void Reset()
    {
        _initialized = false;
        _smoothedFillMs = TargetBufferMs;
        _integral = 0.0;
        _largeErrorDurationSec = 0.0;
        CurrentRatio = 1.0;
    }

    /// <summary>
    /// Updates the drift ratio based on current buffer fill.
    /// Pass isAudioFlowing = false during silence/pause so the integrator never winds up.
    /// </summary>
    public DriftUpdateResult Update(double currentBufferMs, double deltaSeconds, bool isAudioFlowing)
    {
        if (!isAudioFlowing || deltaSeconds <= 0.0)
        {
            _largeErrorDurationSec = 0.0;
            return new DriftUpdateResult(CurrentRatio, DriftPpm, _smoothedFillMs, _smoothedFillMs - TargetBufferMs, false);
        }

        if (!_initialized)
        {
            _smoothedFillMs = currentBufferMs;
            _initialized = true;
        }
        else
        {
            double alpha = 1.0 - Math.Exp(-deltaSeconds / _emaTauSeconds);
            _smoothedFillMs += alpha * (currentBufferMs - _smoothedFillMs);
        }

        double errorMs = _smoothedFillMs - TargetBufferMs;

        // Only trigger an emergency resync fade if a large error persists (> 0.6s)
        if (Math.Abs(errorMs) >= _hardResyncThresholdMs)
        {
            _largeErrorDurationSec += deltaSeconds;
            if (_largeErrorDurationSec >= 0.6)
            {
                _largeErrorDurationSec = 0.0;
                _smoothedFillMs = TargetBufferMs;
                return new DriftUpdateResult(CurrentRatio, DriftPpm, _smoothedFillMs, errorMs, NeedsHardResync: true);
            }
        }
        else
        {
            _largeErrorDurationSec = 0.0;
        }

        // Tiny deadband (+/- 0.35 ms) avoids unnecessary micro-jitter once locked
        double effectiveError = Math.Abs(errorMs) < 0.35 ? 0.0 : errorMs;

        double proportional = _kp * effectiveError;
        double candidateIntegral = Math.Clamp(_integral + (_ki * effectiveError * deltaSeconds), -_maxAdjustment, _maxAdjustment);
        double unclampedAdj = proportional + candidateIntegral;

        // Anti-windup: only commit integral update if not saturating further in the same direction
        if (Math.Abs(unclampedAdj) <= _maxAdjustment || Math.Sign(effectiveError) != Math.Sign(unclampedAdj))
        {
            _integral = candidateIntegral;
        }

        double adjustment = Math.Clamp(proportional + _integral, -_maxAdjustment, _maxAdjustment);
        CurrentRatio = 1.0 + adjustment;

        return new DriftUpdateResult(CurrentRatio, DriftPpm, _smoothedFillMs, errorMs, NeedsHardResync: false);
    }
}