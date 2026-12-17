using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Media;
using Avalonia.VisualTree;
using Kitopia.Desktop.Features.CustomScenario;
using NodifyM.Avalonia.Controls;
using PluginCore.CustomScenario;

namespace Kitopia.Desktop.Windows.TaskEditors;

public sealed class ScenarioConnection : Connection
{
    private (Point From, Point To, double Exit, double First, double Last, double? Gutter, double Bend)? _route;

    protected override Type StyleKeyOverride => typeof(Connection);

    internal static Rect RouteRows(NodifyEditor editor, IReadOnlyDictionary<ScenarioNodeBase, Size> sizes)
    {
        // Recover rows once from the measured boxes, including on open of a saved layout.
        var rows = new Dictionary<ScenarioNodeBase, int>();
        var gaps = new List<(double Middle, double HalfHeight)>();
        var right = new Dictionary<(int Row, double X), double>();
        var extent = default(Rect);
        foreach (var (model, size) in sizes.OrderBy(pair => pair.Key.Location.Y))
        {
            var bounds = new Rect(model.Location, size);
            if (rows.Count > 0 && bounds.Top - extent.Bottom >= 64)
                gaps.Add(((extent.Bottom + bounds.Top) / 2, (bounds.Top - extent.Bottom) / 2));
            extent = rows.Count == 0 ? bounds : extent.Union(bounds);
            rows[model] = gaps.Count;
            var column = (gaps.Count, bounds.Left);
            right[column] = Math.Max(bounds.Right, right.GetValueOrDefault(column, bounds.Right));
        }

        // Keep forward links above the first row clear of the return sweep below it.
        gaps.Add((extent.Bottom + 16, 16));
        gaps.Add((extent.Top - 16, 16));
        var lanes = new int[gaps.Count];
        var gutters = 0;
        foreach (var line in editor.GetVisualDescendants().OfType<ScenarioConnection>())
        {
            if (line.DataContext is not ConnectionItem edge) continue;
            var from = edge.Source.Source;
            var to = edge.Target.Source;
            var previous = line._route;
            line._route = null;
            if (rows.TryGetValue(from, out var start) && rows.TryGetValue(to, out var end) && start <= end)
            {
                var exit = right[(start, from.Location.X)];
                if (start < end || (to.Location.X - exit > 192 && right.Keys.Any(c =>
                        c.Row == start && c.X > exit && c.X < to.Location.X)))
                {
                    var firstGap = start == 0 && end == 0 ? gaps.Count - 1 : start;
                    var lastGap = end <= start + 1 ? firstGap : end - 1;
                    var first = NextLane(firstGap);
                    var last = firstGap == lastGap ? first : NextLane(lastGap);
                    double? gutter = end <= start + 1 ? null : extent.Left - 12 - gutters++ % 3 * 8;
                    var bend = Math.Min(26, Math.Min(gaps[firstGap].HalfHeight, gaps[lastGap].HalfHeight) * 0.44);
                    if (start == end) bend = -bend;
                    line._route = (from.Location, to.Location, exit, first, last, gutter, bend);
                }
            }
            line.Classes.Set("data", edge.Source.InputObject.SerializeType != typeof(NodeConnectorClass));
            if (previous != line._route) line.InvalidateGeometry();
        }
        return extent;

        double NextLane(int gap)
        {
            var lane = lanes[gap]++ % 7;
            var (middle, halfHeight) = gaps[gap];
            return middle + (lane % 2 == 0 ? -lane : lane + 1) * Math.Min(3.5, halfHeight / 14);
        }
    }

    protected override ((Point ArrowStartSource, Point ArrowStartTarget), (Point ArrowEndSource, Point ArrowEndTarget))
        DrawLineGeometry(StreamGeometryContext context, Point source, Point target)
    {
        if (_route is not { } route || DataContext is not ConnectionItem edge ||
            route.From != edge.Source.Source.Location || route.To != edge.Target.Source.Location)
        {
            // Nodify’s horizontal control points collapse to a straight line for aligned ports.
            var width = target.X - source.X;
            if (width < 24 || Math.Abs(target.Y - source.Y) > 2)
                return base.DrawLineGeometry(context, source, target);

            var mid = new Point(source.X + width / 2, (source.Y + target.Y) / 2 - Math.Min(12, width / 10));
            var tangent = new Vector(width / 5, 0);
            context.BeginFigure(source, false);
            context.CubicBezierTo(source + tangent, mid - tangent, mid);
            context.CubicBezierTo(mid + tangent, target - tangent, target);
            context.EndFigure(false);
            return ((target, source), (source, target));
        }

        // Horizontal tangents at the sockets, vertical tangents in the column gaps.
        // The long sweep changes height across the gap instead of drawing a horizontal rail.
        var right = Math.Max(source.X, route.Exit) + 28;
        var left = target.X - 28;
        var first = route.First - route.Bend;
        var last = route.Last + route.Bend;
        var exit = new Point(right, (source.Y + first) / 2);
        var entry = new Point(left, (target.Y + last) / 2);
        context.BeginFigure(source, false);
        context.CubicBezierTo(new Point(right, source.Y), new Point(right, source.Y), exit);
        if (route.Gutter is { } gutter)
        {
            var middle = new Point(gutter, (first + last) / 2);
            Sweep(exit, middle, first, route.First + route.Bend);
            Sweep(middle, entry, route.Last - route.Bend, last);
        }
        else Sweep(exit, entry, first, last);
        context.CubicBezierTo(new Point(left, target.Y), new Point(left, target.Y), target);
        context.EndFigure(false);
        return ((target, source), (source, target));

        void Sweep(Point a, Point b, double y1, double y2)
        {
            var dx = b.X - a.X;
            var turn = Math.Clamp(dx / 4, -64, 64);
            context.CubicBezierTo(new Point(a.X, y1), new Point(a.X, y1), new Point(a.X + turn, y1));
            context.CubicBezierTo(new Point(a.X + dx * 0.45, y1), new Point(b.X - dx * 0.45, y2), new Point(b.X - turn, y2));
            context.CubicBezierTo(new Point(b.X, y2), new Point(b.X, y2), b);
        }
    }
}
