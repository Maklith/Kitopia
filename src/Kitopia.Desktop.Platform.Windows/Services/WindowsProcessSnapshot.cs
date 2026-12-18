using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Kitopia.Desktop.Features.ViewModel.Windows;
using static Vanara.PInvoke.Kernel32;

namespace Kitopia.Desktop.Platform.Windows.Services;

public static class WindowsProcessSnapshot
{
    public static IEnumerable<ProcessPickerNode> Read(CancellationToken token)
    {
        using var snapshot = CreateToolhelp32Snapshot(TH32CS.TH32CS_SNAPPROCESS, 0);
        if (snapshot.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
        var image = new StringBuilder(1024);
        foreach (var entry in snapshot.EnumProcess32())
        {
            token.ThrowIfCancellationRequested();
            if (entry.th32ProcessID == 0) continue;
            var name = entry.szExeFile;
            if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
            using var handle = OpenProcess((uint)ProcessAccess.PROCESS_QUERY_LIMITED_INFORMATION, false, entry.th32ProcessID);
            var length = (uint)image.Capacity;
            var path = !handle.IsInvalid && QueryFullProcessImageName(handle, PROCESS_NAME.PROCESS_NAME_WIN32, image, ref length)
                ? image.ToString() : string.Empty;
            yield return new ProcessPickerNode((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, name, path);
        }
    }
}
