using System;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EmpUtils
{
    internal static class GridClipboard
    {
        internal static void Attach(Control control)
        {
            // Layouts reparent controls; each grid must have exactly one handler.
            control.ControlAdded -= ControlAdded;
            control.ControlAdded += ControlAdded;
            if (control is DataGridView grid)
            {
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
            copy(text); return true;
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
