using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Dsm.Tests;

/// <summary>
/// Minimal keep-alive HTTP/1.1 file server for engine tests. /file (and any other path) honours
/// Range and If-Range, /norange ignores both, /redirect points at /file. Behaviour hooks simulate
/// slow, dead, connection-capped and misbehaving servers, and a file that changes on the server.
/// /nolength answers without Content-Length and ends the body by closing. The switches Down, Frozen,
/// Portal and Strand() stand in for a network that goes away, goes quiet, or shows a sign-in page.
/// </summary>
internal sealed class RangeServer : IDisposable
{
    public sealed record Request(int Number, string Path, long Start, long? End, bool Probe, string? IfRange)
    {
        public string Head { get; init; } = ""; // the whole request head, so a test can read the headers it was sent
        public string Remote { get; init; } = ""; // the address the request came from: which network of the client it used
    }

    public enum Fault { None, WrongTotal, WrongStart, NoContentRange, IgnoreRange, Forbidden, ServerError, HeadersOnly, Unavailable, Cut }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<Request> _log = new();
    private readonly ConcurrentDictionary<TcpClient, byte> _open = new();
    private readonly byte[] _body;
    private (int After, byte[] Body, string ETag)? _replacement;
    private int _serving;
    private int _maxServing;
    private long _bytesServed;
    private int _requests;
    private int _faults;
    private int _accepted;
    private int _strand;
    private volatile bool _down, _frozen, _portal;
    private readonly ConcurrentDictionary<string, long> _bytesFrom = new();
    private readonly ConcurrentDictionary<string, int> _servingFrom = new();
    private readonly ConcurrentDictionary<string, int> _maxServingFrom = new();
    private readonly ConcurrentDictionary<string, int> _refusedFrom = new();
    private readonly ConcurrentDictionary<string, byte> _dropped = new();
    private readonly ConcurrentDictionary<string, byte> _silenced = new();

    public RangeServer(byte[] body)
    {
        _body = body;
        _listener.Start();
        _ = AcceptLoopAsync();
    }

    public Func<long, int> DelayFor { get; init; } = _ => 0;   // ms per 64 KiB chunk, by start offset
    public Func<long, bool> StallFor { get; init; } = _ => false; // go silent after the first chunk
    public int MaxConnections { get; init; } = int.MaxValue;     // answer 429 beyond this many transfers
    public Func<Request, Fault> FaultFor { get; init; } = _ => Fault.None; // misbehave on chosen requests
    public string Disposition { get; init; } = "attachment; filename=\"test file.bin\"";   // the header value sent with every file reply
    public Func<string, bool> Accepts { get; init; } = _ => true;   // gets the request head; false answers 403, probes included
    public string? ETag { get; init; } = "\"v1\"";      // the ETag of every file reply; null sends none
    public string? LastModified { get; init; }          // an HTTP date sent as Last-Modified; null sends none
    public Func<string> Location { get; init; } = () => "/file";   // where /redirect points: a path, or a whole address on another server
    public Func<Request, Task>? HoldFor { get; init; }  // awaited before a reply's headers, so a test can act in the middle of a check
    public Func<Request, string>? Extra { get; init; }  // header lines ("Name: value\r\n") added to file replies and to /redirect's reply
    public Func<string, (int Status, string Type, byte[] Body)?>? Pages { get; init; } // other small files by path; null: the path is the file
    public Func<Request, int>? DelayBy { get; init; }   // ms per 64 KiB chunk by request, for a network that is slow; instead of DelayFor
    public int MaxConnectionsPerRemote { get; init; } = int.MaxValue; // answer 429 beyond this many transfers from one address
    public Func<Request, byte[]?>? BodyBy { get; init; }   // another file for chosen requests (same length, or the total differs too)
    public Func<Request, string?>? ETagBy { get; init; }   // another ETag for chosen requests

    /// <summary>Bytes of file replies sent to the client address <paramref name="remote"/>.</summary>
    public long BytesFrom(string remote) => _bytesFrom.GetValueOrDefault(remote);

    /// <summary>The most transfers that ran at once for the client address <paramref name="remote"/>.</summary>
    public int MaxServingFrom(string remote) => _maxServingFrom.GetValueOrDefault(remote);

    /// <summary>How often the client address <paramref name="remote"/> was answered 429 for having too many transfers.</summary>
    public int RefusedFrom(string remote) => _refusedFrom.GetValueOrDefault(remote);

    /// <summary>One network of the client is gone: its connections are reset now, and new ones when they are accepted.</summary>
    public void Drop(string remote)
    {
        _dropped[remote] = 0;
        foreach (var client in _open.Keys)
            if (RemoteOf(client) == remote) Reset(client);
    }

    public void Restore(string remote) => _dropped.TryRemove(remote, out _);

    /// <summary>One network of the client goes quiet: replies to it stop sending, and new requests from it are never answered.</summary>
    public void Silence(string remote) => _silenced[remote] = 0;

    private static string RemoteOf(TcpClient client)
    {
        try { return (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? ""; }
        catch { return ""; } // already closed
    }

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    public int MaxServing => _maxServing;
    public long BytesServed => Interlocked.Read(ref _bytesServed);
    public int Requests => Volatile.Read(ref _requests);   // every request, probes included
    public int Faults => Volatile.Read(ref _faults);       // replies that FaultFor changed
    public IReadOnlyCollection<Request> Log => _log;
    public int Accepted => Volatile.Read(ref _accepted);   // TCP connections accepted, also while Down

    /// <summary>The network is gone: every open connection is reset now, and every new one when it is accepted.</summary>
    public bool Down
    {
        get => _down;
        set
        {
            _down = value;
            if (value) foreach (var client in _open.Keys) Reset(client);
        }
    }

    /// <summary>Sockets go quiet: running replies stop sending, new requests are read and never answered. False lets them continue.</summary>
    public bool Frozen { get => _frozen; set => _frozen = value; }

    /// <summary>Every request gets "200 OK", text/html, a 2 KiB page, no ranges and no ETag, as behind a sign-in page.</summary>
    public bool Portal { get => _portal; set => _portal = value; }

    /// <summary>The replies running now stay silent for good; new requests are served. What sockets look like after sleep.</summary>
    public void Strand() => Interlocked.Increment(ref _strand);

    /// <summary>The file changes on the server: requests numbered above <paramref name="requests"/> see the new one.
    /// Transfers already running keep sending the old body, as a real server does.</summary>
    public void ReplaceAfter(int requests, byte[] body, string etag) => _replacement = (requests, body, etag);

    private async Task AcceptLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await _listener.AcceptTcpClientAsync(_cts.Token); }
            catch { return; }
            Interlocked.Increment(ref _accepted);
            if (_down)
            {
                Reset(client);
                client.Dispose();
                continue;
            }
            _open[client] = 0; // HandleAsync removes it
            if (_down || _dropped.ContainsKey(RemoteOf(client))) Reset(client);
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            var remote = RemoteOf(client);
            try
            {
                while (await ReadHeadAsync(stream) is { } head)
                {
                    if (!await RespondAsync(stream, head, remote)) return;
                }
            }
            catch
            {
                // Client went away.
            }
            finally
            {
                _open.TryRemove(client, out _);
            }
        }
    }

    private static void Reset(TcpClient client)
    {
        try
        {
            client.Client.LingerState = new LingerOption(true, 0); // close with a reset, as a dead route looks
            client.Client.Close();
        }
        catch
        {
            // Already gone.
        }
    }

    /// <summary>Wait while <see cref="Frozen"/> is set. False when the client hung up meanwhile.</summary>
    private async Task<bool> WaitWhileFrozenAsync(NetworkStream stream)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
        var read = stream.ReadAsync(new byte[1], watch.Token).AsTask(); // a hang-up ends it with 0
        try
        {
            while (_frozen && !_down)
            {
                if (read.IsCompleted) return false;
                await Task.WhenAny(read, Task.Delay(50));
            }
            return !read.IsCompleted && !_down;
        }
        finally
        {
            watch.Cancel();
            try { await read; } catch { /* cancelled */ }
        }
    }

    /// <summary>Silent until the client hangs up.</summary>
    private async Task SilentAsync(NetworkStream stream)
    {
        try { _ = await stream.ReadAsync(new byte[1], _cts.Token); }
        catch { /* gone */ }
    }

    private async Task<bool> RespondAsync(NetworkStream stream, string head, string remote)
    {
        var lines = head.Split("\r\n");
        var path = lines[0].Split(' ')[1];
        var range = Header(lines, "Range");
        var ifRange = Header(lines, "If-Range");

        long? askedStart = null, askedEnd = null;
        if (range is not null)
        {
            var spec = range[(range.IndexOf('=') + 1)..].Trim().Split('-');
            askedStart = long.Parse(spec[0]);
            if (spec[1].Length > 0) askedEnd = long.Parse(spec[1]);
        }
        var number = Interlocked.Increment(ref _requests);
        var request = new Request(number, path, askedStart ?? 0, askedEnd, askedStart == 0 && askedEnd == 0, ifRange) { Head = head, Remote = remote };
        _log.Enqueue(request);

        if (_down || _dropped.ContainsKey(remote)) return false;
        if (_silenced.ContainsKey(remote))
        {
            await SilentAsync(stream);
            return false;
        }
        var frozen = false;
        if (_frozen)
        {
            frozen = true; // the read that watched for a hang-up may have taken the next request's first byte
            if (!await WaitWhileFrozenAsync(stream)) return false;
        }
        if (_portal)
        {
            var page = Encoding.ASCII.GetBytes("<!DOCTYPE html><html><body><h1>Sign in to the network</h1>" + new string(' ', 2048 - 70) + "</body></html>");
            await WriteAsync(stream, $"HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: {page.Length}\r\n\r\n");
            await stream.WriteAsync(page, _cts.Token);
            return !frozen;
        }
        var strand = Volatile.Read(ref _strand);

        if (!Accepts(head))
        {
            await WriteAsync(stream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
            return true;
        }

        if (path == "/redirect")
        {
            await WriteAsync(stream, $"HTTP/1.1 302 Found\r\nLocation: {Location()}\r\n{Extra?.Invoke(request)}Content-Length: 0\r\n\r\n");
            return true;
        }
        if (Pages?.Invoke(path) is { } small)
        {
            await WriteAsync(stream, $"HTTP/1.1 {(small.Status == 200 ? "200 OK" : $"{small.Status} Not Found")}\r\nContent-Type: {small.Type}\r\nContent-Length: {small.Body.Length}\r\n\r\n");
            await stream.WriteAsync(small.Body, _cts.Token);
            return true;
        }

        var (body, etag) = _replacement is { } next && number > next.After ? (next.Body, next.ETag) : (_body, ETag);
        if (BodyBy?.Invoke(request) is { } other) body = other;
        if (ETagBy?.Invoke(request) is { } tag) etag = tag;
        if (HoldFor is { } hold) await hold(request);

        var serving = Interlocked.Increment(ref _serving);
        var servingHere = _servingFrom.AddOrUpdate(remote, 1, (_, n) => n + 1);
        try
        {
            if (serving > MaxConnections || servingHere > MaxConnectionsPerRemote)
            {
                _refusedFrom.AddOrUpdate(remote, 1, (_, n) => n + 1);
                await WriteAsync(stream, "HTTP/1.1 429 Too Many Requests\r\nContent-Length: 0\r\n\r\n");
                return true;
            }
            InterlockedMax(ref _maxServing, serving);
            _maxServingFrom.AddOrUpdate(remote, servingHere, (_, n) => Math.Max(n, servingHere));

            var fault = FaultFor(request);
            if (fault != Fault.None) Interlocked.Increment(ref _faults);
            if (fault is Fault.Forbidden or Fault.ServerError or Fault.Unavailable)
            {
                await WriteAsync(stream, fault switch
                {
                    Fault.Forbidden => "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n",
                    Fault.Unavailable => "HTTP/1.1 503 Service Unavailable\r\nContent-Length: 0\r\n\r\n",
                    _ => "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n",
                });
                return !frozen;
            }

            // /norange ignores Range; so does a server answering If-Range for a version it no longer has.
            var noLength = path == "/nolength";
            var ranges = path != "/norange" && !noLength;
            var honour = ranges && range is not null && fault != Fault.IgnoreRange && (ifRange is null || ifRange == etag || ifRange == LastModified);
            long start = 0, end = body.Length - 1;
            var status = "200 OK";
            var extra = new StringBuilder();
            if (ranges) extra.Append("Accept-Ranges: bytes\r\n");
            if (honour)
            {
                start = askedStart!.Value;
                if (askedEnd is long last) end = Math.Min(last, body.Length - 1);
                status = "206 Partial Content";
                var total = fault == Fault.WrongTotal ? body.Length + 1000 : body.Length;
                if (fault == Fault.WrongStart) start++;
                if (fault != Fault.NoContentRange) extra.Append($"Content-Range: bytes {start}-{end}/{total}\r\n");
            }
            await WriteAsync(stream,
                $"HTTP/1.1 {status}\r\nContent-Type: application/octet-stream\r\n" +
                $"Content-Disposition: {Disposition}\r\n{(etag is null ? "" : $"ETag: {etag}\r\n")}{(LastModified is null ? "" : $"Last-Modified: {LastModified}\r\n")}{Extra?.Invoke(request)}{extra}" +
                (noLength ? "Connection: close\r\n\r\n" : $"Content-Length: {end - start + 1}\r\n\r\n"));
            if (fault == Fault.Cut) return false; // the headers, then the connection closes: the reply ends early
            if (fault == Fault.HeadersOnly)
            {
                _ = await stream.ReadAsync(new byte[1], _cts.Token); // silent until the client hangs up
                return false;
            }
            if (fault == Fault.WrongTotal) body = Enumerable.Repeat((byte)0xEE, body.Length).ToArray();

            var delay = DelayBy?.Invoke(request) ?? DelayFor(start);
            var stall = StallFor(start);
            for (var i = start; i <= end; i += 64 * 1024)
            {
                if ((stall && i > start) || Volatile.Read(ref _strand) != strand)
                {
                    await SilentAsync(stream); // silent until the client hangs up
                    return false;
                }
                if (_down || _portal || _dropped.ContainsKey(remote)) return false;
                if (_silenced.ContainsKey(remote))
                {
                    await SilentAsync(stream);
                    return false;
                }
                if (_frozen)
                {
                    frozen = true;
                    if (!await WaitWhileFrozenAsync(stream)) return false;
                    if (Volatile.Read(ref _strand) != strand) { await SilentAsync(stream); return false; }
                }
                var count = (int)Math.Min(64 * 1024, end - i + 1);
                await stream.WriteAsync(body.AsMemory((int)i, count), _cts.Token);
                Interlocked.Add(ref _bytesServed, count);
                _bytesFrom.AddOrUpdate(remote, count, (_, n) => n + count);
                if (delay > 0) await Task.Delay(delay, _cts.Token);
            }
            if (noLength)
            {
                stream.Socket.Shutdown(SocketShutdown.Send); // the end of the body
                await SilentAsync(stream);
                return false;
            }
            return !frozen;
        }
        finally
        {
            Interlocked.Decrement(ref _serving);
            _servingFrom.AddOrUpdate(remote, 0, (_, n) => n - 1);
        }
    }

    private static string? Header(string[] lines, string name) =>
        lines.Skip(1).FirstOrDefault(l => l.StartsWith(name + ":", StringComparison.OrdinalIgnoreCase)) is { } line
            ? line[(line.IndexOf(':') + 1)..].Trim()
            : null;

    private static async Task<string?> ReadHeadAsync(NetworkStream stream)
    {
        var bytes = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one) == 0) return null;
            bytes.Add(one[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray());
        }
    }

    private async Task WriteAsync(NetworkStream stream, string text) =>
        await stream.WriteAsync(Encoding.ASCII.GetBytes(text), _cts.Token);

    private static void InterlockedMax(ref int target, int value)
    {
        int current;
        while (value > (current = Volatile.Read(ref target)) && Interlocked.CompareExchange(ref target, value, current) != current) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Stop();
    }
}
