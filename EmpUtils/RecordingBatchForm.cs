using System;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace EmpUtils
{
    public sealed class RecordingBatchForm : Form
    {
        private readonly IQueryRunner runner;
        private readonly IRecordingDownloader downloader;
        private CancellationTokenSource request;
        private bool closing;
        private AwsSessionCredentials credentials;
        private DataTable results;
        private readonly CancellationTokenSource profileLifetime = new CancellationTokenSource();
        private bool loadingProfiles;
        private string vncPlayerOverride;
        private readonly IRecordingStreamingSource streamingSource;
        private CancellationTokenSource playbackRequest;
        private Form playbackWindow;
        internal Func<string, Uri, Form> StreamingPlayerFactory { get; set; } = (name, uri) => new S3PlaybackForm(name, uri);
        private readonly ComboBox mode = new ComboBox { Name = "batchLookupMode", DropDownStyle = ComboBoxStyle.DropDownList };
        private readonly TextBox values = new TextBox { Name = "batchValues", MaxLength = 512000, Multiline = true, WordWrap = false, ScrollBars = ScrollBars.Vertical };
        private readonly TextBox program = new TextBox { Name = "batchProgram", MaxLength = 128 };
        private readonly TextBox destination = new TextBox { Name = "batchDestination" };
        private readonly ComboBox profile = new ComboBox { Name = "batchAwsProfile", DropDownStyle = ComboBoxStyle.DropDown,
            AutoCompleteMode = AutoCompleteMode.SuggestAppend, AutoCompleteSource = AutoCompleteSource.ListItems };
        private readonly TextBox region = new TextBox { Name = "batchAwsRegion", Text = "us-east-1", MaxLength = 80 };
        private readonly Button collect = new Button { Name = "collectRecordings", Text = "Collect", AutoSize = true };
        private readonly Button cancel = new Button { Name = "cancelRecordings", Text = "Cancel", Enabled = false };
        private readonly CheckBox autoDownload = new CheckBox { Name = "batchAutoDownload", Text = "Download on collect", AutoSize = true };
        private readonly CheckBox includeVideo = new CheckBox { Name = "batchIncludeVideo", Text = "Include video", AutoSize = true };
        private readonly DataGridView grid = new DataGridView { Name = "recordingResults", Dock = DockStyle.Fill, ReadOnly = true,
            AllowUserToAddRows = false, AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None, RowHeadersVisible = false };
        private readonly TextBox sql = new TextBox { Name = "recordingSql", Dock = DockStyle.Fill, Multiline = true, ReadOnly = true,
            ScrollBars = ScrollBars.Both, WordWrap = false, Font = new Font("Consolas", 9F) };
        private readonly Label status = new Label { Name = "batchStatus", Dock = DockStyle.Fill, AutoEllipsis = true, Text = "Enter lookup values and Collect, then Play directly from S3. Downloads and update SQL are optional." };
        private readonly Label credentialStatus = new Label { Name = "batchCredentialStatus", Text = "Profile/default credential chain", AutoSize = true };
        private readonly TableLayoutPanel fields;
        internal Func<string, ProcessStartInfo> PlayerStartInfo { get; set; }

        public RecordingBatchForm() : this(new QueryRunner(), new AwsCliRecordingDownloader()) { }
        internal RecordingBatchForm(IQueryRunner runner, IRecordingDownloader downloader, IRecordingStreamingSource streamingSource = null)
        {
            this.runner = runner; this.downloader = downloader;
            this.streamingSource = streamingSource ?? downloader as IRecordingStreamingSource ?? new AwsCliRecordingDownloader();
            Text = "Recording batch"; Font = new Font("Segoe UI", 9F); Size = new Size(1250, 850); MinimumSize = new Size(1020, 700);
            AppBranding.Apply(this);
            PlayerStartInfo = file => MediaPlayback.CreateStartInfo(file, vncPlayerOverride ?? FindVncPlayer());
            grid.CellFormatting += (sender, args) =>
            {
                if (args.RowIndex < 0 || GridClipboard.IsHighlighted(grid, args.RowIndex) || !grid.Columns.Contains("DownloadStatus")) return;
                string state = Convert.ToString(grid.Rows[args.RowIndex].Cells["DownloadStatus"].Value);
                string videoState = grid.Columns.Contains("VideoDownloadStatus") ? Convert.ToString(grid.Rows[args.RowIndex].Cells["VideoDownloadStatus"].Value) : "";
                if (state.StartsWith("Failed", StringComparison.Ordinal) || videoState.StartsWith("Failed", StringComparison.Ordinal) || state == "Not found")
                {
                    args.CellStyle.BackColor = LowLightTheme.ErrorBackground; args.CellStyle.SelectionBackColor = LowLightTheme.ErrorSelection;
                    args.CellStyle.SelectionForeColor = LowLightTheme.Text;
                }
            };
            mode.Items.AddRange(new object[] { "CallDetail IDs", "Audio filenames" }); mode.SelectedIndex = 0;
            profile.DropDown += async (sender, args) => await LoadProfilesAsync();
            program.TextChanged += (sender, args) => { if (request == null) GenerateSql(); };
            destination.Text = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "EmpUtils", "Recordings");
            var root = new TableLayoutPanel { Name = "recordingLayout", Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 5, Padding = new Padding(12, 7, 12, 5) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            foreach (int height in new[] { 36, 166, 37 }) root.RowStyles.Add(new RowStyle(SizeType.Absolute, height));
            root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 25));
            root.Controls.Add(new Label { Text = "Recording batch", Font = new Font(Font.FontFamily, 17F, FontStyle.Bold), AutoSize = true, Anchor = AnchorStyles.Left }, 0, 0);
            fields = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8), BackColor = Color.White };
            fields.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            for (int index = 0; index < 3; index++) fields.RowStyles.Add(new RowStyle(SizeType.Percent, 33.333F));
            var lookupRow = Row(170, 0); lookupRow.Controls.Add(Field("Lookup by", mode), 0, 0); lookupRow.Controls.Add(Field("Values (comma-separated, up to 500)", values), 1, 0);
            var fileRow = Row(170, 0, 95); fileRow.Controls.Add(Field("Program code (SQL only)", program), 0, 0); fileRow.Controls.Add(Field("Download folder (optional)", destination), 1, 0);
            var browse = new Button { Name = "browseRecordingFolder", Text = "Browse…", Dock = DockStyle.Bottom, Height = 25, Margin = new Padding(3, 0, 0, 4) };
            browse.Click += (sender, args) => { using (var dialog = new FolderBrowserDialog { SelectedPath = destination.Text }) if (dialog.ShowDialog(this) == DialogResult.OK) destination.Text = dialog.SelectedPath; };
            fileRow.Controls.Add(browse, 2, 0);
            var awsRow = Row(245, 115, 0); awsRow.Controls.Add(Field("AWS profile (blank = default chain)", profile), 0, 0); awsRow.Controls.Add(Field("Region", region), 1, 0);
            var awsActions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0), Padding = new Padding(0, 10, 0, 0) };
            var paste = new Button { Name = "batchUseCredentials", Text = "Temporary credentials…", AutoSize = true }; var clear = new Button { Name = "batchClearCredentials", Text = "Clear credentials", AutoSize = true };
            paste.Click += (sender, args) => { using (var dialog = new AwsRecordingCredentialsDialog()) if (dialog.ShowDialog(this) == DialogResult.OK) { credentials = dialog.Credentials; profile.Enabled = false; credentialStatus.Text = "Temporary credentials • memory only"; } };
            clear.Click += (sender, args) => { ClosePlayback(); credentials = null; profile.Enabled = true; credentialStatus.Text = "Profile/default credential chain"; };
            awsActions.Controls.AddRange(new Control[] { paste, clear, credentialStatus }); awsRow.Controls.Add(awsActions, 2, 0);
            fields.Controls.Add(lookupRow, 0, 0); fields.Controls.Add(fileRow, 0, 1); fields.Controls.Add(awsRow, 0, 2); root.Controls.Add(fields, 0, 1);
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false };
            foreach (Button button in new[] { collect, cancel }) { button.Height = 28; button.Margin = new Padding(0, 3, 6, 0); actions.Controls.Add(button); }
            autoDownload.Margin = new Padding(4, 8, 8, 0); actions.Controls.Add(autoDownload);
            includeVideo.Margin = new Padding(4, 8, 8, 0); actions.Controls.Add(includeVideo);
            var playAudio = new Button { Name = "playBatchAudio", Text = "Play audio", AutoSize = true };
            var playVideo = new Button { Name = "playBatchVideo", Text = "Play video", AutoSize = true };
            var regenerate = new Button { Name = "regenerateRecordingSql", Text = "Refresh SQL", AutoSize = true };
            var downloadSelected = new Button { Name = "downloadSelectedRecording", Text = "Download selected", AutoSize = true };
            downloadSelected.Click += async (sender, args) => await DownloadSelectedAsync();
            playAudio.Click += async (sender, args) => await PlayAsync(false); playVideo.Click += async (sender, args) => await PlayAsync(true);
            regenerate.Click += (sender, args) => GenerateSql();
            actions.Controls.AddRange(new Control[] { playAudio, playVideo, downloadSelected, regenerate }); root.Controls.Add(actions, 0, 2);
            var split = new SplitContainer { Name = "recordingSplit", Dock = DockStyle.Fill, Orientation = Orientation.Horizontal,
                Size = new Size(1000, 500), SplitterDistance = 270, Panel1MinSize = 100, Panel2MinSize = 100, SplitterWidth = 7 };
            split.Panel1.Controls.Add(grid);
            var preview = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 2 };
            preview.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); preview.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));
            preview.RowStyles.Add(new RowStyle(SizeType.Absolute, 36)); preview.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            preview.Controls.Add(new Label { Text = "UPDATE SQL preview — not executed; includes all matched IDs", Dock = DockStyle.Fill, TextAlign = ContentAlignment.MiddleLeft }, 0, 0);
            var sqlActions = new FlowLayoutPanel { AutoSize = true, WrapContents = false, Dock = DockStyle.Fill };
            var copySql = new Button { Name = "copyRecordingSql", Text = "Copy SQL", AutoSize = true }; var saveSql = new Button { Name = "saveRecordingSql", Text = "Save SQL…", AutoSize = true };
            copySql.Click += (sender, args) => { try { if (sql.TextLength > 0) { Clipboard.SetText(sql.Text); status.Text = "SQL copied. No database changes have been executed."; } } catch (System.Runtime.InteropServices.ExternalException) { status.Text = "Clipboard is busy. Try Copy SQL again."; } };
            saveSql.Click += async (sender, args) =>
            {
                if (sql.TextLength == 0) { status.Text = "Collect matching calls and enter a target program code before saving SQL."; return; }
                using (var dialog = new SaveFileDialog { Filter = "SQL script (*.sql)|*.sql", FileName = "qatch-program-update.sql" })
                    if (dialog.ShowDialog(this) == DialogResult.OK)
                        try { string text = sql.Text; string path = dialog.FileName; await Task.Run(() => File.WriteAllText(path, text)); status.Text = "SQL script saved. It has not been executed."; }
                        catch (Exception ex) { status.Text = "Could not save SQL: " + ex.Message; }
            };
            sqlActions.Controls.AddRange(new Control[] { copySql, saveSql }); preview.Controls.Add(sqlActions, 1, 0);
            preview.Controls.Add(sql, 0, 1); preview.SetColumnSpan(sql, 2); split.Panel2.Controls.Add(preview); root.Controls.Add(split, 0, 3);
            root.Controls.Add(status, 0, 4); Controls.Add(root); AcceptButton = collect;
            collect.Click += async (sender, args) => await CollectAsync(); cancel.Click += (sender, args) => { request?.Cancel(); status.Text = "Cancel requested…"; };
            FormClosing += (sender, args) => { if (request != null) { args.Cancel = true; closing = true; request.Cancel(); } };
            FormClosed += (sender, args) => { ClosePlayback(); credentials = null; profileLifetime.Cancel(); profileLifetime.Dispose(); };
        }
        private static TableLayoutPanel Row(params int[] widths)
        {
            var row = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 1, ColumnCount = widths.Length, Margin = new Padding(0) };
            row.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            foreach (int width in widths) row.ColumnStyles.Add(new ColumnStyle(width == 0 ? SizeType.Percent : SizeType.Absolute, width == 0 ? 100 : width));
            return row;
        }
        private static Control Field(string title, Control input)
        {
            var field = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Margin = new Padding(0, 0, 8, 3) };
            field.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100)); field.RowStyles.Add(new RowStyle(SizeType.Absolute, 20)); field.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            field.Controls.Add(new Label { Text = title, AutoSize = true, Margin = new Padding(0) }, 0, 0); input.Dock = DockStyle.Fill; input.Margin = new Padding(0); field.Controls.Add(input, 0, 1); return field;
        }
        private void GenerateSql()
        {
            if (results == null) return;
            try { sql.Text = SqlPreview(results, program.Text); status.Text = "SQL preview refreshed. No database changes have been executed."; }
            catch (ArgumentException ex) { sql.Clear(); status.Text = ex.Message; }
        }
        private async Task LoadProfilesAsync()
        {
            if (loadingProfiles || profile.Items.Count > 0) return;
            loadingProfiles = true;
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(profileLifetime.Token))
            {
                timeout.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var names = await AwsCliRecordingDownloader.ProfilesAsync(timeout.Token);
                    if (IsDisposed) return;
                    string typed = profile.Text; profile.Items.AddRange(names.Cast<object>().ToArray()); profile.Text = typed;
                }
                catch (Exception ex) when (ex is InvalidOperationException || ex is OperationCanceledException)
                { if (!IsDisposed && request == null) status.Text = "Profile list unavailable. Type a profile name, use default credentials, or apply temporary credentials."; }
                finally { loadingProfiles = false; }
            }
        }
        internal async Task CollectAsync()
        {
            if (request != null) return;
            string[] inputs; string code; string folder;
            try
            {
                inputs = RecordingBatch.ParseInputs(values.Text); code = program.Text.Trim();
                if (code.Length > 0) RecordingBatch.ValidateProgram(code);
                folder = autoDownload.Checked ? RequireDownloadFolder() : "";
            }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException) { status.Text = ex.Message; return; }
            var settings = new AudioDownloadSettings { Profile = profile.Text.Trim(), Region = region.Text.Trim(), Credentials = credentials };
            bool filenames = mode.SelectedIndex == 1, video = includeVideo.Checked, download = autoDownload.Checked;
            playbackRequest?.Cancel();
            var watch = Stopwatch.StartNew(); var operation = new CancellationTokenSource(); request = operation;
            collect.Enabled = false; fields.Enabled = false; autoDownload.Enabled = false; includeVideo.Enabled = false; cancel.Enabled = true;
            grid.DataSource = null; results = null; sql.Clear(); status.Text = "Looking up matching recordings in Qatch…";
            try
            {
                var found = await runner.ExecuteAsync(RecordingBatch.BuildQuery(inputs, filenames), operation.Token);
                operation.Token.ThrowIfCancellationRequested();
                results = RecordingBatch.PrepareResults(found, inputs, filenames); grid.DataSource = results;
                grid.AutoResizeColumns(DataGridViewAutoSizeColumnsMode.DisplayedCells);
                int displayIndex = 0;
                foreach (string column in new[] { "UnmatchedInput", "CallDetailId", "AudioFile", "DownloadStatus", "VideoDownloadStatus", "CurrentProgramCode", "AudioFileLocation", "VideoFile", "VideoFileLocation", "DownloadedTo", "VideoDownloadedTo", "S3Path", "VideoS3Path" })
                    if (grid.Columns.Contains(column)) grid.Columns[column].DisplayIndex = displayIndex++;
                foreach (DataGridViewColumn column in grid.Columns) column.Width = Math.Min(350, column.Width);
                sql.Text = SqlPreview(results, code);
                if (download)
                    await RecordingBatch.DownloadAllAsync(results, folder, settings, downloader,
                        new Progress<string>(text => { if (request == operation && !operation.IsCancellationRequested) status.Text = text; }), operation.Token, video);
                else
                    foreach (DataRow row in results.Rows)
                        if (Convert.ToString(row["S3Path"]).Length > 0) row["DownloadStatus"] = "Not downloaded • Play streams S3";
                int downloaded = results.Rows.Cast<DataRow>().Count(row => Convert.ToString(row["DownloadStatus"]).StartsWith("Downloaded", StringComparison.Ordinal));
                int missing = results.Rows.Cast<DataRow>().Count(row => Convert.ToString(row["DownloadStatus"]) == "Not found");
                int videos = results.Rows.Cast<DataRow>().Count(row => Convert.ToString(row["VideoDownloadStatus"]).StartsWith("Downloaded", StringComparison.Ordinal));
                int failures = results.Rows.Cast<DataRow>().Count(row => Convert.ToString(row["DownloadStatus"]).StartsWith("Failed", StringComparison.Ordinal)
                    || Convert.ToString(row["VideoDownloadStatus"]).StartsWith("Failed", StringComparison.Ordinal));
                status.Text = (download ? "Complete" : "Lookup complete • Select a row and Play to stream") + " • Audio saved: " + downloaded + " • Video saved: " + videos + " • Missing inputs: " + missing + " • Failed rows: " + failures
                    + " • " + watch.Elapsed.TotalSeconds.ToString("0.00") + " s. SQL prepared only.";
            }
            catch (OperationCanceledException)
            {
                if (results != null)
                    foreach (DataRow row in results.Rows)
                    foreach (string column in video ? new[] { "DownloadStatus", "VideoDownloadStatus" } : new[] { "DownloadStatus" })
                        if (new[] { "Pending", "Downloading…", "Not requested" }.Contains(Convert.ToString(row[column]))) row[column] = "Canceled before download";
                status.Text = "Canceled • " + watch.Elapsed.TotalSeconds.ToString("0.00") + " s. Completed downloads remain; SQL contains matched IDs only.";
            }
            catch (Exception ex) { status.Text = "Batch failed: " + ex.Message; }
            finally
            {
                request = null; operation.Dispose(); collect.Enabled = true; fields.Enabled = true; profile.Enabled = credentials == null;
                autoDownload.Enabled = true; includeVideo.Enabled = true; cancel.Enabled = false;
                if (closing) Close();
            }
        }
        private static string FindVncPlayer()
        {
            string besideApp = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "ServerFileEditor.exe");
            return File.Exists(besideApp) ? besideApp : @"D:\Codex\ServerFileViewer\artifacts\editor-2.6.2-win-x64\ServerFileEditor.exe";
        }
        private static string SqlPreview(DataTable table, string code) => string.IsNullOrWhiteSpace(code)
            ? "-- Enter a target program code to prepare UPDATE SQL. Playback does not require one."
            : RecordingBatch.GenerateSql(table, code);
        private string RequireDownloadFolder()
        {
            if (string.IsNullOrWhiteSpace(destination.Text)) throw new ArgumentException("Choose a folder when downloading files.");
            return Path.GetFullPath(destination.Text.Trim());
        }
        private AudioDownloadSettings PlaybackSettings()
        {
            if (string.IsNullOrWhiteSpace(region.Text)) throw new ArgumentException("Enter the recording's AWS region.");
            return new AudioDownloadSettings { Profile = profile.Text.Trim(), Region = region.Text.Trim(), Credentials = credentials };
        }
        private void ClosePlayback()
        {
            playbackRequest?.Cancel(); playbackRequest?.Dispose(); playbackRequest = null;
            var previous = playbackWindow; playbackWindow = null;
            if (previous != null && !previous.IsDisposed) previous.Close();
        }
        internal async Task PlayAsync(bool video)
        {
            if (grid.CurrentRow == null) { status.Text = "Select a recording first."; return; }
            string column = video ? "VideoS3Path" : "S3Path";
            string s3Path = grid.Columns.Contains(column) ? Convert.ToString(grid.CurrentRow.Cells[column].Value) : "";
            if (s3Path.Length == 0) { await PlayDownloadedAsync(video); return; }
            string name = Convert.ToString(grid.CurrentRow.Cells[video ? "VideoFile" : "AudioFile"].Value);
            ClosePlayback(); var operation = new CancellationTokenSource(); var token = operation.Token; playbackRequest = operation;
            status.Text = "Opening direct S3 stream…";
            try
            {
                var uri = await streamingSource.PlaybackUriAsync(s3Path, PlaybackSettings(), token);
                token.ThrowIfCancellationRequested();
                if (IsDisposed || playbackRequest != operation) return;
                var player = StreamingPlayerFactory(name, uri); playbackWindow = player; player.Show(this);
                status.Text = "Streaming " + Path.GetFileName(name) + " from S3. No recording file saved.";
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!IsDisposed && playbackRequest == operation) status.Text = "Could not start streaming. Check AWS profile/session, region, S3/KMS access, and supported media format."; }
            finally { if (playbackRequest == operation) playbackRequest = null; operation.Dispose(); }
        }
        internal async Task DownloadSelectedAsync()
        {
            if (request != null) return;
            var view = grid.CurrentRow?.DataBoundItem as DataRowView;
            if (view == null) { status.Text = "Select a recording to download."; return; }
            string folder; AudioDownloadSettings settings;
            try { folder = RequireDownloadFolder(); settings = PlaybackSettings(); }
            catch (Exception ex) when (ex is ArgumentException || ex is NotSupportedException) { status.Text = ex.Message; return; }
            var row = view.Row; var single = results.Clone(); single.ImportRow(row);
            var operation = new CancellationTokenSource(); request = operation;
            bool video = includeVideo.Checked;
            collect.Enabled = false; fields.Enabled = false; autoDownload.Enabled = false; includeVideo.Enabled = false; cancel.Enabled = true;
            try
            {
                await RecordingBatch.DownloadAllAsync(single, folder, settings, downloader,
                    new Progress<string>(text => { if (request == operation && !operation.IsCancellationRequested) status.Text = text; }), operation.Token, video);
                status.Text = "Download operation complete. Check the selected row's audio/video outcomes.";
            }
            catch (OperationCanceledException) { status.Text = "Download canceled. Completed files remain."; }
            catch (Exception ex) { status.Text = "Download failed: " + ex.Message; }
            finally
            {
                foreach (string name in new[] { "DownloadedTo", "VideoDownloadedTo", "DownloadStatus", "VideoDownloadStatus" }) row[name] = single.Rows[0][name];
                request = null; operation.Dispose(); collect.Enabled = true; fields.Enabled = true; profile.Enabled = credentials == null;
                autoDownload.Enabled = true; includeVideo.Enabled = true; cancel.Enabled = false;
                if (closing) Close();
            }
        }
        private async Task PlayDownloadedAsync(bool video)
        {
            if (grid.CurrentRow == null) { status.Text = "Select a downloaded recording first."; return; }
            string column = video ? "VideoDownloadedTo" : "DownloadedTo";
            string file = grid.Columns.Contains(column) ? Convert.ToString(grid.CurrentRow.Cells[column].Value) : "";
            if (file.Length == 0 || !await Task.Run(() => File.Exists(file))) { status.Text = "This file is not downloaded. Enable video downloads and collect again if needed."; return; }
            if (IsDisposed) return;
            try
            {
                var info = PlayerStartInfo(file);
                if (Path.GetExtension(file).Equals(".vnc", StringComparison.OrdinalIgnoreCase) && !File.Exists(info.FileName))
                {
                    using (var dialog = new OpenFileDialog { Filter = "Server File Editor|ServerFileEditor.exe", Title = "Choose the VNC-capable Server File Editor" })
                    { if (dialog.ShowDialog(this) != DialogResult.OK) return; vncPlayerOverride = dialog.FileName; info = MediaPlayback.CreateStartInfo(file, dialog.FileName); }
                }
                Process.Start(info); status.Text = "Opened player for " + Path.GetFileName(file);
            }
            catch (Exception ex) { status.Text = "Could not open player: " + ex.Message; }
        }
    }
    internal static class MediaPlayback
    {
        internal static ProcessStartInfo CreateStartInfo(string path, string vncPlayer)
        {
            string extension = Path.GetExtension(path);
            if (extension.Equals(".vnc", StringComparison.OrdinalIgnoreCase))
                return new ProcessStartInfo(vncPlayer, "--open " + AwsCliRecordingDownloader.QuoteArgument(path)) { UseShellExecute = false };
            if (!new[] { ".wav", ".mp3", ".mp4" }.Contains(extension, StringComparer.OrdinalIgnoreCase))
                throw new ArgumentException("Playback supports WAV, MP3, MP4, and VNC recordings.");
            return new ProcessStartInfo(path) { UseShellExecute = true };
        }
    }
}
