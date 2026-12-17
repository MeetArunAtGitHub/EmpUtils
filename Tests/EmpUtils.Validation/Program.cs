using System;
using System.Data;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EmpUtils;

internal static class Program
{
    private static int checks;
    internal static void Assert(bool condition, string description)
    { if (!condition) throw new Exception(description); checks++; }
    internal static T Find<T>(Form form, string name) where T : Control
    { var found = form.Controls.Find(name, true); Assert(found.Length == 1, "Missing control: " + name); return (T)found[0]; }
    internal static void PumpUntil(Func<bool> completed)
    {
        var end = DateTime.UtcNow.AddSeconds(8);
        while (!completed() && DateTime.UtcNow < end) { Application.DoEvents(); Thread.Sleep(5); }
        Assert(completed(), "Async operation timed out.");
    }
    private sealed class FakeRunner : IQueryRunner
    {
        internal int Calls;
        internal QuerySpec Last;
        internal bool Slow;
        public Task<DataTable> ExecuteAsync(QuerySpec query, CancellationToken token)
        {
            Calls++; Last = query;
            if (Slow)
            {
                var pending = new TaskCompletionSource<DataTable>();
                token.Register(() => pending.TrySetCanceled()); return pending.Task;
            }
            var table = new DataTable(); table.Columns.Add("DomainId"); table.Columns.Add("Message");
            table.Rows.Add("sample.agent", "Synthetic validation row"); return Task.FromResult(table);
        }
    }
    internal static void Show(Form form)
    {
        form.WindowState = FormWindowState.Normal;
        form.ShowInTaskbar = false; form.StartPosition = FormStartPosition.Manual;
        form.Location = new Point(-30000, -30000); form.Show(); Application.DoEvents();
    }
    internal static void Layout(Form form, string file)
    {
        foreach (int width in new[] { 1020, 1500 })
        {
            form.ClientSize = new Size(width, 760); form.PerformLayout(); Application.DoEvents();
            CheckBounds(form, form);
        }
        string folder = Environment.GetEnvironmentVariable("EMPUTILS_SCREENSHOTS");
        if (string.IsNullOrEmpty(folder)) return;
        Directory.CreateDirectory(folder);
        using (var image = new Bitmap(form.Width, form.Height))
        {
            form.DrawToBitmap(image, new Rectangle(Point.Empty, form.Size));
            image.Save(Path.Combine(folder, file + ".png"), System.Drawing.Imaging.ImageFormat.Png);
        }
    }
    private static void CheckBounds(Form form, Control parent)
    {
        foreach (Control control in parent.Controls)
        {
            if (!control.Visible) continue;
            if (control is TextBox || control is DateTimePicker || control is ComboBox || control is Button || control is CheckBox)
            {
                var bounds = control.RectangleToScreen(control.ClientRectangle);
                for (Control ancestor = control.Parent; ancestor != null && ancestor != form; ancestor = ancestor.Parent)
                    Assert(ancestor.RectangleToScreen(ancestor.ClientRectangle).Contains(bounds), "Clipped: " + form.Text + "/" + control.Name
                        + " in " + ancestor.GetType().Name + " " + bounds + " vs " + ancestor.RectangleToScreen(ancestor.ClientRectangle));
            }
            if (!(control is DataGridView)) CheckBounds(form, control);
        }
    }
    private static void Pages()
    {
        var fake = new FakeRunner();
        using (var form = new Resource(fake))
        {
            Show(form);
            Find<TextBox>(form, "txtDomainid").Text = "agent' OR 1=1 --";
            Find<TextBox>(form, "txtResourceSecurityGroup").Text = "group_%";
            Application.DoEvents(); Assert(fake.Calls == 0, "Typing must not query Resources.");
            var query = form.BuildQuery();
            Assert(!query.Sql.Contains("agent'"), "Resource values must be parameterized.");
            Assert(query.Sql.Contains("lower(te.DomainId) = lower(@domain)"), "Filter the employee side first so mapping DomainId can use its index.");
            Assert(query.Sql.Contains("tar.domainid = te.domainid"), "Employee-side filtering requires the equality join.");
            Assert(query.Parameters["group"].Equals("group~_~%%"), "Prefix metacharacters must be literal.");
            Find<Button>(form, "button1").PerformClick();
            PumpUntil(() => fake.Calls == 1 && Find<DataGridView>(form, "dataGridView1").Rows.Count == 1);
            Layout(form, "resources");
            fake.Slow = true; Find<Button>(form, "button1").PerformClick();
            Assert(Find<Button>(form, "cancelQuery").Enabled, "Cancel must stay usable.");
            Find<Button>(form, "cancelQuery").PerformClick();
            PumpUntil(() => Find<Button>(form, "button1").Enabled);
            Assert(Find<Label>(form, "lblStatus").Text.Contains("Canceled"), "Cancellation state missing.");
        }
        using (var form = new Qadence(new FakeRunner()))
        {
            Show(form); Find<TextBox>(form, "txtDomainid").Text = "O'Neil";
            var detail = form.BuildQuery(false); var distinct = form.BuildQuery(true);
            Assert(detail.ConnectionName == "Qadence" && !detail.Sql.Contains("O'Neil"), "Qadence must use parameters.");
            Assert(distinct.Sql.Contains("DISTINCT employee.domainid") && distinct.Parameters.ContainsKey("domain"), "Distinct query missing filters.");
            Find<TextBox>(form, "txtRows").Text = "1001";
            bool rejected = false; try { form.BuildQuery(false); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Invalid row count must be rejected."); Find<TextBox>(form, "txtRows").Text = "200";
            Layout(form, "qadence");
        }
        using (var form = new Logging(new FakeRunner()))
        {
            Show(form); Find<TextBox>(form, "txtApplicationId").Text = "1, 2";
            Find<TextBox>(form, "txtAppsubCompId").Text = "3,4";
            Find<TextBox>(form, "txtMessage").Text = "50% [test]_";
            var query = form.BuildQuery(true);
            Assert(query.SqlServer && query.Parameters["app1"].Equals(2), "Logging IDs must be separate typed parameters.");
            Assert(query.Sql.Contains("tl.LogLevel = 3") && query.Sql.Contains("GROUP BY"), "Error summary changed.");
            Assert(!query.Sql.Contains("50%"), "Message should not be interpolated.");
            Layout(form, "logging");
        }
    }
    private sealed class ActivityRunner : IQueryRunner
    {
        internal readonly List<QuerySpec> Queries = new List<QuerySpec>();
        internal readonly List<TaskCompletionSource<DataTable>> Pending = new List<TaskCompletionSource<DataTable>>();
        internal bool Delay;
        internal bool PartialLogins;
        internal string FailureConnection; internal bool FailAvaya; internal bool FailQatchCalls; internal bool NoAvayaCalls;
        public Task<DataTable> ExecuteAsync(QuerySpec query, CancellationToken token)
        {
            Queries.Add(query);
            if (Delay)
            {
                // Intentionally ignore cancellation to verify stale-result protection.
                var pending = new TaskCompletionSource<DataTable>(); Pending.Add(pending); return pending.Task;
            }
            if (query.ConnectionName == FailureConnection) return Task.FromException<DataTable>(new Exception("Synthetic unavailable source"));
            if ((FailAvaya && query.Sql.Contains("WITH AvRecords")) || (FailQatchCalls && query.Sql.Contains("dbo.call_details")))
                return Task.FromException<DataTable>(new Exception("Synthetic count source failure"));
            var result = Result(query);
            if (NoAvayaCalls && query.Sql.Contains("WITH AvRecords")) result.Rows.Clear();
            if (PartialLogins && query.ConnectionName == "Qadence")
                for (int i = 0; i < 200; i++) result.Rows.Add(DateTime.UtcNow.AddHours(-1), "sample-host");
            return Task.FromResult(result);
        }
        internal static DataTable Result(QuerySpec query)
        {
            var table = new DataTable();
            if (query.ConnectionName == "Qadence")
            {
                table.Columns.Add("LoginUTC", typeof(DateTime)); table.Columns.Add("Hostname");
                table.Columns.Add("LastHeartbeatUTC", typeof(DateTime)); table.Columns.Add("IPAddress");
                table.Columns.Add("VDIIPAddress"); table.Columns.Add("VDIHostname");
                table.Rows.Add(DateTime.UtcNow.AddHours(-1), "sample-host", DateTime.UtcNow,
                    "10.1.2.3", "10.9.8.7", "sample-vdi");
            }
            else if (query.Sql.Contains("WITH AvRecords"))
            {
                table.Columns.Add("CallDateET", typeof(DateTime)); table.Columns.Add("AvayaCallCount", typeof(long));
                table.Rows.Add(new ActivityWindow(DateTime.UtcNow).ThroughEastern.Date, 9L);
            }
            else
            {
                table.Columns.Add("CallDateET", typeof(DateTime)); table.Columns.Add("CallCount", typeof(long));
                table.Columns.Add("VideoOnlyCount", typeof(long));
                table.Columns.Add("NonVideoCallCount", typeof(long));
                table.Rows.Add(new ActivityWindow(DateTime.UtcNow).ThroughEastern.Date, 7L, 2L, 5L);
            }
            return table;
        }
        internal void Complete(int index) { Pending[index].SetResult(Result(Queries[index])); }
    }
    private static DataGridView Employees(Form1 form)
    {
        var table = new DataTable(); table.Columns.Add("DomainId"); table.Columns.Add("Status");
        table.Rows.Add("sample.agent", "Active"); table.Rows.Add("sample.other", "Active");
        var grid = Find<DataGridView>(form, "dataGridView1"); grid.DataSource = table;
        grid.CurrentCell = grid.Rows[0].Cells[0]; Application.DoEvents(); return grid;
    }
    private static void Activity()
    {
        var window = new ActivityWindow(new DateTime(2026, 11, 2, 12, 0, 0, DateTimeKind.Utc));
        Assert(window.FromEastern == new DateTime(2026, 10, 30), "Window must begin at midnight three Eastern dates ago.");
        Assert(window.FromUtc.Hour == 4 && window.ThroughEastern.Hour == 7, "Eastern boundaries must honor DST.");
        var example = new ActivityWindow(new DateTime(2026, 11, 6, 19, 0, 0, DateTimeKind.Utc));
        Assert(example.FromEastern == new DateTime(2026, 11, 3) && example.ThroughEastern == new DateTime(2026, 11, 6, 14, 0, 0), "User's Nov 6 2 PM EST example must match exactly.");
        Assert(example.FromUtc == new DateTime(2026, 11, 3, 5, 0, 0, DateTimeKind.Utc), "Midnight EST must map to 05:00 UTC.");
        foreach (int count in new[] { 1, 90 })
        {
            var custom = new ActivityWindow(example.ThroughUtc, count);
            Assert(custom.FromEastern == example.ThroughEastern.Date.AddDays(-count), "Custom day boundary incorrect.");
            Assert(ActivityQueries.FillCallDays(new DataTable(), custom).Rows.Count == count + 1, "Custom window must include today.");
        }
        foreach (int count in new[] { 0, 91 })
        {
            bool rejected = false;
            try { new ActivityWindow(example.ThroughUtc, count); } catch (ArgumentOutOfRangeException) { rejected = true; }
            Assert(rejected, "Out-of-range activity window must be rejected.");
        }
        var calls = ActivityQueries.Calls("O'Neil", window); var logins = ActivityQueries.Logins("O'Neil", window);
        Assert(!calls.Sql.Contains("O'Neil") && calls.Parameters["domain"].Equals("O'Neil"), "Activity domain must be a parameter.");
        Assert(calls.Sql.Contains("cd.CallDate >= @from") && !calls.Sql.Contains("WHERE cd.CallDate::date"), "Date predicates must remain on the original column.");
        Assert(calls.Parameters["from"].ToString().StartsWith("2026-10-30 00:00"), "Qatch must use Eastern time.");
        Assert(logins.Parameters["from"].ToString().StartsWith("2026-10-30 04:00") && logins.Parameters["from"].ToString().EndsWith("Z"), "Qadence query bounds must use UTC.");
        Assert(logins.Sql.Contains("s.clip") && logins.Sql.Contains("AS IPAddress") && logins.Sql.Contains("AS VDIIPAddress"), "Logins must query separate IP columns.");
        Assert(calls.Sql.Contains("WHERE cd.CallId <> 99999"), "Non-video count must use the requested SQL condition.");
        var rawLogins = ActivityRunner.Result(logins);
        rawLogins.Rows[0]["LoginUTC"] = new DateTime(2026, 11, 6, 14, 0, 0, DateTimeKind.Utc);
        rawLogins.Rows[0]["LastHeartbeatUTC"] = DBNull.Value;
        var easternLogins = ActivityQueries.EasternLogins(rawLogins);
        Assert((DateTime)easternLogins.Rows[0]["Login (ET)"] == new DateTime(2026, 11, 6, 9, 0, 0), "Winter login display must use EST.");
        Assert(easternLogins.Rows[0]["IP address"].Equals("10.1.2.3") && easternLogins.Rows[0]["VDI IP address"].Equals("10.9.8.7"), "IP addresses must remain separate from hostname.");
        Assert(easternLogins.Rows[0].IsNull("Last heartbeat (ET)"), "Missing heartbeat must remain blank.");
        rawLogins.Rows[0]["LoginUTC"] = new DateTime(2026, 7, 6, 14, 0, 0, DateTimeKind.Utc);
        Assert((DateTime)ActivityQueries.EasternLogins(rawLogins).Rows[0]["Login (ET)"] == new DateTime(2026, 7, 6, 10, 0, 0), "Summer login display must honor EDT.");
        using (var command = calls.CreateCommand(null))
            Assert(command.Parameters.Count == 3 && command.Parameters["domain"].Value.Equals("O'Neil"), "PostgreSQL parameter binding failed.");
        var noCalls = new DataTable(); var days = ActivityQueries.FillCallDays(noCalls, window);
        Assert(days.Rows.Count == 4 && days.Rows.Cast<DataRow>().All(r => Convert.ToInt64(r[1]) == 0), "Previous three days plus today should include zero-count dates.");
        var midnight = new ActivityWindow(new DateTime(2026, 11, 6, 5, 0, 0, DateTimeKind.Utc));
        Assert(ActivityQueries.FillCallDays(noCalls, midnight).Rows.Count == 3, "Exclusive midnight end must not add a fourth empty date.");
        var runner = new ActivityRunner();
        using (var form = new Form1(runner))
        {
            Show(form); Assert(!Find<Control>(form, "employeeActivity").Visible, "Activity panel should wait for an employee.");
            var grid = Employees(form);
            Assert(runner.Queries.Count == 0, "Selecting an employee must not start database calls.");
            var daysInput = Find<TextBox>(form, "employeeActivityDays");
            Assert(daysInput.Text == "3", "Days must default to three.");
            foreach (string invalid in new[] { "", "abc", "0", "91", "1.5", "999999999999" })
            {
                daysInput.Text = invalid;
                var invalidLoad = form.LoadEmployeeActivityAsync(); PumpUntil(() => invalidLoad.IsCompleted);
                Assert(runner.Queries.Count == 0, "Invalid days must not query databases.");
                Assert(Find<Label>(form, "loginActivityStatus").Text.Contains("1 to 90"), "Invalid days feedback missing.");
            }
            daysInput.Text = "3";
            var load = form.LoadEmployeeActivityAsync(); PumpUntil(() => load.IsCompleted); load.GetAwaiter().GetResult();
            Assert(runner.Queries.Count == 3, "Load details should query logins, Qatch counts and Avaya counts.");
            Assert(runner.Queries.All(q => q.Parameters["domain"].Equals("sample.agent")), "Wrong employee domain.");
            Assert(Find<DataGridView>(form, "employeeLogins").Rows.Count == 1, "Login results missing.");
            var callGrid = Find<DataGridView>(form, "employeeCallCounts");
            Assert(callGrid.Rows.Cast<DataGridViewRow>().Sum(r => Convert.ToInt64(r.Cells["Avaya calls"].Value)) == 9, "Avaya daily counts missing.");
            Assert(callGrid.Rows.Cast<DataGridViewRow>().Sum(r => Convert.ToInt64(r.Cells[1].Value)) == 7, "Call counts lost.");
            Assert(callGrid.Rows.Cast<DataGridViewRow>().Sum(r => Convert.ToInt64(r.Cells["Calls excl. video"].Value)) == 5, "Non-video counts must have a separate column.");
            Layout(form, "employee-activity");
            daysInput.Text = "90";
            Assert(callGrid.DataSource == null, "Changing days must clear old results.");
            var customLoad = form.LoadEmployeeActivityAsync(); PumpUntil(() => customLoad.IsCompleted);
            var callQuery = runner.Queries.Last(q => q.ConnectionName == "Qatch");
            var loginQuery = runner.Queries.Last(q => q.ConnectionName == "Qadence");
            var throughUtc = DateTime.Parse(loginQuery.Parameters["through"].ToString(), null, System.Globalization.DateTimeStyles.RoundtripKind);
            var expectedWindow = new ActivityWindow(throughUtc, 90);
            Assert(callQuery.Parameters["from"].Equals(ActivityQueries.Calls("sample.agent", expectedWindow).Parameters["from"]), "Days must control Qatch bounds.");
            Assert(loginQuery.Parameters["from"].Equals(ActivityQueries.Logins("sample.agent", expectedWindow).Parameters["from"]), "Days must control Qadence bounds.");
            Assert(callGrid.Rows.Count == 91 && daysInput.Enabled, "90-day results or restored input missing.");
            grid.CurrentCell = grid.Rows[1].Cells[0]; Application.DoEvents();
            Assert(daysInput.Text == "90", "Employee switch should retain days.");
            Assert(Find<DataGridView>(form, "employeeLogins").DataSource == null && callGrid.DataSource == null, "Employee switch must clear prior results.");
        }
        runner = new ActivityRunner { FailureConnection = "Qadence" };
        using (var form = new Form1(runner))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync(); PumpUntil(() => load.IsCompleted);
            Assert(Find<Label>(form, "loginActivityStatus").Text.StartsWith("Unavailable"), "Login failure must be explicit.");
            Assert(Find<DataGridView>(form, "employeeCallCounts").Rows.Count > 0, "One failure must not hide the other dataset.");
        }
        runner = new ActivityRunner { Delay = true };
        using (var form = new Form1(runner))
        {
            Show(form); var grid = Employees(form);
            var oldLoad = form.LoadEmployeeActivityAsync();
            Assert(!Find<TextBox>(form, "employeeActivityDays").Enabled, "Days must be disabled while loading.");
            grid.CurrentCell = grid.Rows[1].Cells[0]; Application.DoEvents();
            Find<TextBox>(form, "employeeActivityDays").Text = "1";
            var newLoad = form.LoadEmployeeActivityAsync();
            Assert(runner.Pending.Count == 6, "Switching employees must permit a fresh load.");
            runner.Complete(0); runner.Complete(1); runner.Complete(2); PumpUntil(() => oldLoad.IsCompleted);
            Assert(Find<DataGridView>(form, "employeeLogins").DataSource == null, "Stale results were displayed.");
            runner.Complete(3); runner.Complete(4); runner.Complete(5); PumpUntil(() => newLoad.IsCompleted);
            Assert(Find<DataGridView>(form, "employeeLogins").Rows.Count == 1, "New employee results missing.");
            Assert(Find<Label>(form, "activityEmployee").Text.Contains("sample.other"), "Activity heading is stale.");
            Assert(Find<DataGridView>(form, "employeeCallCounts").Rows.Count == 2, "One-day query should include yesterday and today.");
        }
        runner = new ActivityRunner { Delay = true };
        using (var form = new Form1(runner))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync();
            Find<Button>(form, "cancelEmployeeActivity").PerformClick();
            runner.Complete(0); runner.Complete(1); runner.Complete(2); PumpUntil(() => load.IsCompleted);
            Assert(Find<Label>(form, "loginActivityStatus").Text.StartsWith("Canceled"), "Canceled results must not remain Loading.");
            Assert(Find<DataGridView>(form, "employeeLogins").DataSource == null, "Canceled results were applied.");
            Assert(Find<TextBox>(form, "employeeActivityDays").Enabled, "Days must be restored after cancellation.");
        }
        runner = new ActivityRunner { PartialLogins = true };
        using (var form = new Form1(runner))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync(); PumpUntil(() => load.IsCompleted);
            Assert(Find<DataGridView>(form, "employeeLogins").Rows.Count == 200, "Login preview must be bounded.");
            Assert(Find<Label>(form, "loginActivityStatus").Text.Contains("additional sessions"), "Partial sessions must be labeled.");
        }
        runner = new ActivityRunner { Delay = true };
        using (var form = new Form1(runner))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync(); form.Close();
            runner.Complete(0); runner.Complete(1); runner.Complete(2); PumpUntil(() => load.IsCompleted);
            Assert(form.IsDisposed && !load.IsFaulted, "Closing during activity load must safely discard callbacks.");
        }
    }
    private static void AnalyticsTime()
    {
        using (var form = new Qatch())
        {
            Show(form);
            var from = Find<DateTimePicker>(form, "startDate");
            from.Value = new DateTime(2026, 11, 3, 11, 47, 23);
            Find<DateTimePicker>(form, "endDate").Value = new DateTime(2026, 11, 6, 14, 5, 0);
            Assert(from.CustomFormat.Contains("HH:mm"), "Call Analytics must expose start time.");
            Assert(form.CallDateFilter.Contains("2026-11-03 11:47:23") && form.CallDateFilter.Contains("2026-11-06 14:05:00"), "Analytics filters must preserve the selected times.");
            var getter = typeof(Qatch).GetProperty("CallDateFilter", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetGetMethod(true);
            var expected = BitConverter.GetBytes(getter.MetadataToken);
            foreach (var name in new[] { "button1_Click", "button2_Click", "button3_Click", "button4_Click" })
            {
                var code = typeof(Qatch).GetMethod(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance).GetMethodBody().GetILAsByteArray();
                bool found = false;
                for (int i = 0; i < code.Length - 4; i++)
                    if (code[i] == 0x28 && code.Skip(i + 1).Take(4).SequenceEqual(expected)) { found = true; break; }
                Assert(found, "Every Analytics view must use the date/time filter: " + name);
            }
            Layout(form, "analytics-time");
        }
    }
    private static void PumpFor(int milliseconds)
    {
        var until = DateTime.UtcNow.AddMilliseconds(milliseconds);
        while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(5); }
    }
    private sealed class EmployeeRunner : IQueryRunner
    {
        internal readonly List<QuerySpec> Queries = new List<QuerySpec>();
        internal readonly List<TaskCompletionSource<DataTable>> Pending = new List<TaskCompletionSource<DataTable>>();
        internal readonly List<CancellationToken> Tokens = new List<CancellationToken>();
        internal bool Delay;
        internal bool Fail;
        internal static DataTable Result(string domain)
        {
            var table = new DataTable(); table.Columns.Add("DomainId"); table.Columns.Add("Status");
            table.Rows.Add(domain, "Active"); return table;
        }
        public Task<DataTable> ExecuteAsync(QuerySpec query, CancellationToken token)
        {
            Queries.Add(query); Tokens.Add(token);
            if (Delay)
            {
                var pending = new TaskCompletionSource<DataTable>(); Pending.Add(pending); return pending.Task;
            }
            if (Fail) return Task.FromException<DataTable>(new Exception("Synthetic lookup failure"));
            return Task.FromResult(Result(query.Parameters["prefix"].ToString().TrimEnd('%')));
        }
    }
    private static void EmployeeLookup()
    {
        var runner = new EmployeeRunner();
        using (var form = new Form1(runner))
        {
            Show(form);
            var input = Find<TextBox>(form, "txtDomainid");
            input.Text = "s"; PumpFor(150); input.Text = "sa"; PumpFor(150); input.Text = "sample";
            Assert(runner.Queries.Count == 0, "Continuous typing must not query.");
            PumpFor(250); Assert(runner.Queries.Count == 0, "Debounce must restart with each character.");
            PumpUntil(() => runner.Queries.Count == 1);
            Assert(runner.Queries[0].Parameters["prefix"].Equals("sample%"), "Debounce must use the final text.");
            input.Text = "O'Neil_%";
            Find<Button>(form, "button1").PerformClick();
            Assert(runner.Queries.Count == 2, "Refresh must bypass debounce.");
            Assert(runner.Queries[1].Parameters["prefix"].Equals("O'Neil~_~%%") && !runner.Queries[1].Sql.Contains("O'Neil"), "Lookup must parameterize literal prefixes.");
            PumpFor(600); Assert(runner.Queries.Count == 2, "Refresh must stop the pending debounce.");
            var manager = Find<TextBox>(form, "txtDept"); manager.Text = "manager";
            PumpUntil(() => runner.Queries.Count == 3);
            Assert(runner.Queries[2].Sql.Contains("lower(emp.managerlogonuserid)"), "Manager search must also debounce.");
            manager.Text = ""; PumpFor(600);
            Assert(runner.Queries.Count == 3, "Empty filter must not scan employees.");
            runner.Fail = true; input.Text = "unavailable";
            var failed = form.LoadEmployeesAsync(); PumpUntil(() => failed.IsCompleted);
            Assert(Find<Label>(form, "lblStatus").Text.Contains("Synthetic lookup failure"), "Lookup failure must be shown inline.");
        }
        runner = new EmployeeRunner { Delay = true };
        using (var form = new Form1(runner))
        {
            Show(form); var input = Find<TextBox>(form, "txtDomainid");
            input.Text = "old"; var oldLoad = form.LoadEmployeesAsync();
            input.Text = "new";
            Assert(runner.Tokens[0].IsCancellationRequested, "Typing must cancel the prior request.");
            var newLoad = form.LoadEmployeesAsync();
            runner.Pending[1].SetResult(EmployeeRunner.Result("new")); PumpUntil(() => newLoad.IsCompleted);
            runner.Pending[0].SetResult(EmployeeRunner.Result("old")); PumpUntil(() => oldLoad.IsCompleted);
            Assert(Find<DataGridView>(form, "dataGridView1").Rows[0].Cells["DomainId"].Value.Equals("new"), "Late lookup must not overwrite current results.");
            input.Text = "closing"; form.Close(); PumpFor(600);
            Assert(runner.Queries.Count == 2, "Closing must stop the pending timer.");
        }
        runner = new EmployeeRunner { Delay = true };
        using (var form = new Form1(runner))
        {
            Show(form); Find<TextBox>(form, "txtDomainid").Text = "closing";
            var pending = form.LoadEmployeesAsync(); form.Close();
            Assert(runner.Tokens[0].IsCancellationRequested, "Closing must cancel the active lookup.");
            runner.Pending[0].SetResult(EmployeeRunner.Result("closing")); PumpUntil(() => pending.IsCompleted);
            Assert(!pending.IsFaulted, "Late lookup after closing must be ignored safely.");
        }
        using (var form = new Form1(new ActivityRunner()))
        {
            Show(form); var grid = Employees(form);
            var split = Find<SplitContainer>(form, "employeeActivitySplit");
            Assert(!split.Panel2Collapsed && !split.IsSplitterFixed, "Activity divider must be movable.");
            int before = split.Panel2.Height;
            split.SplitterDistance -= 40; Application.DoEvents();
            Assert(split.Panel2.Height == before + 40, "Moving divider up must expand activity.");
            split.SplitterDistance += 20; int distance = split.SplitterDistance;
            grid.CurrentCell = grid.Rows[1].Cells[0];
            Find<TextBox>(form, "employeeActivityDays").Text = "7";
            Assert(split.SplitterDistance == distance, "Selection and day changes must preserve divider position.");
            Layout(form, "employee-resizable");
            form.ClientSize = new Size(1020, 580); Application.DoEvents();
            Assert(split.Panel1.Height >= split.Panel1MinSize && split.Panel2.Height >= split.Panel2MinSize, "Both panels must remain usable at minimum size.");
            grid.DataSource = null; Application.DoEvents();
            Assert(split.Panel2Collapsed, "No selected employee must collapse activity.");
        }
    }
    private static void AvayaCounts()
    {
        var window = new ActivityWindow(new DateTime(2026, 11, 6, 19, 0, 0, DateTimeKind.Utc));
        var query = ActivityQueries.AvayaCalls("O'Neil", window);
        Assert(query.ConnectionName == "Qatch" && !query.SqlServer, "Avaya must use Qatch PostgreSQL.");
        Assert(query.Sql.Contains("echi_r17_dbo.qorc_ftp_files") && query.Sql.Contains("echi_r17_dbo.qorb_ftp_files")
            && query.Sql.Contains("cms_reporting_r17_root.synonyms"), "Avaya tables or employee mapping missing.");
        Assert(query.Sql.Contains(" UNION ") && !query.Sql.Contains("UNION ALL") && query.Sql.Contains("b.agt_released"), "Avaya must deduplicate the supplied complete-record projection.");
        Assert(query.Sql.Contains("b.disposition IN (1, 2)") && query.Sql.Contains("b.duration - b.disptime > 0")
            && query.Sql.Contains("COALESCE(c.item_type, 'agname') = 'agname'"), "Avaya eligibility filters changed.");
        Assert(!query.Sql.Contains("AgentsToIgnore") && !query.Sql.Contains("O'Neil") && query.Parameters["domain"].Equals("O'Neil"), "Avaya domain must be parameterized without ignored-agent exclusion.");
        Assert(query.Sql.Contains("b.segstart >= @from AND b.segstart < @through")
            && query.Parameters["from"].ToString().StartsWith("2026-11-03 00:00")
            && query.Parameters["through"].ToString().StartsWith("2026-11-06 14:00"), "Avaya must use shared Eastern bounds with an exclusive end.");
        var empty = new DataTable();
        var merged = ActivityQueries.MergeCallDays(null, empty, window);
        Assert(merged.Rows.Count == 4 && merged.Rows.Cast<DataRow>().All(r => r.IsNull("Calls (all)") && (long)r["Avaya calls"] == 0), "Unavailable Qatch must remain blank while empty successful Avaya shows zero.");
        merged = ActivityQueries.MergeCallDays(empty, null, window);
        Assert(merged.Rows.Cast<DataRow>().All(r => (long)r["Calls (all)"] == 0 && r.IsNull("Avaya calls")), "Unavailable Avaya must not appear as zero.");
        foreach (bool failAvaya in new[] { true, false })
        {
            var runner = new ActivityRunner { FailAvaya = failAvaya, FailQatchCalls = !failAvaya };
            using (var form = new Form1(runner))
            {
                Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync(); PumpUntil(() => load.IsCompleted);
                var grid = Find<DataGridView>(form, "employeeCallCounts");
                Assert(grid.Rows.Count > 0 && grid.Rows[0].Cells[failAvaya ? "Avaya calls" : "Calls (all)"].Value == DBNull.Value, "Failed source must remain blank.");
                Assert(Convert.ToInt64(grid.Rows[0].Cells[failAvaya ? "Calls (all)" : "Avaya calls"].Value) == (failAvaya ? 7 : 9), "Healthy source must remain visible.");
                Assert(Find<Label>(form, "callActivityStatus").Text.Contains("Unavailable"), "Count source error missing.");
            }
        }
        using (var form = new Form1(new ActivityRunner { NoAvayaCalls = true }))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync(); PumpUntil(() => load.IsCompleted);
            Assert(Find<DataGridView>(form, "employeeCallCounts").Rows.Cast<DataGridViewRow>().All(r => (long)r.Cells["Avaya calls"].Value == 0), "Absent Avaya records must show successful zero counts.");
        }
        var delayed = new ActivityRunner { Delay = true };
        using (var form = new Form1(delayed))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync();
            delayed.Complete(2); Application.DoEvents();
            var grid = Find<DataGridView>(form, "employeeCallCounts");
            Assert(grid.Rows[0].Cells["Calls (all)"].Value == DBNull.Value && (long)grid.Rows[0].Cells["Avaya calls"].Value == 9, "Avaya must display before pending Qatch completes.");
            delayed.Complete(0); delayed.Complete(1); PumpUntil(() => load.IsCompleted);
            Assert((long)grid.Rows[0].Cells["Calls (all)"].Value == 7 && (long)grid.Rows[0].Cells["Avaya calls"].Value == 9, "Later Qatch must preserve Avaya counts.");
            Layout(form, "employee-avaya");
        }
    }
    private static void AgentInfoAndClipboard()
    {
        var runner = new FakeRunner();
        using (var form = new AgentMachineInfo(runner))
        {
            Show(form);
            Find<TextBox>(form, "txtDomain").Text = "O'Neil_%[";
            Find<TextBox>(form, "txtResource").Text = "Dept_";
            Assert(runner.Calls == 0, "Agent info typing must not query.");
            var query = form.BuildQuery();
            Assert(query.SqlServer && query.ConnectionName == "Telephony", "Agent info source changed.");
            Assert(query.Parameters["days"].Equals(7) && query.Parameters["rows"].Equals(200), "Agent info defaults changed.");
            Assert(query.Parameters["domain"].Equals("O'Neil~_~%~[%") && query.Parameters["department"].Equals("Dept~_%"), "Agent info prefixes must escape SQL Server metacharacters.");
            Assert(!query.Sql.Contains("O'Neil") && query.Sql.Contains("AND DepartmentCode LIKE @department"), "Agent info filters must combine as parameters.");
            Find<TextBox>(form, "agentInfoDays").Text = "91";
            Find<Button>(form, "button2").PerformClick();
            Assert(runner.Calls == 0 && Find<Label>(form, "lblStatus").Text.Contains("1 and 90"), "Invalid agent days must not query.");
            Find<TextBox>(form, "agentInfoDays").Text = "1";
            Find<TextBox>(form, "agentInfoMaxRows").Text = "1001";
            bool rejected = false; try { form.BuildQuery(); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Invalid agent row limit must be rejected.");
            Find<TextBox>(form, "agentInfoMaxRows").Text = "1000";
            Find<Button>(form, "button2").PerformClick();
            PumpUntil(() => runner.Calls == 1);
            Assert(Find<DataGridView>(form, "dataGridView1").Rows.Count == 1, "Agent results missing.");
            Layout(form, "agent-info");
            runner.Slow = true; Find<Button>(form, "button2").PerformClick();
            Find<Button>(form, "cancelQuery").PerformClick();
            PumpUntil(() => Find<Button>(form, "button2").Enabled);
            Assert(Find<Label>(form, "lblStatus").Text.Contains("Canceled"), "Agent info cancellation missing.");
        }
        using (var grid = new DataGridView { AllowUserToAddRows = false })
        {
            grid.Columns.Add("Value", "Value"); grid.Rows.Add("Unicode Ω\r\nSecond line"); grid.Rows.Add(DBNull.Value);
            string copied = null; int writes = 0;
            Action<string> copy = value => { copied = value; writes++; };
            Assert(GridClipboard.CopyCell(grid, 0, 0, copy) && copied == "Unicode Ω\r\nSecond line", "Copy must preserve complete Unicode text.");
            Assert(!GridClipboard.CopyCell(grid, -1, 0, copy) && !GridClipboard.CopyCell(grid, 0, -1, copy)
                && !GridClipboard.CopyCell(grid, 9, 0, copy), "Header/outside clicks must not copy.");
            Assert(!GridClipboard.CopyCell(grid, 1, 0, copy) && writes == 1, "Blank cells must preserve the clipboard.");
            grid.Columns.Add(new DataGridViewTextBoxColumn { Name = "Date", ValueType = typeof(DateTime),
                DefaultCellStyle = new DataGridViewCellStyle { Format = "yyyy-MM-dd HH:mm" } });
            grid.Rows[0].Cells[1].Value = new DateTime(2026, 11, 15, 14, 30, 0);
            Assert(GridClipboard.CopyCell(grid, 0, 1, copy) && copied == "2026-11-15 14:30", "Copy must use displayed date formatting.");
        }
        // Verify the actual event hookup in every form, including dynamically added activity grids.
        using (var home = new Form1(new FakeRunner()))
        using (var agent = new AgentMachineInfo(new FakeRunner()))
        using (var resource = new Resource(new FakeRunner()))
        using (var qadence = new Qadence(new FakeRunner()))
        using (var logging = new Logging(new FakeRunner()))
        using (var qatch = new Qatch())
        using (var callbar = new CallbarAgent())
        {
            var eventsProperty = typeof(System.ComponentModel.Component).GetProperty("Events", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            var eventField = typeof(DataGridView).GetFields(System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)
                .Single(f => f.Name.Equals("EVENT_DATAGRIDVIEWCELLDOUBLECLICK", StringComparison.OrdinalIgnoreCase));
            foreach (var form in new Form[] { home, agent, resource, qadence, logging, qatch, callbar })
            {
                GridClipboard.Attach(form); GridClipboard.Attach(form);
                CheckCopyHandlers(form, eventsProperty, eventField.GetValue(null));
            }
        }
    }
    private static void CheckCopyHandlers(Control parent, System.Reflection.PropertyInfo eventsProperty, object eventKey)
    {
        if (parent is DataGridView grid)
        {
            var events = (System.ComponentModel.EventHandlerList)eventsProperty.GetValue(grid);
            var handler = events[eventKey];
            Assert(handler != null && handler.GetInvocationList().Count(d => d.Method.DeclaringType == typeof(GridClipboard)) == 1,
                "Every grid must have exactly one copy handler: " + grid.Name);
            return;
        }
        foreach (Control child in parent.Controls) CheckCopyHandlers(child, eventsProperty, eventKey);
    }
    private static Color CellBackground(DataGridView grid, int row, int column)
    {
        grid.Refresh(); Application.DoEvents();
        using (var bitmap = new Bitmap(grid.Width, grid.Height))
        {
            grid.DrawToBitmap(bitmap, grid.ClientRectangle);
            var bounds = grid.GetCellDisplayRectangle(column, row, false);
            return bitmap.GetPixel(bounds.Right - 12, bounds.Bottom - 6);
        }
    }
    private static void GridFeedbackAndWidths()
    {
        using (var form = new Logging(new FakeRunner()))
        {
            Show(form); form.ClientSize = new Size(1500, 760);
            var grid = Find<DataGridView>(form, "dataGridView1");
            var data = new DataTable(); data.Columns.Add("Message"); data.Columns.Add("LogLevel", typeof(int));
            data.Rows.Add("Synthetic error", 3); data.Rows.Add("Synthetic info", 2); data.Rows.Add("No level", DBNull.Value);
            grid.DataSource = data; grid.Columns["Message"].Width = 680; Application.DoEvents();
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.ErrorSelection, "Selected level 3 must have a light red background.");
            grid.CurrentCell = grid.Rows[1].Cells[0];
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.ErrorBackground, "Unselected level 3 must have a light red background.");
            Assert(CellBackground(grid, 1, 0) != LowLightTheme.ErrorBackground, "Other levels must keep their normal colors.");
            Assert(CellBackground(grid, 2, 0) != LowLightTheme.ErrorBackground, "Missing levels must not be marked as errors.");
            grid.CurrentCell = grid.Rows[0].Cells[0];
            GridClipboard.CopyCell(grid, 0, 0, text => { });
            Assert(GridClipboard.IsHighlighted(grid, 0), "Successful copy must highlight its row.");
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.CopyBackground, "Copy yellow must be visible over selected error red.");
            Layout(form, "logging-copy-feedback");
            var watch = System.Diagnostics.Stopwatch.StartNew();
            PumpUntil(() => !GridClipboard.IsHighlighted(grid, 0));
            Assert(watch.Elapsed.TotalSeconds >= 4, "Copy highlight must last approximately five seconds.");
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.ErrorSelection, "Copy expiry must restore error selection color.");
            Assert(grid.Columns["Message"].Width == 680, "Repaint and animation must preserve the user's Message width.");
            GridClipboard.CopyCell(grid, 0, 0, text => { });
            GridClipboard.CopyCell(grid, 1, 0, text => { });
            Assert(!GridClipboard.IsHighlighted(grid, 0) && GridClipboard.IsHighlighted(grid, 1), "New copy must move feedback to the latest row.");
            try { GridClipboard.CopyCell(grid, 2, 0, text => { throw new InvalidOperationException("Synthetic clipboard failure"); }); }
            catch (InvalidOperationException) { }
            Assert(!GridClipboard.IsHighlighted(grid, 2), "Failed copy must not indicate success.");
            grid.Sort(grid.Columns["Message"], System.ComponentModel.ListSortDirection.Ascending);
            Assert(Enumerable.Range(0, grid.Rows.Count).All(i => !GridClipboard.IsHighlighted(grid, i)), "Sorting must clear feedback safely.");
            Assert(grid.Columns["Message"].Width == 680, "Sorting must preserve manual column width.");
            grid.DataSource = new DataTable();
            Layout(form, "logging-no-level");
        }
        var runner = new ActivityRunner { Delay = true };
        using (var form = new Form1(runner))
        {
            Show(form); Employees(form); var load = form.LoadEmployeeActivityAsync();
            runner.Complete(0); runner.Complete(1); Application.DoEvents();
            var counts = Find<DataGridView>(form, "employeeCallCounts");
            var logins = Find<DataGridView>(form, "employeeLogins");
            Assert(counts.AutoSizeColumnsMode == DataGridViewAutoSizeColumnsMode.None
                && logins.AutoSizeColumnsMode == DataGridViewAutoSizeColumnsMode.None, "Activity columns must allow manual widths.");
            counts.Columns[0].Width = 260; logins.Columns[0].Width = 300;
            runner.Complete(2); PumpUntil(() => load.IsCompleted); counts.Refresh(); logins.Refresh();
            Assert(counts.Columns[0].Width == 260, "Late Avaya results must preserve user-resized count columns.");
            Assert(logins.Columns[0].Width == 300, "Login repaint must preserve user-resized columns.");
            GridClipboard.CopyCell(counts, 0, 0, text => { }); counts.DataSource = null;
            Assert(!GridClipboard.IsHighlighted(counts, 0), "Rebinding must clear copy feedback.");
        }
    }
    private static void AnalyticsResultTotals()
    {
        using (var form = new Qatch())
        {
            Show(form);
            var details = new DataTable(); details.Columns.Add("calldetailid", typeof(long));
            details.Columns.Add("department"); details.Columns.Add("statecode"); details.Columns.Add("audiofile");
            details.Rows.Add(101L, "A", "CA", "one.wav"); details.Rows.Add(101L, "A", "CA", "one-video.vnc");
            details.Rows.Add(102L, "B", "NY", "two.wav");
            form.DisplayAnalyticsResults(details, TimeSpan.FromMilliseconds(120));
            Assert(Find<Label>(form, "lblStatus").Text.Contains("Total calls loaded: 2"), "Detail totals must count distinct calls.");
            var grid = Find<DataGridView>(form, "dataGridView1");
            Assert(grid.Columns["department"].DisplayIndex == grid.Columns.Count - 2
                && grid.Columns["statecode"].DisplayIndex == grid.Columns.Count - 1, "Department and StateCode must be the last columns.");
            var summary = new DataTable(); summary.Columns.Add("ProgCode"); summary.Columns.Add("callcount", typeof(long));
            summary.Rows.Add("A", 12L); summary.Rows.Add("B", 8L); summary.Rows.Add("C", DBNull.Value);
            form.DisplayAnalyticsResults(summary, TimeSpan.FromSeconds(1));
            Assert(Find<Label>(form, "lblStatus").Text.Contains("Total calls loaded: 20"), "Summary total must sum loaded groups.");
            summary.Rows.Clear(); form.DisplayAnalyticsResults(summary, TimeSpan.Zero);
            Assert(Find<Label>(form, "lblStatus").Text.Contains("Total calls loaded: 0"), "Empty results must show zero loaded calls.");
            form.ClientSize = new Size(1500, 760);
            var recordings = new DataTable(); recordings.Columns.Add("AudioFile"); recordings.Columns.Add("AudioFileLocation");
            recordings.Columns.Add("VideoFileLocation"); recordings.Columns.Add("CallDuration");
            recordings.Rows.Add("both-aws.wav", "AWS-bucket/audio", "aws-bucket/video", "2");
            recordings.Rows.Add("not-moved.wav", @"\\server\recordings", "aws-video", "2");
            recordings.Rows.Add("blank.wav", DBNull.Value, "aws-video", "30");
            recordings.Rows.Add("audio-only.wav", "aws-bucket", DBNull.Value, "30");
            recordings.Rows.Add("short.wav", "aws-bucket", "other", "2");
            form.DisplayAnalyticsResults(recordings, TimeSpan.FromMilliseconds(20));
            grid.Columns[0].Width = 300; grid.CurrentCell = grid.Rows[3].Cells[0];
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.SuccessBackground, "Both AWS locations must be light green, even for short calls.");
            Assert(CellBackground(grid, 1, 0) == LowLightTheme.ErrorBackground, "Non-AWS audio must be light red, even for short calls.");
            Assert(CellBackground(grid, 2, 0) == LowLightTheme.ErrorBackground, "Blank audio location must be light red.");
            grid.CurrentCell = grid.Rows[0].Cells[0];
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.SuccessSelection, "Selected AWS rows must remain green.");
            Assert(CellBackground(grid, 3, 0) != LowLightTheme.SuccessBackground, "AWS audio alone must not imply both recordings moved.");
            Assert(CellBackground(grid, 4, 0).ToArgb() == LowLightTheme.ShortCallBackground.ToArgb(), "Existing short-call gray must remain for neutral rows.");
            grid.CurrentCell = grid.Rows[1].Cells[0];
            Assert(CellBackground(grid, 1, 0) == LowLightTheme.ErrorSelection, "Selected non-AWS audio rows must remain red.");
            Layout(form, "analytics-storage-status");
            GridClipboard.CopyCell(grid, 1, 0, text => { });
            Assert(CellBackground(grid, 1, 0) == LowLightTheme.CopyBackground, "Yellow copy feedback must override storage colors.");
            var noLocations = new DataTable(); noLocations.Columns.Add("CallCount", typeof(long)); noLocations.Rows.Add(3L);
            form.DisplayAnalyticsResults(noLocations, TimeSpan.Zero);
            Assert(CellBackground(grid, 0, 0) != LowLightTheme.ErrorSelection, "Summary rows must not inherit prior storage colors.");
        }
    }
    private static void AnalyticsCategoriesAndSort()
    {
        using (var form = new Qatch())
        {
            Show(form);
            var sort = Find<ComboBox>(form, "cmbSortDirection");
            for (int view = 1; view <= 4; view++) Assert(form.AnalyticsOrderBy(view).Contains("DESC"), "Default query order must be descending.");
            sort.SelectedIndex = 1;
            for (int view = 1; view <= 4; view++) Assert(!form.AnalyticsOrderBy(view).Contains("DESC"), "Ascending order must apply in every view.");
            Assert(form.AnalyticsOrderBy(3).StartsWith(" ORDER BY 2 ASC"), "Program summary must sort by count.");
            Assert(form.AnalyticsOrderBy(4).Contains("1 ASC, 3 ASC"), "Client summary must sort by date then count.");
            var detail = new DataTable(); detail.Columns.Add("CallDetailId", typeof(long)); detail.Columns.Add("CallId", typeof(long));
            detail.Columns.Add("AudioFile"); detail.Columns.Add("AudioFileLocation"); detail.Columns.Add("VideoFileLocation");
            detail.Rows.Add(1L, 99999L, "overlap_Audio_r.wav", DBNull.Value, "aws-video");
            detail.Rows.Add(2L, 999L, "livevox_Audio_r.wav", "aws-audio", "aws-video");
            detail.Rows.Add(3L, 123L, "call_AUDIO_R.wav", "aws-audio", "aws-video");
            detail.Rows.Add(3L, 123L, "duplicate.wav", "aws-audio", "aws-video");
            detail.Rows.Add(4L, 124L, "other.wav", "local", "local");
            detail.Rows.Add(5L, DBNull.Value, "call_Audio_r_extra.wav", "aws-audio", "aws-video");
            form.DisplayAnalyticsResults(detail, TimeSpan.Zero);
            string status = Find<Label>(form, "lblStatus").Text;
            Assert(status.Contains("Total calls loaded: 5") && status.Contains("Video-only: 1") && status.Contains("LiveVox: 1")
                && status.Contains("ReQorder: 2") && status.Contains("Other: 1"), "Call type counts must be distinct and prioritize explicit CallIds.");
            var grid = Find<DataGridView>(form, "dataGridView1");
            grid.Columns[0].Width = 220; grid.CurrentCell = grid.Rows[4].Cells[0];
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.SuccessBackground, "Video-only AWS rows must ignore missing audio locations.");
            detail.Rows[0]["AudioFileLocation"] = "aws-audio"; detail.Rows[0]["VideoFileLocation"] = "local-video";
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.ErrorBackground, "Video-only local video must be red despite AWS audio.");
            detail.Rows[0]["VideoFileLocation"] = DBNull.Value;
            Assert(CellBackground(grid, 0, 0) == LowLightTheme.ErrorBackground, "Video-only missing video location must be red.");
            detail.Rows[0]["VideoFileLocation"] = "AWS-video";
            Layout(form, "analytics-call-types");
            var summary = new DataTable(); summary.Columns.Add("Program");
            foreach (string column in new[] { "CallCount", "VideoOnlyCount", "LiveVoxCount", "ReQorderCount" }) summary.Columns.Add(column, typeof(long));
            summary.Rows.Add("A", 20L, 2L, 4L, 6L); summary.Rows.Add("B", 30L, 3L, 2L, 14L);
            form.DisplayAnalyticsResults(summary, TimeSpan.Zero); status = Find<Label>(form, "lblStatus").Text;
            Assert(status.Contains("Total calls loaded: 50") && status.Contains("Video-only: 5") && status.Contains("LiveVox: 6")
                && status.Contains("ReQorder: 20") && status.Contains("Other: 19"), "Summary category totals must sum loaded groups.");
            Assert((long)summary.Rows[0]["OtherCount"] == 8L, "Summary rows must include other-call counts.");
            Assert(Qatch.SummaryCategoryProjection.Contains("EXISTS") && Qatch.SummaryCategoryProjection.Contains("'_audio_r'")
                && !Qatch.SummaryCategoryProjection.Contains("LIKE") && Qatch.SummaryCategoryProjection.Contains("IS DISTINCT FROM 99999"), "Summary classification must avoid duplicate recording rows and wildcard underscores.");
            Find<Button>(form, "clearFiltersButton").PerformClick();
            Assert(sort.SelectedIndex == 0, "Reset must restore descending order.");
        }
    }
    private static double Contrast(Color first, Color second)
    {
        Func<Color, double> luminance = color =>
        {
            Func<byte, double> channel = value => value / 255.0 <= 0.04045 ? value / 255.0 / 12.92
                : Math.Pow((value / 255.0 + 0.055) / 1.055, 2.4);
            return 0.2126 * channel(color.R) + 0.7152 * channel(color.G) + 0.0722 * channel(color.B);
        };
        double a = luminance(first), b = luminance(second);
        return (Math.Max(a, b) + 0.05) / (Math.Min(a, b) + 0.05);
    }
    private static void LowLightAppearance()
    {
        foreach (var background in new[] { LowLightTheme.Window, LowLightTheme.Surface, LowLightTheme.Input,
            LowLightTheme.Header, LowLightTheme.Selection, LowLightTheme.ErrorBackground, LowLightTheme.ErrorSelection,
            LowLightTheme.SuccessBackground, LowLightTheme.SuccessSelection, LowLightTheme.ShortCallBackground })
            Assert(Contrast(LowLightTheme.Text, background) >= 4.5, "Dark surfaces must retain readable text contrast.");
        Assert(Contrast(LowLightTheme.CopyText, LowLightTheme.CopyBackground) >= 4.5, "Copy feedback text must be readable.");
        Assert(Contrast(LowLightTheme.Muted, LowLightTheme.Surface) >= 4.5, "Secondary labels must remain readable.");
        var fake = new FakeRunner();
        foreach (var form in new Form[] { new Form1(fake), new Qatch(), new Resource(fake), new Qadence(fake),
            new Logging(fake), new AgentMachineInfo(fake), new CallbarAgent() })
        using (form)
        {
            Show(form);
            Assert(form.BackColor == LowLightTheme.Window, "Every form must use the low-light background: " + form.Text);
            var grid = Find<DataGridView>(form, "dataGridView1");
            Assert(grid.BackgroundColor == LowLightTheme.Surface && grid.DefaultCellStyle.ForeColor == LowLightTheme.Text,
                "Empty grids and data text must use the shared low-light palette.");
            Assert(Contrast(grid.DefaultCellStyle.ForeColor, grid.DefaultCellStyle.BackColor) >= 4.5, "Grid text contrast insufficient.");
            if (form is Form1 home)
            {
                Employees(home);
                var days = Find<TextBox>(home, "employeeActivityDays"); days.Text = "8";
                Assert(days.BackColor == LowLightTheme.Input, "Changing Days must not restore a bright white input.");
                var dynamicInput = new TextBox(); home.Controls.Add(dynamicInput);
                Assert(dynamicInput.BackColor == LowLightTheme.Input, "Dynamically added controls must inherit the theme.");
                home.Controls.Remove(dynamicInput); dynamicInput.Dispose();
            }
            Layout(form, "low-light-" + form.GetType().Name);
        }
        Assert(fake.Calls == 0, "Applying appearance must not trigger database queries.");
    }
    private static void ThemeSwitchingAndPersistence()
    {
        string folder = Path.Combine(Path.GetTempPath(), "EmpUtils-Theme-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, "appearance.xml");
        var originalStore = LowLightTheme.PreferenceStore;
        bool originalDark = LowLightTheme.IsDark;
        try
        {
            var store = new ThemePreferenceStore(path);
            Assert(store.LoadDark(), "First run must preserve the dark default.");
            store.Save(false); Assert(!new ThemePreferenceStore(path).LoadDark(), "Light preference must survive a new store instance.");
            store.Save(true); Assert(new ThemePreferenceStore(path).LoadDark(), "Dark preference must overwrite the previous choice.");
            File.WriteAllText(path, "<Appearance version='1' theme='Light'><broken");
            Assert(store.LoadDark(), "Malformed settings must safely fall back to Dark.");
            File.WriteAllText(path, "<Appearance version='99' theme='Light'/>");
            Assert(store.LoadDark(), "Unknown settings version must safely fall back to Dark.");
            LowLightTheme.PreferenceStore = store;
            LowLightTheme.ChangeTheme(true, false);
            var runner = new FakeRunner();
            using (var home = new Form1(runner))
            using (var analytics = new Qatch())
            using (var logging = new Logging(runner))
            {
                Show(home); Show(analytics); Show(logging);
                var homeSelector = Find<ComboBox>(home, "themeSelector");
                var analyticsSelector = Find<ComboBox>(analytics, "themeSelector");
                var loggingSelector = Find<ComboBox>(logging, "themeSelector");
                var filter = Find<TextBox>(analytics, "txtDomainid"); filter.Text = "sample.agent";
                var table = new DataTable(); table.Columns.Add("CallDetailId", typeof(long)); table.Columns.Add("CallId", typeof(long));
                table.Columns.Add("AudioFile"); table.Columns.Add("AudioFileLocation"); table.Columns.Add("VideoFileLocation");
                table.Rows.Add(1L, 123L, "sample_Audio_r.wav", "local", "local");
                analytics.DisplayAnalyticsResults(table, TimeSpan.Zero);
                var grid = Find<DataGridView>(analytics, "dataGridView1"); grid.Columns[0].Width = 240;
                string status = Find<Label>(analytics, "lblStatus").Text;
                var dates = Find<DateTimePicker>(analytics, "startDate").Value;
                homeSelector.SelectedIndex = 0; Application.DoEvents();
                Assert(!LowLightTheme.IsDark && !new ThemePreferenceStore(path).LoadDark(), "Choosing Light must persist it immediately.");
                Assert(analyticsSelector.SelectedIndex == 0 && loggingSelector.SelectedIndex == 0, "Selectors must stay synchronized.");
                Assert(home.BackColor == Color.FromArgb(243, 246, 250) && grid.BackgroundColor.ToArgb() == Color.White.ToArgb(),
                    "Light must apply to every open form and grid.");
                Assert(grid.DataSource == table && grid.Columns[0].Width == 240 && filter.Text == "sample.agent"
                    && dates == Find<DateTimePicker>(analytics, "startDate").Value && status == Find<Label>(analytics, "lblStatus").Text,
                    "Switching themes must preserve results, filters, dates, widths, and status.");
                Assert(CellBackground(grid, 0, 0) == LowLightTheme.ErrorSelection, "Storage tint must use the active Light palette.");
                foreach (var background in new[] { LowLightTheme.Window, LowLightTheme.Surface, LowLightTheme.Input,
                    LowLightTheme.Header, LowLightTheme.Selection, LowLightTheme.ErrorBackground, LowLightTheme.ErrorSelection,
                    LowLightTheme.SuccessBackground, LowLightTheme.SuccessSelection })
                    Assert(Contrast(LowLightTheme.Text, background) >= 4.5, "Light theme text contrast insufficient.");
                Assert(Contrast(LowLightTheme.CopyText, LowLightTheme.CopyBackground) >= 4.5, "Light copy feedback contrast insufficient.");
                Layout(home, "theme-switch-home-light"); Layout(analytics, "theme-switch-analytics-light");
                using (var newPage = new AgentMachineInfo(runner))
                {
                    Show(newPage);
                    Assert(Find<ComboBox>(newPage, "themeSelector").SelectedIndex == 0 && newPage.BackColor == LowLightTheme.Window,
                        "New pages must open with the current theme.");
                }
                analyticsSelector.SelectedIndex = 1; Application.DoEvents();
                Assert(LowLightTheme.IsDark && new ThemePreferenceStore(path).LoadDark(), "Choosing Dark must persist it immediately.");
                Assert(homeSelector.SelectedIndex == 1 && loggingSelector.SelectedIndex == 1, "Changing from a child form must update all selectors.");
                Assert(grid.DataSource == table && grid.Columns[0].Width == 240 && grid.BackgroundColor == LowLightTheme.Surface,
                    "Returning to Dark must preserve the grid.");
                Layout(home, "theme-switch-home-dark"); Layout(analytics, "theme-switch-analytics-dark");
                store.Save(false);
                LowLightTheme.LoadPreference();
                Assert(!LowLightTheme.IsDark && homeSelector.SelectedIndex == 0, "Startup loading must restore the saved theme.");
                Assert(runner.Calls == 0, "Theme switching must not cause database requests.");
            }
        }
        finally
        {
            LowLightTheme.PreferenceStore = originalStore; LowLightTheme.ChangeTheme(originalDark, false);
            foreach (string file in Directory.GetFiles(folder)) File.Delete(file);
            Directory.Delete(folder);
        }
    }
    private static void LoggingOrderAndClipboardShortcuts()
    {
        var runner = new FakeRunner();
        using (var form = new Logging(runner))
        {
            Show(form);
            var sort = Find<ComboBox>(form, "logSortDirection");
            Assert(form.BuildQuery(false).Sql.EndsWith("ORDER BY tl.LogDateTime DESC"), "Logging must default to newest first.");
            Assert(form.BuildQuery(true).Sql.EndsWith("ORDER BY ErrorCount DESC"), "Error summary must default to highest count first.");
            sort.SelectedIndex = 1;
            Assert(form.BuildQuery(false).Sql.EndsWith("ORDER BY tl.LogDateTime ASC")
                && form.BuildQuery(true).Sql.EndsWith("ORDER BY ErrorCount ASC"), "Both Logging views must support ascending order.");
            var domain = Find<TextBox>(form, "txtDomainid"); domain.Text = "typed.agent";
            Keys modifiers = Keys.None; string clipboard = "  clipboard.agent\r\n"; int reads = 0;
            form.ReadShortcutModifiers = () => modifiers;
            form.ReadClipboardText = () => { reads++; return clipboard; };
            var load = Find<Button>(form, "button1"); load.PerformClick();
            PumpUntil(() => runner.Calls == 1);
            Assert(reads == 0 && runner.Last.Parameters["domain"].Equals("typed.agent"), "Normal Logging load must use typed domain without reading clipboard.");
            modifiers = Keys.Control | Keys.Shift;
            load.PerformClick(); PumpUntil(() => runner.Calls == 2);
            Assert(reads == 1 && domain.Text == "clipboard.agent" && runner.Last.Parameters["domain"].Equals("clipboard.agent"), "Ctrl-load must trim and parameterize clipboard Domain ID.");
            Assert(runner.Last.Sql.EndsWith("ORDER BY tl.LogDateTime ASC"), "Ctrl-load must preserve sort direction.");
            foreach (string invalid in new[] { "", "   ", "one\r\ntwo", "one\ttwo", "one\u2028two", new string('x', 65) })
            {
                clipboard = invalid; load.PerformClick();
                Assert(runner.Calls == 2 && domain.Text == "clipboard.agent", "Invalid clipboard must not start Logging query or overwrite domain.");
                Assert(Find<Label>(form, "lblStatus").Text.Contains("No query was run"), "Clipboard rejection must explain that no query ran.");
            }
            form.ReadClipboardText = () => { throw new System.Runtime.InteropServices.ExternalException("Synthetic busy clipboard"); };
            load.PerformClick();
            Assert(runner.Calls == 2 && Find<Label>(form, "lblStatus").Text.Contains("busy"), "Busy clipboard must stop Logging load.");
            Find<Button>(form, "button2").PerformClick(); PumpUntil(() => runner.Calls == 3);
            Assert(runner.Last.Sql.Contains("GROUP BY") && domain.Text == "clipboard.agent", "Error summary must not read clipboard.");
            Layout(form, "logging-sort-and-clipboard");
        }
        var queries = new List<string>();
        using (var form = new Qatch((query, filter) => { queries.Add(query + filter); return ""; }))
        {
            Show(form);
            var domain = Find<TextBox>(form, "txtDomainid"); domain.Text = "typed.agent";
            Keys modifiers = Keys.None; string clipboard = "  O'Neil\r\n"; int reads = 0;
            form.ReadShortcutModifiers = () => modifiers;
            form.ReadClipboardText = () => { reads++; return clipboard; };
            var load = Find<Button>(form, "button1"); load.PerformClick();
            Assert(queries.Count == 1 && reads == 0 && domain.Text == "typed.agent", "Normal Call details click must not read clipboard.");
            modifiers = Keys.Control; load.PerformClick();
            Assert(queries.Count == 2 && reads == 1 && domain.Text == "O'Neil", "Ctrl-Call details must use trimmed clipboard text.");
            Assert(queries.Last().Contains("lower(@domain)") && !queries.Last().Contains("O'Neil"), "Clipboard Domain ID must not be embedded into SQL.");
            Find<TextBox>(form, "txtCallDetailId").Text = "42"; load.PerformClick();
            Assert(queries.Last().Contains("cd.CallDetailid = '42'") && queries.Last().Contains("lower(@domain)"), "Ctrl-domain must be applied alongside exact CallDetail ID.");
            modifiers = Keys.None; load.PerformClick();
            Assert(!queries.Last().Contains("@domain"), "Normal exact-ID lookup must preserve existing filter behavior.");
            modifiers = Keys.Control;
            foreach (string invalid in new[] { "", "one\ntwo", new string('x', 65) })
            {
                clipboard = invalid; load.PerformClick();
                Assert(queries.Count == 4 && domain.Text == "O'Neil", "Invalid clipboard must stop Call details without changing domain.");
            }
            form.ReadClipboardText = () => { throw new System.Runtime.InteropServices.ExternalException("Synthetic busy clipboard"); };
            load.PerformClick();
            Assert(queries.Count == 4 && Find<Label>(form, "lblStatus").Text.Contains("busy"), "Busy clipboard must stop Call details.");
            Find<TextBox>(form, "txtCallDetailId").Clear();
            foreach (string button in new[] { "button2", "button3", "button4" }) Find<Button>(form, button).PerformClick();
            Assert(queries.Count == 7 && queries.Skip(4).All(query => query.Contains("lower(@domain)") && !query.Contains("O'Neil")),
                "Summary views must parameterize current domain without clipboard access.");
        }
    }
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            Application.EnableVisualStyles(); Application.SetCompatibleTextRenderingDefault(false);
            Pages();
            Activity();
            AnalyticsTime();
            EmployeeLookup();
            AgentInfoAndClipboard();
            AvayaCounts();
            GridFeedbackAndWidths();
            AnalyticsResultTotals();
            AnalyticsCategoriesAndSort();
            LowLightAppearance();
            ThemeSwitchingAndPersistence();
            LoggingOrderAndClipboardShortcuts();
            RecordingBatchChecks.Run();
            S3StreamingChecks.Run();
            Console.WriteLine("PASS: " + checks + " assertions. Synthetic data only; no database connections."); return 0;
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); return 1; }
    }
}
