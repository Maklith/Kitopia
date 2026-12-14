#region

using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using NodifyM.Avalonia.Controls;
using CommunityToolkit.Mvvm.Messaging;
using Kitopia.Desktop.Features.CustomScenario;
using Kitopia.Desktop.Features.CustomScenario.ViewModels.TaskEditor;
using NodifyM.Avalonia.Events;
using PluginCore.CustomScenario;
using Ursa.Controls;
using CustomScenarioModel = Kitopia.Desktop.Features.CustomScenario.CustomScenario;
using DragDrop = Avalonia.Input.DragDrop;
using DragEventArgs = Avalonia.Input.DragEventArgs;
using Point = Avalonia.Point;

#endregion

namespace Kitopia.Desktop.Windows.TaskEditors;

public partial class TaskEditor : UrsaWindow
{
    private Point _lastMousePosition;

    public TaskEditor()
    {
        InitializeComponent();
        Editor.AddHandler(DragDrop.DropEvent, NodifyEditor_Drop);
        Editor.AddHandler(KeyDownEvent, Editor_KeyDown);
        Editor.PointerPressed += (_, args) =>
        {
            if (args.GetCurrentPoint(Editor).Properties.IsRightButtonPressed && args.Source is Visual visual &&
                visual.GetSelfAndVisualAncestors().All(item => item is not Node and not KnotNode and not Connection))
            {
                _lastMousePosition = args.GetPosition(Editor);
                ShowNodeSearch(null);
                args.Handled = true;
            }
        };

        // Track pointer position more reliably using Tunneling and handledEventsToo: true
        this.AddHandler(PointerMovedEvent, (sender, args) =>
        {
            _lastMousePosition = args.GetPosition(Editor);
        }, RoutingStrategies.Tunnel, true);

        WeakReferenceMessenger.Default.Register<RequestNodeSearchMessage>(this, OnNodeSearchRequested);
    }

    private void OnNodeSearchRequested(object recipient, RequestNodeSearchMessage message)
    {
        if (IsActive) ShowNodeSearch(message.Source);
    }

    private void ShowNodeSearch(ConnectorItem? source)
    {
        var point = _lastMousePosition;
        // Calculate canvas location: (LocalPoint - Offset)
        var canvasLocation = point - new Point(Editor.OffsetX, Editor.OffsetY);

        var searchWin = new TaskNodeSearchWindow();
        var vm = new TaskNodeSearchViewModel(source, (TaskEditorViewModel)DataContext, canvasLocation);
        searchWin.DataContext = vm;

        var visualEditor = (Visual)Editor;
        var screenPos = visualEditor.PointToScreen(point);
        if (Screens.ScreenFromPoint(screenPos) is { } screen)
        {
            var area = screen.WorkingArea;
            searchWin.Width = Math.Min(searchWin.Width, area.Width / screen.Scaling);
            searchWin.Height = Math.Min(searchWin.Height, area.Height / screen.Scaling);
            var size = PixelSize.FromSize(new Size(searchWin.Width, searchWin.Height), screen.Scaling);
            screenPos = new PixelPoint(
                Math.Clamp(screenPos.X, area.X, Math.Max(area.X, area.Right - size.Width)),
                Math.Clamp(screenPos.Y, area.Y, Math.Max(area.Y, area.Bottom - size.Height)));
        }
        searchWin.Position = screenPos;

        searchWin.Show(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        TriggerList.ItemsSource = null;
        Editor.RemoveHandler(DragDrop.DropEvent, NodifyEditor_Drop);
        Editor.RemoveHandler(KeyDownEvent, Editor_KeyDown);
        WeakReferenceMessenger.Default.UnregisterAll(this);
    }

    public void LoadTask(CustomScenarioModel name)
    {
        ((TaskEditorViewModel)DataContext).Load(name);
    }

    private void ArrangeNodes_Click(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not TaskEditorViewModel vm || vm.Graph.Nodes.Count == 0) return;
        Editor.UpdateLayout();
        var sizes = new Dictionary<ScenarioNodeBase, Size>();
        foreach (var view in Editor.GetVisualDescendants().OfType<BaseNode>())
            if (view.DataContext is ScenarioNodeBase node) sizes[node] = view.Bounds.Size;
        if (vm.Graph.Nodes.Any(node => !sizes.ContainsKey(node))) return;

        var extent = vm.ArrangeNodes(sizes);
        // Programmatic Location bindings do not raise Nodify's drag event.
        foreach (var connector in Editor.GetVisualDescendants().OfType<Connector>()) connector.UpdateAnchor();
        if (Editor.Parent is Control viewport)
            Editor.Zoom = Math.Clamp(Math.Min(viewport.Bounds.Width / extent.Width, viewport.Bounds.Height / extent.Height), 0.1, 1);
        Editor.ViewTranslateTransform.X = Editor.OffsetX = 0;
        Editor.ViewTranslateTransform.Y = Editor.OffsetY = 0;
    }

    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is Visual visual && visual.GetSelfAndVisualAncestors().Any(item => item is TextBox or ComboBox)) return;
        if (e.Key == Key.Space)
        {
            e.Handled = true;
            ShowNodeSearch(null);
            return;
        }
        if (e.Key != Key.Delete) return;

        var vm = (TaskEditorViewModel)DataContext!;
        foreach (var node in Editor.GetSelectedNode().ToList())
        {
            if (node.DataContext is ScenarioNodeBase scenarioNode)
                vm.DelNodeCommand.Execute(scenarioNode);
        }
    }

    private void NodifyEditor_Drop(object? sender, DragEventArgs e)
    {
        if (TaskEditorViewModel.CurrentDragPayload is ScenarioMethodNode fromListNode)
        {
            var command = Add.Command;
            if (command != null &&
                command.CanExecute(fromListNode)) // Check if the command is not null and can be executed
            {
                var point = e.GetPosition(Editor);
                point -= new Point(Editor.ViewTranslateTransform.X, Editor.ViewTranslateTransform.Y);
                fromListNode.Location = point;
                command.Execute(fromListNode); // Pass null or any other parameter as needed
            }
        }
    }

    private void NodifyEditor_DragOver(object sender, DragEventArgs e)
    {
        //throw new System.NotImplementedException();
    }

    private void NodifyEditor_DragEnter(object sender, DragEventArgs e)
    {
        //throw new System.NotImplementedException();
    }

    private void NodifyEditor_DragLeave(object sender, DragEventArgs e)
    {
        //throw new System.NotImplementedException();
    }

    public void BaseConnection_OnSplit(object sender, ConnectionEventArgs e)
    {
        if (e.Connection is ConnectionItem connection)
        {
            var vm = (TaskEditorViewModel)DataContext;
            vm.SplitConnection(connection, e.SplitLocation);
        }
    }

    private void AutoTriggerCheckBox_OnClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { DataContext: KeyValuePair<string, CustomScenarioTriggerInfo> trigger } checkBox ||
            DataContext is not TaskEditorViewModel vm)
        {
            return;
        }

        var isEnabled = checkBox.IsChecked == true;
        var scenario = vm.Scenario;
        if (isEnabled == scenario.AutoTriggers.Contains(trigger.Key))
        {
            return;
        }

        WeakReferenceMessenger.Default.Send(new CustomScenarioChangeMsg
        {
            Type = 1,
            Name = trigger.Key,
            CustomScenario = scenario
        });

        if (isEnabled)
        {
            scenario.AutoTriggers.Add(trigger.Key);
        }
        else
        {
            scenario.AutoTriggers.Remove(trigger.Key);
        }

        vm.IsModified = true;
    }
}
