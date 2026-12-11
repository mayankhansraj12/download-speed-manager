namespace Dsm.Engine;

public sealed partial class DownloadItem
{
    private readonly Dictionary<string, string> _hashes = []; // guarded by _sync: what the file hashed to, by algorithm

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

    /// <summary>Caller holds _sync.</summary>
    private VerifyState Compare() =>
        Expected is { } expected && _hashes.TryGetValue(expected.Algorithm, out var have)
            ? (have == expected.Hex ? VerifyState.Verified : VerifyState.Mismatch)
            : VerifyState.None;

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
