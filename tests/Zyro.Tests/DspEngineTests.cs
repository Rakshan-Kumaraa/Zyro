using Zyro.Core.Audio;

namespace Zyro.Tests;

public class DspEngineTests
{
    [Fact]
    public void RingBuffer_HandlesWraparoundWithoutCorruption()
    {
        var ring = new AudioRingBuffer(sampleRate: 48000, channels: 2, capacityMs: 50, prefillMs: 10);

        // Push and pull 300 ms total across a ~50 ms buffer to force multiple wraparounds
        const int chunkSamples = 480 * 2; // 10 ms stereo
        var writeBuf = new float[chunkSamples];
        var readBuf = new float[chunkSamples];

        int writeCounter = 0;
        int readCounter = 0;

        for (int block = 0; block < 30; block++)
        {
            for (int i = 0; i < chunkSamples; i++)
                writeBuf[i] = ++writeCounter;

            Assert.Equal(chunkSamples, ring.Write(writeBuf));

            if (block >= 1) // After prefill is met
            {
                ring.ReadDirectOrSilence(readBuf);
                for (int i = 0; i < chunkSamples; i++)
                {
                    Assert.Equal(++readCounter, readBuf[i]);
                }
            }
        }

        Assert.Equal(0, ring.UnderrunCount);
        Assert.Equal(0, ring.OverrunCount);
    }

    [Fact]
    public void SmoothDelayLine_DelaysImpulseByExactFrameCount()
    {
        const int sampleRate = 1000; // 1 frame = 1 ms for simple verification
        var delay = new SmoothDelayLine(sampleRate, crossfadeMs: 5);
        delay.SetDelayMs(50);
        delay.Reset(); // Snap immediately to 50 ms for exact impulse measurement

        var buffer = new float[200 * 2];
        buffer[0] = 1.0f; // Left impulse at frame 0
        buffer[1] = -1.0f; // Right impulse at frame 0

        delay.ProcessInPlace(buffer);

        for (int f = 0; f < 200; f++)
        {
            float expectedL = f == 50 ? 1.0f : 0f;
            float expectedR = f == 50 ? -1.0f : 0f;
            Assert.Equal(expectedL, buffer[f * 2], precision: 5);
            Assert.Equal(expectedR, buffer[f * 2 + 1], precision: 5);
        }
    }

    [Fact]
    public void SmoothDelayLine_CrossfadeProducesNoHardDiscontinuity()
    {
        var delay = new SmoothDelayLine(sampleRate: 48000, crossfadeMs: 20);
        var block = new float[4800 * 2]; // 100 ms

        // Prime with constant 0.5 DC signal so any abrupt drop to 0 would show as a click
        Array.Fill(block, 0.5f);
        delay.ProcessInPlace(block);

        // Jump delay from 0 ms to 50 ms mid-stream
        delay.SetDelayMs(50);
        Array.Fill(block, 0.5f);
        delay.ProcessInPlace(block);

        // Every sample during crossfade must stay smoothly at 0.5 (no zero-drop click)
        foreach (float sample in block)
        {
            Assert.InRange(sample, 0.499f, 0.501f);
        }
    }

    [Fact]
    public void OutputChannelDsp_SoftLimiterPreventsClipping()
    {
        var dsp = new OutputChannelDsp(inputSampleRate: 48000, outputSampleRate: 48000, prefillMs: 10);

        // Feed hot +5.0f signal (way above 1.0 full scale)
        var hotInput = new float[4800 * 2];
        Array.Fill(hotInput, 5.0f);
        dsp.RingBuffer.Write(hotInput);

        var output = new float[2400 * 2];
        dsp.Process(output);

        foreach (float sample in output)
        {
            Assert.InRange(sample, -1.0f, 1.0f);
        }

        // Normal signals below 0.90 threshold must pass completely untouched
        Assert.Equal(0.5f, OutputChannelDsp.SoftLimit(0.5f), precision: 6);
        Assert.Equal(-0.85f, OutputChannelDsp.SoftLimit(-0.85f), precision: 6);
    }

    [Fact]
    public void OutputChannelDsp_VolumeAndMuteWorkSmoothly()
    {
        var dsp = new OutputChannelDsp(inputSampleRate: 48000, outputSampleRate: 48000, prefillMs: 10);

        var input = new float[4800 * 2];
        Array.Fill(input, 0.8f);
        dsp.RingBuffer.Write(input);

        // Mute and process 50 ms (ramp finishes after 10 ms)
        dsp.SetMuted(true);
        var output = new float[2400 * 2];
        dsp.Process(output);

        // Tail of buffer must be completely silent
        for (int i = output.Length - 200; i < output.Length; i++)
        {
            Assert.Equal(0f, output[i], precision: 6);
        }

        // Unmute at 50% volume (perceptual curve 0.5^2 = 0.25 -> 0.8 * 0.25 = 0.20)
        dsp.SetMuted(false);
        dsp.SetVolume(0.5f);
        dsp.Process(output);

        Assert.Equal(0.20f, output[^1], precision: 3);
    }

    [Fact]
    public void OutputChannelDsp_Resamples48kTo44_1kWithoutUnderruns()
    {
        var dsp = new OutputChannelDsp(inputSampleRate: 48000, outputSampleRate: 44100, prefillMs: 50);

        // Push 200 ms at 48 kHz
        var input = new float[9600 * 2];
        for (int f = 0; f < 9600; f++)
        {
            float s = MathF.Sin(2f * MathF.PI * 440f * f / 48000f) * 0.5f;
            input[f * 2] = s;
            input[f * 2 + 1] = s;
        }
        dsp.RingBuffer.Write(input);

        // Pull 100 ms at 44.1 kHz
        var output = new float[4410 * 2];
        dsp.Process(output);

        Assert.Equal(0, dsp.RingBuffer.UnderrunCount);
        Assert.Contains(output, s => MathF.Abs(s) > 0.4f);
    }
}