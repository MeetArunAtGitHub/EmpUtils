using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;

namespace EmpUtils
{
    // Seekable S3 input with one bounded in-memory range, never a recording file.
    internal sealed class HttpRangeReadStream : Stream
    {
        private readonly Uri uri;
        private readonly HttpClient client;
        private readonly bool ownsClient;
        private readonly CancellationToken token;
        private readonly int blockSize;
        private byte[] block = new byte[0];
        private long blockStart = -1, position, length = -1;
        private string etag;
        private bool disposed;
        internal HttpRangeReadStream(Uri uri, CancellationToken token, HttpClient client = null, int blockSize = 262144)
        {
            if (uri == null || uri.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("HTTPS is required for recording streams.");
            if (blockSize < 16 || blockSize > 1048576) throw new ArgumentOutOfRangeException(nameof(blockSize));
            this.uri = uri; this.token = token; this.blockSize = blockSize;
            ownsClient = client == null;
            this.client = client ?? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, AutomaticDecompression = DecompressionMethods.None })
            { Timeout = TimeSpan.FromSeconds(45) };
            try { Fetch(0); } catch { if (ownsClient) this.client.Dispose(); throw; }
        }
        private void Fetch(long start)
        {
            token.ThrowIfCancellationRequested();
            long last = length < 0 ? start + blockSize - 1 : Math.Min(length - 1, start + blockSize - 1);
            using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
            {
                request.Headers.Range = new RangeHeaderValue(start, last);
                request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
                if (etag != null) request.Headers.TryAddWithoutValidation("If-Match", etag);
                using (var response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false).GetAwaiter().GetResult())
                {
                    if (response.StatusCode != HttpStatusCode.PartialContent)
                        throw new IOException("Recording range request failed (HTTP " + (int)response.StatusCode + "). Check session, S3/KMS access, region, and byte-range support.");
                    var range = response.Content.Headers.ContentRange;
                    if (range == null || range.Unit != "bytes" || range.From != start || !range.To.HasValue || !range.Length.HasValue
                        || range.Length <= 0 || range.To < start || range.To > last || range.To >= range.Length)
                        throw new IOException("The server returned an invalid recording range.");
                    string nextTag = response.Headers.ETag?.Tag;
                    if (length >= 0 && (range.Length.Value != length || (etag != null && nextTag != etag)))
                        throw new IOException("The recording changed during playback. Reopen the stream.");
                    length = range.Length.Value; etag = nextTag;
                    int expected = checked((int)(range.To.Value - start + 1));
                    var bytes = new byte[expected];
                    using (var input = response.Content.ReadAsStreamAsync().ConfigureAwait(false).GetAwaiter().GetResult())
                    {
                        int count = 0;
                        while (count < bytes.Length)
                        {
                            int read = input.ReadAsync(bytes, count, bytes.Length - count, token).ConfigureAwait(false).GetAwaiter().GetResult();
                            if (read == 0) throw new EndOfStreamException("Incomplete recording range.");
                            count += read;
                        }
                    }
                    block = bytes; blockStart = start;
                }
            }
        }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (disposed) throw new ObjectDisposedException(nameof(HttpRangeReadStream));
            if (buffer == null) throw new ArgumentNullException(nameof(buffer));
            if (offset < 0 || count < 0 || offset > buffer.Length - count) throw new ArgumentOutOfRangeException();
            int total = 0;
            while (count > 0 && position < length)
            {
                token.ThrowIfCancellationRequested();
                if (position < blockStart || position >= blockStart + block.Length) Fetch(position);
                int copy = (int)Math.Min(count, blockStart + block.Length - position);
                Buffer.BlockCopy(block, (int)(position - blockStart), buffer, offset, copy);
                position += copy; offset += copy; count -= copy; total += copy;
            }
            return total;
        }
        public override long Seek(long offset, SeekOrigin origin)
        {
            if (disposed) throw new ObjectDisposedException(nameof(HttpRangeReadStream));
            long next = checked((origin == SeekOrigin.Begin ? 0 : origin == SeekOrigin.Current ? position : length) + offset);
            if (next < 0 || next > length) throw new IOException("Invalid recording position.");
            return position = next;
        }
        public override long Length => length;
        public override long Position { get => position; set => Seek(value, SeekOrigin.Begin); }
        public override bool CanRead => !disposed;
        public override bool CanSeek => !disposed;
        public override bool CanWrite => false;
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        protected override void Dispose(bool disposing)
        {
            disposed = true; block = new byte[0];
            if (disposing && ownsClient) client.Dispose();
            base.Dispose(disposing);
        }
    }
}
