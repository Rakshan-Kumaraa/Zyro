using System.Text.Json;
using System.Text.Json.Serialization;

namespace Zyro.Core.Settings;

public enum PreferredEngineMode
{
    Instant,
    CompatibilityVbCable
}

public enum AppThemePreference
{
    System,
    Dark,
    Light
}

public sealed class DevicePairProfile
{
    public string Device1Id { get; set; } = string.Empty;
    public string Device1Name { get; set; } = string.Empty;
    public int Device1DelayMs { get; set; }
    public float Device1Volume { get; set; } = 1.0f;
    public bool Device1Muted { get; set; }

    public string Device2Id { get; set; } = string.Empty;
    public string Device2Name { get; set; } = string.Empty;
    public int Device2DelayMs { get; set; }
    public float Device2Volume { get; set; } = 1.0f;
    public bool Device2Muted { get; set; }

    public DateTimeOffset LastUsedUtc { get; set; } = DateTimeOffset.UtcNow;
}

public sealed record ResolvedPairSettings(
    int DelayAMs,
    float VolumeA,
    bool MuteA,
    int DelayBMs,
    float VolumeB,
    bool MuteB);

public sealed class ZyroSettings
{
    public int SchemaVersion { get; set; } = 1;
    public PreferredEngineMode PreferredMode { get; set; } = PreferredEngineMode.Instant;
    public AppThemePreference Theme { get; set; } = AppThemePreference.Dark;
    public int BufferMs { get; set; } = 100;
    public bool MinimizeToTray { get; set; } = true;
    public bool HasSeenTrayHint { get; set; }
    public bool HasCompletedOnboarding { get; set; }
    public string? LastDeviceAId { get; set; }
    public string? LastDeviceBId { get; set; }
    public Dictionary<string, DevicePairProfile> Pairs { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public static string BuildCanonicalPairKey(string idA, string idB)
    {
        return string.Compare(idA, idB, StringComparison.OrdinalIgnoreCase) <= 0
            ? $"{idA}||{idB}"
            : $"{idB}||{idA}";
    }

    public ResolvedPairSettings GetPairSettings(string deviceAId, string deviceBId)
    {
        string key = BuildCanonicalPairKey(deviceAId, deviceBId);
        if (!Pairs.TryGetValue(key, out DevicePairProfile? profile))
        {
            return new ResolvedPairSettings(0, 1.0f, false, 0, 1.0f, false);
        }

        bool aIsFirst = string.Equals(profile.Device1Id, deviceAId, StringComparison.OrdinalIgnoreCase);
        return aIsFirst
            ? new ResolvedPairSettings(
                Math.Clamp(profile.Device1DelayMs, 0, 500),
                Math.Clamp(profile.Device1Volume, 0f, 1f),
                profile.Device1Muted,
                Math.Clamp(profile.Device2DelayMs, 0, 500),
                Math.Clamp(profile.Device2Volume, 0f, 1f),
                profile.Device2Muted)
            : new ResolvedPairSettings(
                Math.Clamp(profile.Device2DelayMs, 0, 500),
                Math.Clamp(profile.Device2Volume, 0f, 1f),
                profile.Device2Muted,
                Math.Clamp(profile.Device1DelayMs, 0, 500),
                Math.Clamp(profile.Device1Volume, 0f, 1f),
                profile.Device1Muted);
    }

    public void SavePairSettings(
        string deviceAId, string deviceAName, int delayAMs, float volumeA, bool muteA,
        string deviceBId, string deviceBName, int delayBMs, float volumeB, bool muteB)
    {
        string key = BuildCanonicalPairKey(deviceAId, deviceBId);
        bool aIsFirst = string.Compare(deviceAId, deviceBId, StringComparison.OrdinalIgnoreCase) <= 0;

        Pairs[key] = aIsFirst
            ? new DevicePairProfile
            {
                Device1Id = deviceAId,
                Device1Name = deviceAName,
                Device1DelayMs = Math.Clamp(delayAMs, 0, 500),
                Device1Volume = Math.Clamp(volumeA, 0f, 1f),
                Device1Muted = muteA,
                Device2Id = deviceBId,
                Device2Name = deviceBName,
                Device2DelayMs = Math.Clamp(delayBMs, 0, 500),
                Device2Volume = Math.Clamp(volumeB, 0f, 1f),
                Device2Muted = muteB,
                LastUsedUtc = DateTimeOffset.UtcNow
            }
            : new DevicePairProfile
            {
                Device1Id = deviceBId,
                Device1Name = deviceBName,
                Device1DelayMs = Math.Clamp(delayBMs, 0, 500),
                Device1Volume = Math.Clamp(volumeB, 0f, 1f),
                Device1Muted = muteB,
                Device2Id = deviceAId,
                Device2Name = deviceAName,
                Device2DelayMs = Math.Clamp(delayAMs, 0, 500),
                Device2Volume = Math.Clamp(volumeA, 0f, 1f),
                Device2Muted = muteA,
                LastUsedUtc = DateTimeOffset.UtcNow
            };

        LastDeviceAId = deviceAId;
        LastDeviceBId = deviceBId;
    }

    public void Normalize()
    {
        BufferMs = Math.Clamp(BufferMs, 40, 250);
        Pairs ??= new Dictionary<string, DevicePairProfile>(StringComparer.OrdinalIgnoreCase);
    }
}

public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    public string FilePath { get; }
    public bool WasRecoveredFromCorruption { get; private set; }
    public string? BackupPath { get; private set; }

    public SettingsStore(string? customFilePath = null)
    {
        if (!string.IsNullOrWhiteSpace(customFilePath))
        {
            FilePath = customFilePath;
        }
        else
        {
            string appData = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Zyro");
            FilePath = Path.Combine(appData, "settings.json");
        }
    }

    public ZyroSettings Load()
    {
        WasRecoveredFromCorruption = false;
        BackupPath = null;

        if (!File.Exists(FilePath))
        {
            return new ZyroSettings();
        }

        try
        {
            string json = File.ReadAllText(FilePath);
            ZyroSettings? loaded = JsonSerializer.Deserialize<ZyroSettings>(json, JsonOptions);
            if (loaded is null)
            {
                throw new JsonException("Settings JSON deserialized to null.");
            }

            loaded.Normalize();
            return loaded;
        }
        catch (Exception)
        {
            // Back up corrupted settings file and return clean defaults
            WasRecoveredFromCorruption = true;
            try
            {
                string stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                BackupPath = $"{FilePath}.corrupt-{stamp}.bak";
                File.Move(FilePath, BackupPath, overwrite: true);
            }
            catch
            {
                // Ignore backup failure if file is locked
            }

            return new ZyroSettings();
        }
    }

    public void Save(ZyroSettings settings)
    {
        settings.Normalize();

        string? dir = Path.GetDirectoryName(FilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = $"{FilePath}.tmp";
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(tempPath, json);
        File.Move(tempPath, FilePath, overwrite: true);
    }
}