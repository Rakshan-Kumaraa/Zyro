namespace Zyro.Core.Audio;

/// <summary>
/// Lock-free SPSC ring buffer for interleaved 32-bit float stereo samples.
/// Safe for one writer thread (capture/generator) and one reader thread (WASAPI render).
/// </summary>
public sealed class AudioRingBuffer
{
    private readonly float[] _buffer;
    private readonly int _capacity;
    private readonly int _mask;
    private readonly int _prefillSamples;

    private long _writePos;
    private long _readPos;
    private int _primed;

    private long _underrunCount;
    private long _overrunCount;

    public int SampleRate { get; }
    public int Channels { get; }
    public int TargetPrefillSamples => _prefillSamples;
    public double TargetPrefillMs => _prefillSamples / (double)(SampleRate * Channels) * 1000.0;

    public long UnderrunCount => Interlocked.Read(ref _underrunCount);
    public long OverrunCount => Interlocked.Read(ref _overrunCount);
    public bool IsPrimed => Volatile.Read(ref _primed) != 0;

    public int BufferedSamples
    {
        get
        {
            long diff = Volatile.Read(ref _writePos) - Volatile.Read(ref _readPos);
            return diff <= 0 ? 0 : (int)Math.Min(diff, _capacity);
        }
    }

    public double BufferedMilliseconds =>
        BufferedSamples / (double)(SampleRate * Channels) * 1000.0;

    public AudioRingBuffer(int sampleRate, int channels = 2, int capacityMs = 1000, int prefillMs = 100)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(sampleRate, 0);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(channels, 0);

        SampleRate = sampleRate;
        Channels = channels;

        int minSamples = (int)Math.Ceiling(sampleRate * channels * (capacityMs / 1000.0));
        _capacity = NextPowerOfTwo(Math.Max(minSamples, 4096));
        _mask = _capacity - 1;
        _buffer = new float[_capacity];

        int prefill = (int)(sampleRate * channels * (prefillMs / 1000.0));
        _prefillSamples = Math.Clamp(prefill & ~1, 2, _capacity / 2);
    }

    public void Reset()
    {
        Volatile.Write(ref _primed, 0);
        Volatile.Write(ref _readPos, 0);
        Volatile.Write(ref _writePos, 0);
        Interlocked.Exchange(ref _underrunCount, 0);
        Interlocked.Exchange(ref _overrunCount, 0);
        Array.Clear(_buffer);
    }

    /// <summary>
    /// Snaps the read cursor back to the target prefill distance behind the write cursor.
    /// Must be called from the reader thread only (during a fade-out trough or before playback).
    /// </summary>
    public void ResyncToTarget()
    {
        long writePos = Volatile.Read(ref _writePos);
        long targetRead = Math.Max(0L, writePos - _prefillSamples) & ~1L;
        Volatile.Write(ref _readPos, targetRead);
        Volatile.Write(ref _primed, (writePos - targetRead) >= _prefillSamples ? 1 : 0);
    }

    public int Write(ReadOnlySpan<float> samples)
    {
        int incoming = samples.Length & ~1;
        if (incoming == 0) return 0;

        long writePos = _writePos;
        long readPos = Volatile.Read(ref _readPos);
        long free = _capacity - (writePos - readPos);

        int toWrite = incoming;
        if (toWrite > free)
        {
            Interlocked.Increment(ref _overrunCount);
            toWrite = (int)(free & ~1L);
            if (toWrite <= 0) return 0;
        }

        int startIdx = (int)(writePos & _mask);
        int firstPart = Math.Min(toWrite, _capacity - startIdx);
        samples[..firstPart].CopyTo(_buffer.AsSpan(startIdx, firstPart));

        int remaining = toWrite - firstPart;
        if (remaining > 0)
        {
            samples.Slice(firstPart, remaining).CopyTo(_buffer.AsSpan(0, remaining));
        }

        long newWritePos = writePos + toWrite;
        Volatile.Write(ref _writePos, newWritePos);

        if (Volatile.Read(ref _primed) == 0 && (newWritePos - readPos) >= _prefillSamples)
        {
            Volatile.Write(ref _primed, 1);
        }

        return toWrite;
    }

    public int WriteSilence(int sampleCount)
    {
        int incoming = sampleCount & ~1;
        if (incoming == 0) return 0;

        long writePos = _writePos;
        long readPos = Volatile.Read(ref _readPos);
        long free = _capacity - (writePos - readPos);

        int toWrite = incoming;
        if (toWrite > free)
        {
            Interlocked.Increment(ref _overrunCount);
            toWrite = (int)(free & ~1L);
            if (toWrite <= 0) return 0;
        }

        int startIdx = (int)(writePos & _mask);
        int firstPart = Math.Min(toWrite, _capacity - startIdx);
        _buffer.AsSpan(startIdx, firstPart).Clear();

        int remaining = toWrite - firstPart;
        if (remaining > 0)
        {
            _buffer.AsSpan(0, remaining).Clear();
        }

        long newWritePos = writePos + toWrite;
        Volatile.Write(ref _writePos, newWritePos);

        if (Volatile.Read(ref _primed) == 0 && (newWritePos - readPos) >= _prefillSamples)
        {
            Volatile.Write(ref _primed, 1);
        }

        return toWrite;
    }

    public void ReadDirectOrSilence(Span<float> destination)
    {
        int needed = destination.Length & ~1;
        if (needed == 0) return;

        if (Volatile.Read(ref _primed) == 0)
        {
            destination.Clear();
            return;
        }

        long readPos = _readPos;
        long writePos = Volatile.Read(ref _writePos);
        long available = (writePos - readPos) & ~1L;

        int toRead = (int)Math.Min(needed, available);
        if (toRead > 0)
        {
            int startIdx = (int)(readPos & _mask);
            int firstPart = Math.Min(toRead, _capacity - startIdx);
            _buffer.AsSpan(startIdx, firstPart).CopyTo(destination[..firstPart]);

            int remaining = toRead - firstPart;
            if (remaining > 0)
            {
                _buffer.AsSpan(0, remaining).CopyTo(destination.Slice(firstPart, remaining));
            }

            Volatile.Write(ref _readPos, readPos + toRead);
        }

        if (toRead < needed)
        {
            destination[toRead..].Clear();
            Interlocked.Increment(ref _underrunCount);
        }
    }

    public bool TryPeekCursor(out long readPos, out long writePos)
    {
        readPos = _readPos;
        writePos = Volatile.Read(ref _writePos);
        return Volatile.Read(ref _primed) != 0;
    }

    public bool TryReadFrameLocal(ref long readPos, long writePos, out float left, out float right)
    {
        if (writePos - readPos < 2)
        {
            left = 0f;
            right = 0f;
            return false;
        }

        int idx = (int)(readPos & _mask);
        left = _buffer[idx];
        right = _buffer[(idx + 1) & _mask];
        readPos += 2;
        return true;
    }

    public void CommitReadCursor(long newReadPos, bool hadUnderrun)
    {
        Volatile.Write(ref _readPos, newReadPos);
        if (hadUnderrun)
        {
            Interlocked.Increment(ref _underrunCount);
        }
    }

    private static int NextPowerOfTwo(int value)
    {
        int v = 1;
        while (v < value) v <<= 1;
        return v;
    }
}