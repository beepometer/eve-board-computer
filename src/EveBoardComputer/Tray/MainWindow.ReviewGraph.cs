using System.Drawing;
using System.Windows.Forms;
using EveBoardComputer.Computer;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private static readonly Color DamageIn = Theme.Bad;
    private static readonly Color DamageOut = Theme.Cyan;

    private static Control EvidenceGraph(FightReview fight, FightEvidence evidence)
    {
        var card = Column(card: true);
        card.Controls.Add(Section("Logged damage"));
        if (evidence.Damage.Count > 0)
            card.Controls.Add(Row(Key(fight.DamageTaken is { } incoming ? $"In · {incoming:N0}" : "In", DamageIn),
                Key(fight.DamageDealt is { } outgoing ? $"Out · {outgoing:N0}" : "Out", DamageOut)));
        else
            card.Controls.Add(Caption(evidence.HasLogGap ? "Partial log" : "No damage logged"));

        var graph = new Panel
        {
            Size = new Size(PageWidth - 34, 116), Margin = new Padding(0, 0, 0, 3),
            AccessibleName = "Logged damage in and out by second, UTC", AccessibleRole = AccessibleRole.Chart
        };
        graph.Paint += (_, args) => PaintEvidence(graph, args.Graphics, evidence);
        card.Controls.Add(graph);

        var markerKey = Row();
        foreach (var marker in evidence.Markers.DistinctBy(m => m.Kind).OrderBy(m => MarkerStyle(m.Kind).Order))
        {
            var style = MarkerStyle(marker.Kind);
            markerKey.Controls.Add(Key(marker.Label, style.Color, style.Symbol));
        }
        card.Controls.Add(markerKey);
        return card;

        static Control Key(string label, Color color, string symbol = "■")
        {
            var key = Row();
            key.Margin = new Padding(0, 0, 13, 0);
            key.Controls.Add(Caption(symbol, color: color).Also(l => l.Margin = new Padding(0, 1, 5, 1)));
            key.Controls.Add(Caption(label).Also(l => l.Margin = new Padding(0, 1, 0, 1)));
            return key;
        }
    }

    private static (string Symbol, Color Color, int Order) MarkerStyle(string kind) => kind switch
    {
        FightMarker.Contact => ("●", Theme.Cyan, 0),
        FightMarker.Tackle => ("◆", Theme.Warn, 1),
        FightMarker.Exit => ("■", Theme.Good, 2),
        FightMarker.Loss => ("■", Theme.Bad, 2),
        FightMarker.LogGap => ("▧", Theme.Bad, 3),
        _ => ("▧", Theme.Dim, 4)
    };

    private static void PaintEvidence(Control graph, Graphics graphics, FightEvidence evidence)
    {
        var scale = graphics.DpiX / 96;
        var left = (int)(52 * scale);
        var width = graph.Width - left - (int)(8 * scale);
        var top = (int)(13 * scale);
        var bottom = graph.Height - (int)(50 * scale);
        var height = bottom - top;
        if (height <= 0 || width <= 0) return;
        var span = Math.Max(1, (evidence.End - evidence.Start).TotalSeconds);
        var peak = evidence.Damage.Select(d => Math.Max(d.In, d.Out)).DefaultIfEmpty().Max();
        var bar = (float)Math.Clamp(width / (span + 1) / 2, scale, 4 * scale);
        var xStart = left + bar * 2;
        var xEnd = left + width - bar * 2;
        float X(DateTime at) => xStart + (float)((at - evidence.Start).TotalSeconds / span) * (xEnd - xStart);

        foreach (var gap in evidence.Markers.Where(m => m.Until is not null))
        {
            var color = MarkerStyle(gap.Kind).Color;
            using var brush = new System.Drawing.Drawing2D.HatchBrush(System.Drawing.Drawing2D.HatchStyle.ForwardDiagonal,
                Color.FromArgb(100, color), Color.FromArgb(20, color));
            graphics.FillRectangle(brush, X(gap.At), top, Math.Max(2 * scale, X(gap.Until!.Value) - X(gap.At)), height);
        }

        using var grid = new Pen(Theme.Border, scale);
        graphics.DrawLine(grid, left, bottom, left + width, bottom);
        if (peak > 0)
        {
            graphics.DrawLine(grid, left, top, left + width, top);
            graphics.DrawLine(grid, left, top + height / 2, left + width, top + height / 2);
            Draw($"{peak:N0}", left - (int)(5 * scale), top - (int)(8 * scale), Theme.Dim, right: true);
            Draw("0", left - (int)(5 * scale), bottom - (int)(8 * scale), Theme.Dim, right: true);

            using var damageIn = new SolidBrush(DamageIn);
            using var damageOut = new SolidBrush(DamageOut);
            foreach (var point in evidence.Damage)
            {
                var x = X(point.At);
                if (point.In > 0) Bar(damageIn, x - bar, point.In);
                if (point.Out > 0) Bar(damageOut, x, point.Out);
            }
        }

        foreach (var marker in evidence.Markers.Where(m => m.Until is null).OrderBy(m => MarkerStyle(m.Kind).Order))
        {
            var (symbol, color, order) = MarkerStyle(marker.Kind);
            var y = bottom + (int)((order == 1 ? 12 : 2) * scale);
            Draw(symbol, (int)(X(marker.At) - 6 * scale), y, color);
        }
        var timeY = bottom + (int)(30 * scale);
        var startTime = EveTime.Clock(evidence.Start);
        var endTime = EveTime.Clock(evidence.End);
        Draw(startTime, left, timeY, Theme.Dim);
        if (startTime != endTime)
            Draw(endTime, left + width, timeY, Theme.Dim, right: true);

        void Bar(Brush brush, float x, long amount)
        {
            var h = Math.Max(scale, (float)amount / peak * height);
            graphics.FillRectangle(brush, x, bottom - h, bar, h);
        }

        void Draw(string text, int x, int y, Color color, bool right = false)
        {
            const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix;
            if (right) x -= TextRenderer.MeasureText(graphics, text, Theme.Small, Size.Empty, flags).Width;
            TextRenderer.DrawText(graphics, text, Theme.Small, new Point(x, y), color, flags);
        }
    }
}
