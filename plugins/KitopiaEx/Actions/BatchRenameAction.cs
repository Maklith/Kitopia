using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using KitopiaEx.BatchRename;
using PluginCore;

namespace KitopiaEx.Actions;

public sealed class BatchRenameAction : IAction
{
    public ActionDefinition Definition { get; } = new()
    {
        Id = "kitopiaex/batch-rename", Name = "lang.kitopiaex.batch_rename.title",
        Description = "lang.kitopiaex.batch_rename.description", Category = "lang.kitopia.files_and_devices",
        IconSymbol = 0xf66a, Order = 230, Surfaces = ActionInputs.CommonSurfaces | ActionSurface.Explorer,
        Inputs = [new("files", ActionInputType.Files, Multiple: true)]
    };

    public ActionAvailability GetAvailability(ActionContext context) => ActionAvailability.Available;

    public IEnumerable<ActionSuggestion> GetSuggestions(ActionContext context)
    {
        var paths = ActionInputs.ExistingFiles(context, _ => true, includeDirectories: true);
        return paths.Length > 0
            ? [new ActionSuggestion(Definition.Name, ActionInputs.Bind(context, "files", paths), IconSymbol: Definition.IconSymbol)]
            : ActionInputs.Named(Definition, context);
    }

    public async ValueTask ExecuteAsync(ActionContext context, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await BatchRenameWindow.OpenFilesAsync(ActionInputs.Files(context));
        cancellationToken.ThrowIfCancellationRequested();
    }
}
