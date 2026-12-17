using System;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EmpUtils
{
    internal static class LowLightTheme
    {
        internal static bool IsDark { get; private set; } = true;
        internal static ThemePreferenceStore PreferenceStore { get; set; } = new ThemePreferenceStore(
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "EmpUtils", "appearance.xml"));
        private sealed class ControlRole { internal bool Surface; }
        private static readonly ConditionalWeakTable<Control, ControlRole> Roles = new ConditionalWeakTable<Control, ControlRole>();
        internal static void LoadPreference() => ChangeTheme(PreferenceStore.LoadDark(), false);
        internal static void ChangeTheme(bool dark, bool persist = true)
        {
            IsDark = dark;
            foreach (var form in Application.OpenForms.Cast<Form>().ToArray())
            {
                if (form.IsDisposed) continue;
                form.SuspendLayout(); Apply(form);
                foreach (ComboBox selector in form.Controls.Find("themeSelector", true))
                    selector.SelectedIndex = dark ? 1 : 0;
                form.ResumeLayout(true); form.Invalidate(true);
            }
            if (!persist) return;
            try { PreferenceStore.Save(dark); }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                MessageBox.Show("The theme changed for this session, but could not be saved: " + ex.Message,
                    "EmpUtils appearance", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }
        internal static Color Window => IsDark ? Color.FromArgb(24, 29, 36) : Color.FromArgb(243, 246, 250);
        internal static Color Surface => IsDark ? Color.FromArgb(30, 37, 46) : Color.FromArgb(255, 255, 255);
        internal static Color Input => IsDark ? Color.FromArgb(39, 48, 60) : Color.FromArgb(255, 255, 255);
        internal static Color Text => IsDark ? Color.FromArgb(226, 233, 242) : Color.FromArgb(32, 47, 67);
        internal static Color Muted => IsDark ? Color.FromArgb(166, 182, 201) : Color.FromArgb(83, 101, 124);
        internal static Color Header => IsDark ? Color.FromArgb(43, 55, 70) : Color.FromArgb(229, 236, 245);
        internal static Color Border => IsDark ? Color.FromArgb(66, 82, 101) : Color.FromArgb(207, 217, 229);
        internal static Color Selection => IsDark ? Color.FromArgb(55, 82, 113) : Color.FromArgb(215, 231, 251);
        internal static Color ErrorBackground => IsDark ? Color.FromArgb(74, 43, 49) : Color.FromArgb(255, 235, 235);
        internal static Color ErrorSelection => IsDark ? Color.FromArgb(105, 51, 61) : Color.FromArgb(250, 207, 207);
        internal static Color SuccessBackground => IsDark ? Color.FromArgb(36, 67, 52) : Color.FromArgb(230, 245, 233);
        internal static Color SuccessSelection => IsDark ? Color.FromArgb(46, 95, 66) : Color.FromArgb(202, 230, 208);
        internal static Color CopyBackground => IsDark ? Color.FromArgb(98, 79, 32) : Color.FromArgb(255, 243, 168);
        internal static Color CopyText => IsDark ? Color.FromArgb(255, 237, 178) : Color.FromArgb(32, 47, 67);
        internal static Color ShortCallBackground => IsDark ? Color.FromArgb(49, 56, 66) : Color.FromArgb(211, 211, 211);
        internal static Color WarningBackground => IsDark ? Color.FromArgb(68, 60, 40) : Color.FromArgb(250, 250, 210);

        internal static void Install(Form form, bool themeSelector = true)
        {
            form.Load += (sender, args) => { if (themeSelector) AddSelector(form); Apply(form); };
            form.Shown += (sender, args) => Apply(form);
            form.HandleCreated += (sender, args) => DarkCaption(form);
        }
        internal static void Apply(Control control)
        {
            Color oldBackground = control.BackColor;
            var role = Roles.GetValue(control, value => new ControlRole { Surface = value.BackColor.ToArgb() == Color.White.ToArgb() });
            control.ControlAdded -= Added;
            control.ControlAdded += Added;
            if (control.ContextMenuStrip != null) StyleMenu(control.ContextMenuStrip);
            if (control is Form form)
            {
                form.BackColor = Window; form.ForeColor = Text; DarkCaption(form);
            }
            else if (control is DataGridView grid)
            {
                grid.BackgroundColor = Surface; grid.ForeColor = Text; grid.GridColor = Border;
                grid.EnableHeadersVisualStyles = false;
                grid.DefaultCellStyle.BackColor = Surface; grid.DefaultCellStyle.ForeColor = Text;
                grid.DefaultCellStyle.SelectionBackColor = Selection; grid.DefaultCellStyle.SelectionForeColor = Text;
                grid.AlternatingRowsDefaultCellStyle.BackColor = IsDark ? Color.FromArgb(34, 43, 54) : Color.FromArgb(248, 250, 253);
                grid.AlternatingRowsDefaultCellStyle.ForeColor = Text;
                foreach (var style in new[] { grid.ColumnHeadersDefaultCellStyle, grid.RowHeadersDefaultCellStyle })
                {
                    style.BackColor = Header; style.ForeColor = Text;
                    style.SelectionBackColor = Selection; style.SelectionForeColor = Text;
                }
                grid.BorderStyle = BorderStyle.None;
                return;
            }
            else if (control is TextBoxBase || control is ComboBox || control is NumericUpDown)
            {
                bool invalid = oldBackground.ToArgb() == Color.FromArgb(74, 43, 49).ToArgb()
                    || oldBackground.ToArgb() == Color.FromArgb(255, 235, 235).ToArgb();
                control.BackColor = invalid ? ErrorBackground : Input; control.ForeColor = Text;
                if (control is TextBoxBase box) box.BorderStyle = BorderStyle.FixedSingle;
                if (control is ComboBox combo)
                {
                    combo.FlatStyle = FlatStyle.Flat; combo.DrawMode = DrawMode.OwnerDrawFixed;
                    combo.DrawItem -= DrawComboItem; combo.DrawItem += DrawComboItem;
                }
                else NativeInput(control);
            }
            else if (control is DateTimePicker picker)
            {
                picker.CalendarMonthBackground = Input; picker.CalendarForeColor = Text;
                picker.CalendarTitleBackColor = Header; picker.CalendarTitleForeColor = Text;
                picker.CalendarTrailingForeColor = Muted;
                NativeInput(picker);
            }
            else if (control is Button button)
            {
                bool primary = oldBackground.B > oldBackground.R + 70 && oldBackground.B > oldBackground.G + 40;
                button.UseVisualStyleBackColor = false; button.FlatStyle = FlatStyle.Flat;
                button.BackColor = primary ? (IsDark ? Color.FromArgb(45, 88, 145) : Color.FromArgb(35, 91, 170)) : Input;
                button.ForeColor = primary ? Color.White : Text;
                button.FlatAppearance.BorderColor = Border;
                button.FlatAppearance.MouseOverBackColor = Header;
                button.FlatAppearance.MouseDownBackColor = Selection;
            }
            else if (control is Label label)
            {
                label.BackColor = Color.Transparent;
                label.ForeColor = label.Font.Size >= 14 ? Text : Muted;
            }
            else if (control is SplitterPanel)
            {
                control.BackColor = Window; control.ForeColor = Text;
            }
            else
            {
                control.BackColor = role.Surface ? Surface
                    : control.Parent == null ? Window : control.Parent.BackColor;
                control.ForeColor = Text;
                if (control is SplitContainer split) split.BackColor = Border;
            }
            foreach (Control child in control.Controls) Apply(child);
        }
        private static void Added(object sender, ControlEventArgs args)
        {
            if (args.Control.FindForm()?.Visible == true) Apply(args.Control);
        }
        private static void AddSelector(Form form)
        {
            if (form.Controls.Find("themeSelector", true).Length > 0) return;
            var host = new FlowLayoutPanel { Name = "themeSelectorHost", Size = new Size(130, 30), WrapContents = false,
                Margin = new Padding(10, 0, 0, 0), Anchor = AnchorStyles.Right };
            host.Controls.Add(new Label { Text = "Theme", AutoSize = true, Margin = new Padding(0, 7, 5, 0) });
            var selector = new ComboBox { Name = "themeSelector", DropDownStyle = ComboBoxStyle.DropDownList,
                Width = 78, Margin = new Padding(0, 3, 0, 0), AccessibleName = "Application theme" };
            selector.Items.AddRange(new object[] { "Light", "Dark" }); selector.SelectedIndex = IsDark ? 1 : 0;
            selector.SelectedIndexChanged += (sender, args) =>
            {
                bool dark = selector.SelectedIndex == 1;
                if (dark != IsDark) ChangeTheme(dark);
            };
            host.Controls.Add(selector);
            var homeHeader = form.Controls.Find("homeHeader", true).FirstOrDefault() as TableLayoutPanel;
            if (homeHeader != null)
            {
                homeHeader.ColumnCount = 3; homeHeader.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                homeHeader.Controls.Add(host, 2, 0); return;
            }
            var root = form.Controls.OfType<TableLayoutPanel>().FirstOrDefault();
            var title = root?.GetControlFromPosition(0, 0);
            if (title != null)
            {
                var header = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1, Margin = new Padding(0) };
                header.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
                header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
                root.Controls.Remove(title); header.Controls.Add(title, 0, 0); header.Controls.Add(host, 1, 0);
                root.Controls.Add(header, 0, 0);
            }
            else
            {
                host.Location = new Point(Math.Max(0, form.ClientSize.Width - 145), 5);
                host.Anchor = AnchorStyles.Top | AnchorStyles.Right; form.Controls.Add(host); host.BringToFront();
            }
        }
        private static void DrawComboItem(object sender, DrawItemEventArgs args)
        {
            var combo = (ComboBox)sender;
            bool selected = (args.State & DrawItemState.Selected) != 0 && (args.State & DrawItemState.ComboBoxEdit) == 0;
            using (var brush = new SolidBrush(selected ? Selection : Input)) args.Graphics.FillRectangle(brush, args.Bounds);
            string text = args.Index >= 0 ? combo.GetItemText(combo.Items[args.Index]) : combo.Text;
            TextRenderer.DrawText(args.Graphics, text, args.Font, args.Bounds, combo.Enabled ? Text : Muted,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        private static void StyleMenu(ToolStrip strip)
        {
            strip.Renderer = new ToolStripProfessionalRenderer(new MenuColors());
            strip.BackColor = Surface; strip.ForeColor = Text;
            foreach (ToolStripItem item in strip.Items)
            {
                item.BackColor = Surface; item.ForeColor = Text;
                if (item is ToolStripDropDownItem dropdown && dropdown.HasDropDownItems) StyleMenu(dropdown.DropDown);
            }
        }
        private sealed class MenuColors : ProfessionalColorTable
        {
            public override Color ToolStripDropDownBackground => Surface;
            public override Color ImageMarginGradientBegin => Surface;
            public override Color ImageMarginGradientMiddle => Surface;
            public override Color ImageMarginGradientEnd => Surface;
            public override Color MenuItemSelected => Header;
            public override Color MenuItemSelectedGradientBegin => Header;
            public override Color MenuItemSelectedGradientEnd => Header;
            public override Color MenuItemPressedGradientBegin => Header;
            public override Color MenuItemPressedGradientEnd => Header;
            public override Color MenuItemBorder => Border;
            public override Color MenuBorder => Border;
        }
        private static void NativeInput(Control control)
        {
            control.HandleCreated -= InputCreated;
            control.HandleCreated += InputCreated;
            if (control.IsHandleCreated) InputCreated(control, EventArgs.Empty);
        }
        private static void InputCreated(object sender, EventArgs args)
        {
            try { SetWindowTheme(((Control)sender).Handle, IsDark ? "DarkMode_Explorer" : null, null); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }
        private static void DarkCaption(Form form)
        {
            if (!form.IsHandleCreated) return;
            try { int enabled = IsDark ? 1 : 0; DwmSetWindowAttribute(form.Handle, 20, ref enabled, sizeof(int)); }
            catch (DllNotFoundException) { }
            catch (EntryPointNotFoundException) { }
        }
        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);
        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr window, string subAppName, string subIdList);
    }
}
