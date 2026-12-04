using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using EveBoardComputer.Computer;
using System.Globalization;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record DamageProjection(FightEvidence Evidence, long Peak, string Incoming, string Outgoing)
{
    internal static DamageProjection From(FightReview fight, FightEvidence evidence) => new(evidence,
        evidence.Damage.Select(p => Math.Max(p.In, p.Out)).DefaultIfEmpty().Max(),
        fight.DamageTaken is { } i ? $"In · {i:N0}" : "In", fight.DamageDealt is { } o ? $"Out · {o:N0}" : "Out");
}

internal sealed class DamageGraph(DamageProjection plot) : Control
{
    internal static (string Mark, IBrush Tone, int Order) Key(string kind) => kind switch
    {
        FightMarker.Contact => ("●", Cyan, 0), FightMarker.Tackle => ("◆", Warn, 1),
        FightMarker.Exit => ("■", Good, 2), FightMarker.Loss => ("■", Bad, 2),
        FightMarker.LogGap => ("▧", Bad, 3), _ => ("▧", Dim, 4)
    };

    public override void Render(DrawingContext context)
    {
        var evidence = plot.Evidence;
        const double left = 52, top = 13, bottom = 66;
        var right = Bounds.Width - 8;
        var span = Math.Max(1, (evidence.End - evidence.Start).TotalSeconds);
        var bar = Math.Clamp((right - left) / (span + 1) / 2, 1, 4);
        double X(DateTime at) => left + bar * 2 + (at - evidence.Start).TotalSeconds / span * (right - left - bar * 4);
        foreach (var gap in evidence.Markers.Where(m => m.Until is not null))
        {
            var rect = new Rect(X(gap.At), top, Math.Max(2, X(gap.Until!.Value) - X(gap.At)), bottom - top);
            using (context.PushClip(rect))
            using (context.PushOpacity(0.4))
                for (double x = rect.X; x < rect.Right + rect.Height; x += 5)
                    context.DrawLine(new Pen(Key(gap.Kind).Tone), new(x, top), new(x - rect.Height, bottom));
        }
        var grid = new Pen(Edge);
        context.DrawLine(grid, new(left, bottom), new(right, bottom));
        if (plot.Peak > 0)
        {
            foreach (var y in new[] { top, (top + bottom) / 2 }) context.DrawLine(grid, new(left, y), new(right, y));
            Text($"{plot.Peak:N0}", left - 5, top - 8, Dim, true);
            Text("0", left - 5, bottom - 8, Dim, true);
            foreach (var point in evidence.Damage)
            {
                Bar(point.In, X(point.At) - bar, Bad);
                Bar(point.Out, X(point.At), Cyan);
            }
        }
        foreach (var marker in evidence.Markers.Where(m => m.Until is null).OrderBy(m => Key(m.Kind).Order))
        {
            var key = Key(marker.Kind);
            Text(key.Mark, X(marker.At) - 4, bottom + (key.Order == 1 ? 12 : 2), key.Tone);
        }
        Text("+0s", left, bottom + 30, Dim);
        if (evidence.End > evidence.Start) Text(EveTime.ElapsedSeconds(evidence.Start, evidence.End), right, bottom + 30, Dim, true);

        void Bar(long value, double x, IBrush brush)
        {
            if (value == 0) return;
            var height = Math.Max(1, (double)value / plot.Peak * (bottom - top));
            context.FillRectangle(brush, new Rect(x, bottom - height, bar, height));
        }
        void Text(string value, double x, double y, IBrush tone, bool alignRight = false)
        {
            var text = new FormattedText(value, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface(Font), Small, tone);
            context.DrawText(text, new(x - (alignRight ? text.Width : 0), y));
        }
    }
}
