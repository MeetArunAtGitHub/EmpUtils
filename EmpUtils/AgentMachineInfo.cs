using System;
using System.Windows.Forms;

namespace EmpUtils
{
    public partial class AgentMachineInfo : Form
    {
        private readonly PageShell shell;
        private readonly TextBox days = new TextBox { Name = "agentInfoDays", Text = "7" };
        private readonly TextBox maxRows = new TextBox { Name = "agentInfoMaxRows", Text = "200" };
        public AgentMachineInfo() : this(new QueryRunner()) { }
        internal AgentMachineInfo(IQueryRunner runner)
        {
            InitializeComponent(); AppBranding.Apply(this);
            button2.Text = "Load agent info";
            shell = new PageShell(this, "Agent info", dataGridView1, lblStatus,
                new[] { new[] { new PageField("Domain ID starts with", txtDomain),
                    new PageField("Department starts with", txtResource),
                    new PageField("Days (1–90, server time)", days),
                    new PageField("Max rows (1–1000)", maxRows) } }, new[] { button2 }, runner);
            lblStatus.Text = "Last 7 days by default. Enter filters and click Load; typing does not query. Double-click a cell to copy.";
        }
        internal QuerySpec BuildQuery()
        {
            int dayCount;
            if (!int.TryParse(days.Text, out dayCount) || dayCount < 1 || dayCount > 90)
                throw new ArgumentException("Days must be a whole number between 1 and 90.");
            int rowCount = QueryFilters.Rows(maxRows.Text);
            var query = new QuerySpec("Telephony",
                "SELECT TOP (@rows) DomainId, MachineName, MachineIP, CreatedDt, ProgramCode, Extension, " +
                "Status, DepartmentCode, CreatedBy FROM agentmachineinfo " +
                "WHERE CreatedDt > DATEADD(day, -@days, GETDATE()) ", true);
            query.Add("rows", rowCount); query.Add("days", dayCount);
            AddPrefix(query, "DomainId", "domain", txtDomain.Text);
            AddPrefix(query, "DepartmentCode", "department", txtResource.Text);
            query.Sql += " ORDER BY CreatedDt DESC, DomainId";
            return query;
        }
        private static void AddPrefix(QuerySpec query, string column, string name, string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            // SQL Server also treats '[' as a LIKE metacharacter.
            query.Add(name, QueryFilters.Prefix(value).Replace("[", "~["));
            query.Sql += " AND " + column + " LIKE @" + name + " ESCAPE '~' ";
        }
        private async void button2_Click(object sender, EventArgs e) => await shell.LoadAsync(BuildQuery);
        private void txtDomain_TextChanged(object sender, EventArgs e) { }
        private void txtResource_TextChanged(object sender, EventArgs e) { }
    }
}
