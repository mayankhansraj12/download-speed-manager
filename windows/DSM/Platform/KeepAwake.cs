using Microsoft.Win32.SafeHandles;

namespace Dsm.Platform;

/// <summary>Asks Windows not to fall asleep by itself while downloads run. Never keeps the display on,
/// and cannot stop a sleep the user asks for (lid, power button, Start menu).</summary>
public static class KeepAwake
{
    private static readonly object Gate = new();
    private static SafeFileHandle? _request;
    private static bool? _refused; // what Windows said no to: not asked again until the wish changes

    /// <summary>Tests: called instead of Windows with true (hold) or false (release); returns success.</summary>
    internal static Func<bool, bool>? Apply;

    /// <summary>True while the request is held.</summary>
    public static bool Held { get; private set; }

    /// <summary>Hold or release the request. Windows is only asked when the wish changes.</summary>
    public static void Set(bool wanted)
    {
        lock (Gate)
        {
            if (wanted != _refused) _refused = null;
            if (wanted == Held || wanted == _refused) return;
            if ((Apply ?? System)(wanted))
            {
                Held = wanted;
            }
            else
            {
                _refused = wanted;
                ErrorLog.Write(null, wanted ? "Keep awake: Windows refused the request" : "Keep awake: Windows refused the release");
            }
        }
    }

    /// <summary>Tests: forget what was held or refused (the class is static).</summary>
    internal static void Reset()
    {
        lock (Gate)
        {
            Held = false;
            _refused = null;
        }
    }

    /// <summary>Pure: should the request be held?</summary>
    internal static bool Wanted(bool enabled, bool anyBusy, bool onBattery, bool batterySaver) =>
        enabled && anyBusy && !(onBattery && batterySaver);

    /// <summary>(on battery, battery saver on) from GetSystemPowerStatus; (false, false) when unknown.</summary>
    public static (bool OnBattery, bool Saver) Power() =>
        Native.GetSystemPowerStatus(out var status) ? (status.ACLineStatus == 0, status.SystemStatusFlag == 1) : (false, false);

    /// <summary>One power request for the whole app, created on first use; set and cleared on demand. Its reason
    /// ("Downloading files") is what powercfg /requests lists.</summary>
    private static unsafe bool System(bool hold)
    {
        if (_request is null)
        {
            fixed (char* reason = "Downloading files")
            {
                var context = new Native.REASON_CONTEXT
                {
                    Version = Native.PowerRequestContextVersion,
                    Flags = Native.PowerRequestContextSimpleString,
                    SimpleReasonString = (nint)reason,
                };
                var request = Native.PowerCreateRequest(in context);
                if (request.IsInvalid)
                {
                    request.Dispose();
                    return false;
                }
                _request = request;
            }
        }
        return hold
            ? Native.PowerSetRequest(_request, Native.POWER_REQUEST_TYPE.PowerRequestSystemRequired)
            : Native.PowerClearRequest(_request, Native.POWER_REQUEST_TYPE.PowerRequestSystemRequired);
    }
}
