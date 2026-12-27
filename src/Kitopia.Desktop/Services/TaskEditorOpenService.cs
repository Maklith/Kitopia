#region

using System;
using System.Linq;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Microsoft.Extensions.DependencyInjection;
using CustomScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;
using Kitopia.Desktop.Windows.TaskEditors;
using TaskEditor = Kitopia.Desktop.Windows.TaskEditors.TaskEditor;

#endregion

namespace Kitopia.Desktop.Services;

public class TaskEditorOpenService(IServiceProvider services) : ITaskEditorOpenService
{
    private readonly Dictionary<string, TaskEditor> _previews = new();

    private static Window? FindEditor(CustomScenarioModel scenario, bool modifiedOnly) =>
        (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.Windows
            .FirstOrDefault(window => window.DataContext switch
            {
                TaskEditorViewModel { IsPreview: false } editor => editor.Scenario.Uuid == scenario.Uuid &&
                    (!modifiedOnly || editor.IsModified),
                OfflineScenarioEditorViewModel offline => offline.Scenario.Uuid == scenario.Uuid &&
                    (!modifiedOnly || offline.IsModified),
                _ => false
            });

    public bool IsEditing(CustomScenarioModel scenario, bool modifiedOnly = false) =>
        FindEditor(scenario, modifiedOnly) != null;

    public void Preview(string draftId, Func<CustomScenarioModel> snapshot, bool open) =>
        Preview(draftId, snapshot, open, arrange: false);

    public void Preview(string draftId, Func<CustomScenarioModel> snapshot, bool open, bool arrange)
    {
        if (!_previews.TryGetValue(draftId, out var window))
        {
            if (!open) return;
            window = services.GetRequiredService<TaskEditor>();
            var model = (TaskEditorViewModel)window.DataContext!;
            model.IsPreview = true;
            window.Closed += (_, _) =>
            {
                _previews.Remove(draftId);
                model.Scenario.Dispose();
            };
            _previews.Add(draftId, window);
        }
        var previous = ((TaskEditorViewModel)window.DataContext!).Scenario;
        window.LoadPreview(snapshot(), arrange);
        previous.Dispose();
        if (!window.IsVisible) window.Show();
        if (open) window.Activate();
    }

    public void ClosePreview(string draftId)
    {
        if (_previews.TryGetValue(draftId, out var window)) window.Close();
    }

    public void Open()
    {
        Dispatcher.UIThread.Post(() =>
        {
            services.GetRequiredService<TaskEditor>().Show();
        });
    }

    public void Open(CustomScenarioModel scenario)
    {
        Dispatcher.UIThread.Post(() =>
        {
            // A queued open can outlive the permission prompt and target the live debug graph.
            if (scenario.IsRemoteDebugging) return;
            if (FindEditor(scenario, false) is { } existing)
            {
                if (existing.WindowState == WindowState.Minimized)
                    existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            if (scenario.IsOffline)
            {
                new OfflineScenarioEditor { DataContext = new OfflineScenarioEditorViewModel(scenario) }.Show();
                return;
            }
            if (scenario.Nodes.Count == 0) return;
            var taskEditor = services.GetRequiredService<TaskEditor>();
            taskEditor.LoadTask(scenario);
            taskEditor.Show();
        });
    }
}
