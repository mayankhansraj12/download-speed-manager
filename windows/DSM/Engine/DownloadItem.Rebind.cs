using Dsm.Platform;

namespace Dsm.Engine;

public enum RebindOutcome
{
    Accepted, Busy, Completed, BadAddress, Unreachable, Refused, WebPage, NotResumable, DifferentSize, DifferentVersion,
    DifferentContent, Unreadable, NotSaved,
}

/// <summary>A new address for a download. Headers: what the browser sent with it (cookie, referer, user-agent); none for a pasted link.</summary>
public sealed record NewAddress(string Url, IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>What the check of a new address found. Message is for the user; on success it says what was compared.</summary>
public sealed record RebindResult(RebindOutcome Outcome, string Message, ValidatorMatch Validators = ValidatorMatch.None,
    int Samples = 0, long SampledBytes = 0, bool HadProgress = false, bool NeedsRestart = false)
{
    public bool Ok => Outcome == RebindOutcome.Accepted;
}

public sealed partial class DownloadItem
{
    // Sizes and timing of a check. Fields, so tests can shorten them; the app never changes them.
    internal int RebindSampleBytes = 16 * 1024;
    internal int RebindSamplesSame = 8;      // samples when both addresses' validators agree
    internal int RebindSamplesNone = 24;     // samples when they have nothing in common to compare
    internal int RebindRetries = 2;          // extra tries of one request after a hiccup, a 429 or a 503
    internal TimeSpan RebindRetryWait = TimeSpan.FromMilliseconds(500);
    internal TimeSpan RebindTimeout = TimeSpan.FromSeconds(20);

    private bool _rebinding;  // guarded by _sync: a new address is being checked

    private sealed class Refusal(RebindOutcome outcome, string message) : Exception(message)
    {
        public RebindOutcome Outcome { get; } = outcome;
    }

    /// <summary>Check that <paramref name="address"/> gives the file whose part is on disk and, if it does, continue from
    /// there with it. On any refusal nothing has changed.</summary>
    public async Task<RebindResult> RebindAsync(NewAddress address, CancellationToken ct = default)
    {
        if (!Uri.TryCreate(address.Url, UriKind.Absolute, out var link) || link.Scheme is not ("http" or "https"))
            return new RebindResult(RebindOutcome.BadAddress, "Only http and https links are supported.");
        int epoch;
        lock (_sync)
        {
            if (Status == DownloadStatus.Completed) return new RebindResult(RebindOutcome.Completed, "The download is complete: it needs no new address.");
            if (_running is { IsCompleted: false } || _rebinding)
                return new RebindResult(RebindOutcome.Busy, "The download is running. Pause it before changing its address.");
            _rebinding = true;
            epoch = _epoch;
        }
        try
        {
            // On a pool thread: the caller is a window, and the part may be on a slow drive.
            return await Task.Run(() => CheckAndApplyAsync(link, address.Headers, epoch, ct), ct);
        }
        catch (Refusal refusal)
        {
            return new RebindResult(refusal.Outcome, refusal.Message);
        }
        finally
        {
            lock (_sync) _rebinding = false;
        }
    }

    private async Task<RebindResult> CheckAndApplyAsync(Uri link, IReadOnlyDictionary<string, string>? given, int epoch, CancellationToken ct)
    {
        // A run that started, or a cancel or a restart that came, while the address was checked: the answer no longer fits.
        void Idle()
        {
            lock (_sync)
            {
                if (_running is { IsCompleted: false } || _epoch != epoch)
                    throw new Refusal(RebindOutcome.Busy, "The download started or changed while the new address was checked. Try again.");
            }
        }

        var headers = HeadersFor(link, given);
        var info = await CheckStepAsync(t => Http.ProbeAsync(link, headers, t), ct);
        Idle();
        await _saveLock.WaitAsync(ct); // a save from the run that just ended is read whole
        _saveLock.Release();
        var read = await ReadProgressAsync(ct);
        if (read.State == ReadState.Unreadable)
            throw new Refusal(RebindOutcome.Unreadable, $"{WhyUnreadable(read.Error)} Nothing was changed: try again.");
        var damaged = read.State == ReadState.Damaged;
        var saved = Got(read.Value) > 0 ? read.Value : null;
        Idle();
        if (IsWebPageReply(info) && !IsWebPageName(DisplayName))
            throw new Refusal(RebindOutcome.WebPage, "The new address gives a web page instead of the file. It may need a sign-in.");

        var result = damaged
            ? new RebindResult(RebindOutcome.Accepted, "The new address was taken without a comparison: this download's progress file is damaged, so the download can't continue where it stopped. Restart it from the beginning.", NeedsRestart: true)
            : new RebindResult(RebindOutcome.Accepted, "Nothing was on disk to compare. The download starts with the new address.");
        if (saved is not null)
        {
            if (!info.Resumable) throw new Refusal(RebindOutcome.NotResumable, "The new address can't continue the download where it stopped.");
            if (info.Size != saved.Size)
                throw new Refusal(RebindOutcome.DifferentSize,
                    $"The new address gives a file of {Dsm.Ui.Format.Bytes(info.Size)}, not {Dsm.Ui.Format.Bytes(saved.Size)}.");
            var validators = Http.CompareValidators(saved.ETag, saved.LastModified, info.ETag, info.LastModified);
            if (validators == ValidatorMatch.Differ) throw new Refusal(RebindOutcome.DifferentVersion, "The new address gives another version of the file.");
            var plan = Segments.SamplePlan(saved.Segments, validators == ValidatorMatch.Same ? RebindSamplesSame : RebindSamplesNone, RebindSampleBytes);
            var compared = await CompareSamplesAsync(link, headers, info, plan, Idle, ct);
            var tag = validators == ValidatorMatch.Same ? "the same version tag" : "the server gives no version tag to compare";
            var samples = plan.Count == 1 ? "1 sample" : $"{plan.Count} samples";
            result = new RebindResult(RebindOutcome.Accepted,
                $"The same file: {Dsm.Ui.Format.Bytes(saved.Size)}, {tag}, {samples} of the downloaded part match.", validators, plan.Count, compared, HadProgress: true);
        }

        // The same file. From here to the sidecar on disk in one piece: a run that starts now waits for the lock (TransferAsync).
        await _saveLock.WaitAsync(CancellationToken.None);
        try
        {
            (string, IReadOnlyDictionary<string, string>, string?, bool, Uri?, string?, string?, string?, bool, string?, DateTime?, bool) before;
            lock (_sync)
            {
                if (_running is { IsCompleted: false } || _epoch != epoch)
                    throw new Refusal(RebindOutcome.Busy, "The download started or changed while the new address was checked. Try again.");
                before = (Url, Headers, _sealed, SecretsUnreadable, FinalUrl, ETag, LastModified, Error, LinkExpired, FirstAddress, RefreshedAt, _startOver);
                FirstAddress ??= new Uri(Url).GetLeftPart(UriPartial.Path); // without the query: a signed link's token is not kept twice
                Url = link.AbsoluteUri;
                Headers = headers;
                _sealed = null;            // sealed for the old site; the next save seals the new headers for the new one
                SecretsUnreadable = false;
                FinalUrl = null;
                ETag = info.ETag ?? saved?.ETag ?? ETag; // what was known stays when the new address doesn't say
                LastModified = info.LastModified ?? saved?.LastModified ?? LastModified;
                Error = null;
                LinkExpired = false;
                RefreshedAt = DateTime.Now;
                if (!damaged) _startOver = false; // the progress was just found good: continue it
            }
            if (saved is not null)
            {
                try
                {
                    saved.Url = Url;
                    saved.ETag = ETag;
                    saved.LastModified = LastModified;
                    await WriteProgressAsync(saved, SavePatience);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    lock (_sync)
                    {
                        if (_running is not { IsCompleted: false } && _epoch == epoch)
                            (Url, Headers, _sealed, SecretsUnreadable, FinalUrl, ETag, LastModified, Error, LinkExpired, FirstAddress, RefreshedAt, _startOver) = before;
                    }
                    throw new Refusal(RebindOutcome.NotSaved, $"The new address couldn't be saved: {ex.Message}");
                }
            }
        }
        finally
        {
            _saveLock.Release();
        }
        bool failed;
        lock (_sync) failed = Status == DownloadStatus.Error && _running is not { IsCompleted: false };
        if (failed) SetStatus(DownloadStatus.Paused); // raises StatusChanged: the queue saves the list, the row repaints
        return result;
    }

    /// <summary>Headers for a new address. A fresh sign-in replaces everything; otherwise the saved one never goes to another site.</summary>
    private Dictionary<string, string> HeadersFor(Uri link, IReadOnlyDictionary<string, string>? given)
    {
        given ??= new Dictionary<string, string>();
        if (given.Keys.Any(Secrets.IsSecret)) return new Dictionary<string, string>(given, StringComparer.OrdinalIgnoreCase);
        var sameSite = link.GetLeftPart(UriPartial.Authority) == new Uri(Url).GetLeftPart(UriPartial.Authority);
        var next = Headers.Where(h => sameSite || !Secrets.IsSecret(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in given) next[name] = value;
        return next;
    }

    /// <summary>One request of a check, tried again after a hiccup, a 429 or a 503; its failure as a refusal.</summary>
    private async Task<T> CheckStepAsync<T>(Func<CancellationToken, Task<T>> attempt, CancellationToken ct)
    {
        for (var tries = 0; ; tries++)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(RebindTimeout);
            try
            {
                return await attempt(limit.Token);
            }
            catch (Exception ex) when (ex is not Refusal && !ct.IsCancellationRequested)
            {
                var again = Http.IsTransport(ex) || ex is HttpStatusError { Status: 429 or 503 };
                if (again && tries < RebindRetries)
                {
                    await Task.Delay(RebindRetryWait, ct);
                    continue;
                }
                throw ex switch
                {
                    HttpStatusError status => new Refusal(RebindOutcome.Refused, $"The new address answers HTTP {status.Status}."),
                    RangeReplyError { Total: not null } range => new Refusal(RebindOutcome.DifferentSize, Sentence(range.Message)),
                    RangeReplyError range => new Refusal(RebindOutcome.NotResumable,
                        $"The new address can't continue the download where it stopped. {Sentence(range.Message)}"),
                    _ => new Refusal(RebindOutcome.Unreachable, Sentence(Http.Describe(ex))),
                };
            }
        }
    }

    /// <summary>Compare each sample of the part on disk with the same bytes from the new address, one request after the other.</summary>
    private async Task<long> CompareSamplesAsync(Uri link, IReadOnlyDictionary<string, string> headers, ProbeResult info,
        List<Segments.Sample> plan, Action idle, CancellationToken ct)
    {
        // The local bytes first, and the file closed again before the network is asked: a run that starts meanwhile
        // must not find its part file held open.
        var local = new List<byte[]>(plan.Count);
        try
        {
            using var file = File.OpenHandle(PartPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            foreach (var sample in plan)
            {
                var bytes = new byte[sample.Length];
                for (var done = 0; done < bytes.Length;)
                {
                    var read = RandomAccess.Read(file, bytes.AsSpan(done), sample.Start + done);
                    if (read == 0) throw new IOException("The part file is shorter than its progress says.");
                    done += read;
                }
                local.Add(bytes);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new Refusal(RebindOutcome.Unreadable, $"The part already downloaded can't be read: {ex.Message}");
        }
        idle();
        var ifRange = info.ETag is { } tag && !tag.StartsWith("W/", StringComparison.Ordinal) ? tag : info.LastModified;
        long compared = 0;
        for (var i = 0; i < plan.Count; i++)
        {
            var sample = plan[i];
            var remote = await CheckStepAsync(t => Http.ReadRangeAsync(link, headers, sample.Start, sample.Length, info.Size!.Value,
                ifRange, info.ETag, info.LastModified, t), ct);
            idle(); // a run that started meanwhile may have rewritten the part: that is no answer about the address
            if (!remote.AsSpan().SequenceEqual(local[i]))
                throw new Refusal(RebindOutcome.DifferentContent, "The new address gives a file with other bytes than the part already downloaded.");
            compared += sample.Length;
        }
        return compared;
    }

    /// <summary>The validators the progress belongs to, for Properties: this session's when the server was asked, else the sidecar's.
    /// Reads a file: not for the UI thread.</summary>
    public (string? ETag, string? LastModified) Validators() =>
        ETag is not null || LastModified is not null ? (ETag, LastModified)
        : LookAtProgress().Value is { } state && Got(state) > 0 ? (state.ETag, state.LastModified) : (null, null); // one try: the row then says "Not known yet"
}
