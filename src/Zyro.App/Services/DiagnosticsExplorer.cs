using System.IO;
using System.Reflection;
using System.Text;
using Zyro.Audio;
using Zyro.Core.Audio;

namespace Zyro.App.Services;

public static class DiagnosticsExporter
{
    public static string BuildReport(
        IReadOnlyList<AudioDeviceInfo> activeDevices,
        ZyroEngineSnapshot? snapshot,
        string logDirectory)
    {
        var sb = new StringBuilder();
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.0.0";

        sb.AppendLine("============================================================");
        sb.AppendLine("  ZYRO — OFFLINE DIAGNOSTICS REPORT");
        sb.AppendLine("  (Generated locally. No data is transmitted over the network.)");
        sb.AppendLine("============================================================");
        sb.AppendLine($"Timestamp (UTC) : {DateTime.UtcNow:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"Zyro Version    : {version}");
        sb.AppendLine($"OS Version      : {Environment.OSVersion.VersionString}");
        sb.AppendLine($".NET Runtime    : {Environment.Version}");
        sb.AppendLine($"Architecture    : {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
        sb.AppendLine($"CPU Cores       : {Environment.ProcessorCount}");
        sb.AppendLine();

        sb.AppendLine("--- Active Stereo Render Endpoints ---");
        if (activeDevices.Count == 0)
        {
            sb.AppendLine("  (None detected)");
        }
        else
        {
            foreach (AudioDeviceInfo dev in activeDevices)
            {
                string tags = $"{(dev.IsDefaultRender ? " [DEFAULT]" : "")}{(dev.IsVirtualCable ? " [VB-CABLE]" : "")}";
                sb.AppendLine($"  * {dev.FriendlyName} | {dev.SampleRate} Hz, {dev.Channels} ch{tags}");
                sb.AppendLine($"    Endpoint ID: {dev.Id}");
            }
        }
        sb.AppendLine();

        sb.AppendLine("--- Engine Telemetry Snapshot ---");
        if (snapshot is null)
        {
            sb.AppendLine("  Engine is currently stopped.");
        }
        else
        {
            sb.AppendLine($"  Mode         : {snapshot.Mode}");
            sb.AppendLine($"  State        : {snapshot.Status.State} — {snapshot.Status.Message}");
            sb.AppendLine($"  Elapsed      : {snapshot.Elapsed:hh\\:mm\\:ss}");
            sb.AppendLine($"  Packets      : {snapshot.CapturePackets}");
            sb.AppendLine($"  Channel A    : {snapshot.ChannelA.DeviceName} ({snapshot.ChannelA.OutputSampleRate} Hz)");
            sb.AppendLine($"                 State={snapshot.ChannelA.ConnectionState}, Delay={snapshot.ChannelA.DelayMs}ms, Vol={snapshot.ChannelA.Volume:P0}, Buf={snapshot.ChannelA.BufferMs:F1}ms, Drift={snapshot.ChannelA.DriftPpm:+0.0;-0.0;0.0}ppm, U={snapshot.ChannelA.Underruns}, O={snapshot.ChannelA.Overruns}, Resyncs={snapshot.ChannelA.ResyncCount}");
            sb.AppendLine($"  Channel B    : {snapshot.ChannelB.DeviceName} ({snapshot.ChannelB.OutputSampleRate} Hz)");
            sb.AppendLine($"                 State={snapshot.ChannelB.ConnectionState}, Delay={snapshot.ChannelB.DelayMs}ms, Vol={snapshot.ChannelB.Volume:P0}, Buf={snapshot.ChannelB.BufferMs:F1}ms, Drift={snapshot.ChannelB.DriftPpm:+0.0;-0.0;0.0}ppm, U={snapshot.ChannelB.Underruns}, O={snapshot.ChannelB.Overruns}, Resyncs={snapshot.ChannelB.ResyncCount}");
        }
        sb.AppendLine();

        sb.AppendLine("--- Recent Rolling Logs (Last 120 Lines) ---");
        try
        {
            if (Directory.Exists(logDirectory))
            {
                string? latestLog = Directory.GetFiles(logDirectory, "*.log")
                    .OrderByDescending(File.GetLastWriteTimeUtc)
                    .FirstOrDefault();

                if (latestLog is not null)
                {
                    using var fs = new FileStream(latestLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    using var sr = new StreamReader(fs);
                    string[] lines = sr.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (string line in lines.TakeLast(120))
                    {
                        sb.AppendLine("  " + line);
                    }
                }
                else
                {
                    sb.AppendLine("  (No log files found)");
                }
            }
        }
        catch (Exception ex)
        {
            sb.AppendLine($"  (Could not read log file: {ex.Message})");
        }

        return sb.ToString();
    }
}