using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.VisualTree;

namespace EveBoardComputer.Desktop;

/// <summary>Keep variable-height rows in the scroll range, but only draw and hit-test complete rows.</summary>
internal sealed class WholeRowListBox : ListBox
{
    private ScrollContentPresenter? _viewport;

    internal WholeRowListBox()
    {
        Background = BoardControls.Surface;
        ScrollViewer.SetHorizontalScrollBarVisibility(this, ScrollBarVisibility.Disabled);
        LayoutUpdated += (_, _) =>
        {
            _viewport ??= this.GetVisualDescendants().OfType<ScrollContentPresenter>().FirstOrDefault();
            if (_viewport is null) return;
            foreach (var row in GetRealizedContainers())
            {
                var origin = row.TranslatePoint(default, _viewport);
                if (origin is null) continue;
                var visible = origin.Value.Y >= -0.5 && origin.Value.Y + row.Bounds.Height <= _viewport.Bounds.Height + 0.5;
                row.Opacity = visible ? 1 : 0;
                row.IsHitTestVisible = visible;
            }
        };
    }

    protected override Type StyleKeyOverride => typeof(ListBox);
    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        _viewport = null;
    }
}
