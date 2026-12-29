using System.Text;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Feature.Localization;

namespace Kitopia.Desktop.Features.CustomScenario;

public partial class ScenarioMethodNode
{
    private async Task AccessStoredValueAsync(ScenarioMethodType operation, ScenarioRunInputs inputs, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var key = Input[1].RuntimeValue as string;
        if (string.IsNullOrWhiteSpace(key) || Encoding.UTF8.GetByteCount(key) > 64 ||
            !Guid.TryParse(inputs.ScenarioId, out var id))
            throw new ArgumentException(Lang.Get("lang.kitopia.flow.invalidKey"));
        // Never use a supplied scenario ID or a user-entered key as a path component.
        var directory = KitopiaPaths.GetScenarioDataDirectory(id);
        var path = Path.Combine(directory, Convert.ToHexString(Encoding.UTF8.GetBytes(key)) + ".txt");
        if (operation == ScenarioMethodType.ReadValue)
        {
            var exists = File.Exists(path);
            Output[1].InputObject.Value = exists;
            Output[2].InputObject.Value = exists ? await File.ReadAllTextAsync(path, token).ConfigureAwait(false) : "";
        }
        else if (operation == ScenarioMethodType.DeleteValue)
        {
            if (Directory.Exists(directory)) File.Delete(path);
        }
        else
        {
            Directory.CreateDirectory(directory);
            var temp = Path.Combine(directory, Path.GetRandomFileName());
            try
            {
                await File.WriteAllTextAsync(temp, (string?)Input[2].RuntimeValue ?? "", token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                File.Move(temp, path, overwrite: true);
            }
            finally { File.Delete(temp); }
        }
    }
}
