#region

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Numerics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Templates;
using Avalonia.Data;
using Avalonia.Data.Converters;
using Avalonia.Layout;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
using Kitopia.Feature.Localization;
using Microsoft.Extensions.DependencyInjection;
using PluginCore;
using NodifyM.Avalonia.Controls;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Metadata;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.Utils;

#endregion

namespace Kitopia.Desktop.Windows.TaskEditors;

public class NodeInputDataTemplateSelector : IDataTemplate
{
    public static readonly FuncValueConverter<object?, string?> IntegerText = new(
        value => (value as BigInteger?)?.ToString(CultureInfo.InvariantCulture),
        text => BigInteger.TryParse(text, CultureInfo.InvariantCulture, out var number) ? number : null);

    [Content] public string TemplateType { get; set; } = String.Empty;

    ResourceInclude Templates { get; } =
        new ResourceInclude(new Uri("avares://Kitopia.Desktop/Windows/TaskEditors/NodeInputTemplates.axaml"))
        {
            Source = new Uri("avares://Kitopia.Desktop/Windows/TaskEditors/NodeInputTemplates.axaml")
        };

    public Control? Build(object? item)
    {
        if (item is ConnectorItem pointItem)
        {
            if (TemplateType == "show" || !pointItem.InputObject.IsSelf || pointItem.InputObject.ShowType == null)
                return GetTemplate("InputTemplate")
                    .Build(item);

            var editor = BuildEditor(pointItem);
            if (editor is null) return GetTemplate("InputTemplate").Build(item);
            if (pointItem.OnlySelfInput) return editor;
            if (GetTemplate("InputTemplate").Build(item) is not NodeInput { Header: Control label } port)
                throw new InvalidOperationException("InputTemplate must create a NodeInput with a control header.");
            label.Bind(Control.IsVisibleProperty, new Binding(nameof(ConnectorItem.IsConnected)) { Source = pointItem });
            editor.Bind(Control.IsVisibleProperty, new Binding("!IsConnected") { Source = pointItem });
            port.Header = new Grid { Children = { label, editor } };
            return port;
        }
        return null;
    }

    private Control? BuildEditor(ConnectorItem pointItem)
    {
            var item = pointItem;

            if (pointItem.IsPluginInputConnector)
            {
                if (pointItem.PluginInputConnector is not { } connector ||
                    connector.IDataTemplate.Build(item) is not { } control) return null;
                control.DataContext = connector;
                IDisposable? subscription = null;
                control.AttachedToVisualTree += (_, _) =>
                    subscription = connector.Value.Subscribe(
                        x => { pointItem.InputObject.Value = x.Value; });
                control.DetachedFromVisualTree += (_, _) =>
                {
                    subscription?.Dispose();
                    subscription = null;
                };
                pointItem.InputObject.Value = connector.Value.Value.Value;
                control.Styles.Add(connector.Style);
                return control;
            }

            if (pointItem.InputObject.ShowType.IsEnum)
            {
                var control = GetTemplate("EnumTemplate").Build(item);
                if (control?.GetChildOfType<ComboBox>("ComboBox") is not { } childOfType)
                    throw new InvalidOperationException("EnumTemplate must contain a ComboBox named ComboBox.");
                childOfType.ItemsSource = pointItem.InputObject.ShowType.GetEnumValues();
                // ComboBox opens on release. Do not let NodeInput capture the pointer on press.
                childOfType.PointerPressed += static (_, e) =>
                {
                    if (e.GetCurrentPoint(null).Properties.IsLeftButtonPressed) e.Handled = true;
                };
                return control;
            }

            if (pointItem.InputObject.ShowType == typeof(IReadOnlyList<string>) && pointItem.BindingName == "files")
            {
                var select = CreateBrowseButton(item);
                select.Bind(Button.ContentProperty, new Binding("InputObject.Value")
                {
                    Source = item,
                    Converter = new FuncValueConverter<IReadOnlyList<string>, string>(paths => paths is { Count: > 0 }
                        ? Lang.Format("lang.kitopia.nodes.selected_files", paths.Count)
                        : Lang.Get("lang.kitopia.nodes.select_files"))
                });
                select.Bind(ToolTip.TipProperty, new Binding("InputObject.Value")
                {
                    Source = item,
                    Converter = new FuncValueConverter<IReadOnlyList<string>, string?>(paths => paths is { Count: > 0 }
                        ? string.Join(Environment.NewLine, paths.Take(10)) + (paths.Count > 10 ? "\n…" : "") : null)
                });
                var clear = CreateCompactButton(Lang.Get("lang.kitopia.clear"), new Thickness(10, 0));
                clear.Click += (_, _) => item.InputObject.Value = Array.Empty<string>();
                return new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Avalonia.Thickness(10, 4),
                    Children = { select, clear }
                };
            }

            switch (pointItem.InputObject.ShowType.FullName)
            {
                case "System.String":
                    if (GetTemplate("StringTemplate").Build(item) is not Grid text)
                        throw new InvalidOperationException("StringTemplate must create a Grid.");
                    if (pointItem.Source is not ScenarioMethodNode { ScenarioMethod: { } descriptor }) return text;
                    var method = descriptor.Method;
                    if (method is null && descriptor.Type != ScenarioMethodType.Default) return text;
                    var name = pointItem.BindingName;
                    if (name == "gesture" && descriptor.Attribute?.Id == "keyboard.chord")
                    {
                        var record = CreateCompactButton("…", new Thickness(8, 0));
                        ToolTip.SetTip(record, Lang.Get("lang.kitopia.hotkeys.capture_keyboard_hint"));
                        record.Click += async (_, _) =>
                        {
                            if (TopLevel.GetTopLevel(record) is Window owner &&
                                await new HotKeyEditorWindow().ShowDialog<string?>(owner) is { } gesture)
                                item.InputObject.Value = gesture;
                        };
                        text.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                        Grid.SetColumn(record, 2);
                        text.Children.Add(record);
                        return text;
                    }
                    var folder = name is "directory" or "outputDirectory";
                    var save = name is "destination" or "outputPath" || name == "path" && method is not null &&
                        (method.Name.StartsWith("Save", StringComparison.Ordinal) || method.Name.StartsWith("Create", StringComparison.Ordinal));
                    if (!folder && !save && name is not ("path" or "source") && name?.EndsWith("Path", StringComparison.Ordinal) != true) return text;

                    if (descriptor.Type == ScenarioMethodType.Default && text.GetChildOfType<TextBlock>() is { } label)
                        label.IsVisible = false;
                    var path = text.GetChildOfType<TextBox>() ?? throw new InvalidOperationException("StringTemplate requires a TextBox.");
                    path.MinWidth = 124;
                    var newDirectory = name == "directory" && descriptor.Attribute?.Id == "zip.extract";
                    var hint = newDirectory ? "lang.kitopia.nodes.enter_new_directory" : "lang.kitopia.nodes.enter_path";
                    BindLabel(path, TextBox.PlaceholderTextProperty, hint);
                    path.Bind(ToolTip.TipProperty, new Binding("InputObject.Value") { Source = item });
                    if (newDirectory) return text;
                    var browse = CreateBrowseButton(item, folder, save);
                    var action = folder ? "lang.kitopia.select_folder" : save ? "lang.kitopia.nodes.choose_save_path" : "lang.kitopia.select_file";
                    BindLabel(browse, Button.ContentProperty, action);
                    text.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
                    Grid.SetColumn(browse, 2);
                    text.Children.Add(browse);
                    return text;
                case "System.Numerics.BigInteger":
                    return GetTemplate("BigIntegerTemplate").Build(item);
                case "System.Int32":
                    return GetTemplate("IntTemplate").Build(item);
                case "System.Double":
                    return GetTemplate("DoubleTemplate").Build(item);
                case "System.Boolean":
                    return GetTemplate("BoolTemplate").Build(item);
                case "PluginCore.SearchViewItem":
                    return GetTemplate("SearchItemTemplate").Build(item);
                default:
                    return null;
            }
    }

    private static void BindLabel(Control control, AvaloniaProperty property, string key)
    {
        IDisposable? subscription = null;
        control.AttachedToVisualTree += (_, _) =>
            subscription = control.Bind(property, new Binding($"[{key}]") { Source = Lang.Current });
        control.DetachedFromVisualTree += (_, _) =>
        {
            subscription?.Dispose();
            subscription = null;
        };
    }

    private static Button CreateCompactButton(object? content, Thickness padding)
    {
        var button = new Button
        {
            Content = content,
            Height = 28,
            MinHeight = 28,
            Padding = padding,
            FontSize = 12,
            CornerRadius = new CornerRadius(6)
        };
        if (Application.Current?.TryFindResource("KitopiaStandardButton", out var theme) == true &&
            theme is ControlTheme standardTheme)
        {
            button.Theme = standardTheme;
        }

        return button;
    }

    private static Button CreateBrowseButton(ConnectorItem item, bool folder = false, bool save = false)
    {
        var button = CreateCompactButton(null, new Thickness(10, 0));
        button.Click += async (_, _) =>
        {
            if (TopLevel.GetTopLevel(button)?.StorageProvider is not { } storage) return;
            var multiple = item.InputObject.ShowType == typeof(IReadOnlyList<string>);
            IReadOnlyList<IStorageItem> selected = [];
            try
            {
                if (save)
                {
                    using var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions());
                    if (file is not null) item.InputObject.Value = LocalPath(file);
                    return;
                }
                selected = folder ? await storage.OpenFolderPickerAsync(new FolderPickerOpenOptions())
                    : await storage.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = multiple });
                if (selected.Count > 0)
                    item.InputObject.Value = multiple ? selected.Select(LocalPath).ToArray() : LocalPath(selected[0]);
            }
            catch (Exception error)
            {
                _ = ServiceManager.Services?.GetService<PluginCore.Notifications.INotificationService>()?.NotifyAsync("Kitopia",
                    Lang.Format("lang.kitopia.nodes.picker_error", error.Message), PluginCore.Notifications.NotificationSeverity.Error);
            }
            finally
            {
                foreach (var entry in selected) entry.Dispose();
            }
        };
        return button;

        static string LocalPath(IStorageItem entry) => entry.TryGetLocalPath() ?? throw new NotSupportedException(entry.Name);
    }

    // Nested content (e.g. browse button text) must use its own template.
    public bool Match(object? data) => data is ConnectorItem;

    private IDataTemplate GetTemplate(string templateName)
    {
        if (templateName == "InputTemplate")
        {
            templateName = TemplateType == "show" ? "ShowInputTemplate" : templateName;
        }

        if (Templates.TryGetResource(templateName, null, out var template) && template is IDataTemplate dataTemplate)
            return dataTemplate;

        throw new InvalidOperationException($"Template '{templateName}' not found in resources.");
    }
}
