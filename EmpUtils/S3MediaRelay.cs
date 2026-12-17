using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EmpUtils
{
    // .NET Framework WPF crashes opening HTTPS outside ClickOnce. Keep S3 HTTPS,
    // and expose only this recording to the native player over a private loopback URL.
    internal sealed class S3MediaRelay : IDisposable
    {
        private readonly Uri source;
        private readonly HttpClient http;
        private readonly bool ownsHttp;
        private readonly TcpListener listener = new TcpListener(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        private readonly string path;
        private int active, disposed;
        internal Uri Address { get; }
        internal S3MediaRelay(Uri source, string extension, HttpClient client = null)
        {
            if (source == null || source.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("HTTPS source required.");
            this.source = source; ownsHttp = client == null;
            http = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
            path = "/" + Guid.NewGuid().ToString("N") + (extension == ".wav" || extension == ".mp3" || extension == ".mp4" ? extension : ".media");
            listener.Start(8);
            Address = new Uri("http://127.0.0.1:" + ((IPEndPoint)listener.LocalEndpoint).Port + path);
            _ = AcceptAsync();
        }
        private async Task AcceptAsync()
        {
            try
            {
                while (!lifetime.IsCancellationRequested)
                {
                    var client = await listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    if (Interlocked.Increment(ref active) > 4) { Interlocked.Decrement(ref active); client.Dispose(); continue; }
                    _ = ServeAsync(client);
                }
            }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }
        private static async Task HeaderAsync(Stream stream, string status, string headers, CancellationToken token)
        {
            byte[] bytes = Encoding.ASCII.GetBytes("HTTP/1.1 " + status + "\r\nConnection: close\r\nCache-Control: no-store\r\n" + headers + "\r\n");
            await stream.WriteAsync(bytes, 0, bytes.Length, token).ConfigureAwait(false);
        }
        private async Task ServeAsync(TcpClient client)
        {
            using (client)
            using (var cancellation = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token))
            {
                cancellation.CancelAfter(TimeSpan.FromMinutes(5));
                var token = cancellation.Token;
                using (token.Register(() => client.Close()))
                {
                    bool started = false;
                    try
                    {
                        var stream = client.GetStream();
                        var buffer = new byte[16384]; int count = 0;
                        // Bound request headers and do not buffer any recording body.
                        while (count < buffer.Length)
                        {
                            int size = await stream.ReadAsync(buffer, count, 1, token).ConfigureAwait(false);
                            if (size == 0) return;
                            count += size;
                            if (count >= 4 && buffer[count - 4] == 13 && buffer[count - 3] == 10 && buffer[count - 2] == 13 && buffer[count - 1] == 10) break;
                        }
                        var lines = Encoding.ASCII.GetString(buffer, 0, count).Split(new[] { "\r\n" }, StringSplitOptions.None);
                        var first = lines[0].Split(' ');
                        if (count == buffer.Length || first.Length != 3 || first[1] != path || (first[0] != "GET" && first[0] != "HEAD"))
                        { await HeaderAsync(stream, "404 Not Found", "Content-Length: 0\r\n", token).ConfigureAwait(false); return; }
                        // Presigned addresses authorize GET, not HEAD. Probe one byte for HEAD.
                        bool head = first[0] == "HEAD";
                        using (var request = new HttpRequestMessage(HttpMethod.Get, source))
                        {
                            if (head) request.Headers.Range = new RangeHeaderValue(0, 0);
                            foreach (string line in lines)
                            {
                                if (!line.StartsWith("Range:", StringComparison.OrdinalIgnoreCase)) continue;
                                RangeHeaderValue range;
                                if (!RangeHeaderValue.TryParse(line.Substring(6).Trim(), out range) || range.Unit != "bytes" || range.Ranges.Count != 1)
                                { await HeaderAsync(stream, "400 Bad Request", "Content-Length: 0\r\n", token).ConfigureAwait(false); return; }
                                if (!head) request.Headers.Range = range;
                            }
                            using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false))
                            {
                                if (!response.IsSuccessStatusCode)
                                {
                                    int code = (int)response.StatusCode;
                                    await HeaderAsync(stream, code + " Playback unavailable", "Content-Length: 0\r\n", token).ConfigureAwait(false); return;
                                }
                                var headers = new StringBuilder();
                                headers.Append("Content-Type: ").Append(response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream").Append("\r\n");
                                var length = head ? response.Content.Headers.ContentRange?.Length ?? response.Content.Headers.ContentLength : response.Content.Headers.ContentLength;
                                if (length.HasValue) headers.Append("Content-Length: ").Append(length.Value).Append("\r\n");
                                if (!head && response.Content.Headers.ContentRange != null) headers.Append("Content-Range: ").Append(response.Content.Headers.ContentRange).Append("\r\n");
                                headers.Append("Accept-Ranges: bytes\r\n");
                                await HeaderAsync(stream, (head ? "200" : ((int)response.StatusCode).ToString()) + " OK", headers.ToString(), token).ConfigureAwait(false);
                                started = true;
                                if (first[0] == "HEAD") return;
                                using (var body = await response.Content.ReadAsStreamAsync().ConfigureAwait(false))
                                {
                                    buffer = new byte[65536]; int read;
                                    while ((read = await body.ReadAsync(buffer, 0, buffer.Length, token).ConfigureAwait(false)) != 0)
                                        await stream.WriteAsync(buffer, 0, read, token).ConfigureAwait(false);
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException || ex is HttpRequestException || ex is OperationCanceledException || ex is ObjectDisposedException || ex is SocketException)
                    {
                        if (!started && !token.IsCancellationRequested)
                            try { await HeaderAsync(client.GetStream(), "502 Playback unavailable", "Content-Length: 0\r\n", token).ConfigureAwait(false); }
                            catch (Exception) { /* The player may already have disconnected. */ }
                    }
                    finally { Interlocked.Decrement(ref active); }
                }
            }
        }
        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0) return;
            lifetime.Cancel(); listener.Stop(); if (ownsHttp) http.Dispose();
            // Keep cancellation source alive until any in-flight connection observes cancellation.
        }
    }
}
