using Avalonia;

namespace Kitopia.Desktop.Features.Services.Interfaces;

public interface IMouseQuickWindowService
{
    void Open(nint? sourceWindow = null, IReadOnlyList<string>? selectedFiles = null);
}
