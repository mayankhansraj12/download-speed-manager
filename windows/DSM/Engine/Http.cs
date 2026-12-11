using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Authentication;
using Dsm.Platform;

namespace Dsm.Engine;

public sealed class HttpStatusError(int status, string host) : IOException($"HTTP {status} from {host}")
{
    public int Status { get; } = status;
    public bool Retryable => Status is 408 or 429 || Status >= 500;
}

public sealed class DownloadError(string message, bool retryable = false) : IOException(message)
{
    public bool Retryable { get; } = retryable;
}

/// <summary>A reply that can't be written at the requested offset of this file.</summary>
public sealed class RangeReplyError(string message, long? total = null) : IOException(message)
{
    /// <summary>The size the reply claimed, when it disagreed with the expected one.</summary>
    public long? Total { get; } = total;
}

/// <summary>A local file problem (disk full, drive gone). Never retried: fetching the bytes again can't help.</summary>
public sealed class StorageError(string message, Exception? inner = null) : IOException(message, inner);

public enum ValidatorMatch { None, Same, Differ }

public sealed record ProbeResult(Uri FinalUri, long? Size, bool Resumable, string? ETag, string? LastModified,
    string? ContentType, string FileName)
{
    /// <summary>The checksum the reply's headers give for the whole file, when they give one.</summary>
    public Checksum? Digest { get; init; }

    /// <summary>The host that said so, when it was the download's own site on a redirect to another server; null when
    /// the server that sends the file said it.</summary>
    public string? DigestSite { get; init; }
}

public static partial class Http
{
    /// <summary>The fallback User-Agent. Downloads caught from a browser send the browser's own.</summary>
    public static readonly string UserAgent = $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) DownloadSpeedManager/{AppPaths.VersionText}";

    /// <summary>Try IPv4 addresses first (as IDM does), falling back to IPv6.</summary>
    public static bool PreferIPv4 { get; set; } = true;

    private static readonly HttpClient Client = Create(ConnectAsync);

    private static HttpClient Create(Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>> connect) => new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, // followed manually so credentials never leak across sites
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        MaxConnectionsPerServer = 256,
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60),
        MaxResponseDrainSize = 64 * 1024,
        ConnectCallback = connect,
    })
    {
        Timeout = Timeout.InfiniteTimeSpan,
    };

    /// <summary>Tests: make connecting to a host fail with this socket error, so no network adapter has to be touched.</summary>
    internal static Func<string, SocketError?>? ConnectFault;

    /// <summary>How long one connection attempt to one address may take.</summary>
    internal static TimeSpan ConnectTimeout = TimeSpan.FromSeconds(10);

    public static bool IsRetryable(Exception ex) => ex switch
    {
        HttpStatusError status => status.Retryable,
        DownloadError error => error.Retryable,
        RangeReplyError => false, // the download asks the server whether the file changed instead
        StorageError => false,    // downloading the bytes again can't fix the disk
        _ => true, // socket resets, DNS hiccups and timeouts are worth retrying
    };

    /// <summary>The first socket error in the chain, or null.</summary>
    public static SocketError? FindSocketError(Exception? ex)
    {
        for (var e = ex; e is not null; e = e.InnerException)
            if (e is SocketException socket) return socket.SocketErrorCode;
        return null;
    }

    /// <summary>The request got no usable HTTP reply: DNS, connect, reset, time-out, or a reply cut short.
    /// Only asked when the download itself was not paused or cancelled.</summary>
    public static bool IsTransport(Exception ex) => ex switch
    {
        HttpStatusError or RangeReplyError or StorageError => false,
        DownloadError error => error.Retryable, // "closed without sending data", "closed before the file finished"
        HttpRequestException http => http.StatusCode is null,
        IOException or SocketException or OperationCanceledException or AuthenticationException => true,
        _ => false,
    };

    /// <summary>The failure itself says this PC has no way out: no route, or names can't be resolved.</summary>
    public static bool IsNoRoute(Exception ex) => FindSocketError(ex) is SocketError.NetworkDown or SocketError.NetworkUnreachable
        or SocketError.HostUnreachable or SocketError.AddressNotAvailable or SocketError.HostNotFound or SocketError.TryAgain
        or SocketError.NoData or SocketError.NoRecovery;

    private static async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var host = context.DnsEndPoint.Host;
        var port = context.DnsEndPoint.Port;
        if (ConnectFault?.Invoke(host) is { } fault) throw new SocketException((int)fault);
        var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await Dns.GetHostAddressesAsync(host, ct);
        IEnumerable<IPAddress> ordered = PreferIPv4
            ? addresses.OrderBy(a => a.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            : addresses;

        Exception? last = null;
        foreach (var address in ordered)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attempt.CancelAfter(ConnectTimeout);
                try { await socket.ConnectAsync(address, port, attempt.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    throw new SocketException((int)SocketError.TimedOut); // our own limit, not a pause
                }
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (Exception ex)
            {
                socket.Dispose(); // also when the request was cancelled
                if (ct.IsCancellationRequested) throw;
                last = ex;
            }
        }
        throw last ?? new SocketException((int)SocketError.HostNotFound);
    }

    /// <summary>GET with manual redirects. The response body is not read.
    /// <paramref name="credentialsFor"/>: the address the cookies and Authorization in <paramref name="headers"/> were given
    /// for, when <paramref name="url"/> is a redirect target that is asked directly. They only ever go to its site, and once
    /// a hop leaves that site they are dropped for good.</summary>
    public static async Task<(HttpResponseMessage Response, Uri FinalUri)> GetAsync(Uri url,
        IReadOnlyDictionary<string, string> headers, long? from, long? to, string? ifRange, CancellationToken ct, Uri? credentialsFor = null,
        Action<Uri, HttpResponseMessage>? onRedirect = null)
    {
        var uri = url;
        var firstAuthority = (credentialsFor ?? url).GetLeftPart(UriPartial.Authority);
        var sendCredentials = url.GetLeftPart(UriPartial.Authority) == firstAuthority;
        for (var hop = 0; ; hop++)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, uri)
            {
                // HTTP/1.1 only: HTTP/2 would multiplex every "connection" over one TCP stream.
                Version = HttpVersion.Version11,
                VersionPolicy = HttpVersionPolicy.RequestVersionExact,
            };
            var h = request.Headers;
            h.TryAddWithoutValidation("User-Agent", headers.GetValueOrDefault("user-agent") ?? UserAgent);
            h.TryAddWithoutValidation("Accept-Encoding", "identity");
            if (headers.TryGetValue("referer", out var referer)) h.TryAddWithoutValidation("Referer", referer);
            if (sendCredentials && headers.TryGetValue("cookie", out var cookie)) h.TryAddWithoutValidation("Cookie", cookie);
            if (sendCredentials && headers.TryGetValue("authorization", out var auth)) h.TryAddWithoutValidation("Authorization", auth);
            if (from is not null) h.Range = new RangeHeaderValue(from, to);
            if (ifRange is not null) h.TryAddWithoutValidation("If-Range", ifRange);

            var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var code = (int)response.StatusCode;
            if (code is 301 or 302 or 303 or 307 or 308 && response.Headers.Location is { } location)
            {
                onRedirect?.Invoke(uri, response); // a redirector may say what the file should hash to (Metalink/HTTP)
                response.Dispose();
                if (hop >= 10) throw new DownloadError("Too many redirects");
                uri = location.IsAbsoluteUri ? location : new Uri(uri, location);
                if (uri.GetLeftPart(UriPartial.Authority) != firstAuthority) sendCredentials = false;
                continue;
            }
            return (response, uri);
        }
    }

    /// <summary>Throws unless the reply can be written at <paramref name="from"/> of a file of <paramref name="size"/> bytes.</summary>
    public static void CheckRange(HttpResponseMessage response, long from, long size, string? etag, string? lastModified)
    {
        var code = (int)response.StatusCode;
        var content = response.Content.Headers;
        if (code is 206 or 416)
        {
            var range = content.ContentRange;
            if (range is null || !string.Equals(range.Unit, "bytes", StringComparison.OrdinalIgnoreCase))
                throw new RangeReplyError("The server's reply didn't say which bytes it contains");
            if (range.HasLength && range.Length != size)
                throw new RangeReplyError($"The server sent a different file than expected ({range.Length} bytes instead of {size})", range.Length);
            if (code == 416) throw new RangeReplyError("The server no longer has these bytes");
            if (!range.HasRange || range.From != from)
                throw new RangeReplyError($"Server sent bytes from {range.From}, expected {from}");
            return;
        }
        if (code == 200)
        {
            if (content.ContentLength is long length && length != size)
                throw new RangeReplyError($"The server sent a different file than expected ({length} bytes instead of {size})", length);
            if (!SameValidators(etag, lastModified, response.Headers.ETag?.ToString(), content.LastModified?.ToString("R")))
                throw new RangeReplyError("The server sent a different version of the file");
            if (from > 0) throw new RangeReplyError("The server stopped honouring byte ranges");
            return;
        }
        throw new RangeReplyError($"Unexpected reply (HTTP {code})");
    }

    /// <summary>False only when both sides have the same kind of validator and they differ.</summary>
    public static bool SameValidators(string? etag, string? lastModified, string? otherETag, string? otherLastModified) =>
        (etag is null || otherETag is null || etag == otherETag)
        && (lastModified is null || otherLastModified is null || lastModified == otherLastModified);

    /// <summary>What two addresses' validators say about each other. Differ: a tag or a date both have is not the same.
    /// Same: a strong tag or a date both have is. None: nothing in common to compare.</summary>
    public static ValidatorMatch CompareValidators(string? etag, string? lastModified, string? otherETag, string? otherLastModified)
    {
        static bool Weak(string tag) => tag.StartsWith("W/", StringComparison.Ordinal);
        static string Opaque(string tag) => Weak(tag) ? tag[2..] : tag;
        if (etag is not null && otherETag is not null && Opaque(etag) != Opaque(otherETag)) return ValidatorMatch.Differ;
        if (lastModified is not null && otherLastModified is not null && lastModified != otherLastModified) return ValidatorMatch.Differ;
        if (etag is not null && otherETag is not null && !Weak(etag) && !Weak(otherETag)) return ValidatorMatch.Same;
        if (lastModified is not null && otherLastModified is not null) return ValidatorMatch.Same;
        return ValidatorMatch.None;
    }

    /// <summary>Exactly <paramref name="length"/> bytes from <paramref name="from"/> of a file of <paramref name="size"/> bytes.
    /// The reply is checked like a segment's (<see cref="CheckRange"/>); a reply that ends early is a failure worth another try.</summary>
    public static async Task<byte[]> ReadRangeAsync(Uri url, IReadOnlyDictionary<string, string> headers, long from, int length, long size,
        string? ifRange, string? etag, string? lastModified, CancellationToken ct)
    {
        var (response, finalUri) = await GetAsync(url, headers, from, from + length - 1, ifRange, ct);
        using (response)
        {
            var code = (int)response.StatusCode;
            if (code >= 400 && code != 416) throw new HttpStatusError(code, finalUri.Host);
            CheckRange(response, from, size, etag, lastModified);
            var buffer = new byte[length];
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            for (var got = 0; got < length;)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(got), ct);
                if (read == 0) throw new DownloadError("The reply ended before the sample was complete", retryable: true);
                got += read;
            }
            return buffer;
        }
    }

    /// <summary>Discover size, range support, validators and a file name without downloading the body.</summary>
    public static async Task<ProbeResult> ProbeAsync(Uri url, IReadOnlyDictionary<string, string> headers, CancellationToken ct)
    {
        Checksum? onTheWay = null;
        string? site = null, siteAt = null;
        var (response, finalUri) = await GetAsync(url, headers, 0, 0, null, ct, onRedirect: (from, reply) =>
        {
            // The first site that names a checksum on the way counts: it is the one the link belongs to.
            if (onTheWay is null && Checksums.FromHeaders(reply, whole: false) is { } sum) (onTheWay, site, siteAt) = (sum, from.Host, from.Authority);
        });
        using (response)
        {
            var code = (int)response.StatusCode;
            if (code >= 400 && code != 416) throw new HttpStatusError(code, finalUri.Host);
            // Said by another site than the one that sends the file: the stronger word. Otherwise the file's own server's.
            if (siteAt == finalUri.Authority) site = null;
            var digest = onTheWay ?? Checksums.FromHeaders(response, whole: code == 200);
            long? size = null;
            var resumable = false;
            if (code is 206 or 416 && response.Content.Headers.ContentRange?.Length is long total)
            {
                size = total;
                resumable = true;
            }
            else if (code == 200)
            {
                size = response.Content.Headers.ContentLength;
            }
            return new ProbeResult(finalUri, size, resumable, response.Headers.ETag?.ToString(),
                response.Content.Headers.LastModified?.ToString("R"),
                response.Content.Headers.ContentType?.MediaType, FileNameFrom(response, finalUri)) { Digest = digest, DigestSite = site };
        }
    }

    /// <summary>A short, human-readable reason for an exception. Socket errors get plain words.</summary>
    public static string Describe(Exception ex)
    {
        if (ex is HttpStatusError or RangeReplyError or DownloadError or StorageError) return ex.Message;
        return FindSocketError(ex) switch
        {
            SocketError.HostNotFound or SocketError.TryAgain or SocketError.NoData or SocketError.NoRecovery
                => "The server's name couldn't be found. Check the link and the internet connection.",
            SocketError.NetworkDown or SocketError.NetworkUnreachable or SocketError.HostUnreachable or SocketError.AddressNotAvailable
                => "There is no network connection.",
            SocketError.ConnectionRefused => "The server refused the connection.",
            SocketError.TimedOut => "The server didn't answer in time.",
            SocketError.ConnectionReset or SocketError.ConnectionAborted => "The connection was closed before the download finished.",
            _ => ex switch
            {
                // Only asked when nobody paused or cancelled: a cancelled wait here is a time limit that ran out.
                OperationCanceledException or TimeoutException or HttpRequestException { InnerException: OperationCanceledException }
                    => "The server didn't answer in time.",
                HttpIOException { HttpRequestError: HttpRequestError.ResponseEnded } => "The connection was closed before the download finished.",
                HttpRequestException { InnerException: { } inner } => inner.Message,
                _ => ex.Message,
            },
        };
    }
}
