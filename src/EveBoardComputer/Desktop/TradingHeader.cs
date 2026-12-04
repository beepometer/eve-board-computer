using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record TradingHeaderProjection(string Wallet, string Escrow, TradingPerformance? Performance,
    string Worth, string WorthAge, IReadOnlyList<double?> WorthHistory, DateTime? WorthAt = null)
{
    internal static TradingHeaderProjection Build(TradingSummary? summary, DateTime now, int days)
    {
        var report = summary?.Performance;
        if (report?.Until != now.Date || (report.Until - report.From).Days != days) report = null;
        var stale = summary?.WorthAt is { } updated && now - updated > TimeSpan.FromHours(2);
        return new(OrderProjection.Isk(summary?.Wallet), OrderProjection.Isk(summary?.BuyEscrow), report,
            OrderProjection.Isk(stale ? null : (decimal?)summary?.NetWorth),
            stale ? $"Stale · {EveTime.Age(summary!.WorthAt!.Value, now)}" : "", summary?.WorthByDay ?? [], summary?.WorthAt);
    }
}

internal static class TradingHeader
{
    internal static Control Cards(TradingHeaderProjection header, int days)
    {
        var report = header.Performance;
        return Cells("*,6,*,6,*,6,*", Metric("Wallet", header.Wallet, $"Buy escrow  {header.Escrow}"),
            new Border(), Metric("Net realized P&L", OrderProjection.Isk(report?.Net),
                report is null ? "" : $"{report.From:MMM d}–{report.Until.AddDays(-1):MMM d}", Profit(report?.Net)),
            new Border(), Metric("Profit / day", OrderProjection.Isk(report?.PerDay),
                report?.PerDay is null ? "" : $"{days} days", Profit(report?.PerDay)),
            new Border(), Metric("Est. net worth", header.Worth, header.WorthAge, points: header.WorthHistory, tip: header.WorthAt is { } at ? $"{EveTime.Stamp(at)} UTC" : null));
    }

    internal static IBrush Profit(decimal? value) => value switch { > 0 => Good, < 0 => Bad, _ => Ink };

    private static Control Metric(string title, string value, string note, IBrush? tone = null, IReadOnlyList<double?>? points = null, string? tip = null)
    {
        var footer = Label(note, Small, Dim);
        Control bottom = footer;
        if (points?.OfType<double>().Any() == true)
        {
            var trend = new WorthTrend(points) { Height = 22, ClipToBounds = true };
            bottom = note.Length == 0 ? trend : Cells("Auto,*", footer, trend);
        }
        var metric = new Grid { RowDefinitions = new("22,26,*") };
        var label = Label(value, Subtitle, tone);
        Grid.SetRow(label, 1);
        Grid.SetRow(bottom, 2);
        metric.Children.AddRange([Label(title, Small, Dim), label, bottom]);
        var card = new Border { Background = Surface, Padding = new Thickness(10, 6, 6, 4), Child = metric };
        ToolTip.SetTip(card, tip);
        return card;
    }

    private sealed class WorthTrend(IReadOnlyList<double?> points) : Control
    {
        public override void Render(DrawingContext context)
        {
            var values = points.OfType<double>().ToArray();
            if (values.Length == 0 || Bounds.Width < 6 || Bounds.Height < 8) return;
            var minimum = values.Min();
            var range = values.Max() - minimum;
            var pen = new Pen(Cyan, 1.4);
            Point? previous = null;
            for (int i = 0; i < points.Count; i++)
            {
                if (points[i] is not { } value) { previous = null; continue; }
                var point = new Point(3 + (Bounds.Width - 6) * i / Math.Max(1, points.Count - 1),
                    4 + (Bounds.Height - 8) * (range > 0 ? 1 - (value - minimum) / range : .5));
                if (previous is { } start) context.DrawLine(pen, start, point);
                else context.DrawEllipse(Cyan, null, point, 1, 1);
                previous = point;
            }
        }
    }
}
