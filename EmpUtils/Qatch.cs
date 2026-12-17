using Npgsql;
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Configuration;
using System.Data;
using System.Data.SqlClient;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EmpUtils
{
    public partial class Qatch : Form
    {
        Stopwatch sw;
        private ToolTip resultTips;
        private readonly Func<string, string, string> callLoader;
        internal Func<Keys> ReadShortcutModifiers { get; set; } = () => Control.ModifierKeys;
        internal Func<string> ReadClipboardText { get; set; } = () => Clipboard.GetText();
        public Qatch() : this(null) { }
        internal Qatch(Func<string, string, string> loadCalls)
        {
            InitializeComponent();
            AppBranding.Apply(this);
            ConfigureAnalyticsLayout();
            dataGridView1.CellFormatting += FormatRecordingCell;
            resultTips = new ToolTip(components) { AutoPopDelay = 20000 };
            callLoader = loadCalls ?? LoadCalls;
        }

        internal string AnalyticsOrderBy(int view)
        {
            string direction = cmbSortDirection.SelectedIndex == 1 ? "ASC" : "DESC";
            if (view == 3) return " ORDER BY 2 " + direction + ", 1 ASC ";
            if (view == 4) return " ORDER BY 1 " + direction + ", 3 " + direction + ", 2 ASC ";
            return " ORDER BY 1 " + direction + " ";
        }
        internal const string SummaryCategoryProjection =
            ", COUNT(*) FILTER (WHERE cd.CallId = 99999) AS VideoOnlyCount" +
            ", COUNT(*) FILTER (WHERE cd.CallId = 999) AS LiveVoxCount" +
            ", COUNT(*) FILTER (WHERE cd.CallId IS DISTINCT FROM 99999 AND cd.CallId IS DISTINCT FROM 999 " +
            "AND EXISTS (SELECT 1 FROM dbo.call_recording_details category_recording WHERE category_recording.calldetailid = cd.calldetailid " +
            "AND strpos(lower(COALESCE(category_recording.AudioFile, '')), '_audio_r') > 0)) AS ReQorderCount ";

        private string VideoOnlyFilter => chkExcludeVideoOnly.Checked ? " and cd.CallId <> 99999 " : string.Empty;
        private string AniFilter => string.IsNullOrWhiteSpace(txtAni.Text) ? string.Empty :
            (cmbAniMatch.SelectedIndex == 1 ? " and cd.Phone::text = @ani " : " and strpos(cd.Phone::text, @ani) > 0 ");
        private string DomainFilter => string.IsNullOrWhiteSpace(txtDomainid.Text) ? string.Empty : " and lower(cd.AgentName) = lower(@domain) ";

        internal string CallDateFilter => " Where cd.Calldate between '" +
            startDate.Value.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "' and '" +
            endDate.Value.ToString("yyyy-MM-dd HH:mm:ss.fffffff", CultureInfo.InvariantCulture) + "' ";

        private void button1_Click(object sender, EventArgs e)
        {
            Keys modifiers = ReadShortcutModifiers();
            if (!ClipboardDomainInput.TryApply(txtDomainid, modifiers, ReadClipboardText, message => lblStatus.Text = message)) return;
            this.Cursor = Cursors.WaitCursor;
            string query = "Select cd.CallDetailId, CallDate, AgentName, crd.AudioFile, ProgramCode, CallDuration, Phone, CallDirection, Avayaucid, cd.CreatedBy, cd.CreatedDt, CallId, WrapCode, crd.AudioFileLocation, " +
                "crd.VideoFile, crd.VideoFileLocation, crd.AudioFileSize, agentidid, Department, StateCode from dbo.call_details cd join dbo.call_recording_details crd on cd.calldetailid = crd.calldetailid ";

            string strFilterCondition = CallDateFilter;
            if (string.IsNullOrWhiteSpace(txtCallDetailId.Text))
            {
                strFilterCondition += DomainFilter;
                strFilterCondition += (string.IsNullOrWhiteSpace(txtClient.Text) ? string.Empty : $" and exists ( select 1 from dbo.program p inner join dbo.client c on p.clientid = c.clientid where p.programcode = cd.programcode and c.clientcode = '{txtClient.Text}')");
                strFilterCondition += (string.IsNullOrWhiteSpace(txtCallDetailId.Text) ? string.Empty : $" and cd.CallDetailid = '{txtCallDetailId.Text}'");
                strFilterCondition += (string.IsNullOrWhiteSpace(txtAudioFile.Text) ? string.Empty : $" and crd.AudioFile = '{txtAudioFile.Text}'");
                strFilterCondition += (string.IsNullOrWhiteSpace(txtAddlCondition.Text) ? string.Empty : $" and ({txtAddlCondition.Text})");
            }
            else
                strFilterCondition = (string.IsNullOrWhiteSpace(txtCallDetailId.Text) ? string.Empty : $" where cd.CallDetailid = '{txtCallDetailId.Text}'");

            // Ctrl-click explicitly requests this domain even when an exact CallDetail ID is present.
            if (!string.IsNullOrWhiteSpace(txtCallDetailId.Text) && (modifiers & Keys.Control) != 0) strFilterCondition += DomainFilter;

            strFilterCondition += VideoOnlyFilter;
            strFilterCondition += AniFilter;

            int intRows = string.IsNullOrEmpty(txtRows.Text) ? 200 : int.Parse(txtRows.Text);
            strFilterCondition += AnalyticsOrderBy(1) + $" Limit {intRows}";
            callLoader(query, strFilterCondition);
            this.Cursor = Cursors.Default;
        }

        string LoadCalls(string query, string strFilterCondition = "")
        {
            sw = Stopwatch.StartNew();
            string connectionString = Utilities.Decode(ConfigurationManager.ConnectionStrings["Qatch"].ConnectionString);

            query += $"{strFilterCondition}";

            string errMessage = string.Empty;
            DataTable loaded = null;
            try
            {
                using (NpgsqlConnection conn = new NpgsqlConnection(connectionString))
                {
                    conn.Open();
                    DataTable dtResult = new DataTable();
                    using (var command = new NpgsqlCommand())
                    {
                        command.Connection = conn;
                        command.CommandText = query;
                        if (query.Contains("@domain")) command.Parameters.AddWithValue("domain", txtDomainid.Text.Trim());
                        if (!string.IsNullOrWhiteSpace(txtAni.Text))
                            command.Parameters.AddWithValue("ani", txtAni.Text.Trim());

                        using (var reader = command.ExecuteReader())
                        {
                            dtResult.Load(reader);
                        }
                        loaded = dtResult;
                    }
                    conn.Close();
                }
            }
            catch (Exception ex)
            {
                errMessage = ex.Message;
                MessageBox.Show($"Error Loading details, Error: + {ex.Message + ex.StackTrace}");
            }
            sw.Stop();
            if (loaded != null) DisplayAnalyticsResults(loaded, sw.Elapsed);
            else lblStatus.Text = "Load failed after " + sw.Elapsed.TotalSeconds.ToString("0.00") + " s.";
            return errMessage;
        }

        internal void DisplayAnalyticsResults(DataTable table, TimeSpan elapsed)
        {
            bool hasBreakdown = table.Columns.Contains("VideoOnlyCount") && table.Columns.Contains("LiveVoxCount") && table.Columns.Contains("ReQorderCount");
            if (hasBreakdown && table.Columns.Contains("CallCount"))
            {
                if (!table.Columns.Contains("OtherCount")) table.Columns.Add("OtherCount", typeof(long));
                foreach (DataRow row in table.Rows)
                    row["OtherCount"] = CountValue(row, "CallCount") - CountValue(row, "VideoOnlyCount")
                        - CountValue(row, "LiveVoxCount") - CountValue(row, "ReQorderCount");
            }
            dataGridView1.DataSource = table;
            dataGridView1.AutoSize = false;
            dataGridView1.AutoResizeColumns();
            if (dataGridView1.Columns.Contains("Department"))
                dataGridView1.Columns["Department"].DisplayIndex = dataGridView1.Columns.Count - 1;
            if (dataGridView1.Columns.Contains("StateCode"))
                dataGridView1.Columns["StateCode"].DisplayIndex = dataGridView1.Columns.Count - 1;
            long calls = table.Columns.Contains("CallCount")
                ? table.Rows.Cast<DataRow>().Sum(row => row.IsNull("CallCount") ? 0L : Convert.ToInt64(row["CallCount"]))
                : table.Columns.Contains("CallDetailId")
                    ? table.Rows.Cast<DataRow>().Where(row => !row.IsNull("CallDetailId")).Select(row => row["CallDetailId"]).Distinct().LongCount()
                    : table.Rows.Count;
            string breakdown = "";
            if (hasBreakdown)
                breakdown = " • Video-only: " + SumCount(table, "VideoOnlyCount").ToString("N0")
                    + " • LiveVox: " + SumCount(table, "LiveVoxCount").ToString("N0")
                    + " • ReQorder: " + SumCount(table, "ReQorderCount").ToString("N0")
                    + " • Other: " + SumCount(table, "OtherCount").ToString("N0");
            else if (table.Columns.Contains("CallId"))
            {
                var groups = table.Rows.Cast<DataRow>().Where(row => !table.Columns.Contains("CallDetailId") || !row.IsNull("CallDetailId"))
                    .GroupBy(row => table.Columns.Contains("CallDetailId") && !row.IsNull("CallDetailId")
                    ? row["CallDetailId"] : (object)row).ToArray();
                var categories = groups.Select(group => group.Any(row => HasCallId(row, 99999)) ? "Video-only"
                    : group.Any(row => HasCallId(row, 999)) ? "LiveVox"
                    : group.Any(row => table.Columns.Contains("AudioFile") && Convert.ToString(row["AudioFile"]).IndexOf("_Audio_r", StringComparison.OrdinalIgnoreCase) >= 0)
                        ? "ReQorder" : "Other").ToArray();
                foreach (string category in new[] { "Video-only", "LiveVox", "ReQorder", "Other" })
                    breakdown += " • " + category + ": " + categories.LongCount(value => value == category).ToString("N0");
            }
            lblStatus.Text = "Total calls loaded: " + calls.ToString("N0") + breakdown + " • " + table.Rows.Count.ToString("N0")
                + " rows • Loaded in " + elapsed.TotalSeconds.ToString("0.00") + " s";
            resultTips.SetToolTip(lblStatus, lblStatus.Text);
        }
        private static long CountValue(DataRow row, string column) => row.IsNull(column) ? 0L : Convert.ToInt64(row[column]);
        private static long SumCount(DataTable table, string column) => table.Columns.Contains(column)
            ? table.Rows.Cast<DataRow>().Sum(row => CountValue(row, column)) : 0L;
        private static bool HasCallId(DataRow row, long expected)
        {
            long value;
            return long.TryParse(Convert.ToString(row["CallId"]), out value) && value == expected;
        }

        private void txtDomainid_TextChanged(object sender, EventArgs e)
        {
            string filterCondition = string.Empty;
            if (!string.IsNullOrWhiteSpace(txtDomainid.Text))
            {
                string strdomainidfilter = string.IsNullOrWhiteSpace(txtDomainid.Text) ? string.Empty : $" and lower(cd.AgentName) = lower('{txtDomainid.Text}') and ";
                filterCondition = $" Where cd.Calldate between '{startDate.Value}' and '{endDate.Value}') ";
            }
            //LoadCalls(filterCondition);
        }

        private void txtDept_TextChanged(object sender, EventArgs e)
        {
            string filterCondition = string.Empty;
            if (!string.IsNullOrWhiteSpace(txtCallDetailId.Text))
            {
                string strresourcefilter = string.IsNullOrWhiteSpace(txtCallDetailId.Text) ? string.Empty : $" cd.CallDetailid like '{txtCallDetailId.Text}' and ";
                filterCondition = $" Where cd.Calldate between '{startDate.Value}' and '{endDate.Value}')";
            }
            //LoadCalls(filterCondition);
        }

        private void Qatch_Load(object sender, EventArgs e)
        {
            ResetAnalyticsDates();
        }

        private void ResetAnalyticsDates()
        {
            DateTime nowEastern = ActivityWindow.ToEastern(DateTime.UtcNow);
            startDate.Value = nowEastern.Date.AddDays(-1);
            endDate.Value = nowEastern.AddDays(1);
        }

        private void button2_Click(object sender, EventArgs e)
        {
            this.Cursor = Cursors.WaitCursor;
            int intRows = string.IsNullOrEmpty(txtRows.Text) ? 200 : int.Parse(txtRows.Text);
            string query = "Select cd.CallDate::Date calldat, Count(1) CallCount " + SummaryCategoryProjection + " from dbo.call_details cd ";

            string strFilterCondition = CallDateFilter;
            strFilterCondition += DomainFilter;
            strFilterCondition += (string.IsNullOrWhiteSpace(txtClient.Text) ? string.Empty : $" and exists ( select 1 from dbo.program p inner join dbo.client c on p.clientid = c.clientid where p.programcode = cd.programcode and c.clientcode = '{txtClient.Text}')");
            strFilterCondition += (string.IsNullOrWhiteSpace(txtAddlCondition.Text) ? string.Empty : $" and ({txtAddlCondition.Text})");
            strFilterCondition += VideoOnlyFilter;
            strFilterCondition += AniFilter;
            strFilterCondition += " group by calldat " + AnalyticsOrderBy(2) + $" limit {intRows}";
            callLoader(query, strFilterCondition);
            this.Cursor = Cursors.Default;
        }

        private void button3_Click(object sender, EventArgs e)
        {
            this.Cursor = Cursors.WaitCursor;
            int intRows = string.IsNullOrEmpty(txtRows.Text) ? 200 : int.Parse(txtRows.Text);
            string query = "Select cd.ProgramCode ProgCode, Count(1) CallCount " + SummaryCategoryProjection + " from dbo.call_details cd ";

            string strFilterCondition = CallDateFilter;
            strFilterCondition += DomainFilter;
            strFilterCondition += (string.IsNullOrWhiteSpace(txtClient.Text) ? string.Empty : $" and exists ( select 1 from dbo.program p inner join dbo.client c on p.clientid = c.clientid where p.programcode = cd.programcode and c.clientcode = '{txtClient.Text}')");
            strFilterCondition += (string.IsNullOrWhiteSpace(txtAddlCondition.Text) ? string.Empty : $" and ({txtAddlCondition.Text})");
            strFilterCondition += VideoOnlyFilter;
            strFilterCondition += AniFilter;
            strFilterCondition += " group by cd.ProgramCode " + AnalyticsOrderBy(3) + $" limit {intRows}";
            callLoader(query, strFilterCondition);
            this.Cursor = Cursors.Default;
        }

        private void button4_Click(object sender, EventArgs e)
        {
            this.Cursor = Cursors.WaitCursor;
            int intRows = string.IsNullOrEmpty(txtRows.Text) ? 200 : int.Parse(txtRows.Text);
            string query = "Select CallDate::date CallDat, Left(cd.ProgramCode, 3) Client, Count(1) CallCount " + SummaryCategoryProjection + " from dbo.call_details cd ";

            string strFilterCondition = CallDateFilter;
            strFilterCondition += DomainFilter;
            strFilterCondition += (string.IsNullOrWhiteSpace(txtClient.Text) ? string.Empty : $" and exists ( select 1 from dbo.program p inner join dbo.client c on p.clientid = c.clientid where p.programcode = cd.programcode and c.clientcode = '{txtClient.Text}')");
            strFilterCondition += (string.IsNullOrWhiteSpace(txtAddlCondition.Text) ? string.Empty : $" and ({txtAddlCondition.Text})");
            strFilterCondition += VideoOnlyFilter;
            strFilterCondition += AniFilter;
            strFilterCondition += " group by CallDat, Client " + AnalyticsOrderBy(4) + $" limit {intRows}";
            callLoader(query, strFilterCondition);
            this.Cursor = Cursors.Default;
        }

        private void dataGridView1_RowPrePaint(object sender, DataGridViewRowPrePaintEventArgs e)
        { }
        private void FormatRecordingCell(object sender, DataGridViewCellFormattingEventArgs e)
        {
            if (e.RowIndex < 0 || GridClipboard.IsHighlighted(dataGridView1, e.RowIndex)) return;
            var row = dataGridView1.Rows[e.RowIndex];
            bool videoOnly = dataGridView1.Columns.Contains("CallId")
                && long.TryParse(Convert.ToString(row.Cells["CallId"].Value), out var callId) && callId == 99999;
            if (videoOnly && dataGridView1.Columns.Contains("VideoFileLocation"))
            {
                bool videoInAws = Convert.ToString(row.Cells["VideoFileLocation"].Value).Trim().StartsWith("aws", StringComparison.OrdinalIgnoreCase);
                e.CellStyle.BackColor = videoInAws ? LowLightTheme.SuccessBackground : LowLightTheme.ErrorBackground;
                e.CellStyle.SelectionBackColor = videoInAws ? LowLightTheme.SuccessSelection : LowLightTheme.ErrorSelection;
                e.CellStyle.SelectionForeColor = ForeColor;
                return;
            }
            if (videoOnly) return;
            if (dataGridView1.Columns.Contains("AudioFileLocation"))
            {
                bool audioInAws = Convert.ToString(row.Cells["AudioFileLocation"].Value).Trim().StartsWith("aws", StringComparison.OrdinalIgnoreCase);
                bool videoInAws = dataGridView1.Columns.Contains("VideoFileLocation")
                    && Convert.ToString(row.Cells["VideoFileLocation"].Value).Trim().StartsWith("aws", StringComparison.OrdinalIgnoreCase);
                if (!audioInAws)
                {
                    e.CellStyle.BackColor = LowLightTheme.ErrorBackground;
                    e.CellStyle.SelectionBackColor = LowLightTheme.ErrorSelection;
                    e.CellStyle.SelectionForeColor = ForeColor;
                    return;
                }
                if (videoInAws)
                {
                    e.CellStyle.BackColor = LowLightTheme.SuccessBackground;
                    e.CellStyle.SelectionBackColor = LowLightTheme.SuccessSelection;
                    e.CellStyle.SelectionForeColor = ForeColor;
                    return;
                }
            }
            double duration;
            if (dataGridView1.Columns.Contains("CallDuration") && double.TryParse(Convert.ToString(row.Cells["CallDuration"].Value),
                NumberStyles.Any, CultureInfo.InvariantCulture, out duration) && duration < 10)
            {
                e.CellStyle.BackColor = LowLightTheme.ShortCallBackground;
            }
        }
    }
}
