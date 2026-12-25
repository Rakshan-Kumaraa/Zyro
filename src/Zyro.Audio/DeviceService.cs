using NAudio.CoreAudioApi;
using Zyro.Core.Audio;

namespace Zyro.Audio;

public sealed class DeviceService : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private MMDeviceNotificationClient? _notifications;

    private static readonly string[] HandsFreeMarkers =
    [
        "hands-free",
        "ag audio",
        "hfp",
        "headset earphone"
    ];

    public event Action<string, bool>? DeviceStateChanged;
    public event Action<string?>? DefaultRenderDeviceChanged;
    public event Action? DevicesChanged;

    public DeviceService()
    {
        _notifications = _enumerator.CreateNotificationClient();

        _notifications.DeviceStateChanged += (_, e) =>
        {
            DeviceStateChanged?.Invoke(e.DeviceId, e.NewState == DeviceState.Active);
            DevicesChanged?.Invoke();
        };

        _notifications.DeviceAdded += (_, e) =>
        {
            DeviceStateChanged?.Invoke(e.DeviceId, true);
            DevicesChanged?.Invoke();
        };

        _notifications.DeviceRemoved += (_, e) =>
        {
            DeviceStateChanged?.Invoke(e.DeviceId, false);
            DevicesChanged?.Invoke();
        };

        _notifications.DefaultDeviceChanged += (_, _) =>
        {
            DefaultRenderDeviceChanged?.Invoke(TryGetDefaultRenderDeviceId());
            DevicesChanged?.Invoke();
        };
    }

    public IReadOnlyList<AudioDeviceInfo> GetActiveStereoRenderDevices()
    {
        string? defaultId = TryGetDefaultRenderDeviceId();
        var results = new List<AudioDeviceInfo>();

        foreach (MMDevice device in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
        {
            using (device)
            {
                string friendly = device.FriendlyName ?? string.Empty;
                string deviceFriendly = device.DeviceFriendlyName ?? string.Empty;

                if (IsHandsFreeEndpoint(friendly) || IsUnsupportedVirtualCableVariant(friendly))
                {
                    continue;
                }

                int sampleRate;
                int channels;
                try
                {
                    using var audioClient = device.CreateAudioClient();
                    var mix = audioClient.MixFormat;
                    sampleRate = mix.SampleRate;
                    channels = mix.Channels;
                }
                catch
                {
                    continue;
                }

                if (channels < 2)
                {
                    continue;
                }

                bool isVbCable = IsVirtualCableName(friendly) || IsVirtualCableName(deviceFriendly);
                if (isVbCable && channels != 2)
                {
                    continue;
                }

                bool isDefault = string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase);

                results.Add(new AudioDeviceInfo(
                    Id: device.ID,
                    FriendlyName: friendly,
                    DeviceFriendlyName: deviceFriendly,
                    SampleRate: sampleRate,
                    Channels: channels,
                    IsVirtualCable: isVbCable,
                    IsDefaultRender: isDefault));
            }
        }

        return results;
    }

    public MMDevice GetDeviceById(string endpointId) =>
        _enumerator.GetDevice(endpointId);

    public MMDevice? TryGetDefaultRenderDevice()
    {
        try
        {
            return _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }

    public string? TryGetDefaultRenderDeviceId()
    {
        using MMDevice? def = TryGetDefaultRenderDevice();
        return def?.ID;
    }

    public static bool IsVirtualCableName(string name) =>
        name.Contains("CABLE Input", StringComparison.OrdinalIgnoreCase) ||
        (name.Contains("VB-Audio Virtual Cable", StringComparison.OrdinalIgnoreCase) &&
         !name.Contains("16ch", StringComparison.OrdinalIgnoreCase)) ||
        (name.Contains("Virtual Audio Cable", StringComparison.OrdinalIgnoreCase) &&
         !name.Contains("16ch", StringComparison.OrdinalIgnoreCase)) ||
        name.StartsWith("Line 1", StringComparison.OrdinalIgnoreCase);
    private static bool IsHandsFreeEndpoint(string friendlyName)
    {
        foreach (string marker in HandsFreeMarkers)
        {
            if (friendlyName.Contains(marker, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static bool IsUnsupportedVirtualCableVariant(string name) =>
        name.Contains("CABLE In 16ch", StringComparison.OrdinalIgnoreCase) ||
        (name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase) &&
         name.Contains("16ch", StringComparison.OrdinalIgnoreCase));

    public void Dispose()
    {
        _notifications?.Dispose();
        _notifications = null;
        _enumerator.Dispose();
    }
}