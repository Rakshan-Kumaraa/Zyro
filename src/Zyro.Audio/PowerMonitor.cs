using System.Runtime.InteropServices;

namespace Zyro.Audio;

/// <summary>
/// Watches Windows suspend/resume power transitions via PowerRegisterSuspendResumeNotification.
/// Works identically in both Console and WPF apps without requiring a Win32 message loop.
/// </summary>
public sealed class PowerMonitor : IDisposable
{
    private const uint DeviceNotifyCallback = 2;
    private const uint PbtApmSuspend = 0x0004;
    private const uint PbtApmResumeSuspend = 0x0007;
    private const uint PbtApmResumeAutomatic = 0x0012;

    private delegate uint DeviceNotifyCallbackRoutine(IntPtr context, uint type, IntPtr setting);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceNotifySubscribeParameters
    {
        public IntPtr Callback;
        public IntPtr Context;
    }

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerRegisterSuspendResumeNotification(
        uint flags,
        ref DeviceNotifySubscribeParameters recipient,
        out IntPtr registrationHandle);

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern uint PowerUnregisterSuspendResumeNotification(IntPtr registrationHandle);

    private readonly DeviceNotifyCallbackRoutine _callback;
    private IntPtr _handle;
    private bool _isSuspended;

    public event Action? Suspending;
    public event Action? Resumed;

    public PowerMonitor()
    {
        _callback = OnPowerEvent;
        var parameters = new DeviceNotifySubscribeParameters
        {
            Callback = Marshal.GetFunctionPointerForDelegate(_callback),
            Context = IntPtr.Zero
        };

        PowerRegisterSuspendResumeNotification(DeviceNotifyCallback, ref parameters, out _handle);
    }

    private uint OnPowerEvent(IntPtr context, uint type, IntPtr setting)
    {
        if (type == PbtApmSuspend && !_isSuspended)
        {
            _isSuspended = true;
            Suspending?.Invoke();
        }
        else if ((type == PbtApmResumeAutomatic || type == PbtApmResumeSuspend) && _isSuspended)
        {
            _isSuspended = false;
            Resumed?.Invoke();
        }

        return 0;
    }

    public void Dispose()
    {
        if (_handle != IntPtr.Zero)
        {
            PowerUnregisterSuspendResumeNotification(_handle);
            _handle = IntPtr.Zero;
        }
        GC.KeepAlive(_callback);
    }
}