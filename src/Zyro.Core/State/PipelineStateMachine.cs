namespace Zyro.Core.State;

public enum PipelineState
{
    Stopped,
    Starting,
    Running,
    Degraded,
    RecoveringFromSleep,
    Error
}

public enum ChannelConnectionState
{
    Disconnected,
    Connecting,
    Connected,
    Reconnecting,
    Failed
}

public sealed record PipelineStatus(
    PipelineState State,
    ChannelConnectionState ChannelA,
    ChannelConnectionState ChannelB,
    string Message,
    string? SuggestedFix);

public sealed class PipelineStateMachine
{
    private PipelineState _state = PipelineState.Stopped;
    private ChannelConnectionState _channelA = ChannelConnectionState.Disconnected;
    private ChannelConnectionState _channelB = ChannelConnectionState.Disconnected;
    private string _nameA = "Device A";
    private string _nameB = "Device B";
    private string _message = "Ready";
    private string? _suggestedFix;

    public PipelineStatus Current => new(_state, _channelA, _channelB, _message, _suggestedFix);

    public PipelineStatus BeginStarting(string nameA, string nameB)
    {
        _nameA = nameA;
        _nameB = nameB;
        _state = PipelineState.Starting;
        _channelA = ChannelConnectionState.Connecting;
        _channelB = ChannelConnectionState.Connecting;
        _message = "Starting audio streams...";
        _suggestedFix = null;
        return Current;
    }

    public PipelineStatus MarkRunning()
    {
        _state = PipelineState.Running;
        _channelA = ChannelConnectionState.Connected;
        _channelB = ChannelConnectionState.Connected;
        _message = "Playing on both devices";
        _suggestedFix = null;
        return Current;
    }

    public PipelineStatus UpdateChannelState(bool isChannelA, ChannelConnectionState newState, string? reason = null)
    {
        if (isChannelA) _channelA = newState;
        else _channelB = newState;

        if (_state is PipelineState.Stopped or PipelineState.RecoveringFromSleep)
        {
            return Current;
        }

        if (_channelA == ChannelConnectionState.Connected && _channelB == ChannelConnectionState.Connected)
        {
            _state = PipelineState.Running;
            _message = "Playing on both devices";
            _suggestedFix = null;
        }
        else if (_channelA == ChannelConnectionState.Connected || _channelB == ChannelConnectionState.Connected)
        {
            string missing = _channelA != ChannelConnectionState.Connected ? _nameA : _nameB;
            string active = _channelA == ChannelConnectionState.Connected ? _nameA : _nameB;
            _state = PipelineState.Degraded;
            _message = $"{missing} disconnected — {active} still playing, waiting to rejoin...";
            _suggestedFix = reason ?? $"Reconnect {missing} in Windows Bluetooth settings. Zyro will rejoin it automatically.";
        }
        else if (_channelA == ChannelConnectionState.Reconnecting || _channelB == ChannelConnectionState.Reconnecting)
        {
            _state = PipelineState.Degraded;
            _message = "Both devices disconnected — waiting to reconnect...";
            _suggestedFix = reason ?? "Make sure both earbuds are powered on and connected in Windows Bluetooth settings.";
        }
        else
        {
            _state = PipelineState.Error;
            _message = reason ?? "Audio playback stopped unexpectedly.";
            _suggestedFix = "Check Bluetooth connections and click Start to retry.";
        }

        return Current;
    }

    public PipelineStatus MarkSuspending()
    {
        _state = PipelineState.RecoveringFromSleep;
        _channelA = ChannelConnectionState.Reconnecting;
        _channelB = ChannelConnectionState.Reconnecting;
        _message = "PC entering sleep — pausing streams...";
        _suggestedFix = null;
        return Current;
    }

    public PipelineStatus MarkResuming()
    {
        _state = PipelineState.RecoveringFromSleep;
        _message = "PC resumed — waiting for Bluetooth devices to reconnect...";
        _suggestedFix = null;
        return Current;
    }

    public PipelineStatus MarkError(string message, string? suggestedFix)
    {
        _state = PipelineState.Error;
        _message = message;
        _suggestedFix = suggestedFix;
        return Current;
    }

    public PipelineStatus MarkStopped(string? message = null)
    {
        _state = PipelineState.Stopped;
        _channelA = ChannelConnectionState.Disconnected;
        _channelB = ChannelConnectionState.Disconnected;
        _message = message ?? "Stopped";
        _suggestedFix = null;
        return Current;
    }
}