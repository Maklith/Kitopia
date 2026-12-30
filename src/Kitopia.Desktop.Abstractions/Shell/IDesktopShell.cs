namespace Kitopia.Desktop.Abstractions.Shell;

public interface IDesktopShell
{
    void Open(string path, string? arguments = "", string? workingDirectory = "");

    /// <summary>Starts an executable or throws. Unlike Open, this must confirm creation of a process.</summary>
    void LaunchExecutable(string path, string arguments, string? workingDirectory = null) =>
        throw new NotSupportedException();

    void RunAsAdmin(string path, string arguments = "");

    bool CanRunCommand => false;

    void RunCommand(string command) => throw new NotSupportedException();

    void OpenFolderAndSelect(string path);
}
