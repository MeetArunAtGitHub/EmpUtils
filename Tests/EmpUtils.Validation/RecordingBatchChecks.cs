using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EmpUtils;

internal static class RecordingBatchChecks
{
    private sealed class Runner : IQueryRunner
    {
        internal readonly List<QuerySpec> Queries = new List<QuerySpec>();
        internal bool Delay;
        internal TaskCompletionSource<DataTable> Pending;
        internal static DataTable Source()
        {
            var table = new DataTable(); table.Columns.Add("CallDetailId", typeof(long)); table.Columns.Add("CurrentProgramCode");
            table.Columns.Add("AudioFile"); table.Columns.Add("AudioFileLocation"); table.Columns.Add("VideoFile"); table.Columns.Add("VideoFileLocation");
            table.Rows.Add(1L, "OLD", "shared.mp3", "awsuse1prdstqatch01/CallRecordings/CRE/2026/10/05/15/12", "one.vnc", "s3://test-bucket/video/");
            table.Rows.Add(2L, "OLD", "shared.mp3", "awsuse1prdstqatch01/CallRecordings/CRE/2026/10/05/15/12", "two.mp4", "test-bucket/video");
            table.PrimaryKey = new[] { table.Columns[0] };
            return table;
        }
        public Task<DataTable> ExecuteAsync(QuerySpec query, CancellationToken token)
        {
            Queries.Add(query);
            if (!Delay) return Task.FromResult(Source());
            Pending = new TaskCompletionSource<DataTable>();
            return Pending.Task; // Deliberately ignore cancellation; the controller must reject the late result.
        }
    }
    private sealed class Downloader : IRecordingDownloader
    {
        internal readonly List<string> Paths = new List<string>();
        internal string Fail;
        internal Action AfterWrite;
        public Task DownloadAsync(string path, string destination, AudioDownloadSettings settings, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Paths.Add(path);
            File.WriteAllText(destination, "Synthetic recording; not real media.");
            if (path.Contains(Fail ?? "never-match-synthetic-failure")) throw new IOException("Synthetic download failure");
            AfterWrite?.Invoke(); return Task.CompletedTask;
        }
    }
    private static void Assert(bool result, string description) => Program.Assert(result, description);
    internal static void Run()
    {
        string root = Path.Combine(Path.GetTempPath(), "EmpUtils-batch-check-" + Guid.NewGuid().ToString("N")); Directory.CreateDirectory(root);
        try
        {
            Core(root); var transfers = Downloads(root); Program.PumpUntil(() => transfers.IsCompleted);
            transfers.GetAwaiter().GetResult(); Forms(root);
        }
        finally { foreach (string file in Directory.GetFiles(root)) File.Delete(file); Directory.Delete(root); }
    }
    private static void Core(string root)
    {
        Assert(RecordingBatch.ParseInputs("1, 2,1\r\n3").SequenceEqual(new[] { "1", "2", "3" }), "Batch input parsing must trim/deduplicate CSV/newline values.");
        foreach (string invalid in new[] { "", string.Join(",", Enumerable.Range(0, 501)) })
        {
            bool rejected = false; try { RecordingBatch.ParseInputs(invalid); } catch (ArgumentException) { rejected = true; }
            Assert(rejected, "Invalid batch input count must be rejected.");
        }
        var query = RecordingBatch.BuildQuery(new[] { "O'Neil.mp3", "other.mp3" }, true);
        Assert(query.ConnectionName == "Qatch" && !query.Sql.Contains("O'Neil") && query.Parameters["value0"].Equals("O'Neil.mp3"), "Batch lookup values must be parameters.");
        Assert(query.Sql.Contains("crd.AudioFile IN") && query.Sql.Contains("LEFT JOIN") && query.Sql.Contains("VideoFileLocation"), "Batch query must return audio/video metadata.");
        Assert(RecordingBatch.BuildQuery(new[] { "1" }, false).Sql.Contains("cd.CallDetailId IN"), "ID mode must use CallDetailId.");
        const string location = "awsuse1prdstqatch01/CallRecordings/CRE/2026/10/05/15/12";
        const string file = "US_20261005082817_115494601_3058902659_ARYAN.AA.mp3";
        Assert(RecordingBatch.ResolveS3Path(location, file) == "s3://" + location + "/" + file, "User's bucket/prefix example must append the filename exactly.");
        Assert(RecordingBatch.ResolveS3Path("s3://test-bucket/a/日本語%20.mp3", "日本語%20.mp3") == "s3://test-bucket/a/日本語%20.mp3", "Exact S3 keys must preserve Unicode/literal percent signs and avoid duplicate filenames.");
        bool nonS3Rejected = false; try { RecordingBatch.ResolveS3Path(@"\\server\share", file); } catch (ArgumentException) { nonS3Rejected = true; }
        Assert(nonS3Rejected, "Non-S3 recording locations must be skipped explicitly.");
        var results = RecordingBatch.PrepareResults(Runner.Source(), new[] { "001", "2", "404" }, false);
        Assert(results.Rows.Count == 3 && Convert.ToString(results.Rows[2]["DownloadStatus"]) == "Not found" && results.Rows[2].IsNull("CallDetailId"), "Missing IDs must remain separate from matched typed identifiers.");
        string sql = RecordingBatch.GenerateSql(results, "NEW'\\CODE");
        Assert(sql.Contains("SET ProgramCode = E'NEW''\\\\CODE'") && sql.Contains("E'1'") && sql.Contains("E'2'") && !sql.Contains("404"), "SQL must escape program values and exclude unmatched IDs.");
        Assert(sql.Contains("RETURNING cd.CallDetailId, cd.ProgramCode") && sql.EndsWith("COMMIT;\r\n"), "Prepared SQL must be a complete reviewable transaction.");
        var duplicate = results.NewRow(); duplicate.ItemArray = results.Rows[0].ItemArray; results.Rows.Add(duplicate);
        Assert(RecordingBatch.GenerateSql(results, "NEW").Contains("-- 2 matched calls."), "Duplicate recording rows must not duplicate update IDs.");
        var empty = Runner.Source(); empty.Rows.Clear();
        Assert(!RecordingBatch.GenerateSql(RecordingBatch.PrepareResults(empty, new[] { "999" }, false), "NEW").Contains("UPDATE dbo"), "No matches must not produce an UPDATE.");
        var settings = new AudioDownloadSettings { Profile = "office profile", Credentials = new AwsSessionCredentials { AccessKey = "SAMPLE_ACCESS", SecretKey = "SAMPLE_SECRET", Token = "SAMPLE_TOKEN" } };
        var info = AwsCliRecordingDownloader.CreateStartInfo(new[] { "s3", "cp", "s3://test-bucket/a file.mp3", @"C:\test folder\file.mp3" }, settings);
        Assert(!info.UseShellExecute && info.CreateNoWindow && !info.Arguments.Contains("SAMPLE_") && !info.Arguments.Contains("--profile"), "Temporary credentials must never enter command arguments or be overridden by a profile.");
        Assert(info.EnvironmentVariables["AWS_SECRET_ACCESS_KEY"] == "SAMPLE_SECRET" && info.EnvironmentVariables["AWS_SESSION_TOKEN"] == "SAMPLE_TOKEN", "Credentials must be scoped to the child process environment.");
        settings.Credentials = null; info = AwsCliRecordingDownloader.CreateStartInfo(new[] { "s3", "cp" }, settings);
        Assert(info.Arguments.Contains("\"office profile\"") && !info.EnvironmentVariables.ContainsKey("AWS_SESSION_TOKEN"), "Explicit profiles must not inherit temporary credential overrides.");
        Assert(AwsCliRecordingDownloader.QuoteArgument("a\"b") == "\"a\\\"b\"", "Windows argument quoting must escape embedded quotes.");
        var credentials = AwsRecordingCredentialsDialog.ParseExport("export AWS_ACCESS_KEY_ID=\"SAMPLE_ACCESS\"\nexport AWS_SECRET_ACCESS_KEY='SAMPLE_SECRET'\n$env:AWS_SESSION_TOKEN=\"SAMPLE_TOKEN\";");
        Assert(credentials.AccessKey == "SAMPLE_ACCESS" && credentials.SecretKey == "SAMPLE_SECRET" && credentials.Token == "SAMPLE_TOKEN", "AWS export parsing must support bash and PowerShell forms.");
        foreach (string extension in new[] { ".wav", ".mp3", ".mp4" }) Assert(MediaPlayback.CreateStartInfo(Path.Combine(root, "recording" + extension), "unused").UseShellExecute, "Standard media must use the Windows association.");
        var vnc = MediaPlayback.CreateStartInfo(Path.Combine(root, "recording file.vnc"), @"C:\Tools\ServerFileEditor.exe");
        Assert(!vnc.UseShellExecute && vnc.Arguments.StartsWith("--open \""), "VNC must open the existing Server File Editor player without elevation.");
        bool executableRejected = false; try { MediaPlayback.CreateStartInfo("unsafe.exe", "unused"); } catch (ArgumentException) { executableRejected = true; }
        Assert(executableRejected, "Playback must not execute arbitrary downloaded file types.");
    }
    private static async Task Downloads(string root)
    {
        var results = RecordingBatch.PrepareResults(Runner.Source(), new[] { "1", "2" }, false);
        var downloader = new Downloader();
        string existing = Path.Combine(root, "1_shared.mp3"); File.WriteAllText(existing, "Keep existing contents");
        await RecordingBatch.DownloadAllAsync(results, root, new AudioDownloadSettings(), downloader, null, CancellationToken.None, true);
        Assert(downloader.Paths.Count == 3 && downloader.Paths.Count(path => path.EndsWith("shared.mp3")) == 1, "Shared audio objects must download only once; optional videos must download too.");
        Assert(File.ReadAllText(existing) == "Keep existing contents", "Downloads must never overwrite an existing local file.");
        Assert(results.Rows.Cast<DataRow>().All(row => File.Exists(Convert.ToString(row["DownloadedTo"])) && File.Exists(Convert.ToString(row["VideoDownloadedTo"]))), "Successful audio and video downloads need playable local paths.");
        Assert(!Directory.GetFiles(root, "*.partial").Any(), "Successful runs must leave no partial downloads.");
        var failed = RecordingBatch.PrepareResults(Runner.Source(), new[] { "1", "2" }, false);
        await RecordingBatch.DownloadAllAsync(failed, root, new AudioDownloadSettings(), new Downloader { Fail = "shared.mp3" }, null, CancellationToken.None);
        Assert(failed.Rows.Cast<DataRow>().All(row => Convert.ToString(row["DownloadStatus"]).StartsWith("Failed:")) && !Directory.GetFiles(root, "*.partial").Any(), "Failed files must be reported and partials removed.");
        using (var canceled = new CancellationTokenSource())
        {
            var cancelResults = RecordingBatch.PrepareResults(Runner.Source(), new[] { "1", "2" }, false);
            bool stopped = false;
            try { await RecordingBatch.DownloadAllAsync(cancelResults, root, new AudioDownloadSettings(), new Downloader { AfterWrite = canceled.Cancel }, null, canceled.Token); }
            catch (OperationCanceledException) { stopped = true; }
            Assert(stopped && !Directory.GetFiles(root, "*.partial").Any(), "Cancellation must stop the batch and remove partial files.");
        }
    }
    private static void Forms(string root)
    {
        var runner = new Runner(); var downloader = new Downloader();
        using (var form = new RecordingBatchForm(runner, downloader))
        {
            Program.Show(form);
            Program.Find<TextBox>(form, "batchValues").Text = "1,2,404";
            Program.Find<TextBox>(form, "batchProgram").Text = "NEW";
            Program.Find<TextBox>(form, "batchDestination").Text = root;
            Program.Find<CheckBox>(form, "batchIncludeVideo").Checked = true;
            Program.Find<CheckBox>(form, "batchAutoDownload").Checked = true;
            var load = form.CollectAsync(); Program.PumpUntil(() => load.IsCompleted); load.GetAwaiter().GetResult();
            Assert(runner.Queries.Count == 1 && runner.Queries[0].Sql.StartsWith("SELECT"), "Batch form must perform lookup only, never execute generated updates.");
            var grid = Program.Find<DataGridView>(form, "recordingResults");
            Assert(grid.Rows.Count == 3 && downloader.Paths.Count == 3, "Batch UI must show missing inputs and download matched media automatically.");
            Assert(grid.Columns["UnmatchedInput"].DisplayIndex == 0 && grid.Columns["DownloadStatus"].DisplayIndex < 4,
                "Missing inputs and download outcomes must be visible without scrolling through long S3 paths.");
            var preview = Program.Find<TextBox>(form, "recordingSql");
            Assert(preview.ReadOnly && preview.Text.Contains("SET ProgramCode = E'NEW'") && !preview.Text.Contains("404"), "SQL preview must contain matched calls only.");
            Program.Find<TextBox>(form, "batchProgram").Text = "NEXT";
            Assert(preview.Text.Contains("SET ProgramCode = E'NEXT'"), "Changing program code must refresh prepared SQL.");
            Program.Find<TextBox>(form, "batchProgram").Text = "";
            Assert(!preview.Text.Contains("UPDATE dbo"), "Empty program input must not leave a stale UPDATE script.");
            Program.Find<TextBox>(form, "batchProgram").Text = "NEXT";
            Program.Layout(form, "recording-batch");
        }
        runner = new Runner { Delay = true }; downloader = new Downloader();
        using (var form = new RecordingBatchForm(runner, downloader))
        {
            Program.Show(form); Program.Find<TextBox>(form, "batchValues").Text = "1";
            Program.Find<TextBox>(form, "batchProgram").Text = "NEW"; Program.Find<TextBox>(form, "batchDestination").Text = root;
            var load = form.CollectAsync(); Program.Find<Button>(form, "cancelRecordings").PerformClick();
            runner.Pending.SetResult(Runner.Source()); Program.PumpUntil(() => load.IsCompleted);
            Assert(downloader.Paths.Count == 0 && Program.Find<TextBox>(form, "recordingSql").TextLength == 0, "Late canceled lookup must not download or generate SQL.");
        }
        using (var form = new AwsRecordingCredentialsDialog()) { Program.Show(form); Program.Layout(form, "recording-credentials"); }
    }
}
