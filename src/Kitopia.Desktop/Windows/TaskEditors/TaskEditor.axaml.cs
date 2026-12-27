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
    private Rect[]? _previewLayout;
    private bool _arrangePreview;
    private bool _nodesMoved;

    public TaskEditor()
    {
        InitializeComponent();
        // Nodify's default alignment list is shared across editor windows.
        Editor.AlignmentLine = [];
        Editor.Loaded += (_, _) =>
        {
            // Nodify resets offsets in OnLoaded. Fit the measured graph on the next pass.
            if (DataContext is not TaskEditorViewModel { IsPreview: true }) Editor.LayoutUpdated += FitLoadedGraph;
            Editor.InvalidateMeasure();
        };
        Editor.AddHandler(DragDrop.DropEvent, NodifyEditor_Drop);
        Editor.AddHandler(BaseNode.LocationChangedEvent, (object? _, NodeLocationEventArgs _) => _nodesMoved = true);
        Editor.AddHandler(PointerReleasedEvent, (_, _) =>
        {
            if (!_nodesMoved) return;
            _nodesMoved = false;
            TryLayoutGraph(arrange: false, fit: false);
        }, RoutingStrategies.Bubble, handledEventsToo: true);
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
        if (DataContext is not TaskEditorViewModel { CanEdit: true }) return;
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
        Editor.LayoutUpdated -= FitLoadedGraph;
        Editor.LayoutUpdated -= RefreshRoutes;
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

    internal void LoadPreview(CustomScenarioModel snapshot, bool arrange)
    {
        Editor.LayoutUpdated -= FitLoadedGraph;
        LoadTask(snapshot);
        _arrangePreview = arrange;
        // Wait for the new snapshot's node templates, including on the first Show().
        Editor.LayoutUpdated += FitLoadedGraph;
        Editor.InvalidateMeasure();
    }

    private void FitLoadedGraph(object? sender, EventArgs e)
    {
        if (Editor.IsLoaded && TryLayoutGraph(_arrangePreview)) Editor.LayoutUpdated -= FitLoadedGraph;
    }

    private void Connection_Loaded(object? sender, RoutedEventArgs e)
    {
        // A split or paste can create several wires in one layout pass.
        Editor.LayoutUpdated -= RefreshRoutes;
        Editor.LayoutUpdated += RefreshRoutes;
        Editor.InvalidateArrange();
    }

    private void RefreshRoutes(object? sender, EventArgs e)
    {
        Editor.LayoutUpdated -= RefreshRoutes;
        TryLayoutGraph(arrange: false, fit: false);
    }

    private void ArrangeNodes_Click(object? sender, RoutedEventArgs e)
    {
        Editor.UpdateLayout();
        TryLayoutGraph(arrange: true);
    }

    private bool TryLayoutGraph(bool arrange, bool fit = true)
    {
        if (DataContext is not TaskEditorViewModel vm || vm.Graph.Nodes.Count == 0) return true;
        if (Editor.Parent is not Control viewport || viewport.Bounds.Width <= 0 || viewport.Bounds.Height <= 0)
            return false;

        var sizes = new Dictionary<ScenarioNodeBase, Size>();
        foreach (var view in Editor.GetVisualDescendants().OfType<BaseNode>())
            if (view.DataContext is ScenarioNodeBase node && view.Bounds.Width > 0 && view.Bounds.Height > 0)
                sizes[node] = view.Bounds.Size;
        if (vm.Graph.Nodes.Any(node => !sizes.ContainsKey(node))) return false;

        if (arrange)
        {
            vm.ArrangeNodes(sizes, viewport.Bounds.Size);
            foreach (var connector in Editor.GetVisualDescendants().OfType<Connector>()) connector.UpdateAnchor();
        }
        var bounds = ScenarioConnection.RouteRows(Editor, sizes);
        if (!fit) return true;
        if (vm.IsPreview)
        {
            // Every refresh replaces the node instances, even for metadata-only edits.
            var layout = vm.Graph.Nodes.Select(node => new Rect(node.Location, sizes[node])).ToArray();
            if (_previewLayout != null && _previewLayout.SequenceEqual(layout)) return true;
            _previewLayout = layout;
        }

        if (arrange || vm.IsPreview || bounds.Width > viewport.Bounds.Width || bounds.Height > viewport.Bounds.Height)
            FitGraph(Editor, bounds.Inflate(32), viewport.Bounds.Size);
        return true;
    }

    internal static void FitGraph(NodifyEditor editor, Rect extent, Size viewport)
    {
        editor.Zoom = Math.Clamp(Math.Min(viewport.Width / extent.Width, viewport.Height / extent.Height), 0.1, 1);
        editor.ViewTranslateTransform.X = editor.OffsetX = Math.Max(0, (viewport.Width / editor.Zoom - extent.Width) / 2) - extent.X;
        editor.ViewTranslateTransform.Y = editor.OffsetY = Math.Max(0, (viewport.Height / editor.Zoom - extent.Height) / 2) - extent.Y;
    }

    private void Editor_KeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not TaskEditorViewModel { CanEdit: true }) return;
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
        if (DataContext is not TaskEditorViewModel { CanEdit: true }) return;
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
