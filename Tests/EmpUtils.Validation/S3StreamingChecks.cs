using System;
using System.Collections.Generic;
using System.Data;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using EmpUtils;

internal static class S3StreamingChecks
{
    private static readonly Uri Signed = new Uri("https://test-bucket.s3.amazonaws.com/recording?X-Amz-Signature=DO_NOT_DISPLAY");
    private static void Assert(bool value, string text) => Program.Assert(value, text);
    private sealed class RangeServer : HttpMessageHandler
    {
        internal byte[] Bytes;
        internal readonly List<Tuple<long, long>> Ranges = new List<Tuple<long, long>>();
        internal bool IgnoreRange, Changed;
        internal HttpStatusCode? Failure;
        internal bool MatchedVersion;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            long start = request.Headers.Range.Ranges.Single().From.Value;
            long end = Math.Min(Bytes.LongLength - 1, request.Headers.Range.Ranges.Single().To.Value);
            Ranges.Add(Tuple.Create(start, end));
            if (request.Headers.IfMatch.Any()) MatchedVersion = true;
            if (Failure.HasValue) return Task.FromResult(new HttpResponseMessage(Failure.Value) { Content = new ByteArrayContent(new byte[0]) });
            var data = new byte[checked((int)(end - start + 1))]; Buffer.BlockCopy(Bytes, (int)start, data, 0, data.Length);
            var response = new HttpResponseMessage(IgnoreRange ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(data) };
            response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start, end, Bytes.LongLength);
            response.Headers.ETag = new EntityTagHeaderValue(Changed ? "\"changed\"" : "\"fixture\"");
            return Task.FromResult(response);
        }
    }
    private sealed class Source : IQueryRunner, IRecordingDownloader, IRecordingStreamingSource
    {
        internal int Queries, Downloads, Presigns;
        public Task<DataTable> ExecuteAsync(QuerySpec query, CancellationToken token)
        {
            Queries++; var result = new DataTable(); result.Columns.Add("CallDetailId", typeof(long)); result.Columns.Add("CurrentProgramCode");
            foreach (string name in new[] { "AudioFile", "AudioFileLocation", "VideoFile", "VideoFileLocation" }) result.Columns.Add(name);
            result.Rows.Add(1L, "OLD", "sample.mp3", "test-bucket/audio/", "sample.vnc", "test-bucket/video/"); return Task.FromResult(result);
        }
        public Task DownloadAsync(string path, string destination, AudioDownloadSettings settings, CancellationToken token)
        { Downloads++; File.WriteAllText(destination, "Synthetic optional download"); return Task.CompletedTask; }
        public Task<Uri> PlaybackUriAsync(string path, AudioDownloadSettings settings, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Presigns++; return Task.FromResult(Signed); }
    }
    private static byte[] VncFixture()
    {
        using (var memory = new MemoryStream())
        using (var writer = new BinaryWriter(memory, Encoding.ASCII))
        {
            Action<byte[]> block = bytes => { writer.Write(bytes.Length); writer.Write(bytes); };
            block(Encoding.ASCII.GetBytes("CALLBARVIDEO 1.2")); writer.Write(2); writer.Write(1);
            block(Encoding.ASCII.GetBytes("17/12/2026 10:00:00:000"));
            writer.Write(0); writer.Write(1);
            block(new byte[] { 0, 0, 0, 0, 0, 2, 0, 1, 0, 0, 0, 0 }); block(new byte[] { 7, 56 });
            block(Encoding.ASCII.GetBytes("17/12/2026 10:00:01:000"));
            writer.Write(0); writer.Write(1);
            block(new byte[] { 0, 1, 0, 0, 0, 1, 0, 1, 0, 0, 0, 1 }); block(new byte[] { 0, 0, 0, 0 });
            writer.Flush(); return memory.ToArray();
        }
    }
    internal static void Run()
    {
        TimeSpan timestamp;
        Assert(S3PlaybackForm.TryPlaybackTime("02:30", out timestamp) && timestamp.TotalSeconds == 150, "Jump accepts minutes and seconds.");
        Assert(S3PlaybackForm.TryPlaybackTime("01:02:30", out timestamp) && timestamp.TotalSeconds == 3750, "Jump accepts hours.");
        foreach (string badTime in new[] { "-1:20", "02:99", "abc", "1:2:3:4" })
            Assert(!S3PlaybackForm.TryPlaybackTime(badTime, out timestamp), "Invalid jump time is rejected.");
        var bytes = Enumerable.Range(0, 1024 * 1024).Select(index => (byte)(index % 251)).ToArray();
        var server = new RangeServer { Bytes = bytes };
        using (var upstream = new HttpClient(server))
        using (var relay = new S3MediaRelay(Signed, ".wav", upstream))
        using (var local = new HttpClient(new HttpClientHandler { UseProxy = false }))
        {
            var request = new HttpRequestMessage(HttpMethod.Get, relay.Address);
            request.Headers.Range = new RangeHeaderValue(10, 39);
            var pending = local.SendAsync(request); Program.PumpUntil(() => pending.IsCompleted);
            using (var response = pending.GetAwaiter().GetResult())
            {
                Assert(response.StatusCode == HttpStatusCode.PartialContent, "Relay must preserve range responses.");
                Assert(response.Content.ReadAsByteArrayAsync().Result.SequenceEqual(bytes.Skip(10).Take(30)), "Relay must stream exact requested bytes.");
            }
            var head = local.SendAsync(new HttpRequestMessage(HttpMethod.Head, relay.Address)); Program.PumpUntil(() => head.IsCompleted);
            using (var response = head.GetAwaiter().GetResult())
                Assert(response.Content.Headers.ContentLength == bytes.Length, "HEAD must report full length using an authorized GET range.");
            Assert(!relay.Address.ToString().Contains("DO_NOT_DISPLAY"), "Native player must not receive AWS credentials.");
        }
        server = new RangeServer { Bytes = bytes };
        using (var client = new HttpClient(server))
        using (var stream = new HttpRangeReadStream(Signed, CancellationToken.None, client, 4096))
        {
            var first = new byte[30]; Assert(stream.Read(first, 0, first.Length) == 30 && first.SequenceEqual(bytes.Take(30)), "S3 range input must return exact bytes.");
            stream.Seek(-20, SeekOrigin.End); var last = new byte[20]; stream.Read(last, 0, last.Length);
            Assert(last.SequenceEqual(bytes.Skip(bytes.Length - 20)), "S3 range input must support seeking without fetching the intervening object.");
            Assert(server.Ranges.Count == 2 && server.Ranges.All(range => range.Item2 - range.Item1 + 1 <= 4096), "Streaming must use bounded ranges rather than whole-object buffering.");
            Assert(server.MatchedVersion, "Subsequent ranges must preserve the object's ETag.");
            Assert(stream.Read(last, 0, 20) == 0 && stream.Length == bytes.Length, "S3 range stream must report EOF and length correctly.");
        }
        server = new RangeServer { Bytes = bytes, IgnoreRange = true };
        using (var client = new HttpClient(server))
        {
            bool rejected = false; try { using (var ignored = new HttpRangeReadStream(Signed, CancellationToken.None, client)) { } } catch (IOException) { rejected = true; }
            Assert(rejected, "A server ignoring Range must be rejected instead of downloading the whole object.");
        }
        server = new RangeServer { Bytes = bytes };
        using (var client = new HttpClient(server))
        using (var stream = new HttpRangeReadStream(Signed, CancellationToken.None, client, 32))
        {
            server.Changed = true; stream.Position = 128;
            bool rejected = false; try { stream.ReadByte(); } catch (IOException) { rejected = true; }
            Assert(rejected, "A changed object must not mix recording versions.");
        }
        foreach (var status in new[] { HttpStatusCode.Forbidden, HttpStatusCode.NotFound })
        using (var client = new HttpClient(new RangeServer { Bytes = bytes, Failure = status }))
        {
            bool rejected = false;
            try { using (var ignored = new HttpRangeReadStream(Signed, CancellationToken.None, client)) { } }
            catch (IOException ex) { rejected = true; Assert(!ex.Message.Contains("DO_NOT_DISPLAY"), "Stream errors must not expose signed URLs."); }
            Assert(rejected, "AWS access failures must stop streaming clearly.");
        }
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel(); bool stopped = false;
            using (var client = new HttpClient(new RangeServer { Bytes = bytes }))
                try { using (var ignored = new HttpRangeReadStream(Signed, canceled.Token, client)) { } } catch (OperationCanceledException) { stopped = true; }
            Assert(stopped, "Canceled playback must not start a range transfer.");
        }
        server = new RangeServer { Bytes = VncFixture() };
        using (var client = new HttpClient(server))
        using (var input = new HttpRangeReadStream(Signed, CancellationToken.None, client, 32))
        using (var reader = new VncStreamReader(input, 1))
        {
            reader.ReadFrame();
            Assert(reader.Width == 2 && reader.Height == 1 && reader.FrameCount == 1 && reader.NextMilliseconds == 1000,
                "VNC streaming must decode the first frame before consuming the full recording.");
            Assert(reader.Pixels[0] == unchecked((int)0xffff0000) && reader.Pixels[1] == unchecked((int)0xff00ff00), "VNC stream must decode recorder colours correctly.");
            reader.ReadFrame();
            Assert(!reader.HasNext && reader.Pixels[1] == reader.Pixels[0], "VNC streaming must decode later CopyRect frames.");
        }
        foreach (string bad in new[] { "http://test-bucket/object", "file:///C:/recording.wav", "not a URL" })
        {
            bool rejected = false; try { AwsCliRecordingDownloader.ValidatePlaybackUri(bad); } catch (InvalidOperationException) { rejected = true; }
            Assert(rejected, "Streaming addresses must use HTTPS.");
        }
        var source = new Source(); string root = Path.Combine(Path.GetTempPath(), "EmpUtils-stream-check-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var form = new RecordingBatchForm(source, source, source))
            {
                Program.Show(form); Program.Find<TextBox>(form, "batchValues").Text = "1";
                Program.Find<TextBox>(form, "batchDestination").Clear();
                Assert(!Program.Find<CheckBox>(form, "batchAutoDownload").Checked, "Saving recordings must be opt-in.");
                var lookup = form.CollectAsync(); Program.PumpUntil(() => lookup.IsCompleted); lookup.GetAwaiter().GetResult();
                Assert(source.Queries == 1 && source.Downloads == 0 && source.Presigns == 0 && !Directory.Exists(root), "Collect must look up metadata without downloading, signing, or requiring a folder/program code.");
                Assert(!Program.Find<TextBox>(form, "recordingSql").Text.Contains("UPDATE dbo"), "Playback-only lookup must not generate an accidental UPDATE.");
                int players = 0;
                form.StreamingPlayerFactory = (name, uri) => { players++; Assert(uri == Signed, "Player must receive the private streaming address in memory."); return new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new System.Drawing.Point(-30000, -30000) }; };
                var audio = form.PlayAsync(false); Program.PumpUntil(() => audio.IsCompleted);
                var video = form.PlayAsync(true); Program.PumpUntil(() => video.IsCompleted);
                Assert(source.Presigns == 2 && source.Downloads == 0 && players == 2, "Play audio/video must stream without invoking downloads.");
                Assert(!Program.Find<Label>(form, "batchStatus").Text.Contains("DO_NOT_DISPLAY"), "Signed streaming URLs must not appear in status text.");
                Program.Find<TextBox>(form, "batchDestination").Text = root;
                var saved = form.DownloadSelectedAsync(); Program.PumpUntil(() => saved.IsCompleted); saved.GetAwaiter().GetResult();
                Assert(source.Downloads == 1 && Directory.GetFiles(root).Length == 1, "Download selected must save only when explicitly requested.");
                Program.Layout(form, "recording-streaming-default");
            }
            foreach (string extension in new[] { ".mp3", ".vnc" })
                using (var player = new S3PlaybackForm("sample" + extension, Signed, false))
                { Program.Show(player); Program.Layout(player, "s3-player-" + extension.Substring(1)); }
            using (var player = new S3PlaybackForm("unavailable.wav", new Uri("https://127.0.0.1:1/unavailable.wav")))
            {
                Program.Show(player);
                var until = DateTime.UtcNow.AddSeconds(2);
                while (DateTime.UtcNow < until) { Application.DoEvents(); Thread.Sleep(10); }
                Assert(!player.IsDisposed, "An unavailable native stream must leave its playback window usable.");
            }
        }
        finally { if (Directory.Exists(root)) { foreach (string file in Directory.GetFiles(root)) File.Delete(file); Directory.Delete(root); } }
    }
}
