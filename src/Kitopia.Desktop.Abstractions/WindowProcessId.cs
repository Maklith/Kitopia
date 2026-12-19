namespace Kitopia.Desktop.Abstractions;

/// <summary>Returns the owning process ID of a native window, or zero if it no longer exists.</summary>
public delegate int WindowProcessId(nint window);
