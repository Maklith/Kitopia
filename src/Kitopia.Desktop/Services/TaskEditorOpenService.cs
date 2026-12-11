#region

using System;
using Avalonia.Threading;
using Kitopia.Desktop.Features.CustomScenario.Services;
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

    public void Open(CustomScenarioModel name)
    {
        Dispatcher.UIThread.Post(() =>
        {
            var taskEditor = services.GetRequiredService<TaskEditor>();
            taskEditor.LoadTask(name);
            taskEditor.Show();
        });
    }
}
