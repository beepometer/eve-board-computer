using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using static EveBoardComputer.Desktop.BoardControls;

namespace EveBoardComputer.Desktop;

internal sealed record TradingColumn(string Name, int Weight, bool Right = false, string? Tip = null);
internal sealed record TradingCell(string Text, string? Detail = null, string? Tone = null,
    string? Secondary = null, string? SecondaryTone = null, bool Wrap = false);

internal sealed class TradingTable<TRow, TKey>(string name, Func<TRow, TKey> key, Func<TRow, TradingCell[]> cells,
    Action selectionChanged) where TRow : class where TKey : notnull
{
    private readonly WholeRowListBox _list = new() { Padding = new(0), BorderThickness = new(0) };
    private readonly Border _header = new();
    private readonly TextBlock _empty = Label("", Body, Dim);
    private readonly ContentControl _emptyContent = new()
    {
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
    };
    private TradingColumn[] _columns = [];
    private string _widths = "";
    private int _rowHeight, _firstCellInset, _verticalPadding;
    private double? _lineHeight;
    private bool _updating;
    private TRow[] _rows = [];
    private TKey? _key;
    private bool _hasKey;

    internal Grid View { get; } = new() { Background = Surface, RowDefinitions = new("32,*") };
    internal TRow? Selected => _list.SelectedItem as TRow;
    internal bool HasRows => _rows.Length > 0;

    internal void Initialize()
    {
        AutomationProperties.SetName(_list, name);
        TradingRowStyle.Apply(_list);
        _list.ItemTemplate = new FuncDataTemplate<TRow>((item, _) => item is null ? null : BuildRow(item));
        _list.SelectionChanged += (_, _) =>
        {
            if (_updating) return;
            _hasKey = Selected is not null;
            if (Selected is { } row) _key = key(row);
            selectionChanged();
        };
        Grid.SetRow(_list, 1);
        Grid.SetRow(_emptyContent, 1);
        View.Children.AddRange([_header, _list, _emptyContent]);
    }

    internal void Columns(TradingColumn[] columns, int height, Action<int>? sort = null,
        int verticalPadding = 4, int firstCellInset = 8, double? lineHeight = null)
    {
        _columns = columns;
        _widths = string.Join(",", columns.Select(c => $"{c.Weight}*"));
        _rowHeight = height;
        _firstCellInset = firstCellInset;
        _verticalPadding = verticalPadding;
        _lineHeight = lineHeight;
        _header.Child = Cells(_widths, columns.Select((column, i) =>
        {
            var label = Label(column.Name, Small, Dim);
            label.TextAlignment = column.Right ? TextAlignment.Right : TextAlignment.Left;
            label.TextWrapping = TextWrapping.NoWrap;
            if (sort is null)
            {
                label.Margin = new Thickness(8, 0);
                return (Control)label;
            }
            var button = BoardControls.Action(column.Name, () => sort(i), height: 32);
            button.Content = label;
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Stretch;
            button.Padding = new Thickness(8, 0, column.Right ? 23 : 8, 0);
            button.BorderThickness = new Thickness(0);
            ToolTip.SetTip(button, column.Tip ?? column.Name);
            return button;
        }).ToArray());
    }

    internal void ResetSelection()
    {
        _hasKey = false;
        _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault()?.ScrollToHome();
    }

    internal void RestoreSelection(TKey selected)
    {
        _key = selected;
        _hasKey = true;
    }

    internal void Show(TRow[] rows, string empty, bool autoSelect, Control? emptyContent = null, bool showEmptyHeader = false)
    {
        if (!_rows.SequenceEqual(rows))
        {
            var scroll = _list.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault();
            var offset = scroll?.Offset;
            _updating = true;
            _rows = rows;
            _list.ItemsSource = rows;
            var selection = _hasKey ? rows.FirstOrDefault(row => EqualityComparer<TKey>.Default.Equals(key(row), _key)) : null;
            _list.SelectedItem = selection ?? (autoSelect ? rows.FirstOrDefault() : null);
            if (Selected is { } selected)
            {
                _key = key(selected);
                _hasKey = true;
            }
            _updating = false;
            if (scroll is not null && offset is { } previous) scroll.Offset = previous;
        }
        _empty.Text = empty;
        _emptyContent.Content = emptyContent ?? _empty;
        _emptyContent.IsVisible = rows.Length == 0;
        _list.IsVisible = rows.Length > 0;
        _header.IsVisible = showEmptyHeader || rows.Length > 0;
        View.RowDefinitions[0].Height = new GridLength(_header.IsVisible ? 32 : 0);
    }

    private Border BuildRow(TRow row)
    {
        var contents = cells(row).Select((cell, i) =>
        {
            var top = Label(cell.Text, Body, Tone(cell.Tone));
            top.TextAlignment = _columns[i].Right ? TextAlignment.Right : TextAlignment.Left;
            top.TextWrapping = cell.Wrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
            top.TextTrimming = TextTrimming.CharacterEllipsis;
            if (_lineHeight is { } height) top.LineHeight = height;
            var cellView = Column(top);
            if (cell.Secondary is { Length: > 0 } secondary)
            {
                var bottom = Label(secondary, Small, Tone(cell.SecondaryTone ?? "dim"));
                bottom.TextAlignment = top.TextAlignment;
                bottom.TextWrapping = TextWrapping.NoWrap;
                bottom.TextTrimming = TextTrimming.CharacterEllipsis;
                cellView.Children.Add(bottom);
            }
            cellView.VerticalAlignment = VerticalAlignment.Center;
            var border = new Border { Child = cellView, Padding = new Thickness(8, 0, i == 0 ? _firstCellInset : 8, 0) };
            ToolTip.SetTip(border, cell.Detail ?? (cell.Secondary is { Length: > 0 } sub ? $"{cell.Text}\n{sub}" : cell.Text));
            return (Control)border;
        }).ToArray();
        return TradingRowStyle.Row(Cells(_widths, contents), _rowHeight, _verticalPadding);
    }

    private static IBrush Tone(string? tone) => tone switch { "good" => Good, "bad" => Bad, "warn" => Warn, "dim" => Dim, _ => Ink };
}
