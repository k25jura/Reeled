using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Reeled.Models;

namespace Reeled.Services.Sharing;

/// <summary>An upload failed for a reason worth telling the user as is (too big, no key, host down).</summary>
public sealed class ShareUploadException : Exception
{
    public ShareUploadException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Upload progress snapshot, distinguishing active byte transfer from waiting for the host's response.</summary>
public readonly record struct UploadProgress(double Fraction, long SentBytes, long TotalBytes, bool WaitingForHost);

/// <summary>
/// Uploads a file to the chosen host and returns the link. All anonymous except PixelDrain, which stopped
/// taking anonymous uploads and needs the user's API key.
/// </summary>
public static class ShareUploader
{
    private static readonly TimeSpan WriteStallTimeout = TimeSpan.FromSeconds(45);
    private static readonly TimeSpan HostResponseTimeout = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ResponseBodyTimeout = TimeSpan.FromSeconds(30);

    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ResponseDrainTimeout = TimeSpan.FromSeconds(10),
            AutomaticDecompression = DecompressionMethods.All,
            KeepAlivePingPolicy = HttpKeepAlivePingPolicy.Always,
            KeepAlivePingDelay = TimeSpan.FromSeconds(20),
            KeepAlivePingTimeout = TimeSpan.FromSeconds(10),
            MaxConnectionsPerServer = 4
        };
        // Overall timeout is infinite so large valid uploads aren't cut off;
        // per-chunk write stall and post-upload host-response watchdogs prevent hanging forever.
        var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var version = typeof(ShareUploader).Assembly.GetName().Version?.ToString(3) ?? "1.0";
        client.DefaultRequestHeaders.UserAgent.ParseAdd($"Reeled/{version} (+https://github.com/k25jura/Reeled)");
        return client;
    }

    /// <summary>The largest file a host accepts, or null when it has no practical limit.</summary>
    public static long? MaxBytes(ShareDestination destination) => destination switch
    {
        ShareDestination.Catbox => 200L * 1024 * 1024,
        ShareDestination.Litterbox => 1024L * 1024 * 1024,
        _ => null
    };

    /// <summary>Whether the host gives a link that plays right in Discord and browsers (not a download page).</summary>
    public static bool GivesDirectLink(ShareDestination destination) =>
        destination is ShareDestination.Catbox or ShareDestination.Litterbox or ShareDestination.PixelDrain;

    public static async Task<string> UploadAsync(ShareDestination destination, string path, string litterboxExpiry,
        string? pixelDrainKey, IProgress<UploadProgress> progress, CancellationToken token)
    {
        long size = new FileInfo(path).Length;
        if (MaxBytes(destination) is long max && size > max)
        {
            throw new ShareUploadException(string.Format(Loc["Share_Error_TooBig"], HostName(destination), max / (1024 * 1024)));
        }

        try
        {
            return destination switch
            {
                ShareDestination.Catbox => await CatboxAsync("https://catbox.moe/user/api.php", "Catbox", path, null, progress, token),
                ShareDestination.Litterbox => await CatboxAsync("https://litterbox.catbox.moe/resources/internals/api.php", "Litterbox", path, litterboxExpiry, progress, token),
                ShareDestination.GoFile => await GoFileAsync(path, progress, token),
                ShareDestination.PixelDrain => await PixelDrainAsync(path, pixelDrainKey, progress, token),
                _ => throw new ArgumentOutOfRangeException(nameof(destination))
            };
        }
        catch (HttpRequestException ex)
        {
            throw new ShareUploadException(string.Format(Loc["Share_Error_Network"], HostName(destination)), ex);
        }
        catch (IOException ex) when (!token.IsCancellationRequested)
        {
            throw new ShareUploadException(string.Format(Loc["Share_Error_Network"], HostName(destination)), ex);
        }
    }

    public static string HostName(ShareDestination destination) => destination switch
    {
        ShareDestination.Catbox => "Catbox",
        ShareDestination.Litterbox => "Litterbox",
        ShareDestination.GoFile => "GoFile",
        ShareDestination.PixelDrain => "PixelDrain",
        _ => string.Empty
    };

    private static ILocalizationService Loc => App.GetService<ILocalizationService>();

    /// <summary>
    /// Sends an upload over HTTP/1.1 with ExpectContinue disabled (avoids HTTP/2 flow-control and 100-continue
    /// stalls behind Cloudflare/nginx proxies) and enforces both a write-stall watchdog and a host-response timeout.
    /// </summary>
    private static async Task<(HttpStatusCode StatusCode, bool IsSuccessStatusCode, string Body)> SendUploadAsync(
        string hostName,
        Func<Action, Action, HttpRequestMessage> buildRequest,
        CancellationToken token)
    {
        using var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        bool waitingForHost = false;

        void OnWriteActivity()
        {
            waitingForHost = false;
            try { watchdogCts.CancelAfter(WriteStallTimeout); } catch (ObjectDisposedException) { }
        }

        void OnBodySent()
        {
            waitingForHost = true;
            try { watchdogCts.CancelAfter(HostResponseTimeout); } catch (ObjectDisposedException) { }
        }

        using var request = buildRequest(OnWriteActivity, OnBodySent);
        request.Version = HttpVersion.Version11;
        request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
        request.Headers.ExpectContinue = false;

        watchdogCts.CancelAfter(WriteStallTimeout);
        try
        {
            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, watchdogCts.Token);
            watchdogCts.CancelAfter(ResponseBodyTimeout);
            string body = await response.Content.ReadAsStringAsync(watchdogCts.Token);
            // The host's own trouble: its error page says nothing useful, and the file isn't to blame
            if ((int)response.StatusCode >= 500)
                throw new ShareUploadException(string.Format(Loc["Share_Error_HostDown"], hostName, (int)response.StatusCode));
            return (response.StatusCode, response.IsSuccessStatusCode, body);
        }
        catch (OperationCanceledException ex) when (!token.IsCancellationRequested)
        {
            string key = waitingForHost ? "Share_Error_ResponseTimeout" : "Share_Error_UploadStalled";
            throw new ShareUploadException(string.Format(Loc[key], hostName), ex);
        }
    }

    /// <summary>Catbox and Litterbox share one API: a multipart form, the link as plain text.</summary>
    private static async Task<string> CatboxAsync(string endpoint, string hostName, string path, string? expiry,
        IProgress<UploadProgress> progress, CancellationToken token)
    {
        var (statusCode, ok, rawBody) = await SendUploadAsync(hostName, (onActivity, onBodySent) =>
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent("fileupload"), "reqtype");
            if (expiry != null) form.Add(new StringContent(expiry), "time");
            form.Add(OpenFile(path, progress, onActivity, onBodySent), "fileToUpload", Path.GetFileName(path));
            return new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
        }, token);

        string body = rawBody.Trim();
        if (!ok || !body.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            throw new ShareUploadException(string.Format(Loc["Share_Error_Host"], hostName,
                body.Length == 0 || body[0] == '<' ? ((int)statusCode).ToString() : Shorten(body)));
        }
        return body;
    }

    /// <summary>GoFile guest upload: <c>upload.gofile.io</c> picks the nearest server; the answer is a download page.</summary>
    private static async Task<string> GoFileAsync(string path, IProgress<UploadProgress> progress, CancellationToken token)
    {
        var (statusCode, _, body) = await SendUploadAsync("GoFile", (onActivity, onBodySent) =>
        {
            var form = new MultipartFormDataContent();
            form.Add(OpenFile(path, progress, onActivity, onBodySent), "file", Path.GetFileName(path));
            return new HttpRequestMessage(HttpMethod.Post, "https://upload.gofile.io/uploadfile") { Content = form };
        }, token);

        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (root.TryGetProperty("status", out var status) && status.GetString() == "ok" &&
                root.TryGetProperty("data", out var data) && data.TryGetProperty("downloadPage", out var page) &&
                page.GetString() is string link)
            {
                return link;
            }
            throw new ShareUploadException(string.Format(Loc["Share_Error_Host"], "GoFile",
                root.TryGetProperty("status", out var s) ? s.ToString() : ((int)statusCode).ToString()));
        }
        catch (JsonException)
        {
            throw new ShareUploadException(string.Format(Loc["Share_Error_Host"], "GoFile", ((int)statusCode).ToString()));
        }
    }

    /// <summary>PixelDrain: PUT the raw file with the key as the Basic-auth password; the viewer page is /u/{id}.</summary>
    private static async Task<string> PixelDrainAsync(string path, string? key, IProgress<UploadProgress> progress, CancellationToken token)
    {
        if (string.IsNullOrWhiteSpace(key)) throw new ShareUploadException(Loc["Share_Error_PixelDrainKey"]);

        var (statusCode, ok, body) = await SendUploadAsync("PixelDrain", (onActivity, onBodySent) =>
        {
            var request = new HttpRequestMessage(HttpMethod.Put, $"https://pixeldrain.com/api/file/{Uri.EscapeDataString(Path.GetFileName(path))}")
            {
                Content = OpenFile(path, progress, onActivity, onBodySent)
            };
            request.Headers.Authorization = new AuthenticationHeaderValue("Basic",
                Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(":" + key.Trim())));
            return request;
        }, token);

        if (statusCode == HttpStatusCode.Unauthorized) throw new ShareUploadException(Loc["Share_Error_PixelDrainKey"]);
        try
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            if (ok && root.TryGetProperty("id", out var id) && id.GetString() is string fileId)
            {
                return $"https://pixeldrain.com/u/{fileId}";
            }
            string reason = root.TryGetProperty("message", out var m) ? m.GetString() ?? string.Empty
                : root.TryGetProperty("value", out var v) ? v.GetString() ?? string.Empty : ((int)statusCode).ToString();
            throw new ShareUploadException(string.Format(Loc["Share_Error_Host"], "PixelDrain", reason));
        }
        catch (JsonException)
        {
            throw new ShareUploadException(string.Format(Loc["Share_Error_Host"], "PixelDrain", ((int)statusCode).ToString()));
        }
    }

    private static ProgressFileContent OpenFile(string path, IProgress<UploadProgress> progress, Action onActivity, Action onBodySent)
    {
        var content = new ProgressFileContent(path, progress, onActivity, onBodySent);
        var mediaType = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".mp4" or ".m4v" => "video/mp4",
            ".webm" => "video/webm",
            ".mov" => "video/quicktime",
            ".mkv" => "video/x-matroska",
            ".avi" => "video/x-msvideo",
            _ => "application/octet-stream"
        };
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        return content;
    }

    private static string Shorten(string text) => text.Length > 120 ? text[..120] + "…" : text;

    /// <summary>Streams a file in 64 KB chunks, flushes at the end, and signals when waiting for the host's reply.</summary>
    private sealed class ProgressFileContent : HttpContent
    {
        private readonly string _path;
        private readonly IProgress<UploadProgress> _progress;
        private readonly Action _onActivity;
        private readonly Action _onBodySent;
        private readonly long _length;

        public ProgressFileContent(string path, IProgress<UploadProgress> progress, Action onActivity, Action onBodySent)
        {
            _path = path;
            _progress = progress;
            _onActivity = onActivity;
            _onBodySent = onBodySent;
            _length = new FileInfo(path).Length;
        }

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            await SerializeToStreamAsync(stream, context, CancellationToken.None);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
        {
            var buffer = new byte[65536];
            long sent = 0;
            long lastReportMs = -100;
            var sw = Stopwatch.StartNew();

            _onActivity();
            await using var file = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read, buffer.Length, useAsync: true);
            int read;
            while ((read = await file.ReadAsync(buffer, token)) > 0)
            {
                await stream.WriteAsync(buffer.AsMemory(0, read), token);
                sent += read;
                _onActivity();

                long elapsed = sw.ElapsedMilliseconds;
                if (elapsed - lastReportMs >= 50 || sent >= _length)
                {
                    lastReportMs = elapsed;
                    double fraction = _length > 0 ? Math.Clamp((double)sent / _length, 0, 1) : 1;
                    _progress.Report(new UploadProgress(fraction, sent, _length, WaitingForHost: false));
                }
            }

            await stream.FlushAsync(token);
            _onBodySent();
            _progress.Report(new UploadProgress(1.0, _length, _length, WaitingForHost: true));
        }

        protected override bool TryComputeLength(out long length)
        {
            length = _length;
            return true;
        }
    }
}
