using System.Drawing;
using System.Windows.Forms;

namespace EveBoardComputer.Tray;

internal sealed class WholeRowGrid : DataGridView
{
    private bool _revealQueued;

    internal bool IsPartialRow(int index)
    {
        if (index < 0 || index == FirstDisplayedScrollingRowIndex) return false;
        var visible = GetRowDisplayRectangle(index, cutOverflow: true);
        return visible.Height > 0 && visible.Height < Rows.SharedRow(index).Height;
    }

    protected override void OnRowPrePaint(DataGridViewRowPrePaintEventArgs e)
    {
        base.OnRowPrePaint(e);
        if (!IsPartialRow(e.RowIndex)) return;

        // Keep the native scroll range and selection. Paint the leftover viewport as empty space.
        using var background = new SolidBrush(BackgroundColor);
        e.Graphics.FillRectangle(background, GetRowDisplayRectangle(e.RowIndex, cutOverflow: true));
        e.Handled = true;
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (!IsPartialRow(HitTest(e.X, e.Y).RowIndex))
            base.OnMouseDown(e);
    }

    protected override void OnCurrentCellChanged(EventArgs e)
    {
        base.OnCurrentCellChanged(e);
        QueueReveal();
    }

    protected override void OnRowHeightChanged(DataGridViewRowEventArgs e)
    {
        base.OnRowHeightChanged(e);
        QueueReveal();
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        QueueReveal();
    }

    private void QueueReveal()
    {
        if (_revealQueued || !IsHandleCreated || CurrentCell is null) return;
        _revealQueued = true;
        BeginInvoke(() =>
        {
            _revealQueued = false;
            RevealCurrentRow();
        });
    }

    internal void RevealCurrentRow()
    {
        if (!Visible || CurrentCell is not { } cell) return;
        // WinForms can select a partly visible row. Move the viewport only as far as needed to show it.
        while (IsPartialRow(cell.RowIndex))
        {
            var first = FirstDisplayedScrollingRowIndex;
            if (first < 0) return;
            var next = Rows.GetNextRow(first, DataGridViewElementStates.Visible);
            if (next < 0 || next > cell.RowIndex) return;
            FirstDisplayedScrollingRowIndex = next;
            if (FirstDisplayedScrollingRowIndex == first) return;
        }
    }
}
