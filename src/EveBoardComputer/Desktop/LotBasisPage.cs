using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using EveBoardComputer.Computer;
using EveBoardComputer.Services;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record LotBasisChoice(TradingBasisGap Gap, string Item)
{
    internal string Label => $"{Item} · {Gap.Pilot} · {EveTime.Stamp(Gap.At.UtcDateTime)}";
}

internal sealed record LotBasisInput(long Units, decimal UnitCost, TradingLotSource Source)
{
    internal static LotBasisInput? Read(TradingBasisGap gap, string? units, string? cost, TradingLotSource? source)
    {
        if (source is null || !long.TryParse(units, NumberStyles.AllowThousands, CultureInfo.CurrentCulture, out var count)
            || count < 1 || count > gap.Units || !decimal.TryParse(cost, NumberStyles.Number, CultureInfo.CurrentCulture, out var price)
            || price is < 0 or > 1_000_000_000_000_000m)
            return null;
        return new(count, price, source.Value);
    }
}

internal static class LotBasisPage
{
    internal static Control Create(LotBasisChoice[] lots, BoardData data, Action<Func<Task>> run, CancellationToken stop,
        Action back, Action<string?> saved)
    {
        var sources = new (string Name, TradingLotSource Kind)[]
        {
            ("Older lot", TradingLotSource.OlderLot), ("Transfer", TradingLotSource.Transfer),
            ("Manufactured", TradingLotSource.Manufactured), ("Other", TradingLotSource.Other)
        };
        var index = 0;
        var saving = false;
        var item = Section("");
        item.Margin = new Thickness(3, 0, 0, 8);
        var location = Caption("");
        var sold = Caption("");
        sold.MinHeight = 24;
        var lot = Picker("Lot", lots.Select(l => l.Label).ToArray(), lots[0].Label, 435, _ => { });
        var source = Picker("Lot source", sources.Select(s => s.Name).ToArray(), null, 175, _ => { });
        var units = TradingInput.Box("Units", "", 175);
        var cost = TradingInput.Box("ISK per unit", "", 175);
        var cancel = BoardControls.Action("Back", back);
        var save = BoardControls.Action("Save basis", null, true);
        save.Click += (_, _) => run(Save);
        location.Margin = sold.Margin = new Thickness(3, 0, 0, 0);
        var sourceRow = Row(Field("Lot source"), source);
        var unitsRow = Row(Field("Units"), units);
        var costRow = Row(Field("ISK per unit"), cost);
        var buttons = Row(save, cancel);
        sourceRow.Margin = new Thickness(0, 3, 0, 26);
        unitsRow.Margin = new Thickness(0, 0, 0, 17);
        costRow.Margin = new Thickness(0, 0, 0, 12);
        var entries = Column(item, location, sold, sourceRow, unitsRow, costRow, buttons);
        if (lots.Length > 1)
        {
            var sale = Row(Field("Sale"), lot);
            sale.Margin = new Thickness(0, 0, 0, 8);
            entries.Children.Insert(0, sale);
        }
        var card = Card(entries);
        card.Padding = new Thickness(16, 14, 16, 17);
        lot.SelectionChanged += (_, _) =>
        {
            if (lot.SelectedIndex < 0) return;
            index = lot.SelectedIndex;
            SelectLot();
        };
        source.SelectionChanged += (_, _) => Validate();
        units.PropertyChanged += TextChanged;
        cost.PropertyChanged += TextChanged;
        SelectLot();
        if (data.Demo)
        {
            source.SelectedIndex = 1;
            cost.Text = lots[0].Gap.SaleId.HasValue ? 91.25m.ToString("N2") : 6_800_000m.ToString("N0");
            Validate();
        }
        return Page(Heading("Lot basis", lots.Length > 1 || lots[0].Gap.SaleId.HasValue), card);

        void SelectLot()
        {
            var selected = lots[index];
            item.Text = selected.Item;
            location.Text = $"{selected.Gap.Pilot} · {selected.Gap.Station}";
            sold.IsVisible = selected.Gap.SaleId.HasValue;
            sold.Text = $"Sold · {EveTime.Stamp(selected.Gap.At.UtcDateTime)}";
            units.Text = selected.Gap.Units.ToString("N0");
            cost.Text = "";
            source.SelectedIndex = -1;
            Validate();
        }

        LotBasisInput? Read() => LotBasisInput.Read(lots[index].Gap, units.Text, cost.Text,
            source.SelectedIndex >= 0 ? sources[source.SelectedIndex].Kind : null);

        void TextChanged(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == TextBox.TextProperty) Validate();
        }

        void Validate() => save.IsEnabled = !saving && Read() is not null;

        async Task Save()
        {
            if (saving || stop.IsCancellationRequested || Read() is not { } input) return;
            if (data.Demo) { back(); return; }
            var gap = lots[index].Gap;
            saving = true;
            lot.IsEnabled = source.IsEnabled = units.IsEnabled = cost.IsEnabled = cancel.IsEnabled = false;
            Validate();
            try
            {
                await Task.Run(() => data.Get<TradingOrderService>().AddBasisAsync(gap, input.Units, input.UnitCost, input.Source, stop), stop);
                if (!stop.IsCancellationRequested) saved(null);
            }
            catch (InvalidOperationException)
            {
                if (!stop.IsCancellationRequested) saved("Lot changed");
            }
            finally
            {
                saving = false;
                lot.IsEnabled = source.IsEnabled = units.IsEnabled = cost.IsEnabled = cancel.IsEnabled = true;
                Validate();
            }
        }
    }
}
