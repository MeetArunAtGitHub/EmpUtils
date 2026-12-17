using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Windows.Forms.Integration;
using WpfMedia = System.Windows.Controls.MediaElement;

namespace EmpUtils
{
    internal sealed class S3PlaybackForm : Form
    {
        private readonly Uri source;
        private readonly bool vnc;
        private readonly WpfMedia media;
        private readonly ElementHost host;
        private readonly PictureBox screen;
        private readonly Label message = new Label { Name = "playbackStatus", Dock = DockStyle.Fill, AutoEllipsis = true };
        private S3MediaRelay relay;
        internal bool PlaybackFailed { get; private set; }
        private readonly Label position = new Label { AutoSize = true, Margin = new Padding(8, 8, 0, 0) };
        private readonly TrackBar seek = new TrackBar { Width = 230, Height = 30, Minimum = 0, Maximum = 1000, TickStyle = TickStyle.None, Enabled = false };
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer { Interval = 80 };
        private readonly Stopwatch clock = new Stopwatch();
        private readonly object gate = new object();
        private readonly ComboBox colours = new ComboBox { Width = 110, DropDownStyle = ComboBoxStyle.DropDownList };
        private CancellationTokenSource opening;
        private VncStreamReader reader;
        private long generation;
        private bool ticking;
        private Snapshot pausedFrame;
        private bool dragging;
        private double vncOffset, knownVncEnd;
        private readonly TextBox jump = new TextBox { Name = "playbackTime", Width = 85, Text = "00:00", AccessibleName = "Jump to time, hours minutes seconds" };
        private sealed class Snapshot
        {
            internal int Width, Height, Number; internal int[] Pixels; internal bool Complete;
        }
        internal S3PlaybackForm(string filename, Uri source, bool autoStart = true)
        {
            if (source == null || source.Scheme != Uri.UriSchemeHttps) throw new ArgumentException("A private HTTPS playback address is required.");
            string extension = Path.GetExtension(filename);
            vnc = extension.Equals(".vnc", StringComparison.OrdinalIgnoreCase);
            if (!vnc && !extension.Equals(".wav", StringComparison.OrdinalIgnoreCase) && !extension.Equals(".mp3", StringComparison.OrdinalIgnoreCase)
                && !extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("Streaming supports WAV, MP3, MP4, and VNC.");
            this.source = source;
            Text = "S3 playback — " + Path.GetFileName(filename); Size = new Size(1000, 670); MinimumSize = new Size(820, 480);
            Font = new Font("Segoe UI", 9F); AppBranding.Apply(this, false);
            var root = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(8) };
            root.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            root.RowStyles.Add(new RowStyle(SizeType.Absolute, 28)); root.RowStyles.Add(new RowStyle(SizeType.Percent, 100)); root.RowStyles.Add(new RowStyle(SizeType.Absolute, 78));
            message.Text = "Direct S3 playback • no recording file is saved. A valid AWS session and Windows codecs are required.";
            root.Controls.Add(message, 0, 0);
            if (vnc)
            {
                screen = new PictureBox { Dock = DockStyle.Fill, BackColor = Color.Black, SizeMode = PictureBoxSizeMode.Zoom };
                root.Controls.Add(screen, 0, 1);
            }
            else
            {
                media = new WpfMedia { LoadedBehavior = System.Windows.Controls.MediaState.Manual,
                    UnloadedBehavior = System.Windows.Controls.MediaState.Manual, Volume = 0.8, Stretch = System.Windows.Media.Stretch.Uniform };
                host = new ElementHost { Dock = DockStyle.Fill, Child = media, BackColor = Color.Black }; root.Controls.Add(host, 0, 1);
                media.MediaOpened += (sender, args) => { seek.Enabled = media.NaturalDuration.HasTimeSpan; message.Text = "Streaming from S3 • no saved recording. Replay obtains a fresh address if the session expires."; };
                media.MediaFailed += (sender, args) => PlaybackError(args.ErrorException);
                media.MediaEnded += (sender, args) => message.Text = "Playback complete. Play restarts the recording.";
                media.BufferingStarted += (sender, args) => message.Text = "Buffering from S3…";
                media.BufferingEnded += (sender, args) => message.Text = "Streaming from S3 • no saved recording.";
            }
            var actions = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = false, Margin = new Padding(0) };
            var play = new Button { Name = "playMedia", Text = "Play", Width = 65 }; var pause = new Button { Name = "pauseMedia", Text = "Pause", Width = 65 }; var stop = new Button { Name = "stopMedia", Text = "Stop", Width = 65 };
            play.Click += async (sender, args) => await PlayAsync();
            pause.Click += (sender, args) => NativeAction(() => { if (vnc) clock.Stop(); else media.Pause(); message.Text = "Paused"; });
            stop.Click += (sender, args) => NativeAction(() => { if (vnc) StopVnc(); else media.Stop(); message.Text = "Stopped. Play restarts from the beginning."; });
            seek.Name = "playbackSeek"; seek.AccessibleName = "Playback position"; seek.SmallChange = 5; seek.LargeChange = 50;
            seek.MouseDown += (sender, args) => dragging = true;
            seek.MouseUp += async (sender, args) => { dragging = false; await SeekAsync(); };
            seek.KeyUp += async (sender, args) => await SeekAsync();
            var go = new Button { Name = "jumpPlayback", Text = "Go", Width = 45 };
            go.Click += async (sender, args) => await JumpAsync();
            jump.KeyDown += async (sender, args) => { if (args.KeyCode == Keys.Enter) { args.SuppressKeyPress = true; await JumpAsync(); } };
            actions.Controls.AddRange(new Control[] { play, pause, stop, new Label { Text = "Time", AutoSize = true, Margin = new Padding(8, 6, 0, 0) }, jump, go, position });
            colours.Items.AddRange(new object[] { "8-bit VNC", "16-bit VNC" }); colours.SelectedIndex = 0; colours.Visible = vnc;
            colours.SelectedIndexChanged += async (sender, args) => { if (vnc) await OpenVncAsync(clock.IsRunning); };
            actions.Controls.Add(colours);
            var transport = new TableLayoutPanel { Dock = DockStyle.Fill, RowCount = 2, ColumnCount = 1, Margin = new Padding(0) };
            transport.RowStyles.Add(new RowStyle(SizeType.Absolute, 34)); transport.RowStyles.Add(new RowStyle(SizeType.Absolute, 40));
            seek.Dock = DockStyle.Fill; transport.Controls.Add(seek, 0, 0); transport.Controls.Add(actions, 0, 1);
            root.Controls.Add(transport, 0, 2); Controls.Add(root);
            timer.Tick += Tick;
            Shown += async (sender, args) => { if (autoStart) { timer.Start(); await PlayAsync(); } };
            FormClosed += (sender, args) =>
            {
                timer.Stop(); timer.Dispose(); StopVnc();
                if (media != null) { try { media.Close(); media.Source = null; } catch (Exception) { } }
                relay?.Dispose(); relay = null;
                if (screen != null) { var image = screen.Image; screen.Image = null; image?.Dispose(); }
                host?.Dispose();
            };
        }
        private async Task SeekAsync()
        {
            if (vnc) await OpenVncAsync(clock.IsRunning, knownVncEnd * seek.Value / 1000.0);
            else NativeAction(() => { if (media.NaturalDuration.HasTimeSpan)
                media.Position = TimeSpan.FromMilliseconds(media.NaturalDuration.TimeSpan.TotalMilliseconds * seek.Value / 1000.0); });
        }
        internal static bool TryPlaybackTime(string text, out TimeSpan value)
        {
            value = TimeSpan.Zero;
            var pieces = text.Trim().Split(':'); int h = 0, m, s;
            if (pieces.Length != 2 && pieces.Length != 3) return false;
            if (pieces.Length == 3 && (!int.TryParse(pieces[0], out h) || h < 0 || h > 999)) return false;
            if (!int.TryParse(pieces[pieces.Length - 2], out m) || !int.TryParse(pieces[pieces.Length - 1], out s)
                || m < 0 || m > 59 || s < 0 || s > 59) return false;
            value = new TimeSpan(h, m, s); return true;
        }
        private async Task JumpAsync()
        {
            TimeSpan target;
            if (!TryPlaybackTime(jump.Text, out target)) { message.Text = "Enter mm:ss or hh:mm:ss, for example 02:30 or 01:02:30."; return; }
            if (vnc) await OpenVncAsync(clock.IsRunning, target.TotalMilliseconds);
            else NativeAction(() => {
                if (!media.NaturalDuration.HasTimeSpan) { message.Text = "Wait for the recording to open before seeking."; return; }
                media.Position = target > media.NaturalDuration.TimeSpan ? media.NaturalDuration.TimeSpan : target;
            });
        }
        private void NativeAction(Action action)
        {
            if (IsDisposed || Disposing) return;
            try { action(); } catch (Exception ex) { PlaybackError(ex); }
        }
        private void PlaybackError(Exception error)
        {
            if (IsDisposed || Disposing) return;
            PlaybackFailed = true; timer.Stop(); seek.Enabled = false;
            // Never display exception messages: native errors can include the signed URL.
            message.Text = "Playback failed (" + (error == null ? "media error" : "0x" + error.HResult.ToString("X8"))
                + "). Check AWS session, S3/KMS access and Windows codecs. Close and reopen Play to retry.";
        }
        private async Task PlayAsync()
        {
            timer.Start();
            if (!vnc)
            {
                NativeAction(() =>
                {
                    if (relay == null) relay = new S3MediaRelay(source, Path.GetExtension(Text).ToLowerInvariant());
                    if (media.Source == null) media.Source = relay.Address;
                    PlaybackFailed = false; message.Text = "Opening S3 stream…"; media.Play();
                });
                return;
            }
            if (reader == null || !reader.HasNext) { await OpenVncAsync(true); return; }
            if (pausedFrame != null) { ShowFrame(pausedFrame); pausedFrame = null; }
            clock.Start(); message.Text = "Streaming VNC from S3 • bounded memory ranges; no local recording.";
        }
        private void StopVnc()
        {
            generation++; opening?.Cancel(); opening?.Dispose(); opening = null; clock.Reset(); vncOffset = 0; pausedFrame = null;
            var previous = reader; reader = null;
            if (previous != null) _ = Task.Run(() => { lock (gate) previous.Dispose(); });
        }
        private async Task OpenVncAsync(bool play, double target = 0)
        {
            StopVnc(); long version = generation; var cancellation = new CancellationTokenSource(); opening = cancellation;
            int pixelBytes = colours.SelectedIndex == 1 ? 2 : 1;
            message.Text = target > 0 ? "Seeking VNC… earlier frames must be read to reconstruct the screen. Stop cancels." : "Opening VNC stream…";
            VncStreamReader pending = null;
            try
            {
                pending = await Task.Run(() =>
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    var stream = new HttpRangeReadStream(source, cancellation.Token);
                    VncStreamReader result = null;
                    try { result = new VncStreamReader(stream, pixelBytes); result.ReadFrame(cancellation.Token);
                        while (result.HasNext && result.NextMilliseconds <= target) result.ReadFrame(cancellation.Token);
                        return result; }
                    catch { if (result != null) result.Dispose(); else stream.Dispose(); throw; }
                }, cancellation.Token);
                if (IsDisposed || version != generation) return;
                reader = pending; pending = null; vncOffset = reader.HasNext ? target : reader.CurrentMilliseconds; knownVncEnd = Math.Max(knownVncEnd, vncOffset);
                ShowFrame(CaptureFrame(reader)); seek.Enabled = knownVncEnd > 0;
                if (play && reader.HasNext) clock.Start();
                message.Text = !reader.HasNext ? "VNC playback complete. Play restarts the stream."
                    : play ? "Streaming VNC from S3 • Pause keeps the current frame." : "Ready. Play starts the VNC stream.";
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!IsDisposed && version == generation) message.Text = "Could not open VNC stream. Check AWS session, S3/KMS access, region, and recorder colour/format."; }
            finally { if (pending != null) { var abandoned = pending; _ = Task.Run(() => abandoned.Dispose()); } }
        }
        private static Snapshot CaptureFrame(VncStreamReader value) => new Snapshot { Width = value.Width, Height = value.Height,
            Pixels = (int[])value.Pixels.Clone(), Number = value.FrameCount, Complete = !value.HasNext };
        private void ShowFrame(Snapshot frame)
        {
            var image = new Bitmap(frame.Width, frame.Height, PixelFormat.Format32bppArgb);
            var data = image.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
            try { Marshal.Copy(frame.Pixels, 0, data.Scan0, frame.Pixels.Length); } finally { image.UnlockBits(data); }
            var previous = screen.Image; screen.Image = image; previous?.Dispose();
            double elapsed = clock.Elapsed.TotalMilliseconds + vncOffset;
            knownVncEnd = Math.Max(knownVncEnd, elapsed); seek.Enabled = knownVncEnd > 0;
            if (!dragging && knownVncEnd > 0) seek.Value = Math.Max(0, Math.Min(1000, (int)(1000 * elapsed / knownVncEnd)));
            seek.AccessibleDescription = "VNC timeline covers explored time. Use the Time field and Go to seek beyond it.";
            position.Text = TimeSpan.FromMilliseconds(elapsed).ToString(@"hh\:mm\:ss") + " • frame " + frame.Number;
            if (frame.Complete) { clock.Stop(); message.Text = "VNC playback complete. Play restarts the stream."; }
        }
        private async void Tick(object sender, EventArgs args)
        {
            if (!vnc)
            {
                NativeAction(() => { if (media.NaturalDuration.HasTimeSpan && media.NaturalDuration.TimeSpan.TotalMilliseconds > 0)
                {
                    if (!dragging && !seek.Focused) seek.Value = Math.Max(0, Math.Min(1000, (int)(1000 * media.Position.TotalMilliseconds / media.NaturalDuration.TimeSpan.TotalMilliseconds)));
                    position.Text = media.Position.ToString(@"hh\:mm\:ss") + " / " + media.NaturalDuration.TimeSpan.ToString(@"hh\:mm\:ss");
                } });
                return;
            }
            if (ticking || reader == null || !clock.IsRunning) return;
            ticking = true; long version = generation; var current = reader; var token = opening.Token; double due = clock.Elapsed.TotalMilliseconds + vncOffset;
            try
            {
                var frame = await Task.Run(() =>
                {
                    lock (gate)
                    {
                        token.ThrowIfCancellationRequested(); int count = 0;
                        while (current.HasNext && current.NextMilliseconds <= due && count++ < 4) current.ReadFrame(token);
                        return count > 0 ? CaptureFrame(current) : null;
                    }
                }, token);
                if (IsDisposed || version != generation || frame == null) return;
                if (clock.IsRunning) ShowFrame(frame); else pausedFrame = frame;
            }
            catch (OperationCanceledException) { }
            catch (Exception) { if (!IsDisposed && version == generation) { clock.Stop(); message.Text = "VNC stream stopped. Reopen Play to refresh the AWS session/address, or check the recorder colour."; } }
            finally { ticking = false; }
        }
    }
}
