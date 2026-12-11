namespace Dsm.Engine;

public sealed partial class DownloadItem
{
    // One file is hashed at a time. Two passes over one hard disk take longer together than one after the other, and a
    // pass keeps a processor core busy.
    private static readonly SemaphoreSlim OnePass = new(1, 1);

    private readonly Dictionary<string, string> _hashes = []; // guarded by _sync: what the file hashed to, by algorithm
    private Dictionary<string, string>? _inline;               // what a single-connection transfer hashed while it wrote
    private Task<VerifyState>? _check;                         // guarded by _sync: a check of the finished file, asked for later
    private CancellationTokenSource? _checkStop;               // guarded by _sync
    private long _verifyDone;
    private long _verifyTotal;

    /// <summary>What the file should hash to, or null when nobody said.</summary>
    public Checksum? Expected { get; private set; }

    /// <summary>Who said so. Only meaningful while <see cref="Expected"/> is set.</summary>
    public ChecksumFrom ExpectedFrom { get; private set; }

    /// <summary>The site that said so, or the address of the checksum file. Null for the user's own.</summary>
    public string? ExpectedWhere { get; private set; }

    /// <summary>What the last check found. None with <see cref="Expected"/> set on a finished file: not checked yet.</summary>
    public VerifyState Verify { get; private set; }

    /// <summary>Why the file wasn't checked, in words, when <see cref="Verify"/> is Unknown.</summary>
    public string? VerifyNote { get; private set; }

    /// <summary>True while the file is being hashed, or a checksum file is being looked for. Not saved in the list.</summary>
    public bool Verifying { get; private set; }

    /// <summary>True during the first part of that: the search for a published checksum.</summary>
    public bool LookingForChecksum { get; private set; }

    /// <summary>How far the pass over the file is, 0 to 1; null when none is running.</summary>
    public double? VerifyFraction
    {
        get
        {
            var total = Volatile.Read(ref _verifyTotal);
            return Verifying && !LookingForChecksum && total > 0 ? Math.Min(1, (double)Volatile.Read(ref _verifyDone) / total) : null;
        }
    }

    /// <summary>The size and the time of last change the finished file had when it was hashed.</summary>
    public (long Size, DateTime WriteUtc)? CheckedStamp { get; private set; }

    /// <summary>The file's hashes worked out so far, by algorithm ("sha256"), in lower-case hex.</summary>
    public IReadOnlyDictionary<string, string> Hashes { get { lock (_sync) return new Dictionary<string, string>(_hashes); } }

    public string? Sha256 { get { lock (_sync) return _hashes.GetValueOrDefault("sha256"); } }

    /// <summary>Raised on a background thread when something other than the status changed that the list saves or shows:
    /// what is expected, the result of a check, a check starting or ending.</summary>
    public event Action<DownloadItem>? DetailsChanged;

    /// <summary>Say what the file should hash to; null takes it back. This is the user's word, and it replaces whatever
    /// the app found by itself. A finished file whose hash is known, and that hasn't changed since, is compared at once.</summary>
    public void Expect(Checksum? sum)
    {
        var current = HashIsCurrent(); // asks the disk: before the lock
        lock (_sync)
        {
            Expected = sum;
            ExpectedFrom = ChecksumFrom.You;
            ExpectedWhere = null;
            VerifyNote = null;
            if (!current) _hashes.Clear();
            Verify = Compare();
        }
        Raise(DetailsChanged, "DetailsChanged handler");
    }

    /// <summary>True when the finished file is still the one that was hashed: same size, same time of last change.</summary>
    public bool HashIsCurrent() =>
        Status == DownloadStatus.Completed && TargetPath is { } path && CheckedStamp is { } stamp && FileHasher.Stamp(path) == stamp;

    /// <summary>Forget what is known about a finished file that was changed since it was hashed. True when it was.</summary>
    public bool ForgetIfChanged()
    {
        if (Status != DownloadStatus.Completed || CheckedStamp is null || HashIsCurrent()) return false;
        lock (_sync)
        {
            _hashes.Clear();
            Verify = VerifyState.None;
            VerifyNote = Expected is null ? null : "The file was changed after it was checked.";
        }
        CheckedStamp = null;
        Raise(DetailsChanged, "DetailsChanged handler");
        return true;
    }

    /// <summary>Hash the finished file (again) and compare it with what is expected. With nothing expected it works out the
    /// SHA-256, for showing and copying. One pass at a time: a second call joins the first.</summary>
    public Task<VerifyState> CheckNowAsync()
    {
        lock (_sync)
        {
            if (Status != DownloadStatus.Completed || TargetPath is null) return Task.FromResult(Verify);
            if (_check is { IsCompleted: false }) return _check;
            var stop = _checkStop = new CancellationTokenSource();
            return _check = Task.Run(() => CheckFileAsync(TargetPath!, stop.Token));
        }
    }

    /// <summary>End a check that was asked for with <see cref="CheckNowAsync"/>. The file and the last result stay.</summary>
    public void StopChecking()
    {
        lock (_sync) _checkStop?.Cancel();
    }

    private async Task<VerifyState> CheckFileAsync(string path, CancellationToken ct)
    {
        Phase(verifying: true, looking: false);
        try
        {
            var before = FileHasher.Stamp(path) ?? throw new FileNotFoundException("The file is no longer where it was saved.");
            var hashes = await HashAsync(path, Wanted(), ct);
            if (FileHasher.Stamp(path) != before) throw new IOException("The file changed while it was being checked.");
            lock (_sync)
            {
                _hashes.Clear();
                foreach (var (algorithm, hex) in hashes) _hashes[algorithm] = hex;
                CheckedStamp = before;
                VerifyNote = null;
                Verify = Compare();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopped by the user: the result from before stands.
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_sync)
            {
                _hashes.Clear();
                CheckedStamp = null;
                Verify = Expected is null ? VerifyState.None : VerifyState.Unknown;
                VerifyNote = Unreadable(ex);
            }
        }
        finally
        {
            Phase(verifying: false, looking: false);
        }
        return Verify;
    }

    /// <summary>The transfer is done and the file still has its .part name. Find out what it should hash to, hash it, and
    /// note what was found. This never fails the download: a mismatch is a result the list shows, and a check that can't
    /// be made, or is stopped, leaves the file "not checked".</summary>
    private async Task VerifyFinishedAsync(CancellationToken ct)
    {
        var inline = Interlocked.Exchange(ref _inline, null);
        try
        {
            if (Expected is null && ChecksumFiles.Enabled && FileName is { } name && ChecksumFiles.Worth(name))
            {
                Phase(verifying: true, looking: true);
                var address = new Uri(Url);
                var names = new[] { name, Http.FileNameFromUrl(address) };
                if (await ChecksumFiles.FindAsync(address, names, Headers, ct) is { } found)
                    Adopt(found.Sum, ChecksumFrom.File, found.Where.AbsoluteUri);
            }
            if (Expected is not { } expected)
            {
                if (inline is not null) Remember(inline); // hashed for free while it was written: kept for Properties
                return;
            }
            Phase(verifying: true, looking: false);
            var hashes = inline is not null && inline.ContainsKey(expected.Algorithm) ? inline : await HashAsync(PartPath, Wanted(), ct);
            // A server that misreads the Digest header describes its reply (nothing, or the one byte that was asked for)
            // instead of the file. Such a value says nothing about the file: forget it rather than call the file wrong.
            if (ExpectedFrom is ChecksumFrom.Server or ChecksumFrom.Site && hashes[expected.Algorithm] != expected.Hex && DescribesAReply(expected, PartPath))
            {
                lock (_sync) Expected = null;
            }
            Remember(hashes);
        }
        catch (OperationCanceledException)
        {
            NotChecked("The check was stopped before it finished.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            NotChecked(Unreadable(ex));
        }
        finally
        {
            Phase(verifying: false, looking: false);
        }
    }

    /// <summary>Under its final name: note which file the hashes belong to.</summary>
    private void StampChecked()
    {
        bool any;
        lock (_sync) any = _hashes.Count > 0;
        CheckedStamp = any && TargetPath is { } path ? FileHasher.Stamp(path) : null;
    }

    /// <summary>A new run makes a new file: what was found about the old one no longer applies.</summary>
    private void ForgetCheck()
    {
        lock (_sync)
        {
            _hashes.Clear();
            Verify = VerifyState.None;
            VerifyNote = null;
            if (ExpectedFrom != ChecksumFrom.You) Expected = null; // what a server said belongs to the run it was said in
        }
        CheckedStamp = null;
        _inline = null;
    }

    /// <summary>What the server's reply says the file should hash to. The user's own word is never replaced.</summary>
    private void Adopt(Checksum? sum, ChecksumFrom from, string? where)
    {
        lock (_sync)
        {
            if (sum is null || (Expected is not null && ExpectedFrom <= from)) return; // nothing, or nothing better
            Expected = sum;
            ExpectedFrom = from;
            ExpectedWhere = where;
        }
    }

    private void Remember(Dictionary<string, string> hashes)
    {
        lock (_sync)
        {
            _hashes.Clear();
            foreach (var (algorithm, hex) in hashes) _hashes[algorithm] = hex;
            VerifyNote = null;
            Verify = Compare();
        }
    }

    private void NotChecked(string why)
    {
        lock (_sync)
        {
            _hashes.Clear();
            Verify = Expected is null ? VerifyState.None : VerifyState.Unknown;
            VerifyNote = Expected is null ? null : why;
        }
    }

    /// <summary>Caller holds _sync.</summary>
    private VerifyState Compare() =>
        Expected is { } expected && _hashes.TryGetValue(expected.Algorithm, out var have)
            ? (have == expected.Hex ? VerifyState.Verified : VerifyState.Mismatch)
            : VerifyState.None;

    /// <summary>SHA-256 always, for showing and copying, and the expected algorithm when it is another one.</summary>
    private string[] Wanted() => Expected is { Algorithm: not "sha256" } expected ? [expected.Algorithm, "sha256"] : ["sha256"];

    private void Phase(bool verifying, bool looking)
    {
        if (Verifying == verifying && LookingForChecksum == looking) return;
        if (!verifying || looking)
        {
            Volatile.Write(ref _verifyDone, 0);
            Volatile.Write(ref _verifyTotal, 0);
        }
        Verifying = verifying;
        LookingForChecksum = looking;
        Raise(DetailsChanged, "DetailsChanged handler");
    }

    private async Task<Dictionary<string, string>> HashAsync(string path, IReadOnlyCollection<string> algorithms, CancellationToken ct)
    {
        await OnePass.WaitAsync(ct);
        try
        {
            // A thread of its own, below the others: the windows and the running transfers come first.
            return await Task.Factory.StartNew(() =>
            {
                Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
                return FileHasher.Hash(path, algorithms, (done, total) =>
                {
                    Volatile.Write(ref _verifyDone, done);
                    Volatile.Write(ref _verifyTotal, total);
                }, ct);
            }, ct, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        }
        finally
        {
            OnePass.Release();
        }
    }

    private static bool DescribesAReply(Checksum expected, string path)
    {
        Span<byte> first = stackalloc byte[1];
        using var file = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var read = RandomAccess.Read(file, first, 0);
        return expected.Hex == Checksums.Of(expected.Algorithm, []) || expected.Hex == Checksums.Of(expected.Algorithm, first[..read]);
    }

    private static string Unreadable(Exception ex) => (ex.HResult & 0xFFFF) is 32 or 33
        ? "Another program was using the file, so it couldn't be read."
        : $"The file couldn't be read. {Sentence(ex.Message)}";

    /// <summary>The checksum fields of a saved record. A finished file keeps what was found about it; anything else only
    /// what is expected. Values this version doesn't know are read as "nothing".</summary>
    private void LoadCheck(DownloadRecord record)
    {
        Expected = Checksums.FromSaved(record.Checksum);
        ExpectedFrom = Enum.TryParse<ChecksumFrom>(record.ChecksumFrom, ignoreCase: true, out var from) ? from : ChecksumFrom.File;
        ExpectedWhere = Expected is null ? null : record.ChecksumWhere;
        if (record.Status != DownloadStatus.Completed) return;
        foreach (var (algorithm, hex) in record.Hashes ?? [])
            if (Checksums.FromSaved($"{algorithm}:{hex}") is not null) _hashes[algorithm] = hex;
        CheckedStamp = record.CheckedSize is long size && record.CheckedWrite is { } write ? (size, DateTime.SpecifyKind(write, DateTimeKind.Utc)) : null;
        var saved = Enum.TryParse<VerifyState>(record.Verify, ignoreCase: true, out var state) ? state : VerifyState.None;
        // What is saved must agree with itself: a result without the hash it came from is no result.
        Verify = saved == VerifyState.Unknown && Expected is not null ? saved : Compare();
        VerifyNote = Verify == VerifyState.Unknown ? record.VerifyNote : null;
    }

    private void SaveCheck(DownloadRecord record)
    {
        lock (_sync)
        {
            record.Checksum = Expected?.ToString();
            record.ChecksumFrom = Expected is null ? null : ExpectedFrom.ToString();
            record.ChecksumWhere = ExpectedWhere;
            record.Hashes = _hashes.Count == 0 ? null : new Dictionary<string, string>(_hashes);
            record.Verify = Verify == VerifyState.None ? null : Verify.ToString();
            record.VerifyNote = VerifyNote;
            record.CheckedSize = CheckedStamp?.Size;
            record.CheckedWrite = CheckedStamp?.WriteUtc;
        }
    }
}
