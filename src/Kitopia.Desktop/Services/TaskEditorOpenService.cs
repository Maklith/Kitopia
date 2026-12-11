#region

using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Microsoft.Extensions.DependencyInjection;
using CustomScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;
using TaskEditor = Kitopia.Desktop.Windows.TaskEditors.TaskEditor;

#endregion

namespace Kitopia.Desktop.Services;

public class TaskEditorOpenService(IServiceProvider services) : ITaskEditorOpenService
{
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
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                desktop.Windows.OfType<TaskEditor>().FirstOrDefault(window =>
                    window.DataContext is TaskEditorViewModel editor && editor.Scenario.Uuid == scenario.Uuid) is { } existing)
            {
                if (existing.WindowState == WindowState.Minimized)
                    existing.WindowState = WindowState.Normal;
                existing.Activate();
                return;
            }

            var taskEditor = services.GetRequiredService<TaskEditor>();
            taskEditor.LoadTask(scenario);
            taskEditor.Show();
        });
    }
}
