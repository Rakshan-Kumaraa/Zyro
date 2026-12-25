namespace Zyro.Core.Audio;

public sealed record AudioDeviceInfo(
    string Id,
    string FriendlyName,
    string DeviceFriendlyName,
    int SampleRate,
    int Channels,
    bool IsVirtualCable,
    bool IsDefaultRender)
{
    public string RateLabel => $"{SampleRate / 1000.0:0.#} kHz";

    public override string ToString() => FriendlyName;
}