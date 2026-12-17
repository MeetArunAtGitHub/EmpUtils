using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace EmpUtils
{
    internal sealed class AudioDownloadSettings
    {
        internal string Profile = "", Region = "us-east-1";
        internal AwsSessionCredentials Credentials;
    }
    internal sealed class AwsSessionCredentials
    {
        internal string AccessKey, SecretKey, Token;
    }
    internal interface IRecordingDownloader
    {
        Task DownloadAsync(string s3Path, string destination, AudioDownloadSettings settings, CancellationToken token);
    }
    internal interface IRecordingStreamingSource
    {
        Task<Uri> PlaybackUriAsync(string s3Path, AudioDownloadSettings settings, CancellationToken token);
    }
    internal static class RecordingBatch
    {
        internal const int MaximumInputs = 500, MaximumRows = 5000;
        internal static string[] ParseInputs(string text)
        {
            var values = (text ?? "").Split(new[] { ',', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
                .Select(value => value.Trim().Trim('"')).Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).ToArray();
            if (values.Length == 0 || values.Length > MaximumInputs)
                throw new ArgumentException("Enter 1–500 comma-separated CallDetail IDs or audio filenames.");
            if (values.Any(value => value.Length > 1024 || value.Any(char.IsControl)))
                throw new ArgumentException("An input value is too long or contains control characters.");
            return values;
        }
        internal static QuerySpec BuildQuery(string[] inputs, bool filenames)
        {
            if (inputs == null || inputs.Length == 0 || inputs.Length > MaximumInputs) throw new ArgumentException("Invalid lookup input count.");
            var query = new QuerySpec("Qatch", "SELECT cd.CallDetailId, cd.ProgramCode AS CurrentProgramCode, crd.AudioFile, crd.AudioFileLocation, crd.VideoFile, crd.VideoFileLocation " +
                "FROM dbo.call_details cd LEFT JOIN dbo.call_recording_details crd ON crd.calldetailid = cd.calldetailid WHERE ");
            var parameters = inputs.Select((value, index) => query.Add("value" + index, value)).ToArray();
            query.Sql += (filenames ? "crd.AudioFile" : "cd.CallDetailId") + " IN (" + string.Join(",", parameters) +
                ") ORDER BY cd.CallDetailId, crd.AudioFile LIMIT " + (MaximumRows + 1);
            return query;
        }
        private static string NormalizeId(string value)
        {
            Guid guid; long number;
            return Guid.TryParse(value, out guid) ? guid.ToString("D")
                : long.TryParse(value, out number) ? number.ToString(CultureInfo.InvariantCulture) : value.ToLowerInvariant();
        }
        internal static DataTable PrepareResults(DataTable source, string[] inputs, bool filenames)
        {
            if (source.Rows.Count > MaximumRows) throw new ArgumentException("More than 5,000 recording rows matched. Narrow the input list and retry.");
            var table = new DataTable();
            foreach (DataColumn column in source.Columns) table.Columns.Add(column.ColumnName, column.DataType);
            foreach (DataRow row in source.Rows) table.Rows.Add(row.ItemArray);
            foreach (string name in new[] { "VideoFile", "VideoFileLocation" }) if (!table.Columns.Contains(name)) table.Columns.Add(name);
            foreach (string name in new[] { "S3Path", "DownloadedTo", "DownloadStatus", "VideoS3Path", "VideoDownloadedTo", "VideoDownloadStatus" }) table.Columns.Add(name);
            var matched = new HashSet<string>(source.Rows.Cast<DataRow>().Select(row => filenames
                ? Convert.ToString(row["AudioFile"]) : NormalizeId(Convert.ToString(row["CallDetailId"]))), StringComparer.Ordinal);
            foreach (DataRow row in table.Rows)
            {
                try { row["S3Path"] = ResolveS3Path(Convert.ToString(row["AudioFileLocation"]), Convert.ToString(row["AudioFile"])); row["DownloadStatus"] = "Pending"; }
                catch (ArgumentException ex) { row["DownloadStatus"] = "Skipped: " + ex.Message; }
                try { row["VideoS3Path"] = ResolveS3Path(Convert.ToString(row["VideoFileLocation"]), Convert.ToString(row["VideoFile"])); row["VideoDownloadStatus"] = "Not requested"; }
                catch (ArgumentException) { row["VideoDownloadStatus"] = "No S3 video available"; }
            }
            foreach (string input in inputs.Where(value => !matched.Contains(filenames ? value : NormalizeId(value))))
            {
                var missing = table.NewRow();
                // Keep database identifier types intact; unmatched input belongs in its own text column.
                if (!table.Columns.Contains("UnmatchedInput")) table.Columns.Add("UnmatchedInput");
                missing["UnmatchedInput"] = input; missing["DownloadStatus"] = "Not found"; table.Rows.Add(missing);
            }
            return table;
        }
        internal static string ResolveS3Path(string location, string audioFile)
        {
            string file = (audioFile ?? "").Trim();
            if (file.Length == 0) throw new ArgumentException("No audio filename.");
            string value = (location ?? "").Trim();
            if (value.StartsWith("s3://", StringComparison.OrdinalIgnoreCase)) value = value.Substring(5);
            if (value.Contains("://") || value.StartsWith("\\") || value.Any(char.IsControl))
                throw new ArgumentException("Location must be an S3 bucket/folder or s3:// path.");
            int slash = value.IndexOf('/');
            string bucket = slash < 0 ? value : value.Substring(0, slash);
            string key = slash < 0 ? "" : value.Substring(slash + 1);
            if (!Regex.IsMatch(bucket, @"^[a-z0-9][a-z0-9.-]{1,61}[a-z0-9]$")) throw new ArgumentException("No valid S3 bucket in location.");
            if (!key.EndsWith("/" + file, StringComparison.Ordinal) && key != file)
                key = key.TrimEnd('/') + "/" + file;
            key = key.TrimStart('/');
            if (key.Any(char.IsControl) || key.Contains('\\')) throw new ArgumentException("Invalid S3 object key.");
            return "s3://" + bucket + "/" + key;
        }
        internal static string ValidateProgram(string program)
        {
            string value = (program ?? "").Trim();
            if (value.Length == 0 || value.Length > 128 || value.Any(char.IsControl))
                throw new ArgumentException("Enter a target program code (1–128 characters, one line).");
            return value;
        }
        private static string Literal(string value) => "E'" + value.Replace("\\", "\\\\").Replace("'", "''") + "'";
        internal static string GenerateSql(DataTable results, string program)
        {
            program = ValidateProgram(program);
            var ids = results.Rows.Cast<DataRow>().Where(row => !row.IsNull("CallDetailId"))
                .Select(row => Convert.ToString(row["CallDetailId"])).Where(value => value.Length > 0).Distinct().ToArray();
            if (ids.Length == 0) return "-- No matching CallDetail IDs. No UPDATE generated.";
            return "-- Prepared only; EmpUtils has NOT executed this SQL.\r\n" +
                "-- " + ids.Length + " matched calls. Includes matched calls even if their download failed/skipped.\r\n" +
                "-- Review download results and run against the writable Qatch endpoint.\r\nBEGIN;\r\n" +
                "UPDATE dbo.call_details AS cd\r\nSET ProgramCode = " + Literal(program) + "\r\nWHERE cd.CallDetailId IN (\r\n    " +
                string.Join(",\r\n    ", ids.Select(Literal)) + ")\r\nRETURNING cd.CallDetailId, cd.ProgramCode;\r\nCOMMIT;\r\n";
        }
        internal static async Task DownloadAllAsync(DataTable results, string folder, AudioDownloadSettings settings,
            IRecordingDownloader downloader, IProgress<string> progress, CancellationToken token, bool includeVideo = false)
        {
            var completed = new Dictionary<string, string>(StringComparer.Ordinal);
            int index = 0;
            foreach (string media in includeVideo ? new[] { "Audio", "Video" } : new[] { "Audio" })
            foreach (DataRow row in results.Rows)
            {
                token.ThrowIfCancellationRequested(); index++;
                string pathColumn = media == "Audio" ? "S3Path" : "VideoS3Path";
                string destinationColumn = media == "Audio" ? "DownloadedTo" : "VideoDownloadedTo";
                string statusColumn = media == "Audio" ? "DownloadStatus" : "VideoDownloadStatus";
                string s3 = Convert.ToString(row[pathColumn]);
                if (s3.Length == 0) continue;
                string existing;
                if (completed.TryGetValue(s3, out existing)) { row[destinationColumn] = existing; row[statusColumn] = "Downloaded (shared object)"; continue; }
                row[statusColumn] = "Downloading…"; progress?.Report("Downloading " + index + "/" + results.Rows.Count * (includeVideo ? 2 : 1));
                string temporary = null;
                try
                {
                    string id = Convert.ToString(row["CallDetailId"]);
                    string name = id + "_" + Convert.ToString(row[media + "File"]).Replace('\\', '/').Split('/').Last();
                    name = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) || char.IsControl(c) ? '_' : c).ToArray());
                    if (name.Length > 160) name = name.Substring(0, 140) + Path.GetExtension(name).Substring(0, Math.Min(16, Path.GetExtension(name).Length));
                    string destination = await Task.Run(() =>
                    {
                        Directory.CreateDirectory(folder);
                        string candidate = Path.Combine(folder, name);
                        if (File.Exists(candidate)) candidate = Path.Combine(folder, Guid.NewGuid().ToString("N") + "_" + name);
                        return candidate;
                    }, token);
                    temporary = Path.Combine(folder, ".emputils-" + Guid.NewGuid().ToString("N") + ".partial");
                    await downloader.DownloadAsync(s3, temporary, settings, token);
                    token.ThrowIfCancellationRequested();
                    await Task.Run(() => File.Move(temporary, destination), token);
                    completed[s3] = destination; row[destinationColumn] = destination; row[statusColumn] = "Downloaded";
                }
                catch (OperationCanceledException) { row[statusColumn] = "Canceled"; throw; }
                catch (Exception ex) { row[statusColumn] = "Failed: " + ex.Message; }
                finally
                {
                    if (temporary != null) await Task.Run(() => { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } });
                }
            }
        }
    }
}
