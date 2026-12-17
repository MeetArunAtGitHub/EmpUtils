using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace EmpUtils
{
    internal static class ClipboardDomainInput
    {
        internal static bool TryApply(TextBox input, Keys modifiers, Func<string> readText, Action<string> report)
        {
            if ((modifiers & Keys.Control) == 0) return true;
            string value;
            try { value = (readText() ?? "").Trim(); }
            catch (ExternalException)
            {
                report("Clipboard is busy or unavailable. Copy the Domain ID and Ctrl-click again. No query was run.");
                return false;
            }
            if (value.Length == 0 || value.Any(c => char.IsControl(c) || c == '\u2028' || c == '\u2029')
                || (input.MaxLength > 0 && value.Length > input.MaxLength))
            {
                report("Clipboard must contain one Domain ID (up to " + input.MaxLength + " characters). No query was run.");
                return false;
            }
            input.Text = value;
            return true;
        }
    }
}
