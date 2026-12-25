using Zyro.Core.Audio;
using Zyro.Core.Settings;
using Zyro.Core.State;

namespace Zyro.Tests;

public class StabilityTests
{
    [Theory]
    [InlineData(+80.0)]  // Output clock 80 ppm faster than capture
    [InlineData(-120.0)] // Output clock 120 ppm slower than capture
    public void DriftController_ConvergesAndStaysWithinLimitForSimulatedClockError(double clockOffsetPpm)
    {
        const double targetMs = 100.0;
        const double dt = 0.1; // 100 ms supervisor tick
        var controller = new DriftController(targetBufferMs: targetMs, maxAdjustment: 0.001);

        double simulatedBufferMs = targetMs;
        double trueOutputRateMultiplier = 1.0 + (clockOffsetPpm / 1_000_000.0);

        // Simulate 5 minutes (300 seconds) of continuous playback
        for (int step = 0; step < 3000; step++)
        {
            DriftUpdateResult res = controller.Update(simulatedBufferMs, dt, isAudioFlowing: true);

            // Never exceeds +/- 0.1% and never triggers emergency resync for routine drift
            Assert.InRange(res.Ratio, 0.999, 1.001);
            Assert.False(res.NeedsHardResync);

            // Buffer fill evolves according to (capture rate - output rate * ratio)
            double netRateError = 1.0 - (trueOutputRateMultiplier * res.Ratio);
            simulatedBufferMs += netRateError * dt * 1000.0;
        }

        // After convergence, buffer stays tightly locked within +/- 2 ms of target
        Assert.InRange(simulatedBufferMs, targetMs - 2.0, targetMs + 2.0);
        // Estimated drift matches the inverse of the hardware clock error
        Assert.InRange(controller.DriftPpm, -clockOffsetPpm - 15.0, -clockOffsetPpm + 15.0);
    }

    [Fact]
    public void DriftController_TriggersHardResyncOnlyAfterSustainedLargeError()
    {
        var controller = new DriftController(targetBufferMs: 100.0, hardResyncThresholdMs: 55.0);

        // Brief jitter (20 ms off) must NEVER trigger a hard resync
        for (int i = 0; i < 50; i++)
        {
            Assert.False(controller.Update(120.0, 0.1, isAudioFlowing: true).NeedsHardResync);
        }

        // Large sustained jump (e.g., 220 ms fill -> +120 ms error) triggers hard resync cleanly
        bool triggered = false;
        for (int i = 0; i < 40; i++)
        {
            if (controller.Update(220.0, 0.1, isAudioFlowing: true).NeedsHardResync)
            {
                triggered = true;
                break;
            }
        }

        Assert.True(triggered);
    }

    [Fact]
    public void OutputChannelDsp_SmoothResyncFadesAndSnapsBufferToTarget()
    {
        var dsp = new OutputChannelDsp(inputSampleRate: 48000, outputSampleRate: 48000, prefillMs: 100);

        // Overfill buffer to 300 ms
        var input = new float[14400 * 2];
        Array.Fill(input, 0.5f);
        dsp.RingBuffer.Write(input);
        Assert.True(dsp.RingBuffer.BufferedMilliseconds > 290.0);

        dsp.RequestSmoothResync();

        // Process 30 ms total (10 ms fade-out + snap + 10 ms fade-in + steady state)
        var block = new float[480 * 2]; // 10 ms
        dsp.Process(block);
        dsp.Process(block);
        dsp.Process(block);

        Assert.Equal(1, dsp.RingBuffer.BufferedMilliseconds > 150.0 ? 0 : 1);
        Assert.Equal(1, dsp.ResyncCount);
        Assert.InRange(dsp.RingBuffer.BufferedMilliseconds, 75.0, 115.0);
    }

    [Fact]
    public void PipelineStateMachine_HandlesDegradedReconnectAndSleepTransitions()
    {
        var sm = new PipelineStateMachine();

        Assert.Equal(PipelineState.Stopped, sm.Current.State);

        sm.BeginStarting("Aavante Bar 610", "moto buds+");
        Assert.Equal(PipelineState.Starting, sm.Current.State);

        sm.MarkRunning();
        Assert.Equal(PipelineState.Running, sm.Current.State);

        // One device drops -> Degraded while the other keeps playing
        PipelineStatus degraded = sm.UpdateChannelState(isChannelA: false, ChannelConnectionState.Reconnecting);
        Assert.Equal(PipelineState.Degraded, degraded.State);
        Assert.Contains("moto buds+", degraded.Message);
        Assert.Contains("Aavante Bar 610", degraded.Message);

        // Dropped device returns -> back to Running
        PipelineStatus recovered = sm.UpdateChannelState(isChannelA: false, ChannelConnectionState.Connected);
        Assert.Equal(PipelineState.Running, recovered.State);

        // Sleep and resume
        Assert.Equal(PipelineState.RecoveringFromSleep, sm.MarkSuspending().State);
        Assert.Equal(PipelineState.RecoveringFromSleep, sm.MarkResuming().State);
        Assert.Equal(PipelineState.Running, sm.MarkRunning().State);
    }

    [Fact]
    public void SettingsStore_SavesOrderIndependentPairsAndRecoversFromCorruption()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "zyro-tests-" + Guid.NewGuid().ToString("N"));
        string filePath = Path.Combine(tempDir, "settings.json");

        try
        {
            var store = new SettingsStore(filePath);
            var settings = new ZyroSettings { BufferMs = 120, Theme = AppThemePreference.Light };
            settings.SavePairSettings(
                "id-aavante", "Aavante Bar 610", 35, 0.8f, false,
                "id-moto", "moto buds+", 0, 0.65f, true);
            store.Save(settings);

            // Reload and look up with A and B swapped -> must still match each device's exact settings!
            ZyroSettings loaded = store.Load();
            Assert.False(store.WasRecoveredFromCorruption);
            Assert.Equal(120, loaded.BufferMs);
            Assert.Equal(AppThemePreference.Light, loaded.Theme);

            ResolvedPairSettings swapped = loaded.GetPairSettings("id-moto", "id-aavante");
            Assert.Equal(0, swapped.DelayAMs);
            Assert.Equal(0.65f, swapped.VolumeA, precision: 3);
            Assert.True(swapped.MuteA);
            Assert.Equal(35, swapped.DelayBMs);
            Assert.Equal(0.8f, swapped.VolumeB, precision: 3);
            Assert.False(swapped.MuteB);

            // Corrupt the file and verify clean recovery + backup
            File.WriteAllText(filePath, "{ broken json !!!");
            ZyroSettings recovered = store.Load();
            Assert.True(store.WasRecoveredFromCorruption);
            Assert.NotNull(store.BackupPath);
            Assert.True(File.Exists(store.BackupPath));
            Assert.Equal(100, recovered.BufferMs);
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }
}