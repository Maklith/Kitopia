using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Resources;
using Windows.Win32;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.Shell;

namespace Kitopia.StoreCompanion;

internal static class Program
{
    [STAThread]
    private static int Main()
    {
        const string protocol = "kitopiaurl";
        try
        {
            // Shell execution alone can show the Windows app picker for an unregistered URI.
            if (HasProtocolHandler(protocol))
            {
                try
                {
                    Process.Start(new ProcessStartInfo($"{protocol}://repeatstartup?value=explorer-menu")
                    {
                        UseShellExecute = true
                    });
                    return 0;
                }
                catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3 or 1155)
                {
                    // The file, path or association disappeared after the check.
                }
            }

            if (ConfirmDownload())
            {
                Process.Start(new ProcessStartInfo("https://github.com/Maklith/Kitopia/releases")
                {
                    UseShellExecute = true,
                    ErrorDialog = true
                });
            }
            return 0;
        }
        catch (Win32Exception error)
        {
            return error.NativeErrorCode;
        }
    }

    private static bool HasProtocolHandler(string protocol)
    {
        var path = new char[32768];
        var length = (uint)path.Length;
        var result = PInvoke.AssocQueryString(ASSOCF.ASSOCF_IS_PROTOCOL | ASSOCF.ASSOCF_VERIFY,
            ASSOCSTR.ASSOCSTR_EXECUTABLE, protocol, "open", path, ref length);
        return result.Value == 0 && length > 1 && File.Exists(new string(path, 0, (int)length - 1));
    }

    private static unsafe bool ConfirmDownload()
    {
        var resources = new ResourceManager("Kitopia.StoreCompanion.Resources", typeof(Program).Assembly);
        fixed (char* title = "Kitopia Companion")
        fixed (char* heading = resources.GetString("MissingClient"))
        fixed (char* details = resources.GetString("Instructions"))
        fixed (char* download = resources.GetString("Download"))
        {
            var button = new TASKDIALOG_BUTTON { nButtonID = 100, pszButtonText = download };
            var dialog = new TASKDIALOGCONFIG
            {
                cbSize = (uint)sizeof(TASKDIALOGCONFIG),
                pszWindowTitle = title,
                pszMainInstruction = heading,
                pszContent = details,
                dwCommonButtons = TASKDIALOG_COMMON_BUTTON_FLAGS.TDCBF_CANCEL_BUTTON,
                cButtons = 1,
                pButtons = &button
            };
            return PInvoke.TaskDialogIndirect(dialog, out var selected, out _, out _).Succeeded &&
                   selected == button.nButtonID;
        }
    }
}
