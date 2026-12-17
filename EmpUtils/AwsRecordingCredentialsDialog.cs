using System;
using System.Drawing;
using System.Linq;
using System.Text.RegularExpressions;
using System.Windows.Forms;

namespace EmpUtils
{
    internal sealed class AwsRecordingCredentialsDialog : Form
    {
        private readonly TextBox access = new TextBox { Dock = DockStyle.Fill, MaxLength = 256 };
        private readonly TextBox secret = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, MaxLength = 4096 };
        private readonly TextBox token = new TextBox { Dock = DockStyle.Fill, UseSystemPasswordChar = true, MaxLength = 32767 };
        private readonly Label status = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
        internal AwsSessionCredentials Credentials { get; private set; }
        internal AwsRecordingCredentialsDialog()
        {
            Text = "Temporary AWS credentials"; Font = new Font("Segoe UI", 9F); Size = new Size(680, 290);
            MinimumSize = Size; StartPosition = FormStartPosition.CenterParent;
            AppBranding.Apply(this, false);
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 6, Padding = new Padding(12) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 120)); root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 44));
            for (int index = 0; index < 3; index++) root.RowStyles.Add(new RowStyle(SizeType.Absolute, 30));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 35));
            var description = new Label { Text = "Use temporary access key, secret key, and session token from your AWS/CyberArk export.\nCredentials stay in memory and are passed only to the AWS CLI child process.", Dock = DockStyle.Fill };
            root.Controls.Add(description, 0, 0); root.SetColumnSpan(description, 2);
            var fields = new[] { access, secret, token }; var labels = new[] { "Access key ID", "Secret access key", "Session token" };
            for (int i = 0; i < 3; i++) { root.Controls.Add(new Label { Text = labels[i], Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, i + 1); root.Controls.Add(fields[i], 1, i + 1); }
            root.Controls.Add(status, 0, 4); root.SetColumnSpan(status, 2);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.RightToLeft, Margin = new Padding(0) };
            var apply = new Button { Text = "Use credentials", AutoSize = true }; var cancel = new Button { Text = "Cancel", DialogResult = DialogResult.Cancel };
            var paste = new Button { Text = "Paste AWS export", AutoSize = true };
            paste.Click += (sender, args) =>
            {
                try
                {
                    var values = ParseExport(Clipboard.GetText()); access.Text = values.AccessKey; secret.Text = values.SecretKey; token.Text = values.Token;
                    status.Text = "Export parsed. Click Use credentials.";
                }
                catch (Exception ex) when (ex is ArgumentException || ex is System.Runtime.InteropServices.ExternalException)
                { status.Text = "Could not read a complete AWS export. Enter all three fields manually."; }
            };
            apply.Click += (sender, args) =>
            {
                if (new[] { access.Text, secret.Text, token.Text }.Any(string.IsNullOrWhiteSpace)) { status.Text = "All three AWS credential values are required."; return; }
                Credentials = new AwsSessionCredentials { AccessKey = access.Text.Trim(), SecretKey = secret.Text.Trim(), Token = token.Text.Trim() };
                DialogResult = DialogResult.OK;
            };
            actions.Controls.AddRange(new Control[] { apply, cancel, paste }); root.Controls.Add(actions, 0, 5); root.SetColumnSpan(actions, 2);
            Controls.Add(root); AcceptButton = apply; CancelButton = cancel;
            FormClosed += (sender, args) => { access.Clear(); secret.Clear(); token.Clear(); };
        }
        internal static AwsSessionCredentials ParseExport(string text)
        {
            if (text != null && text.Length > 65536) throw new ArgumentException("AWS credential export is too large.");
            var values = new System.Collections.Generic.Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (Match match in Regex.Matches(text ?? "", @"(?im)^\s*(?:(?:export|set)\s+|\$env:)?(aws_access_key_id|aws_secret_access_key|aws_session_token|aws_security_token)\s*=\s*(.+?)\s*$"))
                values[match.Groups[1].Value] = match.Groups[2].Value.Trim().TrimEnd(';').Trim('"', '\'');
            string accessKey, secretKey, sessionToken;
            if (!values.TryGetValue("aws_access_key_id", out accessKey) || !values.TryGetValue("aws_secret_access_key", out secretKey)
                || (!values.TryGetValue("aws_session_token", out sessionToken) && !values.TryGetValue("aws_security_token", out sessionToken))
                || new[] { accessKey, secretKey, sessionToken }.Any(string.IsNullOrWhiteSpace))
                throw new ArgumentException("The export must include all three temporary AWS credential values.");
            return new AwsSessionCredentials { AccessKey = accessKey, SecretKey = secretKey, Token = sessionToken };
        }
    }
}
