using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Desktop.Features.Services.Downloads;
using Kitopia.Feature.Downloads;

namespace Kitopia.Desktop.Features.ViewModel.Pages;

public sealed partial class DownloadCenterPageViewModel : ObservableObject
{
    [ObservableProperty] private string? _initializationError;
    public ObservableCollection<DownloadTaskViewModel> Tasks { get; } = [];
    public RelayCommand PauseAllCommand { get; }
    public RelayCommand ResumeAllCommand { get; }

    public DownloadCenterPageViewModel()
    {
        PauseAllCommand = new RelayCommand(() =>
        {
            foreach (var row in Tasks)
                if (row.CanPause) row.PauseCommand.Execute(null);
        }, () => Tasks.Any(row => row.CanPause));
        ResumeAllCommand = new RelayCommand(() =>
        {
            foreach (var row in Tasks)
                if (row.CanResume) row.ResumeCommand.Execute(null);
        }, () => Tasks.Any(row => row.CanResume));
    }

    public void UpdateTasks(IReadOnlyList<DownloadTask> tasks)
    {
        // Preserve controls and keyboard focus across progress notifications.
        var membershipChanged = Tasks.Count != tasks.Count;
        for (var index = 0; index < tasks.Count; index++)
        {
            var task = tasks[index];
            if (index >= Tasks.Count || Tasks[index].Id != task.Id)
            {
                var existing = Tasks.FirstOrDefault(row => row.Id == task.Id);
                if (existing is null)
                    Tasks.Insert(index, new DownloadTaskViewModel(task, UpdateBulkCommands));
                else
                    Tasks.Move(Tasks.IndexOf(existing), index);
                membershipChanged = true;
            }
            Tasks[index].Update(task);
        }
        while (Tasks.Count > tasks.Count) Tasks.RemoveAt(Tasks.Count - 1);
        if (membershipChanged) UpdateBulkCommands();
    }

    private void UpdateBulkCommands()
    {
        PauseAllCommand.NotifyCanExecuteChanged();
        ResumeAllCommand.NotifyCanExecuteChanged();
    }
}
