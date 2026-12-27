using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Kitopia.Feature.Localization;
using Kitopia.Desktop.Abstractions.Shell;
using Kitopia.Desktop.Features.Utils;
using Kitopia.Desktop.Features.CustomScenario.Services;
using Kitopia.Desktop.Features.Services.Interfaces;
using Kitopia.Desktop.Features.Services.Config;
using Kitopia.Desktop.Features.Services;
using Kitopia.Desktop.Features.Services.Plugin;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.Notifications;
using Scenario = Kitopia.Desktop.Features.CustomScenario.CustomScenario;

namespace Kitopia.Desktop.Features.CustomScenario.ViewModels;

public partial class CustomScenariosManagerPageViewModel : ObservableRecipient
{
    public ObservableCollection<Scenario> CustomScenarios => CustomScenarioManger.CustomScenarios;

    [RelayCommand]
    public void NewCustomScenarios()
    {
        ((ITaskEditorOpenService)ServiceManager.Services.GetService(typeof(ITaskEditorOpenService))!).Open();
    }

    [RelayCommand]
    private void ToTaskEditPage(Scenario scenario)
    {
        ((ITaskEditorOpenService)ServiceManager.Services.GetService(typeof(ITaskEditorOpenService))!).Open(
            scenario);
    }

    [RelayCommand]
    private void StopCustomScenario(Scenario scenario)
    {
        scenario.Stop();
    }

    [RelayCommand]
    private async Task RunCustomScenario(Scenario scenario, CancellationToken cancellationToken)
    {
        if (scenario.IsOffline || !scenario.CanRunManually) return;
        await ServiceManager.Services.GetRequiredService<ActionRegistry>()
            .RunScenarioManuallyAsync(scenario, cancellationToken);
    }

    [RelayCommand]
    private void RetryScenario(Scenario scenario)
    {
        // Reload disposes the registered graph; never replace it under an open editor.
        var editor = ServiceManager.Services.GetRequiredService<ITaskEditorOpenService>();
        if (editor.IsEditing(scenario))
        {
            editor.Open(scenario);
            return;
        }
        CustomScenarioManger.Reload(scenario);
    }

    [RelayCommand]
    private void OpenScenarioFile(Scenario scenario)
    {
        ServiceManager.Services.GetRequiredService<IDesktopShell>()
            .Open(KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid));
    }

    [RelayCommand]
    private async Task UploadScenario(Scenario scenario)
    {
        if (scenario.IsOffline) return;
        var account = ServiceManager.Services.GetRequiredService<IAccountService>();
        var dialogWindow = ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow();
        if (!account.IsLoggedIn)
        {
            var signInAction = new PluginCore.Notifications.NotificationAction
            {
                Label = Lang.Get("lang.kitopia.sign_in"),
                IsPrimary = true,
                Callback = account.OpenBrowserLogin
            };
            if (dialogWindow is not null && ServiceManager.Services.GetService<IPromptService>() is { } prompt)
            {
                await prompt.ShowDialogAsync(dialogWindow, new NoticeDialogRequest
                {
                    Title = Lang.Get("lang.kitopia.upload_scenario"),
                    Body = Lang.Get("lang.kitopia.sign_in_to_your_kitopia_account"),
                    Actions = [signInAction]
                });
            }
            else
            {
                await ServiceManager.Services.GetRequiredService<PluginCore.Notifications.INotificationService>().NotifyAsync(
                    new PluginCore.Notifications.NotificationMessage
                    {
                        Title = Lang.Get("lang.kitopia.upload_scenario"),
                        Body = Lang.Get("lang.kitopia.sign_in_to_your_kitopia_account"),
                        Duration = null,
                        Actions = [signInAction]
                    });
            }
            return;
        }
        await ServiceManager.Services.GetRequiredService<IScenarioUploadService>().ShowAsync(scenario, dialogWindow);
    }

    [RelayCommand]
    private void OpenMyScenarios()
    {
        ServiceManager.Services.GetRequiredService<IDesktopShell>().Open($"{ConfigManger.WebUrl}/developer/scenarios");
    }

    [RelayCommand]
    private async Task RemoveCustomScenario(Scenario scenario)
    {
        var title = Lang.Format("lang.kitopia.delete_value", scenario.Name);
        var body = Lang.Get("lang.kitopia.delete_this_scenario_this_cannot_be_undone");
        var okLabel = Lang.Get("lang.kitopia.ok");
        var cancelLabel = Lang.Get("lang.kitopia.cancel");
        var owner = ServiceManager.Services.GetService<IWindowTool>()?.GetForegroundWindow();
        var confirmed = false;
        if (owner is not null && ServiceManager.Services.GetService<IPromptService>() is { } prompt)
        {
            confirmed = await prompt.ConfirmAsync(owner, new ConfirmationRequest
            {
                Title = title,
                Body = body,
                ConfirmLabel = okLabel,
                CancelLabel = cancelLabel
            });
        }
        else
        {
            _ = ServiceManager.Services.GetRequiredService<PluginCore.Notifications.INotificationService>().NotifyAsync(
                new PluginCore.Notifications.NotificationMessage
                {
                    Title = title,
                    Body = body,
                    Severity = PluginCore.Notifications.NotificationSeverity.Warning,
                    Duration = null,
                    Actions =
                    [
                        new PluginCore.Notifications.NotificationAction
                        {
                            Label = okLabel,
                            IsPrimary = true,
                            Callback = () => _ = DeleteScenarioCoreAsync(scenario)
                        },
                        new PluginCore.Notifications.NotificationAction { Label = cancelLabel }
                    ]
                });
            return;
        }

        if (confirmed)
        {
            await DeleteScenarioCoreAsync(scenario);
        }
    }

    private static async Task DeleteScenarioCoreAsync(Scenario scenario)
    {
        try { await CustomScenarioManger.RemoveAsync(scenario); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            await ServiceManager.Services.GetRequiredService<PluginCore.Notifications.INotificationService>().NotifyAsync(
                Lang.Get("lang.kitopia.scenarios"),
                Lang.Format("lang.kitopia.messages.delete_failed_value", error.Message),
                PluginCore.Notifications.NotificationSeverity.Error);
        }
    }
}
