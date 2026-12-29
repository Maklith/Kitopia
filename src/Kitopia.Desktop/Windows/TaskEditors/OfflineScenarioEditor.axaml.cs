using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using NodifyM.Avalonia.Controls;
using PluginCore;
using PluginCore.Notifications;
using Ursa.Controls;

namespace Kitopia.Desktop.Windows.TaskEditors;

public partial class OfflineScenarioEditor : UrsaWindow
{
    private bool _confirming;

    public OfflineScenarioEditor()
    {
        InitializeComponent();
        Editor.AlignmentLine = [];
        Editor.Loaded += (_, _) =>
        {
            Editor.LayoutUpdated += FitLoadedGraph;
            Editor.InvalidateMeasure();
        };
        Closing += ConfirmDiscard;
    }

    private void FitLoadedGraph(object? sender, EventArgs args)
    {
        if (Editor.Parent is not Control viewport || !Editor.IsLoaded) return;
        var nodes = Editor.GetVisualDescendants().OfType<BaseNode>().ToArray();
        if (nodes.Length == 0 || nodes.Any(node => node.Bounds.Width <= 0)) return;
        Editor.LayoutUpdated -= FitLoadedGraph;
        var extent = nodes.Select(node => new Avalonia.Rect(node.Location, node.Bounds.Size)).Aggregate((a, b) => a.Union(b));
        TaskEditor.FitGraph(Editor, extent.Inflate(32), viewport.Bounds.Size);
    }

    private async void ConfirmDiscard(object? sender, WindowClosingEventArgs args)
    {
        if (DataContext is not OfflineScenarioEditorViewModel { IsModified: true } editor ||
            ServiceManager.Services?.GetService<IPromptService>() is not { } prompt) return;
        args.Cancel = true;
        if (_confirming) return;
        _confirming = true;
        try
        {
            if (!await prompt.ConfirmAsync(this, new ConfirmationRequest
                {
                    Title = Lang.Get("lang.kitopia.exit_without_saving"),
                    Body = Lang.Get("lang.kitopia.exit_without_saving_changes"),
                    ConfirmLabel = Lang.Get("lang.kitopia.discard_changes"),
                    CancelLabel = Lang.Get("lang.kitopia.cancel")
                })) return;
            editor.IsModified = false;
            Close();
        }
        finally { _confirming = false; }
    }
}
