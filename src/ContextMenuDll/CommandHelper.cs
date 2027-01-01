using System.Diagnostics;

namespace ContextMenuDll;

public static class CommandHelper
{
    private static IEnumerable<(string Mode, string Arguments)> BuildArguments(string? arguments, List<string> paths)
    {
        var args = arguments ?? string.Empty;
        if (paths.Count == 0)
        {
            yield return ("No files", args);
            yield break;
        }

        var all = args.Contains("{all}") || args.Contains("%*");
        if (!all && (args.Contains("{0}") || args.Contains("%1")))
        {
            var template = args.Replace("\"{0}\"", "{0}").Replace("\"%1\"", "%1");
            foreach (var path in paths)
            {
                var quoted = $"\"{path}\"";
                yield return ("Case 2", template.Replace("{0}", quoted).Replace("%1", quoted));
            }
            yield break;
        }

        var files = "\"" + string.Join("\" \"", paths) + "\"";
        if (all)
            yield return ("Case 1", args.Replace("\"{all}\"", "{all}").Replace("\"%*\"", "%*")
                .Replace("{all}", files).Replace("%*", files));
        else
            yield return ("Case 3", args.Length == 0 ? files : $"{args} {files}".TrimStart());
    }

    public static void ExecuteCommand(ContextMenuItem item, List<string> paths, Action<string> logAction)
    {
        if (string.IsNullOrEmpty(item.Command)) return;
        
        try
        {
            var command = item.Command;
            foreach (var (mode, arguments) in BuildArguments(item.Arguments, paths))
            {
                logAction($"Executing ({mode}): {command} Args: {arguments}");
                using var process = Process.Start(new ProcessStartInfo
                {
                    FileName = command,
                    Arguments = arguments,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            logAction($"Error invoking command: {ex.Message}");
            Debug.WriteLine($"Error invoking command: {ex.Message}");
        }
    }
}
