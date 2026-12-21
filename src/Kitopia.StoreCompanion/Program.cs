using System.ComponentModel;
using System.Diagnostics;

// The desktop client registers this protocol for the current user, including portable installs.
try
{
    Process.Start(new ProcessStartInfo("kitopiaurl://repeatstartup?value=explorer-menu")
    {
        UseShellExecute = true,
        ErrorDialog = true
    });
    return 0;
}
catch (Win32Exception exception)
{
    return exception.NativeErrorCode;
}
