using EveBoardComputer.Computer;
using System.Globalization;
using System.Windows.Forms;
using EveBoardComputer.Services;
using Microsoft.Extensions.DependencyInjection;

namespace EveBoardComputer.Tray;

internal sealed partial class MainWindow
{
    private sealed record LotChoice(TradingBasisGap Gap, string Item)
    {
        public override string ToString() => $"{Item} · {Gap.Pilot} · {EveTime.Stamp(Gap.At.UtcDateTime)}";
    }

    private LotChoice[]? _basisDraft;

    private void EditBasis(string? item, TradingBasisGap[] gaps, IReadOnlyDictionary<long, string>? names = null)
    {
        _basisDraft = gaps.Select(gap => new LotChoice(gap, item ?? names?.GetValueOrDefault(gap.TypeId) ?? $"Type {gap.TypeId}"))
            .ToArray();
        ShowPage("Trading");
    }

    private Control BasisEditor(LotChoice[] lots)
    {
        var page = Page();
        page.Controls.Add(Heading("Lot basis", utc: lots.Length > 1 || lots[0].Gap.SaleId.HasValue));
        var card = Column(card: true);
        var chooser = TradingPicker("Lot", 435);
        chooser.Items.AddRange(lots);
        chooser.SelectedIndex = 0;
        if (lots.Length > 1) card.Controls.Add(Row(Field("Sale"), chooser));
        var item = Section("");
        var location = Caption("");
        var sold = Caption("");
        card.Controls.AddRange([item, location, sold]);

        var sources = new[] { ("Older lot", TradingLotSource.OlderLot), ("Transfer", TradingLotSource.Transfer),
            ("Manufactured", TradingLotSource.Manufactured), ("Other", TradingLotSource.Other) };
        var source = TradingPicker("Lot source", 175);
        source.Items.AddRange(sources.Select(s => (object)s.Item1).ToArray());
        var quantity = Input("Units", width: 175);
        var cost = Input("ISK per unit", width: 175);
        var cancel = Action("Back", Close);
        var saving = false;
        var save = ActionButton("Save basis", primary: true);
        BindAction(save, Save);
        card.Controls.Add(Row(Field("Lot source"), source));
        card.Controls.Add(Row(Field("Units"), quantity));
        card.Controls.Add(Row(Field("ISK per unit"), cost));
        card.Controls.Add(Row(save, cancel));
        page.Controls.Add(card);

        chooser.SelectedIndexChanged += (_, _) => SelectLot();
        source.SelectedIndexChanged += (_, _) => Validate();
        quantity.TextChanged += (_, _) => Validate();
        cost.TextChanged += (_, _) => Validate();
        SelectLot();
        if (_computer.IsDemo)
        {
            source.SelectedIndex = 1;
            cost.Text = lots[0].Gap.SaleId.HasValue ? 91.25m.ToString("N2") : 6_800_000m.ToString("N0");
        }
        return page;

        void SelectLot()
        {
            var lot = lots[chooser.SelectedIndex];
            item.Text = lot.Item;
            location.Text = $"{lot.Gap.Pilot} · {lot.Gap.Station}";
            sold.Visible = lot.Gap.SaleId.HasValue;
            sold.Text = $"Sold · {EveTime.Stamp(lot.Gap.At.UtcDateTime)}";
            quantity.Text = lot.Gap.Units.ToString("N0");
            cost.Clear();
            source.SelectedIndex = -1;
            Validate();
        }

        bool Read(out long units, out decimal unitCost)
        {
            var validUnits = long.TryParse(quantity.Text, NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out units)
                && units > 0 && units <= lots[chooser.SelectedIndex].Gap.Units;
            var validCost = decimal.TryParse(cost.Text, NumberStyles.Number, CultureInfo.CurrentCulture, out unitCost)
                && unitCost is >= 0 and <= 1_000_000_000_000_000m;
            return validUnits && validCost && source.SelectedIndex >= 0;
        }

        void Validate() => save.Enabled = !saving && Read(out _, out _);

        async Task Save()
        {
            if (saving || !Read(out var units, out var unitCost)) return;
            if (_computer.IsDemo) { Close(); return; }
            var lot = lots[chooser.SelectedIndex];
            var kind = sources[source.SelectedIndex].Item2;
            saving = true;
            chooser.Enabled = source.Enabled = quantity.Enabled = cost.Enabled = cancel.Enabled = false;
            Validate();
            try
            {
                await Task.Run(() => _services.GetRequiredService<TradingOrderService>()
                    .AddBasisAsync(lot.Gap, units, unitCost, kind, _lifetime.Token), _lifetime.Token);
                _basisDraft = null;
                if (!page.IsDisposed) Close();
            }
            catch (InvalidOperationException)
            {
                if (!page.IsDisposed)
                {
                    Close();
                    Feedback("Lot changed", Theme.Warn);
                }
            }
            finally
            {
                saving = false;
                if (!page.IsDisposed)
                {
                    chooser.Enabled = source.Enabled = quantity.Enabled = cost.Enabled = cancel.Enabled = true;
                    Validate();
                }
            }
        }

        void Close()
        {
            _basisDraft = null;
            ShowPage("Trading");
        }
    }
}
