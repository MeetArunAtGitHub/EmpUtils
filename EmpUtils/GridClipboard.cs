using System;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EmpUtils
{
    internal static class GridClipboard
    {
        private static readonly ConditionalWeakTable<DataGridView, CopyFeedback> Feedback =
            new ConditionalWeakTable<DataGridView, CopyFeedback>();
        private sealed class CopyFeedback
        {
            private readonly DataGridView grid;
            private readonly Timer timer = new Timer { Interval = 5000 };
            internal DataGridViewRow Row;
            internal CopyFeedback(DataGridView grid)
            {
                this.grid = grid;
                timer.Tick += (sender, args) => Clear();
                grid.CellFormatting += (sender, args) =>
                {
                    if (args.RowIndex < 0 || args.RowIndex >= grid.Rows.Count || grid.Rows[args.RowIndex] != Row) return;
                    args.CellStyle.BackColor = LowLightTheme.CopyBackground;
                    args.CellStyle.ForeColor = LowLightTheme.CopyText;
                    args.CellStyle.SelectionBackColor = args.CellStyle.BackColor;
                    args.CellStyle.SelectionForeColor = LowLightTheme.CopyText;
                };
                grid.DataSourceChanged += (sender, args) => Clear();
                grid.Sorted += (sender, args) => Clear();
                grid.RowsRemoved += (sender, args) => Clear();
                grid.Disposed += (sender, args) => { timer.Dispose(); Row = null; };
            }
            internal void Show(DataGridViewRow row)
            {
                Clear(); Row = row; timer.Start(); Invalidate(row);
            }
            private void Clear()
            {
                timer.Stop(); var previous = Row; Row = null; Invalidate(previous);
            }
            private void Invalidate(DataGridViewRow row)
            {
                if (!grid.IsDisposed && row != null && row.Index >= 0 && row.Index < grid.Rows.Count
                    && grid.Rows[row.Index] == row) grid.InvalidateRow(row.Index);
            }
        }
        internal static bool IsHighlighted(DataGridView grid, int row)
        {
            CopyFeedback feedback;
            return row >= 0 && row < grid.Rows.Count && Feedback.TryGetValue(grid, out feedback)
                && feedback.Row == grid.Rows[row];
        }
        internal static void Attach(Control control)
        {
            // Layouts reparent controls; each grid must have exactly one handler.
            control.ControlAdded -= ControlAdded;
            control.ControlAdded += ControlAdded;
            if (control is DataGridView grid)
            {
                Feedback.GetValue(grid, value => new CopyFeedback(value));
                grid.CellDoubleClick -= CopyDoubleClickedCell;
                grid.CellDoubleClick += CopyDoubleClickedCell;
            }
            foreach (Control child in control.Controls) Attach(child);
        }
        private static void ControlAdded(object sender, ControlEventArgs args) => Attach(args.Control);
        internal static bool CopyCell(DataGridView grid, int row, int column, Action<string> copy)
        {
            if (row < 0 || column < 0 || row >= grid.Rows.Count || column >= grid.Columns.Count
                || grid.Rows[row].IsNewRow) return false;
            string text = Convert.ToString(grid.Rows[row].Cells[column].FormattedValue);
            if (string.IsNullOrEmpty(text)) return false;
            copy(text);
            Feedback.GetValue(grid, value => new CopyFeedback(value)).Show(grid.Rows[row]);
            return true;
        }
        private static void CopyDoubleClickedCell(object sender, DataGridViewCellEventArgs args)
        {
            var grid = (DataGridView)sender;
            try { CopyCell(grid, args.RowIndex, args.ColumnIndex, Clipboard.SetText); }
            catch (ExternalException)
            {
                MessageBox.Show(grid.FindForm(), "The clipboard is busy. Please double-click the cell again.",
                    "Copy cell", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }
    }
}
