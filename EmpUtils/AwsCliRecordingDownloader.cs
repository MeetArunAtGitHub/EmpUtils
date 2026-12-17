using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace EmpUtils
{
    internal sealed class AwsCliRecordingDownloader : IRecordingDownloader, IRecordingStreamingSource
    {
        internal static string QuoteArgument(string value)
        {
            var result = new StringBuilder("\""); int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                if (c == '"') result.Append('\\', slashes * 2 + 1).Append(c);
                else result.Append('\\', slashes).Append(c);
                slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }
        internal static ProcessStartInfo CreateStartInfo(string[] arguments, AudioDownloadSettings settings)
        {
            var args = arguments.ToList();
            if (!string.IsNullOrWhiteSpace(settings.Region)) { args.Add("--region"); args.Add(settings.Region.Trim()); }
            if (settings.Credentials == null && !string.IsNullOrWhiteSpace(settings.Profile)) { args.Add("--profile"); args.Add(settings.Profile.Trim()); }
            args.Add("--no-cli-pager");
            var info = new ProcessStartInfo("aws", string.Join(" ", args.Select(QuoteArgument)))
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            info.EnvironmentVariables["AWS_CLI_AUTO_PROMPT"] = "off";
            if (settings.Credentials != null)
            {
                info.EnvironmentVariables.Remove("AWS_PROFILE"); info.EnvironmentVariables.Remove("AWS_DEFAULT_PROFILE");
                info.EnvironmentVariables.Remove("AWS_SECURITY_TOKEN");
                info.EnvironmentVariables["AWS_ACCESS_KEY_ID"] = settings.Credentials.AccessKey;
                info.EnvironmentVariables["AWS_SECRET_ACCESS_KEY"] = settings.Credentials.SecretKey;
                info.EnvironmentVariables["AWS_SESSION_TOKEN"] = settings.Credentials.Token;
            }
            else if (!string.IsNullOrWhiteSpace(settings.Profile))
                foreach (string variable in new[] { "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_SECURITY_TOKEN" })
                    info.EnvironmentVariables.Remove(variable);
            return info;
        }
        private static string SafeError(string message, AudioDownloadSettings settings)
        {
            if (settings.Credentials != null)
                foreach (string secret in new[] { settings.Credentials.AccessKey, settings.Credentials.SecretKey, settings.Credentials.Token })
                    if (!string.IsNullOrEmpty(secret)) message = message.Replace(secret, "[redacted]");
            message = message.Trim();
            return message.Length > 800 ? message.Substring(0, 800) : message;
        }
        private static Task<string> RunAsync(string[] arguments, AudioDownloadSettings settings, CancellationToken token)
        {
            return Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                using (var process = new Process { StartInfo = CreateStartInfo(arguments, settings) })
                {
                    try { process.Start(); }
                    catch (Win32Exception) { throw new InvalidOperationException("AWS CLI v2 was not found. Install it or add aws.exe to PATH."); }
                    using (token.Register(() => { try { if (!process.HasExited) process.Kill(); } catch (InvalidOperationException) { } catch (Win32Exception) { } }))
                    {
                        var output = process.StandardOutput.ReadToEndAsync();
                        var error = process.StandardError.ReadToEndAsync();
                        await Task.WhenAll(output, error, Task.Run(() => process.WaitForExit()));
                        token.ThrowIfCancellationRequested();
                        if (process.ExitCode != 0)
                            throw new InvalidOperationException(SafeError(error.Result, settings) +
                                " Check the AWS profile/session, s3:GetObject, and KMS decrypt access. For SSO profiles, run aws sso login --profile <profile> first.");
                        return output.Result;
                    }
                }
            }, token);
        }
        public async Task DownloadAsync(string s3Path, string destination, AudioDownloadSettings settings, CancellationToken token)
        {
            await RunAsync(new[] { "s3", "cp", s3Path, destination, "--only-show-errors", "--no-progress" }, settings, token);
        }
        internal static async Task<string[]> ProfilesAsync(CancellationToken token)
        {
            string output = await RunAsync(new[] { "configure", "list-profiles" }, new AudioDownloadSettings(), token);
            return output.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        }
        public async Task<Uri> PlaybackUriAsync(string s3Path, AudioDownloadSettings settings, CancellationToken token)
        {
            string output = await RunAsync(new[] { "s3", "presign", s3Path, "--expires-in", "3600" }, settings, token);
            return ValidatePlaybackUri(output.Trim());
        }
        internal static Uri ValidatePlaybackUri(string value)
        {
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri) || uri.Scheme != Uri.UriSchemeHttps
                || uri.UserInfo.Length != 0 || value.Any(char.IsControl))
                throw new InvalidOperationException("AWS CLI did not return a valid HTTPS streaming address.");
            return uri;
        }
    }
}
