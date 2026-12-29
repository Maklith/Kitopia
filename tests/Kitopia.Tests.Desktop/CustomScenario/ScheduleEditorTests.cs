using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using Kitopia.Desktop.Features.PluginHost.Services;
using Kitopia.Desktop.Features.Services.HotKey;
using Kitopia.Desktop.Features.Services.Plugin;
using Kitopia.Desktop.Features.Utils;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using PluginCore.CustomScenario;
using Frequency = Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor.ScheduleRuleViewModel.Frequency;

namespace KitopiaTest.CustomScenario;

[TestClass]
[DoNotParallelize]
public sealed class ScheduleEditorTests
{
    [TestMethod]
    [DataRow("cron:15 8 * * *", Frequency.Daily)]
    [DataRow("cron:15 8 * * 0", Frequency.Weekly)]
    [DataRow("cron:15 8 31 * *", Frequency.Monthly)]
    [DataRow("cron:*/10 8-16 * * 1-5", Frequency.Cron)]
    [DataRow("cron:  15 8 * * *  ", Frequency.Cron)]
    [DataRow("interval:17:28401120", Frequency.Interval)]
    public void Rule_ReopenRecurring_RetainsTriggerAndPreviewsFiveLocalRuns(string trigger, Frequency mode)
    {
        var rule = new ScheduleRuleViewModel(trigger);
        rule.RefreshCommand.Execute(null);
        Assert.AreEqual(mode, rule.Mode);
        Assert.AreEqual(trigger, rule.Trigger);
        Assert.IsFalse(rule.HasError);
        Assert.HasCount(5, rule.Preview.Split(Environment.NewLine));
    }

    [TestMethod]
    public void Rule_EditFrequency_GeneratesFiveFieldsAndValidatesInvalidInputs()
    {
        var rule = new ScheduleRuleViewModel("once:2000-01-01T12:00");
        Assert.AreEqual(Frequency.Once, rule.Mode);
        Assert.IsTrue(rule.NoUpcoming);
        rule.Time = new TimeSpan(12, 7, 0);
        Assert.IsTrue(rule.HasError);
        rule.Date = new DateTimeOffset(2099, 1, 2, 0, 0, 0, TimeSpan.Zero);
        Assert.AreEqual("once:2099-01-02T12:07", rule.Trigger);
        Assert.AreEqual("2099-01-02 12:07", rule.Preview);
        rule.Mode = Frequency.Daily;
        Assert.AreEqual("cron:7 12 * * *", rule.Trigger);
        rule.Mode = Frequency.Weekly;
        rule.WeekDay = 5;
        Assert.AreEqual("cron:7 12 * * 5", rule.Trigger);
        rule.Mode = Frequency.Monthly;
        rule.MonthDay = 23;
        Assert.AreEqual("cron:7 12 23 * *", rule.Trigger);
        rule.Mode = Frequency.Interval;
        rule.Minutes = "0";
        Assert.IsTrue(rule.HasError);
        rule.Minutes = "2.5";
        Assert.IsTrue(rule.HasError);
        rule.Minutes = "20";
        var start = new DateTimeOffset(new DateTime(2099, 1, 2, 12, 7, 0));
        Assert.AreEqual($"interval:20:{start.ToUnixTimeSeconds() / 60}", rule.Trigger);
        rule.Mode = Frequency.Cron;
        rule.Cron = "0 0 * * * *";
        Assert.IsTrue(rule.HasError);
        Assert.IsFalse(rule.HasPreview);
    }

    [TestMethod]
    public async Task Editor_UnsavedAndFailedChanges_RetainLiveRulesAndRetryDraft()
    {
        await HeadlessTest.RunAsync(() =>
        {
            var editor = new TaskEditorViewModel();
            using var scenario = editor.Scenario;
            var path = KitopiaPaths.GetCustomScenarioFilePath(scenario.Uuid);
            var previous = ServiceManager.Services;
            using var provider = new ServiceCollection()
                .AddSingleton<IPluginManger, PluginMangerService>()
                .AddSingleton<IActionRegistry, ActionRegistry>()
                .BuildServiceProvider();
            ServiceManager.Services = provider;
            try
            {
                scenario.AutoTriggers.Add("Kitopia_SoftwareStarted");
                scenario.AutoTriggers.Add("cron:0 9 * * *");
                var original = scenario.AutoTriggers;
                editor.Load(scenario);
                var daily = editor.Schedules.Single();
                daily.Time = TimeSpan.FromHours(14);
                Assert.IsTrue(editor.IsModified);
                editor.AddScheduleCommand.Execute(null);
                var extra = editor.Schedules.Last();
                extra.Mode = Frequency.Cron;
                extra.Cron = "invalid";
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(File.Exists(path));
                Assert.IsTrue(editor.IsModified);
                extra.Cron = "*/15 * * * *";
                CollectionAssert.AreEqual(new[] { "Kitopia_SoftwareStarted", "cron:0 9 * * *" }, original.ToArray());
                editor.SchedulesEnabled = false;
                editor.SetTrigger("Kitopia_SoftwareStarted", false);
                Assert.IsEmpty(editor.SelectedTriggers);
                Assert.IsTrue(scenario.SchedulesEnabled);
                scenario.Values.Add("unsupported", new CustomScenarioValue(typeof(Guid), Guid.NewGuid()) { IsSelf = true });
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsTrue(editor.IsModified);
                Assert.AreSame(original, scenario.AutoTriggers);
                Assert.IsTrue(original.Contains("Kitopia_SoftwareStarted"));
                Assert.IsEmpty(editor.SelectedTriggers);
                editor.SetTrigger("Kitopia_SoftwareStarted", true);
                Assert.IsTrue(scenario.SchedulesEnabled);
                Assert.IsFalse(editor.SchedulesEnabled);
                Assert.AreSame(extra, editor.Schedules.Last());
                scenario.Values.Remove("unsupported");
                editor.SaveCustomScenarioCommand.Execute(null);
                Assert.IsFalse(editor.IsModified);
                CollectionAssert.AreEqual(new[] { "Kitopia_SoftwareStarted", "cron:0 14 * * *", "cron:*/15 * * * *" },
                    scenario.AutoTriggers.ToArray());
                Assert.IsFalse(scenario.SchedulesEnabled);
                Assert.IsTrue(scenario.IsActive);
                Assert.IsTrue(WeakReferenceMessenger.Default.IsRegistered<HotKeyChanged>(scenario));
                editor.SchedulesEnabled = true;
                editor.RemoveScheduleCommand.Execute(daily);
                Assert.HasCount(3, scenario.AutoTriggers);
                editor.SaveCustomScenarioCommand.Execute(null);
                CollectionAssert.AreEqual(new[] { "Kitopia_SoftwareStarted", "cron:*/15 * * * *" }, scenario.AutoTriggers.ToArray());

                Assert.IsTrue(scenario.SchedulesEnabled);
                editor.IsPreview = true;
                editor.Load(scenario);
                editor.AddScheduleCommand.Execute(null);
                editor.RemoveScheduleCommand.Execute(editor.Schedules.Single());
                Assert.HasCount(1, editor.Schedules);
                Assert.IsFalse(editor.IsModified);
            }
            finally
            {
                WeakReferenceMessenger.Default.UnregisterAll(editor);
                CustomScenarioManger.CustomScenarios.Remove(scenario);
                File.Delete(path);
                ServiceManager.Services = previous;
            }
            return Task.FromResult(true);
        });
    }
}
