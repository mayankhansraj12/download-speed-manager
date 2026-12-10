using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Dsm.Tests;

/// <summary>
/// Minimal keep-alive HTTP/1.1 file server for engine tests. /file (and any other path) honours
/// Range and If-Range, /norange ignores both, /redirect points at /file. Behaviour hooks simulate
/// slow, dead, connection-capped and misbehaving servers, and a file that changes on the server.
/// </summary>
internal sealed class RangeServer : IDisposable
{
    public sealed record Request(int Number, string Path, long Start, long? End, bool Probe, string? IfRange);

    public enum Fault { None, WrongTotal, WrongStart, NoContentRange, IgnoreRange, Forbidden, ServerError, HeadersOnly }

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentQueue<Request> _log = new();
    private readonly byte[] _body;
    private (int After, byte[] Body, string ETag)? _replacement;
    private int _serving;
    private int _maxServing;
    private long _bytesServed;
    private int _requests;
    private int _faults;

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

    public string BaseUrl => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";
    public int MaxServing => _maxServing;
    public long BytesServed => Interlocked.Read(ref _bytesServed);
    public int Requests => Volatile.Read(ref _requests);   // every request, probes included
    public int Faults => Volatile.Read(ref _faults);       // replies that FaultFor changed
    public IReadOnlyCollection<Request> Log => _log;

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
            _ = HandleAsync(client);
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            var stream = client.GetStream();
            try
            {
                while (await ReadHeadAsync(stream) is { } head)
                {
                    if (!await RespondAsync(stream, head)) return;
                }
            }
            catch
            {
                // Client went away.
            }
        }
    }

    private async Task<bool> RespondAsync(NetworkStream stream, string head)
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
        var request = new Request(number, path, askedStart ?? 0, askedEnd, askedStart == 0 && askedEnd == 0, ifRange);
        _log.Enqueue(request);

        if (!Accepts(head))
        {
            await WriteAsync(stream, "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n");
            return true;
        }

        if (path == "/redirect")
        {
            await WriteAsync(stream, "HTTP/1.1 302 Found\r\nLocation: /file\r\nContent-Length: 0\r\n\r\n");
            return true;
        }

        var (body, etag) = _replacement is { } next && number > next.After ? (next.Body, next.ETag) : (_body, "\"v1\"");

        var serving = Interlocked.Increment(ref _serving);
        try
        {
            if (serving > MaxConnections)
            {
                await WriteAsync(stream, "HTTP/1.1 429 Too Many Requests\r\nContent-Length: 0\r\n\r\n");
                return true;
            }
            InterlockedMax(ref _maxServing, serving);

            var fault = FaultFor(request);
            if (fault != Fault.None) Interlocked.Increment(ref _faults);
            if (fault is Fault.Forbidden or Fault.ServerError)
            {
                await WriteAsync(stream, fault == Fault.Forbidden
                    ? "HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\n\r\n"
                    : "HTTP/1.1 500 Internal Server Error\r\nContent-Length: 0\r\n\r\n");
                return true;
            }

            // /norange ignores Range; so does a server answering If-Range for a version it no longer has.
            var ranges = path != "/norange";
            var honour = ranges && range is not null && fault != Fault.IgnoreRange && (ifRange is null || ifRange == etag);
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
                $"Content-Disposition: {Disposition}\r\nETag: {etag}\r\n{extra}" +
                $"Content-Length: {end - start + 1}\r\n\r\n");
            if (fault == Fault.HeadersOnly)
            {
                _ = await stream.ReadAsync(new byte[1], _cts.Token); // silent until the client hangs up
                return false;
            }
            if (fault == Fault.WrongTotal) body = Enumerable.Repeat((byte)0xEE, body.Length).ToArray();

            var delay = DelayFor(start);
            var stall = StallFor(start);
            for (var i = start; i <= end; i += 64 * 1024)
            {
                if (stall && i > start)
                {
                    _ = await stream.ReadAsync(new byte[1], _cts.Token); // silent until the client hangs up
                    return false;
                }
                var count = (int)Math.Min(64 * 1024, end - i + 1);
                await stream.WriteAsync(body.AsMemory((int)i, count), _cts.Token);
                Interlocked.Add(ref _bytesServed, count);
                if (delay > 0) await Task.Delay(delay, _cts.Token);
            }
            return true;
        }
        finally
        {
            Interlocked.Decrement(ref _serving);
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
