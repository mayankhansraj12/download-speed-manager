using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dsm;
using Dsm.Engine;
using Dsm.Integration;
using Dsm.Platform;
using Dsm.Tests;
using Dsm.Ui;
using Dsm.Updates;

const int MB = 1024 * 1024;
const int KB = 1024;
const string Own = "127.0.0.1", NetA = "127.0.0.2", NetB = "127.0.0.3";

// The tests never write the registry or the real data folders; this makes sure a mistake can't either.
AppPaths.Isolated = true;
var testData = Path.Join(Path.GetTempPath(), "dsm-test-data-" + Guid.NewGuid().ToString("N"));
AppPaths.DataDir = Path.Join(testData, "data");
AppPaths.LocalDir = Path.Join(testData, "local");
// Finished test downloads must not call the real Windows attachment API; the mark tests turn it on through WithMark.
MarkOfTheWeb.Enabled = false;
MarkOfTheWeb.HeldOff = true;
// Not the real network: a laptop on a plane must give the same results. Tests that need another state use WithNetwork.
NetworkWatch.Override = () => NetState.Online;
// "Unknown" free space: a nearly full temp drive must not fail a download test. Disk tests set their own and put this back.
Func<string, long?> unknownSpace = _ => null;
DiskSpace.FreeOverride = unknownSpace;
// No test asks Windows for its adapters or its routes: a PC with a VPN or a phone plugged in must give the same results.
NetLinks.Adapters = () => [];
NetLinks.Route = _ => null;
// No test takes a real power request by accident; KeepAwakeWithWindows asks Windows on purpose and puts this back.
KeepAwake.Apply = _ => true;
// No test sleeps, hibernates or shuts down the PC. Tests that need to see the call put their own hook here and restore this one.
PowerActions.Apply = _ => true;
// No test arms a timer that wakes the PC, and none depends on this PC's battery.
WakeTimer.Apply = _ => true;
WakeTimer.OnBattery = () => false;
// No test download asks a server for checksum files unless the test is about that (WithLookup).
ChecksumFiles.Enabled = false;
ChecksumFiles.HeldOff = true;
// A test that breaks inside a window must fail, not open Windows Forms' "unhandled exception" dialog and wait for a click.
Application.SetUnhandledExceptionMode(UnhandledExceptionMode.ThrowException);

var tests = new (string Name, Func<Task> Run)[]
{
    ("multi-connection download is byte-identical and cleans up", MultiConnection),
    ("falls back to one connection without range support", NoRanges),
    ("follows redirects and never overwrites existing files", RedirectsAndUniqueNames),
    ("credentials never reach a host the download was not added for", CredentialsStayHome),
    ("a redirect within the same site keeps the sign-in on every request", CredentialsSameSite),
    ("fast connections take over a slow segment", SlowSegmentTakeover),
    ("a connection that goes silent is recycled", StalledConnection),
    ("pause and resume continue from the saved segments", PauseAndResume),
    ("cancel forgets the progress and removes the partial files", CancelResetsProgress),
    ("a download that finishes while being cancelled stays finished", CancelAfterFinish),
    ("speed limit holds the transfer near the configured rate", SpeedLimit),
    ("adapts when the server caps connections (HTTP 429)", ConnectionCap),
    ("range replies are checked against the expected file", RangeChecks),
    ("a reply for a different file is never written", WrongTotalNeverWritten),
    ("a file that changes on the server stops the download; a restart downloads it as it is now", FileChangesMidDownload),
    ("one odd reply doesn't fail a download whose file is unchanged", OneOddReply),
    ("a server without ranges that changes its file is downloaded as it is now", NoRangesSizeChange),
    ("a connection that keeps failing doesn't fail the file while others work", FailingConnection),
    ("a refused connection is dropped while the others carry on", RefusedConnection),
    ("when every connection is refused the download stops with the server's answer", AllRefused),
    ("a server that fails every request is given up on", AllFailing),
    ("a server that never sends data is given up on", SilentServer),
    ("queue respects the simultaneous-download limit", QueueConcurrency),
    ("shutdown pauses running downloads and starts nothing new", ShutdownStartsNothing),
    ("segment takeover math", SegmentMath),
    ("file names are safe on Windows", FileNames),
    ("a server can't disguise or hide a file's type", ServerNames),
    ("sizes and speeds keep a steady width", Formats),
    ("clipboard: links restored by dictation tools aren't offered again", ClipboardRestores),
    ("browser status says what is known, and no more", BrowserStatusRules),
    ("the native host records which browser reached it", BrowserSeenRecords),
    ("updates: version numbers and the built-in signing key", UpdateBasics),
    ("one version number everywhere", VersionStrings),
    ("updates: a signed newer release is offered and its installer verified", UpdateAvailable),
    ("updates: unsigned, altered or older releases are refused", UpdateRefused),
    ("updates: an installer that doesn't match the checksum is deleted", UpdateBadInstaller),
    ("command line: --update asks the app to update", UpdateCommand),
    ("a test data folder keeps the app away from the registry", IsolatedCopy),
    ("errors on background threads are written to errors.log", BackgroundErrorsLogged),
    ("a failing listener doesn't change a download's result", ListenerErrorsContained),
    ("cookies in the download list are encrypted and leave it when a download finishes", SecretsAtRest),
    ("a download list from an older version is converted when it is opened", SecretsMigration),
    ("secrets from another account, another site or a damaged list are ignored, not fatal", SecretsUnreadableElsewhere),
    ("finished downloads carry the Mark of the Web before they get their final name", MarkApplied),
    ("the mark follows the setting, Windows zones and policy", MarkRules),
    ("a file removed by security software is reported as blocked, not complete", MarkBlocked),
    ("a slow security check doesn't hold a finished download", MarkSlowCheck),
    ("Windows accepts an ordinary file and never loses one to a long address or path", MarkWithWindows),
    ("the download folder's drive is asked whether it can keep the mark", MarkDrive),
    ("network errors in plain words", ErrorsInPlainWords),
    ("network state rules", NetworkStateRules),
    ("a download waits while the network is away and continues when it is back", NetworkDropWaits),
    ("a drop Windows doesn't notice waits for the server", DropWindowsDoesNotNotice),
    ("waiting for a server is bounded", ServerWaitIsBounded),
    ("waiting for the network is bounded", NetworkWaitIsBounded),
    ("a silent drop parks the download within seconds", SilentDropWaits),
    ("a wake replaces every connection at once", WakeReplacesConnections),
    ("a network change leaves healthy connections alone", ChangeLeavesHealthyConnectionsAlone),
    ("a sign-in page never costs the progress", SignInPageKeepsProgress),
    ("a download without ranges waits too", NoRangesWaits),
    ("a server that answers but never delivers is given up on, not waited for", AnswersButNeverDelivers),
    ("pause while waiting ends the run at once", PauseWhileWaiting),
    ("cancel while waiting ends the run at once", CancelWhileWaiting),
    ("a download started offline waits for the network", StartsOffline),
    ("the first request rides out hiccups; a dead name or a refusal fails", StartHiccups),
    ("disk space rules, messages and the real API", DiskSpaceRules),
    ("a download that can't fit is refused before it starts", DiskFullBeforeStart),
    ("a disk that fills while downloading stops the download", DiskFillsWhileDownloading),
    ("a failing write stops the download at once", WriteFailureStopsAtOnce),
    ("two downloads share the free space", TwoDownloadsShareTheSpace),
    ("a download of unknown size is watched for space", UnknownSizeIsWatched),
    ("keep-awake rules", KeepAwakeRules),
    ("keep-awake follows the downloads", KeepAwakeFollowsDownloads),
    ("keep-awake with the real Windows request", KeepAwakeWithWindows),
    ("a new address continues the download from the saved progress", RebindContinues),
    ("a new address that gives another file is refused, and nothing changes", RebindRefuses),
    ("with no validators in common, more of the part is compared", RebindWithoutValidators),
    ("a new address gets the session only on the same site, or when a fresh one is given", RebindSession),
    ("a check of a new address gives way to a start, a cancel and a restart", RebindRaces),
    ("a new address works after a restart of the app", RebindAfterRestart),
    ("Restart from the beginning downloads the whole file again", RestartFromQueue),
    ("a resume that finds another file asks before starting over", ResumeAsksFirst),
    ("samples lie in what was downloaded, and validators are compared", SameFileRules),
    ("a redirect target that expires is asked for again", RedirectTargetExpires),
    ("a connection pinned to a network leaves from its address, and never borrows another network's", PinnedConnections),
    ("an extra network carries part of the file", ExtraNetworkCarriesBytes),
    ("a fast extra network takes most of a slow download", FastExtraNetwork),
    ("a slow extra network gets little, and costs no more time than the takeover needs to notice it", SlowExtraNetwork),
    ("an extra network that drops never fails or parks the download", ExtraNetworkDrops),
    ("an extra network that goes silent is rested", ExtraNetworkGoesSilent),
    ("an extra network the server refuses is not used", ExtraNetworkRefused),
    ("an extra network the server stops accepting is checked again, not written off", ExtraNetworkRefusedLater),
    ("an extra network that gives other bytes never writes one", ExtraNetworkOtherBytes),
    ("the sign-in stays with its site on every network", SignInOnEveryNetwork),
    ("the server's connection cap is kept per network", CapPerNetwork),
    ("an extra network sends the validator its own route gave it", LaneKeepsItsOwnValidator),
    ("the own route can die while an extra network finishes the file", OwnRouteDies),
    ("pause with two networks, resume with one", PauseAcrossNetworks),
    ("the speed limit holds across networks", SpeedLimitAcrossNetworks),
    ("an address no adapter has is given up at once", NetworkWithoutAdapter),
    ("networks that come and go are followed", NetworksComeAndGo),
    ("a download that waits for the network stops its extra networks too", WaitingStopsExtraNetworks),
    ("small downloads and downloads told to use one network stay on one", OneNetworkOnly),
    ("which networks may be used: the rules", NetworkRules),
    ("the Networks page lists what can be used, says why not, and saves what is ticked", NetworksPage),
    ("the list says how many networks a download uses, and which", NetworkTexts),
    ("the progress window shows each network, and why one isn't used", ProgressNetworks),
    ("the status bar shows each network's speed, and only while two are used", StatusBarNetworks),
    ("a screen reader is told once when a download starts or stops using a network", NetworkChangesSaidOnce),
    ("Use one network only is a ticked command, saved with the download and shown in Properties", OneNetworkCommand),
    ("a download from the browser fits a waiting one by path, size or name, and nothing else", RefreshMatchRules),
    ("the host passes the size on, and only a sensible one", HostPassesSize),
    ("the Refresh address window takes a download that fits, and says where it comes from", RefreshWindowOffer),
    ("Properties shows what a download knows, with every field in reach of Tab", PropertiesWindow),
    ("Properties never shows a cookie", PropertiesKeepsSecrets),
    ("Properties opens a window for each selected download, at most five", PropertiesCommand),
    ("Refresh address and Restart need a download that isn't complete", UnfinishedCommands),
    ("a download whose link stopped working says so, and offers Refresh address", ExpiredLinkShown),
    ("New download offers to continue a download whose link stopped working", NewDownloadOffersMatch),
    ("screen readers get a name for every control, and no panel borrows one", AccessibleNames),
    ("the list, the sidebar and the progress bar read as what they show", AccessibleValues),
    ("a name with an ampersand is shown whole", AmpersandNames),
    ("a waiting download says so in its window's title", WaitingTitle),
    ("Tab goes through every window in the order it is read", TabOrders),
    ("the update bar is in the Tab order, left to right", UpdateBarTabOrder),
    ("every letter is used once per window", AltLetters),
    ("one notice when downloads end, none while they run", Notices),
    ("the update bar says each thing once", UpdateBarSaysOnce),
    ("a link check is said once", LinkCheckSaidOnce),
    ("text and focus marks keep their contrast in both themes", ThemeContrast),
    ("a contrast theme draws with the system's colours only", ContrastTheme),
    ("no colour outside the palette", NoColourOutsideThePalette),
    ("a contrast switch builds the main window again", ContrastSwitchRebuilds),
    ("the queue reads the time from a clock tests can set", QueueClock),
    ("a test copy never sleeps, hibernates or shuts down the PC", TestCopyLeavesPowerAlone),
    ("sleep, hibernate and shut down: the questions asked first", PowerActionRules),
    ("the wake timer: asked for only when it should be", WakeTimerRules),
    ("the schedule is saved with the settings, and old settings still load", ScheduleSettingsFile),
    ("schedule arithmetic: starts, stops, days and limits", ScheduleMath),
    ("the queue starts and pauses at its times", SchedulerStartsAndStops),
    ("a start that was missed runs late only while it still makes sense", SchedulerMissedStarts),
    ("an edited schedule and a changed clock run nothing twice", SchedulerEditsAndClockChanges),
    ("a time the clock skips runs once, and a time it shows twice runs once", ScheduleDaylightSaving),
    ("a download starts at its own time", StartAtPerDownload),
    ("the speed limit follows the time of day", ScheduledLimit),
    ("the action after the last download: when it is due and when not", WhenDoneRules),
    ("a run cut short by a restart of Windows continues; one ended by Exit does not", SchedulerRunSurvivesRestart),
    ("the scheduler asks to wake the PC for its next start, and only then", SchedulerWakes),
    ("the countdown: Cancel by default, and never after a sleep", CountdownRules),
    ("after the downloads: asked, counted down, done or cancelled", WhenDoneFlow),
    ("a time is typed the way people type times", TimeBoxReads),
    ("days are chosen from the usual sets, or one by one in the order of the week", DaysPickerValues),
    ("the Scheduler page saves what it shows and refuses what it can't read", SchedulerPage),
    ("limits by time of day are listed in Options and change nothing before OK", LimitsInOptions),
    ("a download that waits for its start time says so, and Start at asks for the time", StartAtShown),
    ("New download can schedule a download for a time", NewDownloadStartAt),
    ("the schedule shows in the status bar and the menus", ScheduleShown),
    ("sizes that hold text follow the font", TextSizes),
    ("the DPI mode is chosen before the first window", DpiModeSetting),
    ("checksums are read the way they are copied, from lists and from headers", ChecksumReading),
    ("a file is hashed in one pass, stops when asked, and is tried again while in use", FileHashing),
    ("a checksum and its result are read from the list leniently", ChecksumRecord),
    ("a finished file that matches its checksum is verified before it gets its name", VerifyMatches),
    ("a file that doesn't match is kept, finished, and marked", VerifyMismatch),
    ("a check that is stopped leaves a finished download, not checked", VerifyStopped),
    ("a file in use is tried again; one that can't be read is not checked", VerifyUnreadable),
    ("MD5, SHA-1 and SHA-512 are checked, and the SHA-256 comes with them", VerifyOtherKinds),
    ("the checksum is compared before Windows checks the file", VerifyThenMark),
    ("a download made in two runs is checked as it is on disk", VerifyResumed),
    ("a finished file is hashed and checked when asked", VerifyLater),
    ("one connection hashes the file as it writes it", VerifySingleConnection),
    ("checksums are saved with the list and read back", ChecksumsInTheList),
    ("a download being checked gives up its place, and one file is read at a time", VerifyingFreesItsPlace),
    ("checking a finished file again doesn't set off the action after the downloads", CheckIsNotAnEnd),
    ("a server's digest headers are used, and never against the user's own value", DigestHeaders),
    ("a checksum published next to the address is found, without the sign-in", ChecksumFileLookup),
    ("the list, Properties and the completion dialog say what the checksum found", ChecksumShown),
    ("the Checksum window checks, copies, pastes and offers what to do about a mismatch", ChecksumWindow),
    ("one notice says a download is verified, or that it doesn't match", ChecksumNotices),
    ("New download takes a checksum, and refuses one it can't read", NewDownloadChecksum),
    ("a resume waits for a progress file that is in use for a moment", ProgressLockedForAMoment),
    ("a resume that can't read its progress stops and changes nothing; the next one continues", ProgressLockedForLong),
    ("a progress file in use until the next pause never costs a correct file", ProgressLockedUntilPause),
    ("starting over leaves the old part alone until its progress file is really gone", StartOverWithReader),
    ("a start over that fails before it began leaves the old part and what the list shows", StartOverThatFails),
    ("a damaged progress file stops the download and asks for a restart", ProgressDamaged),
    ("progress that 1.9.1 left beside an emptied part is not believed", StaleProgressOfOldVersion),
    ("only bytes that were written count as received, zeros included", OnlyWhatWasWritten),
    ("a new download doesn't take a name whose old progress file can't be removed", OrphanSidecar),
    ("a new address is refused while the progress can't be read, and says when it is damaged", RebindWithLockedProgress),
    ("a pause saves the progress although the file is in use for a moment", PauseSavesThroughALock),
    ("files are told apart: missing, readable, damaged, or in use", FileStates),
    ("a download list in use at start-up is never written over; what is added is kept and joins it later", ListLockedAtStart),
    ("a download list that can be read again appears in the window, with what was added", ListReadLater),
    ("a damaged download list is kept under another name, and the app says so", ListDamaged),
    ("a list that couldn't be saved is saved again by itself, and when the app exits", ListSaveRetried),
    ("downloads an update interrupted continue once the list can be read", ResumeAfterUpdateWaits),
    ("settings in use at start-up are waited for, then left alone", SettingsLockedAtStart),
    ("settings that can be read again replace the defaults everywhere", SettingsReadLater),
    ("damaged settings are kept under another name, and the app says so", SettingsDamaged),
    ("the list, settings and progress that 1.9.1 wrote still load and resume", FilesOfOldVersion),
    ("a silent connection whose whole range another one took over costs no progress", SilentConnectionHandedOver),
    ("progress with empty ranges, as 1.9.1 could save it, is continued", EmptyRangesOfOldVersion),
    ("a finished file in use keeps its name and progress until it can be moved, and takes no other download's name", FinishedFileInUse),
    ("a resume waits for a part that Properties has open for a moment", PartInUseBeforeTransfer),
    ("a drive that isn't connected says nothing about the files on it", DriveNotConnected),
    ("on a share the progress file is believed, whatever the server says about holes", HolesOnShares),
    ("a list that can be read but never written is kept in another file, with what was changed and removed", ListNeverWritable),
    ("a list kept in another file stands in only for the list it was made for, and nothing removed comes back", WholeListOutOfDate),
    ("a download added and removed while the list couldn't be read stays removed", RemovedWhileUnread),
    ("a damaged list is left for the next start when the app is closing", DamagedListAtExit),
    ("while the list can't be read the schedule still stops, limits and wakes; a start waits for the list and happens once", ScheduleWithoutList),
    ("a file of kept downloads never gets a name that was used before", KeptNamesUsedOnce),
    ("two unfinished downloads never share a part, whatever file their entries come from", NoSharedParts),
    ("the exit waits for a kept file whose downloads were removed, so they don't come back", KeptFilePutAwayAtExit),
    ("every byte counts once, also when a range is split in the moment it is written", EveryByteCountsOnce),
    // Run only when asked for by name: dotnet run --project windows/DSM.Tests -c Release -- STRESS
    ("STRESS-drops: twelve drops of three kinds in one download", StressDrops),
    ("STRESS-stops: pauses and cancels right after a drop", StressStops),
};

var only = args.Length > 0 ? args[0] : null;
var failed = 0;
foreach (var (name, run) in tests.Where(t => only is null ? !t.Name.StartsWith("STRESS", StringComparison.Ordinal) : t.Name.Contains(only, StringComparison.OrdinalIgnoreCase)))
{
    var watch = Stopwatch.StartNew();
    try
    {
        await run();
        Console.WriteLine($"PASS  {name} ({watch.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        failed++;
        // A failed check says what it found; anything else is unexpected, and where it came from is what matters.
        Console.WriteLine($"FAIL  {name}: {(ex is CheckFailed ? ex.Message : ex.ToString())}");
    }
}
try { Directory.Delete(testData, recursive: true); } catch { /* best effort */ }
Console.WriteLine(failed == 0 ? "All tests passed." : $"{failed} test(s) failed.");
return failed == 0 ? 0 : 1;

static async Task MultiConnection()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 8);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(d.FileName == "test file.bin", $"name was {d.FileName}");
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.MaxServing > 1, "expected parallel connections");
        Check(Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
    });
}

static async Task NoRanges()
{
    var body = RandomNumberGenerator.GetBytes(3 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var d = new DownloadItem(new DownloadRecord { Url = server.BaseUrl + "/norange", Folder = dir, Connections = 8, SuggestedName = "plain.bin" });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(!d.Resumable, "should not be resumable");
        Check(Same(body, Path.Join(dir, "plain.bin")), "content differs");
    });
}

static async Task RedirectsAndUniqueNames()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var first = New(server.BaseUrl + "/redirect", dir, 8);
        var second = New(server.BaseUrl + "/redirect", dir, 8);
        await Task.WhenAll(first.StartAsync(), second.StartAsync());
        Check(first.Status == DownloadStatus.Completed && second.Status == DownloadStatus.Completed, first.Error ?? second.Error);
        Check(Names(dir).SequenceEqual(["test file (1).bin", "test file.bin"]), "names: " + string.Join(", ", Names(dir)));
        Check(Same(body, second.TargetPath!), "content differs");
    });
}

static async Task CredentialsStayHome()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    // B is another site: another port is another authority, as far as cookies and Authorization go.
    using var b = new RangeServer(body) { DelayFor = _ => 2 };
    using var a = new RangeServer(body) { Location = () => b.BaseUrl + "/file" };
    await WithTemp(async dir =>
    {
        var d = new DownloadItem(new DownloadRecord
        {
            Url = a.BaseUrl + "/redirect", Folder = dir, Connections = 4,
            Headers = new() { ["cookie"] = "session=SECRET", ["authorization"] = "Bearer SECRET", ["referer"] = "https://example.com/page" },
        });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(a.Log.Count >= 1 && a.Log.All(r => HasHeader(r, "Cookie: session=SECRET") && HasHeader(r, "Authorization: Bearer SECRET")),
            "every request to the download's own site carries its sign-in");
        Check(b.Log.Count > 2, $"the redirect target was asked for ranges: {b.Log.Count} requests");
        var leaked = b.Log.Count(r => HasHeader(r, "Cookie:") || HasHeader(r, "Authorization:"));
        Check(leaked == 0, $"{leaked} of {b.Log.Count} requests to the redirect target carried the sign-in");
        Check(b.Log.All(r => HasHeader(r, "Referer: https://example.com/page")), "the referrer still goes to the target");
    });
}

static async Task CredentialsSameSite()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body)
    {
        DelayFor = _ => 2,
        Accepts = head => head.Contains("\r\nCookie: session=SECRET\r\n", StringComparison.OrdinalIgnoreCase)
            && head.Contains("\r\nAuthorization: Bearer SECRET\r\n", StringComparison.OrdinalIgnoreCase),
    };
    await WithTemp(async dir =>
    {
        var d = new DownloadItem(new DownloadRecord
        {
            Url = server.BaseUrl + "/redirect", Folder = dir, Connections = 4,
            Headers = new() { ["cookie"] = "session=SECRET", ["authorization"] = "Bearer SECRET" },
        });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, "the server wanted the sign-in: " + d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.Log.Count(r => r.Path == "/file") > 2, "ranges were asked of the target");
    });
}

static bool HasHeader(RangeServer.Request request, string line) =>
    request.Head.Contains("\r\n" + line, StringComparison.OrdinalIgnoreCase);

static async Task SlowSegmentTakeover()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = start => start == 0 ? 40 : 0 }; // first half is slow
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 2);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(d.SnapshotSegments().Length > 2, $"expected takeovers, got {d.SnapshotSegments().Length} segments");
        Check(watch.ElapsedMilliseconds < 32 * 40, $"took {watch.ElapsedMilliseconds} ms; should beat the slow connection alone");
        Check(Same(body, d.TargetPath!), "content differs");
    });
}

static async Task StalledConnection()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { StallFor = start => start == 0 }; // first segment dies after 64 KiB
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 2);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(watch.Elapsed.TotalSeconds < 12, $"took {watch.Elapsed.TotalSeconds:F1}s; the 30 s dead-connection limit should not be needed");
        Check(Same(body, d.TargetPath!), "content differs");
    });
}

static async Task PauseAndResume()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithTemp(async dir =>
    {
        var first = New(server.BaseUrl + "/file", dir, 4);
        var run = first.StartAsync();
        await WaitUntil(() => first.Received >= 2 * MB, "first 2 MB");
        await first.PauseAsync();
        await run;
        Check(first.Status == DownloadStatus.Paused, $"status was {first.Status}");
        Check(first.Received < body.Length, "finished before the pause");
        Check(File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "resume file missing");

        var servedBefore = server.BytesServed;
        var resumed = New(server.BaseUrl + "/file", dir, 4, fileName: first.FileName);
        await resumed.StartAsync();
        Check(resumed.Status == DownloadStatus.Completed, resumed.Error);
        Check(server.BytesServed - servedBefore < body.Length, "resume re-downloaded everything");
        Check(Same(body, resumed.TargetPath!), "content differs");
        Check(Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
    });
}

static async Task CancelResetsProgress()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var events = new List<(DownloadStatus Status, long Received)>();
        d.StatusChanged += item => { lock (events) events.Add((item.Status, item.Received)); };
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        await d.CancelAsync();
        await run;
        Check(d.Status == DownloadStatus.Cancelled, $"status was {d.Status}");
        Check(d.Received == 0 && d.SnapshotSegments().Length == 0 && d.Speed is 0, $"progress kept: {d.Received} bytes, {d.SnapshotSegments().Length} segments");
        Check(d.Fraction == 0 && Dsm.Ui.Format.Percent(d) == "", $"fraction {d.Fraction}, percent '{Dsm.Ui.Format.Percent(d)}'");
        Check(d.ToRecord().Received == 0, "the saved record keeps the old byte count");
        Check(d.Size == body.Length, "the size of the file on the server is kept");
        Check(Names(dir).Length == 0, "leftover files: " + string.Join(", ", Names(dir)));
        lock (events) Check(events.Any(e => e == (DownloadStatus.Cancelled, 0)), "the Cancelled event must carry the reset values");

        var cancelledRecord = d.ToRecord();
        cancelledRecord.Received = 1234; // as a list saved by 1.2.0 holds it
        Check(new DownloadItem(cancelledRecord).Received == 0, "a cancelled entry from an older list shows no progress");

        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs after starting again");
    });
}

static async Task CancelAfterFinish()
{
    var body = RandomNumberGenerator.GetBytes(64 * KB);
    using var server = new RangeServer(body);
    for (var i = 0; i < 100; i++)
    {
        await WithTemp(async dir =>
        {
            var d = New(server.BaseUrl + "/file", dir, 1);
            var run = d.StartAsync();
            await WaitUntil(() => d.Received == body.Length || d.Status == DownloadStatus.Completed, "the whole body");
            await d.CancelAsync();
            await run;
            var path = Path.Join(dir, "test file.bin");
            if (d.Status == DownloadStatus.Completed) Check(File.Exists(path) && Same(body, path), $"run {i}: completed but the file is wrong");
            else if (d.Status == DownloadStatus.Cancelled) Check(Names(dir).Length == 0 && d.Received == 0, $"run {i}: cancelled but left {string.Join(", ", Names(dir))}, {d.Received} bytes");
            else throw new Exception($"run {i}: unexpected status {d.Status}");
        });
    }
}

static async Task SpeedLimit()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4, speedLimit: 512 * KB);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        var seconds = watch.Elapsed.TotalSeconds;
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(seconds >= 1.4 && seconds < 6, $"took {seconds:F2}s at 512 KiB/s");
    });
}

static async Task ConnectionCap()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { MaxConnections = 3, DelayFor = _ => 5 };
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 8);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(server.MaxServing <= 3, $"served {server.MaxServing} at once");
        Check(Same(body, d.TargetPath!), "content differs");
    });
}

static Task RangeChecks()
{
    static HttpResponseMessage Reply(int code, string? contentRange = null, long? length = null, string? etag = null)
    {
        var reply = new HttpResponseMessage((HttpStatusCode)code) { Content = new ByteArrayContent([]) };
        if (contentRange is not null) reply.Content.Headers.ContentRange = ContentRangeHeaderValue.Parse(contentRange);
        if (length is not null) reply.Content.Headers.ContentLength = length;
        if (etag is not null) reply.Headers.ETag = EntityTagHeaderValue.Parse(etag);
        return reply;
    }
    static void Accepts(HttpResponseMessage reply, long from, string why)
    {
        using (reply)
        {
            try { Http.CheckRange(reply, from, 1000, "\"v1\"", null); }
            catch (RangeReplyError ex) { throw new Exception($"{why}: rejected ({ex.Message})"); }
        }
    }
    static void Rejects(HttpResponseMessage reply, long from, long? total, string why)
    {
        using (reply)
        {
            try { Http.CheckRange(reply, from, 1000, "\"v1\"", null); }
            catch (RangeReplyError ex)
            {
                Check(ex.Total == total, $"{why}: total {ex.Total}, expected {total}");
                return;
            }
            throw new Exception(why + ": accepted");
        }
    }

    Accepts(Reply(206, "bytes 100-199/1000"), 100, "the bytes asked for");
    Accepts(Reply(206, "bytes 100-199/*"), 100, "an unknown total");
    Accepts(Reply(200, length: 1000), 0, "the whole file from the start");
    Accepts(Reply(200, length: 1000, etag: "\"v1\""), 0, "the whole file, same version");

    Rejects(Reply(206, "bytes 100-199/1001"), 100, 1001, "another total");
    Rejects(Reply(200, length: 1001), 0, 1001, "a whole file of another size");
    Rejects(Reply(416, "bytes */1001"), 100, 1001, "416 for another size");
    Rejects(Reply(206, "bytes 101-199/1000"), 100, null, "another start");
    Rejects(Reply(206), 100, null, "no Content-Range");
    Rejects(Reply(200, length: 1000), 100, null, "a whole file for a range");
    Rejects(Reply(200, length: 1000, etag: "\"v2\""), 0, null, "another version");
    Rejects(Reply(204), 0, null, "an unexpected status");
    Rejects(Reply(416, "bytes */1000"), 100, null, "416 for the same size");

    Check(Http.SameValidators("\"a\"", "x", "\"a\"", "x"), "equal validators");
    Check(Http.SameValidators("\"a\"", null, null, "y"), "one side missing");
    Check(!Http.SameValidators("\"a\"", null, "\"b\"", null), "different ETags");
    Check(!Http.SameValidators(null, "x", null, "y"), "different dates");
    return Task.CompletedTask;
}

static async Task WrongTotalNeverWritten()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { FaultFor = r => !r.Probe && r.Start >= 4 * MB ? RangeServer.Fault.WrongTotal : RangeServer.Fault.None };
    await WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error, $"status was {d.Status}");
        Check(d.Error?.Contains($"{body.Length + 1000}") == true && d.Error.Contains($"{body.Length}"), "the error names both sizes: " + d.Error);
        Check(!File.Exists(Path.Join(dir, "test file.bin")), "no finished file");
        var part = File.ReadAllBytes(Path.Join(dir, "test file.bin.part"));
        Check(part.Skip(4 * MB).All(b => b == 0), "bytes from another file were written");
        Check(server.Faults >= 2, $"{server.Faults} faults");
    });
}

static async Task FileChangesMidDownload()
{
    foreach (var newLength in new[] { 6 * MB, 8 * MB }) // a 200 with another length, and one with another ETag only
    {
        var bodyA = RandomNumberGenerator.GetBytes(8 * MB);
        var bodyB = RandomNumberGenerator.GetBytes(newLength);
        using var server = new RangeServer(bodyA) { DelayFor = start => start == 0 ? 40 : 2 };
        server.ReplaceAfter(5, bodyB, "\"v2\""); // the probe and the four first requests see the old file
        await WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Error, $"{newLength}: status was {d.Status}");
            Check(d.Error == DownloadItem.FileChanged, $"{newLength}: error was {d.Error}");
            Check(!File.Exists(Path.Join(dir, "test file.bin")), $"{newLength}: no finished file");

            var again = Tuned(New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName));
            again.StartOver();
            await again.StartAsync();
            Check(again.Status == DownloadStatus.Completed, $"{newLength}: resume: {again.Error}");
            Check(Same(bodyB, again.TargetPath!), $"{newLength}: resume must give the new file");
        });
    }
}

static async Task OneOddReply()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var odd = 0;
    using var server = new RangeServer(body)
    {
        DelayFor = _ => 10,
        FaultFor = r => !r.Probe && r.Start >= 4 * MB && Interlocked.Increment(ref odd) <= 2 ? RangeServer.Fault.WrongTotal : RangeServer.Fault.None,
    };
    await WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = new List<DownloadStatus>();
        d.StatusChanged += item => { lock (statuses) statuses.Add(item.Status); };
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.Faults == 2, $"{server.Faults} faults");
        lock (statuses) Check(!statuses.Contains(DownloadStatus.Error), "the download went through Error");
    });
}

static async Task NoRangesSizeChange()
{
    var bodyA = RandomNumberGenerator.GetBytes(3 * MB);
    var bodyB = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(bodyA);
    server.ReplaceAfter(1, bodyB, "\"v2\""); // only the probe sees the old file
    await WithTemp(async dir =>
    {
        var d = new DownloadItem(new DownloadRecord { Url = server.BaseUrl + "/norange", Folder = dir, Connections = 8, SuggestedName = "plain.bin" });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(bodyB, Path.Join(dir, "plain.bin")), "content differs from the file on the server now");
        Check(d.Size == bodyB.Length, $"size {d.Size}");
    });
}

static async Task FailingConnection() => await FailingSecondQuarter(RangeServer.Fault.ServerError, 10);

static async Task RefusedConnection() => await FailingSecondQuarter(RangeServer.Fault.Forbidden, 3);

/// <summary>16 MiB over 4 connections; the first <paramref name="count"/> requests inside the second quarter fail.</summary>
static async Task FailingSecondQuarter(RangeServer.Fault fault, int count)
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    var failed = 0;
    using var server = new RangeServer(body)
    {
        DelayFor = _ => 40, // a healthy quarter takes about 2.5 s
        FaultFor = r => !r.Probe && r.Start >= 4 * MB && r.Start < 8 * MB && Interlocked.Increment(ref failed) <= count
            ? fault : RangeServer.Fault.None,
    };
    await WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = new List<DownloadStatus>();
        d.StatusChanged += item => { lock (statuses) statuses.Add(item.Status); };
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.Faults == count, $"{server.Faults} faults, expected {count}");
        lock (statuses) Check(!statuses.Contains(DownloadStatus.Error), "the download went through Error");
    });
}

static async Task AllRefused()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { FaultFor = r => r.Probe ? RangeServer.Fault.None : RangeServer.Fault.Forbidden };
    await WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("403") == true, $"{d.Status}: {d.Error}");
        Check(watch.Elapsed.TotalSeconds < 5, $"took {watch.Elapsed.TotalSeconds:F1} s");
        Check(server.Faults <= 16, $"{server.Faults} refused requests");
    });
}

static async Task AllFailing()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { FaultFor = r => r.Probe ? RangeServer.Fault.None : RangeServer.Fault.ServerError };
    await WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.QuietLimitMs = 300;
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("500") == true, $"{d.Status}: {d.Error}");
        Check(watch.Elapsed.TotalSeconds < 10, $"took {watch.Elapsed.TotalSeconds:F1} s");
        Check(server.Requests < 200, $"{server.Requests} requests");
    });
}

static async Task SilentServer()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { FaultFor = r => r.Probe ? RangeServer.Fault.None : RangeServer.Fault.HeadersOnly };
    await WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 1));
        d.DeadMs = 300;
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error == "The server stopped sending data", $"{d.Status}: {d.Error}");
        Check(watch.Elapsed.TotalSeconds < 15, $"took {watch.Elapsed.TotalSeconds:F1} s");
        Check(server.Requests is >= 9 and <= 12, $"{server.Requests} requests");
    });
}

static async Task QueueConcurrency()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 5 };
    await WithDataDir(async dir =>
    {
        var settings = new AppSettings { DownloadFolder = dir, SortByCategory = false, MaxConcurrent = 2, DefaultConnections = 2 };
        var queue = new DownloadQueue(settings);
        var maxActive = 0;
        queue.ItemChanged += _ =>
        {
            var active = queue.Items.Count(i => i.IsActive);
            lock (queue) maxActive = Math.Max(maxActive, active);
        };
        for (var i = 0; i < 4; i++) queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: $"f{i}.bin"));
        await WaitUntil(() => queue.Items.All(i => i.Status == DownloadStatus.Completed), "all queued downloads", seconds: 30);
        Check(maxActive <= 2, $"{maxActive} downloads ran at once");
        foreach (var i in Enumerable.Range(0, 4)) Check(Same(body, Path.Join(dir, $"f{i}.bin")), $"f{i}.bin differs");
        await queue.ShutdownAsync(); // saves the list and stops its save timer, which would write into the next test's folder
        Check(File.Exists(Path.Join(dir, "data", "downloads.json")), "download list was not saved");
    });
}

static async Task ShutdownStartsNothing()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithDataDir(async dir =>
    {
        var settings = new AppSettings { DownloadFolder = dir, SortByCategory = false, MaxConcurrent = 1, DefaultConnections = 4 };
        var queue = new DownloadQueue(settings);
        var items = Enumerable.Range(0, 3).Select(i => queue.Add(new AddRequest(server.BaseUrl + $"/file?n={i}", FileName: $"f{i}.bin"))).ToList();
        await WaitUntil(() => items[0].Received >= 1 * MB, "the first download to get going");
        await queue.ShutdownAsync();

        void CheckStopped(string when)
        {
            Check(!items.Any(i => i.IsRunning), $"{when}: something is still running");
            var statuses = string.Join(", ", items.Select(i => i.Status));
            Check(statuses == "Paused, Queued, Queued", $"{when}: statuses were {statuses}");
            Check(!server.Log.Any(r => r.Path.Contains("n=1") || r.Path.Contains("n=2")), $"{when}: a queued download contacted the server");
            Check(Names(dir).SequenceEqual(["f0.bin.part", "f0.bin.part.dsm"]), $"{when}: files " + string.Join(", ", Names(dir)));
        }
        CheckStopped("right after shutdown");
        await Task.Delay(500);
        CheckStopped("500 ms later");

        var saved = Json.Read<List<DownloadRecord>>(Path.Join(dir, "data", "downloads.json"));
        var savedStatuses = saved is null ? "nothing" : string.Join(", ", saved.Select(r => r.Status));
        Check(savedStatuses == "Paused, Queued, Queued", "the saved list has " + savedStatuses);

        queue.Resume(items[1]);
        await Task.Delay(200);
        Check(items[1].Status == DownloadStatus.Queued && !items[1].IsRunning, "resume after shutdown starts nothing");
    });
}

static Task SegmentMath()
{
    var even = new Segment { Start = 0, End = 4 * MB - 1, Received = MB, Speed = 300 * KB };
    var half = Segments.SplitForHelper([even], 300 * KB)!;
    Check(even.End + 1 == half.Piece.Start && half.Piece.End == 4 * MB - 1, "pieces must tile the range");
    Check(Math.Abs(half.Piece.Start - 2.5 * MB) < 100 * KB, $"average split at {half.Piece.Start}");

    var slow = new Segment { Start = 0, End = MB - 1, Received = MB / 2, Speed = 20 * KB };
    var tail = Segments.SplitForHelper([slow], 400 * KB)!;
    Check(tail.Piece.Length > 0.9 * (MB / 2), "a fast helper should take most of a slow tail");

    var stalled = new Segment { Start = 0, End = MB - 1, Received = 1000, Speed = 0 };
    var all = Segments.SplitForHelper([stalled], 400 * KB)!;
    Check(all.Piece.Start == 1000 && stalled.IsDone, "a stalled segment hands over everything");

    var nearlyDone = new Segment { Start = 0, End = 200 * KB, Received = 10 * KB, Speed = 400 * KB };
    Check(Segments.SplitForHelper([nearlyDone], 400 * KB) is null, "not worth a new connection");

    Check(Segments.Plan(10 * MB, 8).Count == 8 && Segments.Plan(500 * KB, 8).Count == 1 && Segments.Plan(0, 8).Count == 0, "planning");
    return Task.CompletedTask;
}

static Task FileNames()
{
    Check(Http.Sanitize("a<b>:c\"d.txt") == "a_b__c_d.txt", Http.Sanitize("a<b>:c\"d.txt"));
    Check(Http.Sanitize("con.txt") == "_con.txt", "reserved names");
    Check(Http.Sanitize("  ") == "download", "empty names");
    Check(Http.Sanitize("invoice\u202Efdp.exe") == "invoicefdp.exe", "a right-to-left override can't disguise the extension");
    Check(Http.Sanitize("a\u200Bb\u2066c\uFEFF.txt") == "abc.txt", "zero-width and isolate characters are dropped");
    Check(Http.FileNameFromUrl(new Uri("http://x/a/setup%20v2.exe?token=1")) == "setup v2.exe", "URL names");
    Check(Categories.For("movie.mkv") == "Video" && Categories.For("x.unknown") == "Other", "categories");

    // The cases shared with the Node.js tests (test/file-names.json): both cleaners must give the same names.
    using var cases = JsonDocument.Parse(File.ReadAllText(Path.Join(AppContext.BaseDirectory, "file-names.json")));
    static string Escaped(string text) => string.Concat(text.Select(c => c is >= ' ' and < (char)0x7F ? c.ToString() : $"\\u{(int)c:X4}"));
    foreach (var pair in cases.RootElement.GetProperty("clean").EnumerateArray())
    {
        var (input, expected) = (pair[0].GetString()!, pair[1].GetString()!);
        var once = Http.Sanitize(input);
        Check(once == expected, $"'{Escaped(input)}' became '{Escaped(once)}', expected '{Escaped(expected)}'");
        Check(Http.Sanitize(expected) == expected, $"'{Escaped(expected)}' changes when cleaned again");
    }
    static string Build(JsonElement spec) =>
        string.Concat(Enumerable.Repeat(spec.GetProperty("repeat")[0].GetString()!, spec.GetProperty("repeat")[1].GetInt32()))
        + spec.GetProperty("tail").GetString();
    foreach (var spec in cases.RootElement.GetProperty("long").EnumerateArray())
    {
        var (input, expected) = (Build(spec), Build(spec.GetProperty("expect")));
        var once = Http.Sanitize(input);
        Check(once == expected, $"a {input.Length}-unit name became {once.Length} units ending '{Escaped(once[^Math.Min(8, once.Length)..])}'");
        Check(Http.Sanitize(expected) == expected, $"the shortened {expected.Length}-unit name changes when cleaned again");
    }
    foreach (var pair in cases.RootElement.GetProperty("risk").EnumerateArray())
    {
        var (name, expected) = (pair[0].GetString()!, pair[1].GetString()!);
        var risk = Http.RiskOf(name).ToString().ToLowerInvariant();
        Check(risk == expected, $"{name}: {risk}, expected {expected}");
    }
    Check(Http.Sanitize("a" + (char)0xD800 + "b.txt") == "a_b.txt", "half a surrogate pair is replaced");

    Check(Http.FitToFolder(@"C:\d", "short.txt") == "short.txt", "a short name is left alone");
    var folder36 = @"C:\" + new string('f', 33);
    var name202 = new string('n', 198) + ".bin";
    var fitted = Http.FitToFolder(folder36, name202);
    Check(fitted.Length == 200 && fitted.EndsWith(".bin"), $"{fitted.Length} units in a 36-character folder");
    Check(Path.Join(folder36, fitted).Length + " (999)".Length + ".part.dsm.tmp".Length == 256, "the longest helper path is 256 characters");
    var deep = Http.FitToFolder(@"C:\" + new string('f', 247), new string('n', 100) + ".pdf");
    Check(deep.Length == 32 && deep.EndsWith(".pdf"), $"a deep folder gives '{deep}'");

    Check(Http.DescribeRisk("report.pdf.exe") is { } warning && warning.Contains(".pdf") && warning.Contains(".exe"), "the disguise is named");
    Check(Http.DescribeRisk("setup.exe")?.Contains("program") == true, "a program is named");
    Check(Http.DescribeRisk("notes.txt") is null, "a document gets no warning");
    return Task.CompletedTask;
}

static async Task ServerNames()
{
    var body = RandomNumberGenerator.GetBytes(64 * KB);
    var rows = new (string Disposition, Func<string, bool> Expected, string Why)[]
    {
        ("attachment; filename*=UTF-8''invoice%E2%80%AEfdp.exe", n => n == "invoicefdp.exe", "an RFC 5987 name with a right-to-left override"),
        ("attachment; filename=\"=?UTF-8?B?aW52b2ljZeKArmZkcC5leGU=?=\"", n => n == "invoicefdp.exe", "a MIME-encoded name with a right-to-left override"),
        ("attachment; filename=\"report.pdf" + new string(' ', 40) + ".exe\"", n => n == "report.pdf .exe", "spaces that push the extension out of view"),
        ("attachment; filename=\"" + new string('a', 300) + ".pdf\"", n => n.EndsWith(".pdf") && n.Length < 300, "a name too long for the folder"),
        ("attachment; filename=CON.txt", n => n == "_CON.txt", "a reserved device name"),
        ("attachment; filename=\"trailing.exe. . \"", n => n == "trailing.exe", "dots and spaces Windows would drop"),
    };
    foreach (var (disposition, expected, why) in rows)
    {
        using var server = new RangeServer(body) { Disposition = disposition };
        await WithTemp(async dir =>
        {
            var d = New(server.BaseUrl + "/file", dir, 2);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, $"{why}: {d.Error}");
            Check(expected(d.FileName!), $"{why}: saved as '{d.FileName}'");
            Check(d.TargetPath!.Length + " (999)".Length + ".part.dsm.tmp".Length <= 259, $"{why}: a {d.TargetPath.Length}-character path");
            Check(Names(dir).SequenceEqual([d.FileName!]), $"{why}: files " + string.Join(", ", Names(dir)));
        });
    }

    using (var server = new RangeServer(body) { Disposition = "inline" })
    {
        await WithTemp(async dir =>
        {
            var d = New(server.BaseUrl + "/%E2%80%AEevil%2F..%5Cb.exe", dir, 2);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, d.Error);
            Check(d.FileName == "evil_.._b.exe", $"the name from the link was '{d.FileName}'");
            Check(Names(dir).SequenceEqual(["evil_.._b.exe"]), "files: " + string.Join(", ", Names(dir)));
        });
    }
}

static Task Formats()
{
    var culture = CultureInfo.CurrentCulture;
    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture; // "6.00", not "6,00"
    try
    {
        const double MiB = MB, TiB = 1024.0 * 1024 * MB;
        (long?, string)[] table =
        [
            (null, "Unknown"), (0, "0 B"), (1023, "1023 B"), (1024, "1.00 KB"), (1536, "1.50 KB"), (10239, "10.0 KB"),
            ((long)(6 * MiB), "6.00 MB"), ((long)(6.03 * MiB), "6.03 MB"), ((long)(6.1 * MiB), "6.10 MB"),
            ((long)(99.94 * MiB), "99.9 MB"), ((long)(99.96 * MiB), "100 MB"), ((long)(1023.4 * MiB), "1023 MB"),
            ((long)(1023.6 * MiB), "1.00 GB"), ((long)(5000 * TiB), "5000 TB"),
        ];
        foreach (var (bytes, text) in table) Check(Dsm.Ui.Format.Bytes(bytes) == text, $"{bytes}: '{Dsm.Ui.Format.Bytes(bytes)}', expected '{text}'");

        var widths = new HashSet<int>();
        for (var b = (long)(5.9 * MiB); b <= (long)(6.2 * MiB); b += KB) widths.Add(Dsm.Ui.Format.Bytes(b).Length);
        Check(widths.Count == 1, "widths between 5.9 and 6.2 MB: " + string.Join(", ", widths));

        Check(Dsm.Ui.Format.Speed(0.4) == "", "an idle speed is empty by default");
        Check(Dsm.Ui.Format.Speed(0.4, "0 B/s") == "0 B/s", "an idle speed with its own text");
        Check(Dsm.Ui.Format.Speed(1536) == "1.50 KB/s", Dsm.Ui.Format.Speed(1536));
        Check(Dsm.Ui.Format.Limit(256 * KB) == "256 KB/s" && Dsm.Ui.Format.Limit(MB) == "1 MB/s" && Dsm.Ui.Format.Limit(3 * MB / 2) == "1.5 MB/s",
            $"limits: {Dsm.Ui.Format.Limit(256 * KB)}, {Dsm.Ui.Format.Limit(MB)}, {Dsm.Ui.Format.Limit(3 * MB / 2)}");

        var cancelled = new DownloadItem(new DownloadRecord { Url = "http://example.com/a.bin", Status = DownloadStatus.Cancelled, Size = MB, Received = MB / 2 });
        Check(Dsm.Ui.Format.Percent(cancelled) == "", "a cancelled download shows no percentage");
    }
    finally
    {
        CultureInfo.CurrentCulture = culture;
    }
    return Task.CompletedTask;
}

static Task ClipboardRestores()
{
    const string link = "https://example.com/files/movie.mkv";

    // Wispr Flow: you copied a link earlier; dictating puts text on the clipboard, pastes it, then restores the link.
    var filter = new ClipboardLinkFilter();
    Check(filter.Offer(link) == link, "a newly copied link is offered");
    Check(filter.Offer("Let's meet at five tomorrow") is null, "dictated text is not a link");
    Check(filter.Offer(link) is null, "the restored link must not be offered again");
    Check(filter.Offer("https://example.com/about") is null, "ordinary pages are not offered");

    var startup = new ClipboardLinkFilter();
    startup.MarkSeen(link);
    Check(startup.Offer(link) is null, "a link already on the clipboard at startup is never offered");

    var listed = new ClipboardLinkFilter { AlreadyInList = url => url == link };
    Check(listed.Offer(link) is null, "a link already in the download list is not offered");

    var privateContent = new ClipboardLinkFilter();
    Check(privateContent.Offer(link, excludedByOwner: true) is null, "content marked private is not offered");
    Check(privateContent.Offer(link) is null, "...nor when it is restored later");

    var disabled = new ClipboardLinkFilter();
    Check(disabled.Offer(link, enabled: false) is null && disabled.Offer(link) is null, "links seen while catching was off stay quiet");

    Check(new ClipboardLinkFilter().Offer("  https://example.com/a.zip \r\n") == "https://example.com/a.zip", "surrounding whitespace is ignored");
    return Task.CompletedTask;
}

static Task BrowserStatusRules()
{
    const string me = @"C:\Apps\DSM\DownloadSpeedManager.exe";
    var now = new DateTime(2026, 12, 11, 12, 0, 0, DateTimeKind.Utc);
    var fresh = new BrowserSeenInfo(now.AddMinutes(-5), true, "1.2.1");
    BrowserState Describe(bool ticked, bool applied, bool installed, string? registered, BrowserSeenInfo? seen) =>
        BrowserIntegration.Describe(ticked, applied, new BrowserFacts(installed, registered, seen), me, now);

    Check(Describe(false, true, true, me, fresh) == BrowserState.Off, "1: an unticked box wins over a fresh record");
    Check(Describe(true, false, true, me, fresh) == BrowserState.PendingOn, "2: ticked but not saved yet");
    Check(Describe(true, true, false, null, null) == BrowserState.NotFound, "3: never seen and not installed");
    Check(Describe(true, true, false, null, fresh) == BrowserState.NotRegistered, "3: a seen record proves the browser is installed");
    Check(Describe(true, true, true, null, null) == BrowserState.NotRegistered, "4: no registration");
    Check(Describe(true, true, true, @"D:\Other\DownloadSpeedManager.exe", fresh) == BrowserState.OtherCopy, "5: another copy wins over a fresh record");
    Check(Describe(true, true, true, @"c:\apps\dsm\downloadspeedmanager.exe", null) == BrowserState.Ready, "6: registered here (any case), never seen");
    Check(Describe(true, true, true, me, fresh with { Enabled = false }) == BrowserState.ExtensionPaused, "7: the extension's switch is off");
    Check(Describe(true, true, true, me, fresh) == BrowserState.Connected, "8: seen within 45 minutes");
    Check(Describe(true, true, true, me, fresh with { Enabled = null }) == BrowserState.Connected, "8: an older extension that doesn't send its switch");
    Check(Describe(true, true, true, me, fresh with { At = now.AddMinutes(-46) }) == BrowserState.SeenEarlier, "9: seen 46 minutes ago");

    foreach (var state in Enum.GetValues<BrowserState>())
    {
        var text = BrowserIntegration.Text(state, fresh);
        Check(text.Contains("connected") == (state == BrowserState.Connected), $"{state}: '{text}'");
    }

    // The second line: an extension that is not the one this app ships.
    static string? Note(BrowserState state, BrowserSeenInfo? seen, string? bundled) => BrowserIntegration.ExtensionNote(state, seen, bundled);
    var current = fresh with { Extension = "1.5.1", Code = "1.5.1", Self = "current" }; // what a 1.5.1 extension sends
    Check(Note(BrowserState.Connected, current, "1.5.1") is null, "the same version: nothing to say");
    Check(Note(BrowserState.Connected, current, "1.5") is null, "an extension newer than the app is left alone");
    Check(Note(BrowserState.Connected, current with { Extension = "1.5.1.0" }, "1.5.1") is null, "1.5.1.0 is 1.5.1");
    Check(Note(BrowserState.Connected, current with { Extension = "1.10.0", Code = "1.10.0" }, "1.9.0") is null, "by number: 1.10 is newer than 1.9");
    Check(Note(BrowserState.Connected, current, "1.6.0") is { } behind && behind.Contains("still version 1.5.1") && behind.Contains("1.6.0") && behind.Contains("few minutes"), "older: it says both versions");
    Check(Note(BrowserState.Connected, fresh, "1.5.1") is { } old && old.Contains("still version 1.2.1") && old.Contains("30 minutes"), "an extension from before 1.5.1 looks every 30 minutes");
    Check(Note(BrowserState.ExtensionPaused, current with { Enabled = false }, "1.6.0") is not null, "also while its switch is off");
    Check(Note(BrowserState.Connected, current with { Self = "elsewhere" }, "1.6.0") is { } other && other.Contains("another folder"), "added from another folder");
    Check(Note(BrowserState.Connected, current with { Self = "stuck" }, "1.6.0") is { } stuck && stuck.Contains("Reload it"), "a reload that didn't help");
    Check(Note(BrowserState.Connected, current with { Self = "store" }, "1.6.0") is null, "a store copy is the browser's to update");
    // Seen in Chrome and Edge 158: after an update with the browser closed, the new manifest runs with the old worker.
    Check(Note(BrowserState.Connected, fresh with { Extension = "1.5.1" }, "1.5.1") is { } stale && stale.Contains("background part of an older version"), "the new manifest with a worker that doesn't say its code");
    Check(Note(BrowserState.Connected, current with { Code = "1.5.0" }, "1.5.1") is null, "a worker that knows it is older reloads by itself: nothing to say");
    Check(Note(BrowserState.Connected, current with { Extension = null }, "1.6.0") is null, "an extension that didn't say its version");
    Check(Note(BrowserState.Connected, current, null) is null && Note(BrowserState.Connected, null, "1.6.0") is null, "nothing known: nothing said");
    foreach (var state in Enum.GetValues<BrowserState>().Where(s => s is not (BrowserState.Connected or BrowserState.ExtensionPaused)))
        Check(Note(state, current, "1.6.0") is null, $"{state}: no note when the browser's extension isn't talking");
    Check(BrowserSeen.ParseVersion("1.4") == new Version(1, 4, 0, 0) && BrowserSeen.ParseVersion("1.4.0.7") == new Version(1, 4, 0, 7), "versions are padded with zeros");
    Check(BrowserSeen.ParseVersion("1.4.0-beta") is null && BrowserSeen.ParseVersion("") is null && BrowserSeen.ParseVersion(null) is null && BrowserSeen.ParseVersion("99999999999.0") is null, "not versions");
    return Task.CompletedTask;
}

static async Task BrowserSeenRecords()
{
    await WithTemp(dir =>
    {
        var folder = Path.Join(dir, "native-messaging");
        BrowserSeen.FolderOverride = folder;
        try
        {
            static object Ping(string json, bool firefox = false)
            {
                using var document = JsonDocument.Parse(json);
                return NativeHost.Handle(document.RootElement.Clone(), firefox);
            }
            static bool Ok(object reply) => JsonDocument.Parse(JsonSerializer.Serialize(reply)).RootElement.GetProperty("ok").GetBoolean();

            Check(Ok(Ping("""{"type":"ping","browser":"Brave","enabled":false,"extension":"1.2.1"}""")), "ping answers ok");
            var brave = BrowserSeen.Read("Brave");
            Check(brave is { Enabled: false, Extension: "1.2.1" }, $"Brave record: {brave}");
            Check(Math.Abs((DateTime.UtcNow - brave!.At).TotalSeconds) < 5, $"recorded at {brave.At:o}");

            Ping("""{"type":"ping","browser":"..\\..\\evil"}""");
            Check(Names(folder).SequenceEqual(["seen-brave.json", "seen-other.json"]), "an unknown name is 'Other': " + string.Join(", ", Names(folder)));
            Check(Names(dir).Length == 0, "nothing is written outside the folder");

            Ping("""{"type":"ping"}""", firefox: true);
            Check(BrowserSeen.Read("Firefox") is { Enabled: null }, "Firefox is known from the host's arguments");

            Ping("""{"type":"ping","browser":"edge","extension":"<script>"}""");
            Check(BrowserSeen.Read("Edge") is { Extension: null }, "a version that isn't one is not stored");

            Ping("""{"type":"ping","browser":"Chrome","enabled":true,"extension":"1.5.1","code":"1.5.1","self":"elsewhere"}""");
            Check(BrowserSeen.Read("Chrome") is { Extension: "1.5.1", Code: "1.5.1", Self: "elsewhere" }, "what the extension says about its own version is kept");
            Ping("""{"type":"ping","browser":"Chrome","enabled":true,"extension":"1.5.1","code":"1.5.1","self":"current"}""");
            Check(BrowserSeen.Read("Chrome") is { Self: "current" }, "a new answer replaces the record within the minute");
            Ping("""{"type":"ping","browser":"Chrome","enabled":true,"extension":"1.5.1","code":"../x","self":"<b>anything</b>"}""");
            Check(BrowserSeen.Read("Chrome") is { Self: null, Code: null }, "only versions and the known answers are stored");
            Check(BrowserSeen.Read("Brave") is { Self: null, Code: null }, "a record from an older extension has neither");

            var blocker = Path.Join(dir, "a file");
            File.WriteAllText(blocker, "");
            BrowserSeen.FolderOverride = Path.Join(blocker, "native-messaging");
            Check(Ok(Ping("""{"type":"ping","browser":"Chrome"}""")), "the ping answers ok even when the record can't be written");
        }
        finally
        {
            BrowserSeen.FolderOverride = null;
        }
        return Task.CompletedTask;
    });
}

static Task UpdateBasics()
{
    Check(UpdateManifest.TryParseVersion("v1.2.3", out var tagged) && tagged == new Version(1, 2, 3), "v-prefixed tags");
    Check(UpdateManifest.TryParseVersion("10.0.1", out var ten) && ten > new Version(9, 9, 9), "numeric, not alphabetical, order");
    Check(!UpdateManifest.TryParseVersion("1.2", out _), "needs three parts");
    Check(!UpdateManifest.TryParseVersion("1.2.3-beta", out _), "pre-releases are not offered as updates");
    Check(!UpdateManifest.TryParseVersion("99999999999.0.0", out _), "overflow is rejected, not thrown");
    var keys = UpdateService.PublicKeys().ToList();
    Check(keys.Count > 0, "the app must embed at least one update key");
    foreach (var publicKey in keys)
    {
        using var key = ECDsa.Create();
        key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
        Check(key.KeySize == 256, "update keys are P-256");
    }
    return Task.CompletedTask;
}

static Task VersionStrings()
{
    // Local builds are 1.0.0 and releases take the tag's number, so only the agreement inside the app is checked;
    // CI compares package.json and the extension's manifest with the CHANGELOG.
    Check(Http.UserAgent.EndsWith("DownloadSpeedManager/" + AppPaths.VersionText), Http.UserAgent);
    Check(UpdateService.CurrentVersion == AppPaths.Version, "the updater uses the app's version");
    Check(AppPaths.VersionText == AppPaths.Version.ToString(3), AppPaths.VersionText);

    var previous = BrowserSeen.FolderOverride;
    BrowserSeen.FolderOverride = Path.Join(Path.GetTempPath(), "dsm-test-" + Guid.NewGuid().ToString("N"));
    try
    {
        using var ping = JsonDocument.Parse("""{"type":"ping"}""");
        var reply = JsonDocument.Parse(JsonSerializer.Serialize(NativeHost.Handle(ping.RootElement, firefox: false))).RootElement;
        Check(reply.GetProperty("version").GetString() == AppPaths.VersionText, "ping version: " + reply.GetProperty("version"));
        Check(reply.GetProperty("appVersion").GetString() == AppPaths.VersionText, "ping appVersion");
        Check(reply.GetProperty("protocol").GetInt32() == 1, "ping protocol"); // the number on the wire: the extension knows it as 1
        // The extension this copy ships: the folder next to the app (or the source tree), and the version in its manifest.
        var bundled = BrowserIntegration.BundledExtension();
        Check(bundled is { Version: not null } && File.Exists(Path.Join(bundled.Value.Folder, "manifest.json")), $"bundled extension: {bundled}");
        Check(reply.GetProperty("extensionVersion").GetString() == bundled!.Value.Version, "ping extensionVersion: " + reply.GetProperty("extensionVersion"));
        Check(reply.GetProperty("extensionDir").GetString() == bundled.Value.Folder, "ping extensionDir");
        var manifest = Path.Join(BrowserSeen.FolderOverride, "manifest.json");
        Directory.CreateDirectory(BrowserSeen.FolderOverride);
        File.WriteAllText(manifest, """{ "version": "1.5.1" }""");
        Check(BrowserIntegration.ManifestVersion(manifest) == "1.5.1", "a manifest's version is read");
        File.WriteAllText(manifest, """{ "version": "1.5.1-beta" }""");
        Check(BrowserIntegration.ManifestVersion(manifest) is null, "a version that isn't one is not passed on");
        File.WriteAllText(manifest, "{ half a file");
        Check(BrowserIntegration.ManifestVersion(manifest) is null && BrowserIntegration.ManifestVersion(manifest + ".missing") is null, "an unreadable manifest is no version");
    }
    finally
    {
        try { Directory.Delete(BrowserSeen.FolderOverride, recursive: true); } catch { /* best effort */ }
        BrowserSeen.FolderOverride = previous;
    }
    return Task.CompletedTask;
}

static async Task UpdateAvailable()
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    string[] trusted = [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())];
    var setup = RandomNumberGenerator.GetBytes(300 * KB);
    using var server = new FeedServer();
    server.Files["/download/v1.4.0/DownloadSpeedManager-Setup-1.4.0.exe"] = setup;
    var manifest = FeedServer.Manifest("1.4.0", server.BaseUrl + "/download/v1.4.0/DownloadSpeedManager-Setup-1.4.0.exe", setup);
    server.Publish(manifest, key);

    var check = await UpdateService.CheckAsync(server.Feed, trusted, new Version(1, 3, 2));
    Check(check.State == UpdateState.Available, $"expected an update, got {check.State}: {check.Error}");
    Check(check.Manifest?.Version == "1.4.0", "manifest version");
    await WithTemp(async dir =>
    {
        var reports = new List<double>();
        var path = await UpdateService.DownloadSetupAsync(check.Manifest!, new SyncProgress<double>(reports.Add), folder: dir);
        Check(Same(setup, path), "installer content differs");
        Check(Path.GetFileName(path) == "DownloadSpeedManager-Setup-1.4.0.exe", "installer name");
        Check(reports.Count > 0 && reports[^1] >= 1, "progress reaches 100%");
    });

    // The installer's name comes from the manifest's address. Whatever that says, the file stays in its folder.
    server.Files["/download/C:evil.exe"] = setup;
    await WithTemp(async dir =>
    {
        var odd = FeedServer.Manifest("1.4.0", server.BaseUrl + "/download/C:evil.exe", setup);
        var path = await UpdateService.DownloadSetupAsync(odd, null, folder: dir);
        Check(Path.GetDirectoryName(path) == dir && Path.GetFileName(path) == "C_evil.exe" && Same(setup, path), $"saved as {path}");
    });

    // A folder that can't be emptied is not used: the installer is alone in the folder it is run from.
    await WithTemp(async dir =>
    {
        var usual = Path.Join(dir, "update");
        Directory.CreateDirectory(usual);
        string path;
        using (new FileStream(Path.Join(usual, "left.dll"), FileMode.Create, FileAccess.Write, FileShare.None))
            path = await UpdateService.DownloadSetupAsync(check.Manifest!, null, folder: usual);
        var used = Path.GetDirectoryName(path)!;
        Check(used != usual && Directory.GetFileSystemEntries(used).Length == 1 && Same(setup, path), $"saved as {path}");
        path = await UpdateService.DownloadSetupAsync(check.Manifest!, null, folder: usual);
        Check(Path.GetDirectoryName(path) == usual && Directory.GetFileSystemEntries(usual).Length == 1, "the usual folder is used again once it can be emptied");
    });

    // Key rotation: the app trusts both keys for a while, so releases signed with the new key still install.
    using var next = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    server.Publish(manifest, next);
    var rotated = await UpdateService.CheckAsync(server.Feed, [.. trusted, Convert.ToBase64String(next.ExportSubjectPublicKeyInfo())], new Version(1, 3, 2));
    Check(rotated.State == UpdateState.Available, "a release signed with the second listed key is accepted");
}

static async Task UpdateRefused()
{
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var stranger = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    string[] trusted = [Convert.ToBase64String(key.ExportSubjectPublicKeyInfo())];
    var current = new Version(1, 3, 2);
    using var server = new FeedServer();
    var manifest = FeedServer.Manifest("2.0.0", server.BaseUrl + "/setup.exe", [1, 2, 3]);

    const string unsigned = "isn't signed by the developer";
    async Task Expect(UpdateState state, string why, string? error = null)
    {
        var check = await UpdateService.CheckAsync(server.Feed, trusted, current);
        Check(check.State == state, $"{why} (got {check.State}: {check.Error})");
        Check(error is null || check.Error?.Contains(error) == true, $"{why}: unexpected reason '{check.Error}'");
        if (state == UpdateState.Failed) Check(check.Manifest is null, why + ": nothing from the manifest may be used");
    }

    server.Publish(manifest, key);
    await Expect(UpdateState.Available, "the correctly signed manifest is accepted");

    server.Publish(manifest, stranger);
    await Expect(UpdateState.Failed, "a manifest signed by another key is refused", unsigned);

    server.Publish(manifest, key);
    var signed = Encoding.UTF8.GetString(server.Files["/latest/latest.json"]);
    server.Files["/latest/latest.json"] = Encoding.UTF8.GetBytes(signed.Replace(server.BaseUrl + "/setup.exe", "https://evil.example/setup.exe"));
    await Expect(UpdateState.Failed, "a manifest changed after signing is refused", unsigned);

    server.Publish(manifest, key);
    server.Files["/latest/latest.json.sig"] = "not a signature"u8.ToArray();
    await Expect(UpdateState.Failed, "a malformed signature is refused", unsigned);

    server.Files.TryRemove("/latest/latest.json.sig", out _);
    await Expect(UpdateState.Failed, "a missing signature is refused", unsigned);

    server.Publish(FeedServer.Manifest("1.3.2", server.BaseUrl + "/setup.exe", [1]), key);
    await Expect(UpdateState.UpToDate, "the same version is not offered");
    server.Publish(FeedServer.Manifest("1.0.0", server.BaseUrl + "/setup.exe", [1]), key);
    await Expect(UpdateState.UpToDate, "an older, correctly signed release never downgrades");

    server.Files.Clear();
    var none = await UpdateService.CheckAsync(server.Feed, trusted, current);
    Check(none.State == UpdateState.Failed && none.Error == "No release has been published yet.", "no release yet: " + none.Error);
}

static async Task UpdateBadInstaller()
{
    var setup = RandomNumberGenerator.GetBytes(64 * KB);
    using var server = new FeedServer();
    var manifest = FeedServer.Manifest("1.4.0", server.BaseUrl + "/setup.exe", setup);
    await WithTemp(async dir =>
    {
        var altered = (byte[])setup.Clone();
        altered[100] ^= 0xFF;
        server.Files["/setup.exe"] = altered;
        await Throws<InvalidDataException>(() => UpdateService.DownloadSetupAsync(manifest, null, folder: dir), "an altered installer is rejected");
        Check(!Directory.Exists(dir) || Directory.GetFiles(dir).Length == 0, "the rejected installer is deleted");

        server.Files["/setup.exe"] = [.. setup, .. "appended"u8.ToArray()];
        await Throws<InvalidDataException>(() => UpdateService.DownloadSetupAsync(manifest, null, folder: dir), "a longer installer is rejected");

        var plainHttp = FeedServer.Manifest("1.4.0", "http://example.com/setup.exe", setup);
        await Throws<InvalidDataException>(() => UpdateService.DownloadSetupAsync(plainHttp, null, folder: dir), "plain HTTP downloads are refused");
    });
}

static Task UpdateCommand()
{
    Check(CommandLine.Parse(["--update"]).Type == "update", "--update");
    Check(CommandLine.Parse(["/update"]).Type == "update", "/update");
    Check(CommandLine.Parse(["--update", "https://example.com/a.zip"]).Type == "update", "a link doesn't turn an update into a download");
    Check(CommandLine.Parse(["https://example.com/a.zip"]).Type == "add", "a bare link still adds a download");
    var sum = CommandLine.Parse(["/d", "https://example.com/a.zip", "--checksum", "SHA256: " + new string('a', 64)]);
    Check(sum is { Type: "add", Checksum: var given } && given == "SHA256: " + new string('a', 64), "--checksum goes with the download, as typed");
    return Task.CompletedTask;
}

static Task IsolatedCopy()
{
    // Pure checks only: never call BrowserIntegration.Register() or Startup.Apply() here. If the guard
    // were missing, the test itself would rewrite the real registry.
    Check(AppPaths.IsolatedFolders(null) is null && AppPaths.IsolatedFolders("") is null, "no DSM_DATA_DIR, no isolation");
    var folders = AppPaths.IsolatedFolders(@"X:\dev data");
    Check(folders == (@"X:\dev data", @"X:\dev data\local"), $"folders were {folders}");

    var (dataDir, localDir) = (AppPaths.DataDir, AppPaths.LocalDir);
    try
    {
        AppPaths.Isolated = false;
        AppPaths.UseDataDir(null);
        Check(!AppPaths.Isolated && AppPaths.DataDir == dataDir && AppPaths.LocalDir == localDir, "an unset DSM_DATA_DIR changes nothing");
        AppPaths.UseDataDir(@"X:\dev data");
        Check(AppPaths.Isolated, "DSM_DATA_DIR marks the copy as isolated");
        Check(AppPaths.DataDir == @"X:\dev data" && AppPaths.LocalDir == @"X:\dev data\local", "both folders move into the test folder");
    }
    finally
    {
        AppPaths.DataDir = dataDir;
        AppPaths.LocalDir = localDir;
        AppPaths.Isolated = true; // as set at the top: no test may touch the real registry
    }
    return Task.CompletedTask;
}

static async Task BackgroundErrorsLogged()
{
    var previous = AppPaths.DataDir;
    await WithTemp(async dir =>
    {
        AppPaths.DataDir = Path.Join(dir, "data");
        try
        {
            ErrorLog.HookBackground();
            ErrorLog.HookBackground(); // safe twice
            var marker = Guid.NewGuid().ToString("N");
            ErrorLog.Write(new InvalidOperationException("boom-1 " + marker), "test");
            var text = File.ReadAllText(ErrorLog.FilePath);
            Check(text.Contains("boom-1") && text.Contains("test") && text.Contains($"[{AppPaths.VersionText}]"), "entry content: " + text);
            Check(Regex.IsMatch(text, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} [+-]\d{2}:\d{2} "), "the time states its offset: " + text.Split('\n')[0]);

            ErrorLog.Write(new InvalidOperationException("twice " + marker), "test");
            ErrorLog.Write(new InvalidOperationException("twice " + marker), "test");
            Check(Regex.Matches(File.ReadAllText(ErrorLog.FilePath), "twice " + marker).Count == 1, "a repeat within a minute is written once");

            var taskMarker = "boom-task " + marker;
            ForgetFaultedTask(taskMarker);
            var deadline = Stopwatch.StartNew();
            while (!File.ReadAllText(ErrorLog.FilePath).Contains(taskMarker))
            {
                if (deadline.Elapsed.TotalSeconds > 5) throw new Exception("an unobserved task exception was not logged");
                GC.Collect();
                GC.WaitForPendingFinalizers();
                await Task.Delay(20);
            }

            File.AppendAllText(ErrorLog.FilePath, new string('x', 1024 * 1024 + 10));
            ErrorLog.Write(new InvalidOperationException("after rotation " + marker), "test");
            var dataDir = Path.Join(dir, "data");
            Check(File.Exists(Path.Join(dataDir, "errors.old.log")), "a full log moves to errors.old.log");
            Check(new FileInfo(ErrorLog.FilePath).Length < 64 * 1024, "the new log starts small");

            var blocker = Path.Join(dir, "a file");
            File.WriteAllText(blocker, "");
            AppPaths.DataDir = Path.Join(blocker, "data");
            ErrorLog.Write(new InvalidOperationException("nowhere to write " + marker), "test"); // must not throw
        }
        finally
        {
            AppPaths.DataDir = previous;
        }
    });
}

[MethodImpl(MethodImplOptions.NoInlining)]
static void ForgetFaultedTask(string message)
{
    var task = Task.Run(() => throw new InvalidOperationException(message));
    SpinWait.SpinUntil(() => task.IsCompleted);
}

static async Task ListenerErrorsContained()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    var previous = AppPaths.DataDir;
    await WithTemp(async dir =>
    {
        AppPaths.DataDir = Path.Join(dir, "data");
        try
        {
            var folder = Path.Join(dir, "files");
            var d = New(server.BaseUrl + "/file", folder, 4);
            var marker = "listener " + Guid.NewGuid().ToString("N");
            d.StatusChanged += _ => throw new InvalidOperationException(marker);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, $"status {d.Status}: {d.Error}");
            Check(Same(body, d.TargetPath!), "content differs");
            Check(File.Exists(ErrorLog.FilePath) && File.ReadAllText(ErrorLog.FilePath).Contains(marker), "the listener's error is logged");
        }
        finally
        {
            AppPaths.DataDir = previous;
        }
    });
}

static async Task SecretsAtRest()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body) { Accepts = head => head.Contains("Cookie: session=SECRET-COOKIE") };
    await WithDataDir(async dir =>
    {
        var list = Path.Join(dir, "data", "downloads.json");
        await SaveSignedInDownload(server, dir);
        var text = File.ReadAllText(list);
        Check(!text.Contains("SECRET-COOKIE") && !text.Contains("SECRET-TOKEN"), "the list holds a readable secret:\n" + text);
        Check(text.Contains("\"secrets\": \"dpapi:") && text.Contains("https://example.com/page"), "the list lacks the protected text or the referer:\n" + text);

        var queue = SecretsQueue(dir);
        queue.Load();
        var bytes = File.ReadAllBytes(list);
        queue.Flush();
        Check(File.ReadAllBytes(list).SequenceEqual(bytes), "an unchanged list is written byte for byte the same");
        var item = queue.Items.Single();
        Check(item.Headers.GetValueOrDefault("cookie") == "session=SECRET-COOKIE", "the cookie is back after loading");
        Check(item.Headers.GetValueOrDefault("authorization") == "Bearer SECRET-TOKEN", "Authorization is back after loading");
        Check(!item.SecretsUnreadable, "readable on this account");

        queue.Resume(item);
        await WaitUntil(() => item.Status is DownloadStatus.Completed or DownloadStatus.Error, "the download to finish");
        Check(item.Status == DownloadStatus.Completed, $"the server wanted the cookie: {item.Error}");
        await queue.ShutdownAsync();
        text = File.ReadAllText(list);
        Check(text.Contains("\"secrets\": null") && !text.Contains("SECRET"), "a finished download keeps its sign-in:\n" + text);
        Check(item.Headers.ContainsKey("referer") && !item.Headers.ContainsKey("cookie") && !item.Headers.ContainsKey("authorization"),
            "headers in memory: " + string.Join(", ", item.Headers.Keys));
    });
}

static async Task SecretsMigration()
{
    await WithDataDir(dir =>
    {
        var list = Path.Join(dir, "data", "downloads.json");
        Directory.CreateDirectory(Path.GetDirectoryName(list)!);
        File.WriteAllText(list, $$"""
            [
              { "id": "paused", "url": "http://127.0.0.1:9/a.bin", "folder": {{JsonSerializer.Serialize(dir)}}, "status": "Paused",
                "headers": { "cookie": "session=OLD-PLAIN", "referer": "http://127.0.0.1:9/page" } },
              { "id": "done", "url": "http://127.0.0.1:9/b.bin", "fileName": "b.bin", "folder": {{JsonSerializer.Serialize(dir)}}, "status": "Completed",
                "headers": { "cookie": "session=OLD-PLAIN", "authorization": "Basic OLD-PLAIN" } }
            ]
            """);
        var queue = SecretsQueue(dir);
        queue.Load();
        var text = File.ReadAllText(list);
        Check(!text.Contains("OLD-PLAIN"), "the converted list still holds the cookie:\n" + text);
        Check(text.Contains("\"secrets\": \"dpapi:") && text.Contains("http://127.0.0.1:9/page"), "the paused download keeps its sign-in and referer:\n" + text);
        Check(queue.Find("paused")!.Headers.GetValueOrDefault("cookie") == "session=OLD-PLAIN", "the paused download has its cookie in memory");
        var done = queue.Find("done")!;
        Check(!done.Headers.ContainsKey("cookie") && !done.Headers.ContainsKey("authorization"), "the finished download dropped its sign-in");
        return Task.CompletedTask;
    });
}

static async Task SecretsUnreadableElsewhere()
{
    var body = RandomNumberGenerator.GetBytes(256 * KB);
    using var server = new RangeServer(body) { Accepts = head => head.Contains("Cookie: session=SECRET-COOKIE") };
    var variants = new (string Name, Action<DownloadRecord> Change)[]
    {
        ("a damaged list", r => r.Secrets = Damage(r.Secrets!)),
        ("a record moved to another site", r => r.Url = r.Url.Replace("127.0.0.1", "localhost")),
    };
    foreach (var (name, change) in variants)
    {
        await WithDataDir(async dir =>
        {
            var list = Path.Join(dir, "data", "downloads.json");
            await SaveSignedInDownload(server, dir);
            var records = Json.Read<List<DownloadRecord>>(list)!;
            change(records[0]);
            Json.WriteAtomic(list, records);

            var queue = SecretsQueue(dir);
            queue.Load();
            var item = queue.Items.Single();
            Check(item.Headers.ContainsKey("referer") && !item.Headers.ContainsKey("cookie"), $"{name}: headers " + string.Join(", ", item.Headers.Keys));
            Check(item.SecretsUnreadable, $"{name}: the sign-in is reported unreadable");
            queue.Flush();
            Check(Json.Read<List<DownloadRecord>>(list)![0].Secrets == records[0].Secrets, $"{name}: the protected text is kept as it was");

            if (records[0].Url.Contains("127.0.0.1"))
            {
                queue.Resume(item);
                await WaitUntil(() => item.Status is DownloadStatus.Completed or DownloadStatus.Error, "the download to stop");
                Check(item.Status == DownloadStatus.Error && item.Error?.Contains("403") == true && item.Error.Contains("can't be read on this PC"),
                    $"{name}: {item.Status}: {item.Error}");
            }
            await queue.ShutdownAsync();
        });
    }

    await WithDataDir(async dir =>
    {
        Secrets.ProtectOverride = (_, _) => throw new CryptographicException("no profile");
        try
        {
            await SaveSignedInDownload(server, dir);
            var text = File.ReadAllText(Path.Join(dir, "data", "downloads.json"));
            Check(!text.Contains("SECRET") && text.Contains("\"secrets\": null"), "when Windows can't encrypt, nothing secret is written:\n" + text);
            Check(File.Exists(ErrorLog.FilePath) && !File.ReadAllText(ErrorLog.FilePath).Contains("SECRET"), "one log line, without the value");
        }
        finally
        {
            Secrets.ProtectOverride = null;
        }
    });

    Check(Secrets.Protect(new Dictionary<string, string> { ["referer"] = "https://example.com/" }, "https://example.com/a") is null, "no secrets, nothing to protect");
    foreach (var text in new[] { null, "plain", "dpapi:", "dpapi:not base64!" })
        Check(Secrets.Unprotect(text, "https://example.com/a") is null, $"'{text}' is not readable");

    static string Damage(string text)
    {
        var chars = text.ToCharArray();
        for (int i = chars.Length / 2, changed = 0; changed < 8; i++)
        {
            if (!char.IsAsciiLetter(chars[i])) continue;
            chars[i] = chars[i] == 'A' ? 'B' : 'A';
            changed++;
        }
        return new string(chars);
    }
}

/// <summary>A paused download with a cookie, Authorization and a referer, saved to the list in <paramref name="dir"/>\data.</summary>
static async Task SaveSignedInDownload(RangeServer server, string dir)
{
    var queue = SecretsQueue(dir);
    queue.Add(new AddRequest(server.BaseUrl + "/file", Headers: new Dictionary<string, string>
    {
        ["cookie"] = "session=SECRET-COOKIE",
        ["authorization"] = "Bearer SECRET-TOKEN",
        ["referer"] = "https://example.com/page",
    }, StartNow: false));
    await queue.ShutdownAsync(); // saves the list and stops its save timer
}

static DownloadQueue SecretsQueue(string dir) =>
    new(new AppSettings { DownloadFolder = Path.Join(dir, "files"), SortByCategory = false, MaxConcurrent = 2 });

/// <summary>A temporary folder that is also the data folder (dir\data), put back afterwards.</summary>
static async Task WithDataDir(Func<string, Task> run)
{
    var previous = AppPaths.DataDir;
    await WithTemp(async dir =>
    {
        AppPaths.DataDir = Path.Join(dir, "data");
        try { await run(dir); }
        finally { AppPaths.DataDir = previous; }
    });
}

static async Task MarkRules()
{
    Check(MarkOfTheWeb.CleanUrl("https://user:pw@example.com/a/b.zip?token=SECRET#part") == "https://example.com/a/b.zip", "user name, query and fragment are left out");
    Check(MarkOfTheWeb.CleanUrl("http://example.com:80/x.bin") == "http://example.com/x.bin", "a default port is left out");
    Check(MarkOfTheWeb.CleanUrl("http://example.com:8080/x.bin") == "http://example.com:8080/x.bin", "another port is kept");
    Check(MarkOfTheWeb.CleanUrl("http://[::1]:8080/x.bin") == "http://[::1]:8080/x.bin", "IPv6: " + MarkOfTheWeb.CleanUrl("http://[::1]:8080/x.bin"));
    var international = $"https://b{(char)0xFC}cher.example/{(char)0x444}.zip";
    Check(MarkOfTheWeb.CleanUrl(international) == "https://xn--bcher-kva.example/%D1%84.zip", "IDN: " + MarkOfTheWeb.CleanUrl(international));
    foreach (var bad in new[] { "ftp://example.com/a.zip", "javascript:alert(1)", "not a link", null, "https://example.com/" + new string('a', 3000) })
        Check(MarkOfTheWeb.CleanUrl(bad) is null, $"'{bad?[..Math.Min(bad.Length, 40)]}' is not used");

    Check(Encoding.ASCII.GetString(MarkOfTheWeb.Text(3, "https://h.example/f.zip", "https://r.example/page"))
        == "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://r.example/page\r\nHostUrl=https://h.example/f.zip\r\n", "zone 3 with a referrer");
    Check(Encoding.ASCII.GetString(MarkOfTheWeb.Text(3, "https://h.example/f.zip", null))
        == "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://h.example/f.zip\r\n", "zone 3 without a referrer");
    Check(Encoding.ASCII.GetString(MarkOfTheWeb.Text(4, "about:internet", null))
        == "[ZoneTransfer]\r\nZoneId=4\r\nHostUrl=about:internet\r\n", "zone 4");

    await MarkDownloads();
}

static async Task MarkApplied()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 5 };
    var calls = new List<(string Path, string? Mark)>();
    await WithMark(() => WithTemp(async dir =>
    {
        var streams = MarkOfTheWeb.SupportedOn(dir);
        var d = new DownloadItem(new DownloadRecord
        {
            Url = server.BaseUrl + "/file?token=SECRET", Folder = dir, Connections = 4,
            Headers = new() { ["referer"] = "https://user:pw@example.com/page?session=SECRET" },
        });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(d.Mark == (streams ? MarkResult.Marked : MarkResult.NotSupported), $"mark: {d.Mark}");
        lock (calls) Check(calls.Count == 1 && calls[0].Path == Path.GetFullPath(d.TargetPath!), "Windows checks the file once, under its final name: " + string.Join(", ", calls.Select(c => c.Path)));
        if (streams)
        {
            var expected = $"[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://example.com/page\r\nHostUrl={server.BaseUrl}/file\r\n";
            Check(MarkOfTheWeb.Read(d.TargetPath!) == expected, "the stream: " + MarkOfTheWeb.Read(d.TargetPath!));
            lock (calls) Check(calls[0].Mark == expected, "the file was marked before Windows was asked: " + calls[0].Mark);
            var mark = MarkOfTheWeb.Read(d.TargetPath!)!;
            Check(!mark.Contains("SECRET") && !mark.Contains("user:pw"), "the mark holds a token or a password");
        }
        Check(Names(dir).SequenceEqual([d.FileName!]), "files: " + string.Join(", ", Names(dir)));
    }), services: (path, _, _) =>
    {
        lock (calls) calls.Add((path, MarkOfTheWeb.Read(path)));
        return 0;
    });
}

static async Task MarkDownloads()
{
    var body = RandomNumberGenerator.GetBytes(64 * KB);
    using var server = new RangeServer(body);
    async Task<(DownloadItem Item, string? Mark, int Calls)> Run(string path = "/file", Action? setup = null, int zone = 3, bool policy = true)
    {
        var calls = 0;
        (DownloadItem, string?, int) outcome = default;
        await WithMark(() => WithTemp(async dir =>
        {
            setup?.Invoke();
            var d = New(server.BaseUrl + path, dir, 2);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, d.Error);
            outcome = (d, MarkOfTheWeb.Read(d.TargetPath!), Volatile.Read(ref calls));
        }), zone, policy, (_, _, _) => { Interlocked.Increment(ref calls); return 0; });
        return outcome;
    }

    string? folderCheck = null;
    await WithTemp(dir => { folderCheck = MarkOfTheWeb.SupportedOn(dir) ? "yes" : "no"; return Task.CompletedTask; });
    var streams = folderCheck == "yes";

    var off = await Run(setup: () => MarkOfTheWeb.Enabled = false);
    Check(off.Item.Mark == MarkResult.Off && off.Mark is null && off.Calls == 0, $"setting off: {off.Item.Mark}, {off.Calls} calls");

    var intranet = await Run(zone: 1);
    Check(intranet.Item.Mark == MarkResult.TrustedSource && intranet.Mark is null && intranet.Calls == 1, $"intranet: {intranet.Item.Mark}, {intranet.Calls} calls");

    var policy = await Run(policy: false);
    Check(policy.Item.Mark == MarkResult.PolicyOff && policy.Mark is null, $"policy: {policy.Item.Mark}");

    var redirected = await Run("/redirect", () => MarkOfTheWeb.ZoneOf = url => url.Contains("/redirect") ? 3 : 1);
    Check(redirected.Item.Mark == (streams ? MarkResult.Marked : MarkResult.NotSupported), $"the least trusted address decides: {redirected.Item.Mark}");

    var restricted = await Run(zone: 4);
    if (streams) Check(restricted.Mark?.Contains("ZoneId=4\r\n") == true, "restricted sites: " + restricted.Mark);
}

static async Task MarkBlocked()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    async Task<DownloadItem> Run(int result, bool remove, int sleepMs = 0)
    {
        DownloadItem? item = null;
        await WithMark(() => WithTemp(async dir =>
        {
            var d = New(server.BaseUrl + "/file", dir, 4);
            var statuses = new List<DownloadStatus>();
            d.StatusChanged += i => { lock (statuses) statuses.Add(i.Status); };
            await d.StartAsync();
            item = d;
            if (remove)
            {
                lock (statuses) Check(!statuses.Contains(DownloadStatus.Completed), "a removed file was reported complete");
                await Task.Delay(2500); // a resume save would have happened by now
                Check(Names(dir).Length == 0, "files after the block: " + string.Join(", ", Names(dir)));
            }
        }), services: (path, _, _) =>
        {
            if (sleepMs > 0) Thread.Sleep(sleepMs);
            if (remove) File.Delete(path);
            return result;
        });
        return item!;
    }

    var antivirus = await Run(unchecked((int)0x80004005), remove: true, sleepMs: 1200); // long enough for a progress tick
    Check(antivirus.Status == DownloadStatus.Error && antivirus.Error?.Contains("antivirus") == true, $"{antivirus.Status}: {antivirus.Error}");
    Check(antivirus.Mark == MarkResult.Blocked, $"mark: {antivirus.Mark}");

    var policy = await Run(unchecked((int)0x800C000E), remove: true);
    Check(policy.Status == DownloadStatus.Error && policy.Error?.Contains("policy") == true, $"{policy.Status}: {policy.Error}");

    var kept = await Run(unchecked((int)0x80004005), remove: false);
    Check(kept.Status == DownloadStatus.Completed, $"a file that is still there is complete, whatever the answer: {kept.Status}");
}

static async Task MarkSlowCheck()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Func<string, string, string?, int> slow = (_, _, _) =>
    {
        entered.TrySetResult();
        Thread.Sleep(5000);
        return 0;
    };

    await WithMark(() => WithTemp(async dir =>
    {
        // Longer than the 2 s between resume saves, so a progress tick that would save falls inside the check.
        MarkOfTheWeb.ServicesTimeout = TimeSpan.FromMilliseconds(3500);
        var d = New(server.BaseUrl + "/file", dir, 4);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && watch.Elapsed.TotalSeconds < 5.5, $"{d.Status} after {watch.Elapsed.TotalSeconds:F1} s");
        if (MarkOfTheWeb.SupportedOn(dir)) Check(MarkOfTheWeb.Read(d.TargetPath!)?.Contains("ZoneId=3") == true, "the stamp stands");
        await Task.Delay(2500); // no resume file may appear next to the finished one
        Check(Names(dir).SequenceEqual([d.FileName!]), "files: " + string.Join(", ", Names(dir)));
    }), services: slow);

    entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await WithMark(() => WithTemp(async dir =>
    {
        MarkOfTheWeb.ServicesTimeout = TimeSpan.FromSeconds(30);
        var d = New(server.BaseUrl + "/file", dir, 4);
        var run = d.StartAsync();
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        Check(d.Checking, "the download says it is being checked");
        var watch = Stopwatch.StartNew();
        await d.PauseAsync();
        await run;
        Check(watch.Elapsed.TotalSeconds < 1, $"pause took {watch.Elapsed.TotalSeconds:F1} s");
        Check(d.Status == DownloadStatus.Completed && !d.Checking, $"pausing during the check: {d.Status}");
        Check(Names(dir).SequenceEqual([d.FileName!]), "files: " + string.Join(", ", Names(dir)));
    }), services: slow);
}


static async Task MarkWithWindows()
{
    var enabled = MarkOfTheWeb.Enabled;
    MarkOfTheWeb.Enabled = true; // the real Windows APIs, with every default seam
    try
    {
        await WithTemp(async dir =>
        {
            var streams = MarkOfTheWeb.SupportedOn(dir);
            // Stream contents are checked only where this PC lets them be written: NTFS, Internet zone, no policy against it.
            var expectMark = streams && MarkOfTheWeb.ZoneOf("https://example.com/") >= 3 && MarkOfTheWeb.PolicyAllows();

            async Task<string?> Finish(string folder, string name, byte[] content, string source)
            {
                Directory.CreateDirectory(folder);
                var part = Path.Join(folder, name + ".part");
                var target = Path.Join(folder, name);
                File.WriteAllBytes(part, content);
                var stamp = MarkOfTheWeb.Stamp(part, [source], source, null);
                Check(!expectMark || stamp == MarkResult.Marked, $"{name}: stamped {stamp}");
                File.Move(part, target);
                var watch = Stopwatch.StartNew();
                var (blocked, result) = await MarkOfTheWeb.CheckAsync(target, source, null);
                Check(!blocked && File.Exists(target), $"{name}: the file is gone (0x{result:X8})");
                if (content.Length == 0 || target.Length > 259) Check(watch.ElapsedMilliseconds < 500 && result == 0, $"{name}: the check should be skipped");
                return MarkOfTheWeb.Read(target);
            }

            var mark = await Finish(dir, "sample.bin", RandomNumberGenerator.GetBytes(64 * KB), "https://example.com/sample.bin");
            if (expectMark) Check(mark?.Contains("ZoneId=3") == true && mark.Contains("HostUrl=https://example.com/sample.bin"), "the mark: " + mark);

            var longSource = "https://example.com/" + new string('a', 3000) + ".bin";
            mark = await Finish(dir, "long address.bin", RandomNumberGenerator.GetBytes(64 * KB), longSource);
            if (expectMark) Check(mark?.Contains("HostUrl=about:internet") == true && !mark.Contains("aaaa"), "a long address is recorded as about:internet: " + mark);

            var deep = Path.Join(dir, new string('d', 120), new string('e', 120));
            mark = await Finish(deep, "deep.bin", RandomNumberGenerator.GetBytes(64 * KB), "https://example.com/deep.bin");
            if (expectMark) Check(mark?.Contains("ZoneId=3") == true && mark.Contains("HostUrl=https://example.com/deep.bin"), "a long path is stamped: " + mark);

            mark = await Finish(dir, "empty.bin", [], "https://example.com/empty.bin");
            if (expectMark) Check(mark?.Contains("ZoneId=3") == true, "an empty file is stamped: " + mark);
        });
    }
    finally
    {
        MarkOfTheWeb.Enabled = enabled;
    }
}

static Task MarkDrive()
{
    _ = MarkOfTheWeb.SupportedOn(Path.GetTempPath());
    Check(MarkOfTheWeb.SupportedOn(@"Q:\nowhere") || DriveInfo.GetDrives().Any(d => d.Name.StartsWith('Q')), "a missing drive counts as able");
    Check(MarkOfTheWeb.SupportedOn(""), "no folder counts as able");
    return Task.CompletedTask;
}

/// <summary>Turn the mark on with fake Windows answers, and put every seam back afterwards.</summary>
static async Task WithMark(Func<Task> run, int zone = 3, bool policy = true, Func<string, string, string?, int>? services = null)
{
    var (enabled, zoneOf, policyAllows, real, timeout) =
        (MarkOfTheWeb.Enabled, MarkOfTheWeb.ZoneOf, MarkOfTheWeb.PolicyAllows, MarkOfTheWeb.Services, MarkOfTheWeb.ServicesTimeout);
    MarkOfTheWeb.Enabled = true;
    MarkOfTheWeb.ZoneOf = _ => zone;
    MarkOfTheWeb.PolicyAllows = () => policy;
    MarkOfTheWeb.Services = services ?? ((_, _, _) => 0);
    try { await run(); }
    finally
    {
        MarkOfTheWeb.Enabled = enabled;
        MarkOfTheWeb.ZoneOf = zoneOf;
        MarkOfTheWeb.PolicyAllows = policyAllows;
        MarkOfTheWeb.Services = real;
        MarkOfTheWeb.ServicesTimeout = timeout;
    }
}

static Task ErrorsInPlainWords()
{
    static Exception Wrapped(SocketError error) => new HttpRequestException("outer", new IOException("middle", new SocketException((int)error)));
    Check(Http.Describe(Wrapped(SocketError.HostNotFound)).Contains("name couldn't be found"), Http.Describe(Wrapped(SocketError.HostNotFound)));
    Check(Http.Describe(Wrapped(SocketError.NetworkUnreachable)).Contains("no network connection"), Http.Describe(Wrapped(SocketError.NetworkUnreachable)));
    Check(Http.Describe(Wrapped(SocketError.ConnectionRefused)) == "The server refused the connection.", Http.Describe(Wrapped(SocketError.ConnectionRefused)));
    Check(Http.Describe(Wrapped(SocketError.TimedOut)) == "The server didn't answer in time.", Http.Describe(Wrapped(SocketError.TimedOut)));
    Check(Http.Describe(new IOException("x", new SocketException((int)SocketError.ConnectionReset))).Contains("closed before the download finished"), "a reset");
    Check(Http.Describe(new HttpStatusError(503, "example.com")) == "HTTP 503 from example.com", "an HTTP status keeps its text");
    Check(Http.Describe(new DownloadError("The server stopped sending data")) == "The server stopped sending data", "an engine error keeps its text");
    Check(Http.Describe(new HttpRequestException("outer", new InvalidOperationException("inner"))) == "inner", "the inner message as before");
    Check(Http.Describe(new TaskCanceledException()) == "The server didn't answer in time.", "a time limit that ran out");

    Check(!Http.IsTransport(new HttpStatusError(503, "h")), "an HTTP status is an answer");
    Check(!Http.IsTransport(new RangeReplyError("r")), "a range reply is an answer");
    Check(!Http.IsTransport(new StorageError("disk")), "a disk problem is not the network");
    Check(!Http.IsTransport(new DownloadError("plain")), "a plain engine error is not the network");
    Check(Http.IsTransport(new DownloadError("x", retryable: true)), "a connection closed early is the network");
    Check(Http.IsTransport(new IOException("x")) && Http.IsTransport(new OperationCanceledException()), "resets and time-outs");
    Check(Http.IsTransport(new HttpRequestException("no reply")), "a request without a reply");
    Check(!Http.IsTransport(new HttpRequestException("status", null, HttpStatusCode.BadGateway)), "a request with a status");

    Check(Http.IsNoRoute(Wrapped(SocketError.HostNotFound)) && Http.IsNoRoute(Wrapped(SocketError.NetworkUnreachable)), "no route");
    Check(!Http.IsNoRoute(Wrapped(SocketError.ConnectionReset)) && !Http.IsNoRoute(new IOException("x")), "a reset has a route");
    Check(!Http.IsRetryable(new StorageError("x")), "a disk problem is never retried");
    return Task.CompletedTask;
}

static async Task NetworkStateRules()
{
    static bool Route() => true;
    static bool NoRoute() => false;
    Check(NetworkWatch.Decide(0x440, true, Route) == NetState.Online, "internet over both");
    Check(NetworkWatch.Decide(0x40, false, NoRoute) == NetState.Online, "internet, test switched off");
    Check(NetworkWatch.Decide(0x20, true, Route) == NetState.NoInternet, "a local network only");
    Check(NetworkWatch.Decide(0x20, false, Route) == NetState.Unknown, "a local network, test switched off");
    Check(NetworkWatch.Decide(0, true, Route) == NetState.Offline, "disconnected");
    Check(NetworkWatch.Decide(null, true, Route) == NetState.Unknown, "can't ask, an adapter has a route");
    Check(NetworkWatch.Decide(null, true, NoRoute) == NetState.Offline, "can't ask, no route");

    // The real Windows answer, once: it must not throw, and Windows must be asked again once the cache runs out.
    var previous = NetworkWatch.Override;
    NetworkWatch.Override = null;
    try
    {
        var before = NetworkWatch.Readings;
        _ = NetworkWatch.State;
        Check(NetworkWatch.Readings > before, "Windows was not asked");
        var first = NetworkWatch.Readings;
        _ = NetworkWatch.State;
        Check(NetworkWatch.Readings == first, "a second reading right away uses the cache");
        await Task.Delay(2500);
        _ = NetworkWatch.State;
        Check(NetworkWatch.Readings > first, "the cache never ran out");
        NetworkWatch.RaiseChanged();
        var afterEvent = NetworkWatch.Readings;
        _ = NetworkWatch.State;
        Check(NetworkWatch.Readings > afterEvent, "a network change forgets the cached state");
    }
    finally
    {
        NetworkWatch.Override = previous;
    }
}

/// <summary>Take the network away the way a pulled cable looks: Windows reports Offline, connections are reset, new ones can't route.</summary>
static void NetworkGone(RangeServer server, Action<NetState> set)
{
    set(NetState.Offline);
    Http.ConnectFault = _ => SocketError.NetworkUnreachable;
    server.Down = true;
}

static void NetworkBack(RangeServer server, Action<NetState> set)
{
    set(NetState.Online);
    server.Down = false;
    server.Frozen = false;
    Http.ConnectFault = null;
    NetworkWatch.RaiseChanged();
}

static async Task NetworkDropWaits()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        NetworkGone(server, set);
        await WaitUntil(() => d.Waiting == WaitReason.Network && d.ActiveConnections == 0, "waiting for the network", seconds: 3);
        Check(d.Status == DownloadStatus.Downloading, $"status {d.Status}");
        var accepted = server.Accepted;
        await Task.Delay(2000); // many times the tuned retry budget
        Check(d.Waiting == WaitReason.Network && d.Status == DownloadStatus.Downloading, $"after 2 s: {d.Status}, {d.Waiting}: {d.Error}");
        Check(server.Accepted == accepted, $"{server.Accepted - accepted} connections reached the server while it waited");

        NetworkBack(server, set);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(d.Waiting == WaitReason.None, $"still {d.Waiting}");
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.BytesServed < body.Length + 2 * MB, $"{server.BytesServed} bytes served for a {body.Length}-byte file");
        Check(Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
        NeverFailed(statuses, "network drop");
    }));
}

static async Task DropWindowsDoesNotNotice()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(_ => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        server.Down = true; // Windows keeps reporting a working network
        await WaitUntil(() => d.Waiting == WaitReason.Server, "waiting for the server", seconds: 10);
        await Task.Delay(1000);
        Check(d.Waiting == WaitReason.Server, $"after 1 s: {d.Status}, {d.Waiting}: {d.Error}");
        server.Down = false; // no event: the download has to find the server by its own looks
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        NeverFailed(statuses, "server drop");
    }));
}

static async Task ServerWaitIsBounded()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(_ => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.ServerWaitLimitMs = 400;
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        server.Down = true;
        await run.WaitAsync(TimeSpan.FromSeconds(6));
        Check(d.Status == DownloadStatus.Error && d.Error?.StartsWith("The server can't be reached") == true, $"{d.Status}: {d.Error}");
        Check(d.Error!.EndsWith("Resume to try again."), d.Error);
        Check(File.Exists(Path.Join(dir, "test file.bin.part")) && File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "the partial files are kept");

        server.Down = false;
        var servedBefore = server.BytesServed;
        var again = Tuned(New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName));
        await again.StartAsync();
        Check(again.Status == DownloadStatus.Completed, again.Error);
        Check(server.BytesServed - servedBefore < body.Length, "resume downloaded everything again");
        Check(Same(body, again.TargetPath!), "content differs");
    }));
}

static async Task NetworkWaitIsBounded()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.NetworkWaitLimitMs = 400;
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        NetworkGone(server, set);
        await run.WaitAsync(TimeSpan.FromSeconds(6));
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("network") == true, $"{d.Status}: {d.Error}");
        Check(File.Exists(Path.Join(dir, "test file.bin.part")) && File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "the partial files are kept");
    }));
}

static async Task SilentDropWaits()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4)); // StallMs stays 6 s
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        server.Frozen = true; // no resets, no connect error: the sockets just go quiet
        set(NetState.Offline);
        await WaitUntil(() => d.Waiting == WaitReason.Network, "waiting for the network", seconds: 8);
        NetworkBack(server, set);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        NeverFailed(statuses, "silent drop");
    }));
}

static async Task WakeReplacesConnections()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(_ => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        server.Strand(); // what sockets look like after sleep: open, and silent for good
        var quiet = Stopwatch.StartNew();
        var seen = d.Received;
        await WaitUntil(() =>
        {
            if (d.Received != seen) { seen = d.Received; quiet.Restart(); }
            return quiet.ElapsedMilliseconds >= 200;
        }, "the connections to go silent");
        var watch = Stopwatch.StartNew();
        d.OnWake();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Check(d.Status == DownloadStatus.Completed && watch.Elapsed.TotalSeconds < 10, $"{d.Status} after {watch.Elapsed.TotalSeconds:F1} s: {d.Error}");
        Check(Same(body, d.TargetPath!), "content differs");
        NeverFailed(statuses, "wake");
    }));
}

static async Task ChangeLeavesHealthyConnectionsAlone()
{
    var body = RandomNumberGenerator.GetBytes(32 * MB); // each connection still has seconds to go after the change
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(_ => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var ticks = 0;
        d.Progress += _ => Interlocked.Increment(ref ticks);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
        var requests = server.Requests;
        var ticksBefore = Volatile.Read(ref ticks);
        NetworkWatch.RaiseChanged();
        await Task.Delay(1500);
        Check(Volatile.Read(ref ticks) > ticksBefore, "no tick ran");
        Check(d.IsRunning && d.Status == DownloadStatus.Downloading, $"status {d.Status}");
        Check(server.Requests == requests, $"{server.Requests - requests} connections were replaced although they kept receiving");
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
    }));
}

static async Task SignInPageKeepsProgress()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);

    // (a) The page appears while downloading and Windows reports no internet: wait, keep every byte, continue after sign-in.
    using (var server = new RangeServer(body) { DelayFor = _ => 25 })
    {
        await WithNetwork(set => WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
            var statuses = Record(d);
            var run = d.StartAsync();
            await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
            set(NetState.NoInternet);
            server.Portal = true;
            await WaitUntil(() => d.Waiting == WaitReason.Network && d.ActiveConnections == 0, "(a) waiting for the network", seconds: 10);
            CheckPart(body, Path.Join(dir, "test file.bin.part"), d.SnapshotSegments(), "(a)");
            NeverFailed(statuses, "(a)");
            server.Portal = false;
            set(NetState.Online);
            NetworkWatch.RaiseChanged();
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Check(d.Status == DownloadStatus.Completed, "(a) " + d.Error);
            Check(Same(body, d.TargetPath!), "(a) content differs");
            NeverFailed(statuses, "(a)");
        }));
    }

    // (b) The same while Windows reports a working internet: the 1.2.1 "file changed" error stands.
    using (var server = new RangeServer(body) { DelayFor = _ => 25 })
    {
        await WithNetwork(_ => WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
            var run = d.StartAsync();
            await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
            server.Portal = true;
            await run.WaitAsync(TimeSpan.FromSeconds(15));
            Check(d.Status == DownloadStatus.Error && d.Error == DownloadItem.FileChanged, $"(b) {d.Status}: {d.Error}");
        }));
    }

    // (c) and (d): a paused download is resumed while every request gets the sign-in page.
    foreach (var online in new[] { false, true })
    {
        var part = online ? "(d)" : "(c)";
        using var server = new RangeServer(body) { DelayFor = _ => 25 };
        await WithNetwork(set => WithTemp(async dir =>
        {
            var first = Tuned(New(server.BaseUrl + "/file", dir, 4));
            var run = first.StartAsync();
            await WaitUntil(() => first.Received >= 4 * MB, "about half");
            await first.PauseAsync();
            await run;
            var partPath = Path.Join(dir, "test file.bin.part");
            var metaPath = partPath + ".dsm";
            var segments = first.SnapshotSegments();
            var (partHash, metaHash) = (SHA256.HashData(File.ReadAllBytes(partPath)), SHA256.HashData(File.ReadAllBytes(metaPath)));

            server.Portal = true;
            set(online ? NetState.Online : NetState.NoInternet);
            var servedBefore = server.BytesServed;
            var resumed = Tuned(New(server.BaseUrl + "/file", dir, 4, fileName: first.FileName));
            var again = resumed.StartAsync();
            if (online)
            {
                await again.WaitAsync(TimeSpan.FromSeconds(10));
                Check(resumed.Status == DownloadStatus.Error && resumed.Error == DownloadItem.WebPageInstead, $"{part} {resumed.Status}: {resumed.Error}");
                Check(SHA256.HashData(File.ReadAllBytes(partPath)).SequenceEqual(partHash), part + " the partial file changed");
                Check(SHA256.HashData(File.ReadAllBytes(metaPath)).SequenceEqual(metaHash), part + " the progress file changed");
                Check(!File.Exists(Path.Join(dir, "test file.bin")), part + " a finished file was made from the page");
                return;
            }
            await WaitUntil(() => resumed.Waiting == WaitReason.Network, part + " waiting for the network", seconds: 5);
            await Task.Delay(500);
            Check(resumed.Status == DownloadStatus.Connecting && resumed.Waiting == WaitReason.Network, $"{part} {resumed.Status}, {resumed.Waiting}: {resumed.Error}");
            Check(new FileInfo(partPath).Length == body.Length, part + " the partial file was cut");
            CheckPart(body, partPath, segments, part);
            Check(!File.Exists(Path.Join(dir, "test file.bin")), part + " a finished file was made from the page");
            server.Portal = false;
            set(NetState.Online);
            NetworkWatch.RaiseChanged();
            await again.WaitAsync(TimeSpan.FromSeconds(30));
            Check(resumed.Status == DownloadStatus.Completed, part + " " + resumed.Error);
            Check(Same(body, resumed.TargetPath!), part + " content differs");
            Check(server.BytesServed - servedBefore < body.Length, part + " the whole file was downloaded again");
        }));
    }
}

/// <summary>Every byte the segments say they received matches the file, and nothing else was written.</summary>
static void CheckPart(byte[] body, string partPath, SegmentState[] segments, string what)
{
    byte[] part;
    using (var stream = new FileStream(partPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
    {
        part = new byte[stream.Length];
        stream.ReadExactly(part);
    }
    foreach (var seg in segments)
    {
        var written = (int)seg.Received;
        Check(part.AsSpan((int)seg.Start, written).SequenceEqual(body.AsSpan((int)seg.Start, written)), $"{what} bytes at {seg.Start} differ from the file");
        var rest = (int)(seg.End - seg.Start + 1) - written;
        Check(!part.AsSpan((int)seg.Start + written, rest).ContainsAnyExcept((byte)0), $"{what} something was written after {seg.Start + written}");
    }
}

static async Task NoRangesWaits()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/norange", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 1 * MB, "first 1 MB");
        NetworkGone(server, set);
        await WaitUntil(() => d.Waiting == WaitReason.Network, "waiting for the network", seconds: 5);
        NetworkBack(server, set);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(!d.Resumable && Same(body, d.TargetPath!), "content differs");
        NeverFailed(statuses, "no ranges");
    }));
}

static async Task AnswersButNeverDelivers()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    foreach (var path in new[] { "/file", "/norange" })
    {
        using var server = new RangeServer(body) { FaultFor = r => r.Probe ? RangeServer.Fault.None : RangeServer.Fault.Cut };
        await WithNetwork(_ => WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + path, dir, 4));
            await d.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
            Check(d.Status == DownloadStatus.Error && d.Waiting == WaitReason.None, $"{path}: {d.Status}, {d.Waiting}: {d.Error}");
            Check(d.Error?.Contains("closed before") == true, $"{path}: {d.Error}");
        }));
    }
}

/// <summary>A download parked by a network drop, for the pause and cancel tests.</summary>
static async Task<(DownloadItem Item, Task Run)> ParkedDownload(RangeServer server, string dir, Action<NetState> set)
{
    var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
    var run = d.StartAsync();
    await WaitUntil(() => d.Received >= 2 * MB, "first 2 MB");
    NetworkGone(server, set);
    await WaitUntil(() => d.Waiting == WaitReason.Network, "waiting for the network", seconds: 3);
    return (d, run);
}

static async Task PauseWhileWaiting()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var (d, run) = await ParkedDownload(server, dir, set);
        var watch = Stopwatch.StartNew();
        await d.PauseAsync();
        await run;
        Check(watch.Elapsed.TotalSeconds < 1, $"pause took {watch.Elapsed.TotalSeconds:F2} s");
        Check(d.Status == DownloadStatus.Paused && d.Waiting == WaitReason.None, $"{d.Status}, {d.Waiting}");
        Check(File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "the progress file is missing");

        NetworkBack(server, set);
        var again = Tuned(New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName));
        await again.StartAsync();
        Check(again.Status == DownloadStatus.Completed, again.Error);
        Check(Same(body, again.TargetPath!), "content differs");
    }));

    // Exit while a queued download waits at its first request. A server of its own: a pooled connection would skip the connect fault.
    using var unreachable = new RangeServer(body);
    await WithNetwork(set => WithDataDir(async dir =>
    {
        set(NetState.Offline);
        Http.ConnectFault = _ => SocketError.HostNotFound;
        var queue = new DownloadQueue(new AppSettings { DownloadFolder = dir, SortByCategory = false, MaxConcurrent = 1 });
        var item = queue.Add(new AddRequest(unreachable.BaseUrl + "/file", FileName: "q.bin"));
        await WaitUntil(() => item.Waiting == WaitReason.Network, "the queued download to wait", seconds: 5);
        var watch = Stopwatch.StartNew();
        await queue.ShutdownAsync();
        Check(watch.Elapsed.TotalSeconds < 1, $"shutdown took {watch.Elapsed.TotalSeconds:F2} s");
        Check(item.Status == DownloadStatus.Paused && !item.IsRunning, $"{item.Status}");
    }));
}

static async Task CancelWhileWaiting()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var (d, run) = await ParkedDownload(server, dir, set);
        var watch = Stopwatch.StartNew();
        await d.CancelAsync();
        await run;
        Check(watch.Elapsed.TotalSeconds < 1, $"cancel took {watch.Elapsed.TotalSeconds:F2} s");
        Check(d.Status == DownloadStatus.Cancelled && d.Received == 0 && d.Waiting == WaitReason.None, $"{d.Status}, {d.Received} bytes, {d.Waiting}");
        Check(Names(dir).Length == 0, "leftover files: " + string.Join(", ", Names(dir)));
    }));
}

static async Task StartsOffline()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body);
    await WithNetwork(set => WithTemp(async dir =>
    {
        set(NetState.Offline);
        Http.ConnectFault = _ => SocketError.HostNotFound;
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await Task.Delay(1000);
        Check(d.Status == DownloadStatus.Connecting && d.Waiting == WaitReason.Network, $"{d.Status}, {d.Waiting}: {d.Error}");
        Check(Names(dir).Length == 0, "files: " + string.Join(", ", Names(dir)));
        Check(server.Requests == 0, $"{server.Requests} requests");
        set(NetState.Online);
        Http.ConnectFault = null;
        NetworkWatch.RaiseChanged();
        await run.WaitAsync(TimeSpan.FromSeconds(15));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        NeverFailed(statuses, "started offline");
    }));
}

static async Task StartHiccups()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);

    // (a) The name doesn't resolve twice, then it does.
    using (var server = new RangeServer(body))
    {
        await WithNetwork(_ => WithTemp(async dir =>
        {
            var calls = 0;
            Http.ConnectFault = _ => Interlocked.Increment(ref calls) <= 2 ? SocketError.HostNotFound : null;
            var d = Tuned(New(server.BaseUrl + "/file", dir, 2));
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, "(a) " + d.Error);
        }));
    }

    // (b) and (c): a 503 or a 500 on the first request only.
    foreach (var fault in new[] { RangeServer.Fault.Unavailable, RangeServer.Fault.ServerError })
    {
        using var server = new RangeServer(body) { FaultFor = r => r.Number == 1 ? fault : RangeServer.Fault.None };
        await WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 2));
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, $"({fault}) {d.Error}");
            Check(server.Requests >= 2, $"({fault}) {server.Requests} requests");
        });
    }

    // (d) A name that never resolves, on a working network: an error after a few quick tries.
    using (var server = new RangeServer(body))
    {
        await WithNetwork(_ => WithTemp(async dir =>
        {
            var calls = 0;
            Http.ConnectFault = _ => { Interlocked.Increment(ref calls); return SocketError.HostNotFound; };
            var d = Tuned(New(server.BaseUrl + "/file", dir, 2));
            var watch = Stopwatch.StartNew();
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Error && watch.Elapsed.TotalSeconds < 3, $"(d) {d.Status} after {watch.Elapsed.TotalSeconds:F1} s");
            Check(d.Error?.Contains("name couldn't be found") == true, "(d) " + d.Error);
            Check(calls == d.StartRetries + 1, $"(d) {calls} tries");
        }));
    }

    // (e) A refusal fails at once.
    using (var server = new RangeServer(body) { FaultFor = r => r.Probe ? RangeServer.Fault.Forbidden : RangeServer.Fault.None })
    {
        await WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 2));
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Error && d.Error?.Contains("403") == true, $"(e) {d.Status}: {d.Error}");
            Check(server.Requests == 1, $"(e) {server.Requests} requests");
        });
    }
}

static async Task StressDrops()
{
    var body = RandomNumberGenerator.GetBytes(32 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 10 };
    await WithNetwork(set => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.StallMs = 1000; // so the silent kind parks in about a second
        var statuses = Record(d);
        var watch = Stopwatch.StartNew();
        var run = d.StartAsync();
        for (var i = 0; i < 12 && !run.IsCompleted; i++)
        {
            var mark = d.Received;
            await WaitUntil(() => d.Received >= Math.Min(body.Length, mark + MB) || run.IsCompleted, $"drop {i}: data flows again", seconds: 30);
            switch (i % 3)
            {
                case 0: NetworkGone(server, set); break;          // the cable
                case 1: server.Down = true; break;                // the server, Windows doesn't notice
                default: server.Frozen = true; set(NetState.Offline); break; // the sockets go quiet
            }
            await Task.Delay(i % 3 == 1 ? 600 : 1500);
            NetworkBack(server, set);
        }
        await run.WaitAsync(TimeSpan.FromSeconds(60));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(watch.Elapsed.TotalSeconds < 60, $"took {watch.Elapsed.TotalSeconds:F0} s");
        NeverFailed(statuses, "drops");
    }));
}

static async Task StressStops()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 10 };
    for (var i = 0; i < 20; i++)
    {
        await WithNetwork(set => WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
            var run = d.StartAsync();
            await WaitUntil(() => d.Received >= 1 * MB, $"round {i}: first 1 MB");
            NetworkGone(server, set);
            await Task.Delay(Random.Shared.Next(0, 400));
            var cancel = i % 2 == 1;
            var watch = Stopwatch.StartNew();
            var stopping = cancel ? d.CancelAsync() : d.PauseAsync();
            string? slow = null; // what the download was doing when it didn't stop in time
            if (await Task.WhenAny(stopping, Task.Delay(1000)) != stopping)
                slow = $"{d.Status}, {d.Waiting}, connections: " + string.Join("; ", d.SnapshotConnections().Select(c => $"{c.Number} {c.State} {c.Received}"));
            await stopping;
            await run.WaitAsync(TimeSpan.FromSeconds(30));
            Check(watch.Elapsed.TotalSeconds < 1, $"round {i}: stopping took {watch.Elapsed.TotalSeconds:F2} s ({slow})");
            var expected = cancel ? DownloadStatus.Cancelled : DownloadStatus.Paused;
            Check(d.Status == expected && d.Waiting == WaitReason.None && !d.IsRunning, $"round {i}: {d.Status}, {d.Waiting}");
            if (cancel) Check(Names(dir).Length == 0, $"round {i}: files " + string.Join(", ", Names(dir)));
            NetworkBack(server, set);
        }));
    }
}

/// <summary>Run with a fake free space for every folder; the pinned "unknown" and any write fault are put back afterwards.</summary>
static async Task WithSpace(Func<string, long?>? free, Func<Task> run)
{
    var previous = DiskSpace.FreeOverride;
    DiskSpace.FreeOverride = free;
    try { await run(); }
    finally
    {
        DiskSpace.FreeOverride = previous;
        DownloadItem.WriteFault = null;
    }
}

static async Task DiskSpaceRules()
{
    const long Reserve = 10 * MB;
    Check(DiskSpace.Explain(@"D:\", "NTFS", 100 * MB + Reserve, 100 * MB, 100 * MB, 0, Reserve) is null, "exactly enough");
    var shortBy = DiskSpace.Explain(@"D:\", "NTFS", 100 * MB + Reserve - 1, 100 * MB, 100 * MB, 0, Reserve);
    Check(shortBy?.StartsWith(@"Not enough free space on D:\") == true && shortBy.Contains("100 MB"), "one byte short: " + shortBy);
    Check(DiskSpace.Explain(@"D:\", "NTFS", null, 100 * MB, 100 * MB, 0, Reserve) is null, "unknown free space never blocks");
    Check(DiskSpace.Explain(@"D:\", "NTFS", 1 * MB, 100 * MB, 0, 0, Reserve) is null, "nothing more to write");
    Check(DiskSpace.Explain(@"D:\", "NTFS", 1 * MB, null, 0, 0, Reserve)?.Contains("almost full") == true, "an unknown size on a drive inside its margin");
    Check(DiskSpace.Explain(@"D:\", "NTFS", 1 * MB + Reserve, null, 0, 0, Reserve) is null, "an unknown size with room");
    Check(DiskSpace.Explain(@"D:\", "NTFS", 300 * MB + Reserve, 100 * MB, 100 * MB, 250 * MB, Reserve) is not null, "what others still have to write counts");
    const long FiveGiB = 5L * 1024 * MB;
    Check(DiskSpace.Explain(@"E:\", "FAT32", null, FiveGiB, FiveGiB, 0, Reserve)?.Contains("FAT32") == true, "FAT32 can't hold 5 GB");
    Check(DiskSpace.Explain(@"E:\", "exFAT", null, FiveGiB, FiveGiB, 0, Reserve) is null && DiskSpace.Explain(@"E:\", "NTFS", null, FiveGiB, FiveGiB, 0, Reserve) is null, "exFAT and NTFS can");

    var temp = Path.GetTempPath();
    Check(DiskSpace.Promised(temp, new object()) == 0, "something is still promised after the earlier tests");
    var owner = new object();
    using (var promise = DiskSpace.Announce(temp, owner, () => 5 * MB))
    {
        Check(DiskSpace.Promised(temp, new object()) == 5 * MB, "another download's promise counts");
        Check(DiskSpace.Promised(temp, owner) == 0, "a download's own promise doesn't");
        var otherVolume = DiskSpace.Volume(temp).StartsWith("Q:", StringComparison.OrdinalIgnoreCase) ? @"R:\x" : @"Q:\x";
        Check(DiskSpace.Promised(otherVolume, new object()) == 0, "a promise on another drive doesn't count");
        promise.Dispose(); // and once more when the block ends: twice is harmless
    }
    Check(DiskSpace.Promised(temp, new object()) == 0, "a released promise still counts");

    Check(DiskSpace.WriteFailed(new IOException("full", unchecked((int)0x80070070)), temp).Message.Contains("is full"), "disk full");
    Check(DiskSpace.WriteFailed(new IOException("full", unchecked((int)0x80070027)), temp).Message.Contains("is full"), "handle disk full");
    Check(DiskSpace.WriteFailed(new IOException("quota", unchecked((int)0x8007050F)), temp).Message.Contains("quota"), "quota");
    Check(DiskSpace.WriteFailed(new IOException("other"), temp).Message.StartsWith("Couldn't write to"), "anything else");
    Check(!Http.IsRetryable(new StorageError("x")), "a disk problem is not retried");

    // The real Windows calls.
    await WithSpace(null, () => // null: the real Windows calls
    {
        var free = DiskSpace.Free(temp);
        Check(free > 0, $"free space of the temp folder: {free}");
        var notYet = DiskSpace.Free(Path.Join(temp, "dsm-test-" + Guid.NewGuid().ToString("N"), "deeper"));
        Check(notYet is long n && Math.Abs(n - free!.Value) < 256L * MB, $"a folder that doesn't exist yet: {notYet} vs {free}");
        var watch = Stopwatch.StartNew();
        Check(DiskSpace.Free(@"\\127.0.0.1\no-such-share-xyz\x") is null, "a share that doesn't exist");
        Check(watch.Elapsed.TotalSeconds < 2, $"the missing share took {watch.Elapsed.TotalSeconds:F1} s");
        Check(DiskSpace.Volume(temp).EndsWith('\\'), DiskSpace.Volume(temp));
        Check(!string.IsNullOrEmpty(DiskSpace.FileSystem(temp)), "the temp folder's file system");
        return Task.CompletedTask;
    });
}

static async Task DiskFullBeforeStart()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body);
    await WithSpace(_ => 1 * MB, () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("Not enough free space") == true && d.Error.Contains("8.00 MB"), $"{d.Status}: {d.Error}");
        Check(server.Requests == 1 && server.BytesServed <= 1, $"{server.Requests} requests, {server.BytesServed} bytes");
        Check(Names(dir).Length == 0, "files: " + string.Join(", ", Names(dir)));

        DiskSpace.FreeOverride = _ => null;
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
    }));
}

static async Task DiskFillsWhileDownloading()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 100 };
    DownloadItem? d = null;
    await WithSpace(_ => d is { Received: > 2 * MB } ? 1 * MB : 1024L * MB, () => WithTemp(async dir =>
    {
        d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.DiskCheckMs = 200;
        var run = d.StartAsync();
        await WaitUntil(() => d.Received > 2 * MB, "the first 2 MB", seconds: 30);
        var watch = Stopwatch.StartNew();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("Not enough free space") == true, $"{d.Status}: {d.Error}");
        Check(watch.Elapsed.TotalSeconds < 3, $"stopped {watch.Elapsed.TotalSeconds:F1} s after the space ran out");
        Check(File.Exists(Path.Join(dir, "test file.bin.part")) && File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "the partial files are kept");
        Check(server.BytesServed < 6 * MB, $"{server.BytesServed} bytes served");

        DiskSpace.FreeOverride = _ => null;
        var servedBefore = server.BytesServed;
        var again = Tuned(New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName));
        await again.StartAsync();
        Check(again.Status == DownloadStatus.Completed, again.Error);
        Check(Same(body, again.TargetPath!), "content differs");
        Check(server.BytesServed - servedBefore < body.Length, "resume downloaded everything again");
    }));
}

static async Task WriteFailureStopsAtOnce()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body);
    await WithSpace(_ => null, () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4); // real timings: in 1.2.1 this took 121 s
        var statuses = Record(d);
        var firstFailure = new Stopwatch();
        DownloadItem.WriteFault = (item, _) =>
        {
            if (item != d || item.Received <= 3 * MB) return null;
            lock (firstFailure) if (!firstFailure.IsRunning) firstFailure.Start();
            return new IOException("There is not enough space on the disk.", unchecked((int)0x80070070));
        };
        await d.StartAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("is full") == true, $"{d.Status}: {d.Error}");
        Check(firstFailure.IsRunning && firstFailure.Elapsed.TotalSeconds < 2, $"stopped {firstFailure.Elapsed.TotalSeconds:F1} s after the first failed write");
        Check(server.Requests <= 5, $"{server.Requests} requests");
        lock (statuses) Check(statuses.Count(s => s == DownloadStatus.Error) == 1, "statuses: " + string.Join(", ", statuses));
        Check(File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "the progress file is missing");
    }));
}

static async Task TwoDownloadsShareTheSpace()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithTemp(async dir =>
    {
        var room = 8 * MB + DiskSpace.Reserve(dir) + 1 * MB; // enough for one of them
        await WithSpace(_ => room, async () =>
        {
            var first = Tuned(New(server.BaseUrl + "/file?n=1", dir, 4, fileName: null));
            var run = first.StartAsync();
            await WaitUntil(() => first.Status == DownloadStatus.Downloading, "the first download");
            var second = Tuned(new DownloadItem(new DownloadRecord { Url = server.BaseUrl + "/file?n=2", Folder = dir, Connections = 4, SuggestedName = "second.bin" }));
            await second.StartAsync();
            Check(second.Status == DownloadStatus.Error && second.Error?.Contains("Not enough free space") == true, $"second: {second.Status}: {second.Error}");
            Check(server.Log.Count(r => r.Path.Contains("n=2")) == 1, "the second download asked for more than its first request");
            await run;
            Check(first.Status == DownloadStatus.Completed, "first: " + first.Error);

            for (var round = 0; round < 20; round++)
            {
                var a = Tuned(new DownloadItem(new DownloadRecord { Url = server.BaseUrl + $"/file?a={round}", Folder = dir, Connections = 2, SuggestedName = $"a{round}.bin" }));
                var b = Tuned(new DownloadItem(new DownloadRecord { Url = server.BaseUrl + $"/file?b={round}", Folder = dir, Connections = 2, SuggestedName = $"b{round}.bin" }));
                var runs = new[] { a.StartAsync(), b.StartAsync() };
                await WaitUntil(() => a.Status is DownloadStatus.Downloading or DownloadStatus.Error && b.Status is DownloadStatus.Downloading or DownloadStatus.Error,
                    $"round {round}: both decided");
                var admitted = new[] { a, b }.Count(x => x.Status == DownloadStatus.Downloading);
                Check(admitted == 1, $"round {round}: {admitted} admitted ({a.Error ?? "-"} / {b.Error ?? "-"})");
                await Task.WhenAll(a.CancelAsync(), b.CancelAsync());
                await Task.WhenAll(runs);
            }
        });
    });
}

static async Task UnknownSizeIsWatched()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithSpace(_ => 1024L * MB, () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/nolength", dir, 4));
        d.DiskCheckMs = 200;
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Size == body.Length, $"{d.Status}, size {d.Size}: {d.Error}");
        Check(Same(body, d.TargetPath!), "content differs");
    }));
    DownloadItem? watched = null;
    await WithSpace(_ => watched is { Received: > 2 * MB } ? 1 * MB : 1024L * MB, () => WithTemp(async dir =>
    {
        watched = Tuned(New(server.BaseUrl + "/nolength", dir, 4));
        watched.DiskCheckMs = 200;
        var run = watched.StartAsync();
        await WaitUntil(() => watched.Received > 2 * MB, "the first 2 MB");
        var watch = Stopwatch.StartNew();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
        Check(watched.Status == DownloadStatus.Error && watched.Error?.Contains("almost full") == true, $"{watched.Status}: {watched.Error}");
        Check(watch.Elapsed.TotalSeconds < 3, $"stopped {watch.Elapsed.TotalSeconds:F1} s after the space ran out");
    }));
}

static async Task KeepAwakeRules()
{
    Check(KeepAwake.Wanted(true, true, false, false), "enabled and busy on mains");
    Check(!KeepAwake.Wanted(false, true, false, false), "turned off");
    Check(!KeepAwake.Wanted(true, false, false, false), "nothing busy");
    Check(KeepAwake.Wanted(true, true, true, false), "on battery without battery saver");
    Check(!KeepAwake.Wanted(true, true, true, true), "on battery with battery saver");
    Check(KeepAwake.Wanted(true, true, false, true), "battery saver on mains");

    // A real download: busy while it runs, not after waiting longer than the grace, not when stopped.
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using (var server = new RangeServer(body) { DelayFor = _ => 25 })
    {
        await WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/file", dir, 2));
            Check(!d.KeepsAwake, "a download that hasn't started");
            var run = d.StartAsync();
            await WaitUntil(() => d.Status == DownloadStatus.Downloading, "downloading");
            Check(d.KeepsAwake, "a running download");
            await run;
            Check(!d.KeepsAwake, "a finished download");
        });
    }
    var grace = DownloadItem.AwakeGrace;
    DownloadItem.AwakeGrace = TimeSpan.FromMilliseconds(200);
    try
    {
        using var unreachable = new RangeServer(body);
        await WithNetwork(set => WithTemp(async dir =>
        {
            set(NetState.Offline);
            Http.ConnectFault = _ => SocketError.NetworkUnreachable;
            var d = Tuned(New(unreachable.BaseUrl + "/file", dir, 2));
            var run = d.StartAsync();
            await WaitUntil(() => d.Waiting == WaitReason.Network, "waiting for the network");
            Check(d.KeepsAwake, "just started waiting");
            await Task.Delay(400);
            Check(!d.KeepsAwake, "waiting longer than the grace");
            await d.PauseAsync();
            await run;
            Check(!d.KeepsAwake, "paused");
        }));
    }
    finally
    {
        DownloadItem.AwakeGrace = grace;
    }

    // Windows is asked only when the wish changes, and a refusal is not asked again for the same wish.
    var apply = KeepAwake.Apply;
    try
    {
        var calls = 0;
        KeepAwake.Reset();
        KeepAwake.Apply = _ => { Interlocked.Increment(ref calls); return true; };
        Parallel.For(0, 10_000, _ => KeepAwake.Set(true));
        Check(calls == 1 && KeepAwake.Held, $"{calls} calls for 10,000 wishes");
        KeepAwake.Set(false);
        Check(calls == 2 && !KeepAwake.Held, $"{calls} calls after the release");

        calls = 0;
        KeepAwake.Apply = _ => { Interlocked.Increment(ref calls); return false; };
        for (var i = 0; i < 100; i++) KeepAwake.Set(true);
        Check(calls == 1 && !KeepAwake.Held, $"a refusal was asked {calls} times");
        KeepAwake.Set(false);
        KeepAwake.Set(true);
        Check(calls == 2, $"a new wish after a refusal: {calls} calls");
    }
    finally
    {
        KeepAwake.Apply = apply;
        KeepAwake.Reset();
    }
}

static async Task KeepAwakeFollowsDownloads()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    var apply = KeepAwake.Apply;
    var calls = new List<bool>();
    string Calls() { lock (calls) return string.Join(",", calls.Select(c => c ? "true" : "false")); }
    KeepAwake.Apply = wanted => { lock (calls) calls.Add(wanted); return true; };
    try
    {
        async Task Scenario(string name, Func<DownloadQueue, string, Task> run, bool enabled = true)
        {
            KeepAwake.Reset();
            lock (calls) calls.Clear();
            await WithDataDir(async dir =>
            {
                var queue = new DownloadQueue(new AppSettings { DownloadFolder = dir, SortByCategory = false, MaxConcurrent = 1, DefaultConnections = 2, KeepAwake = enabled });
                try { await run(queue, dir); }
                finally { await queue.ShutdownAsync(); }
            });
        }

        await Scenario("one download", async (queue, _) =>
        {
            var item = queue.Add(new AddRequest(server.BaseUrl + "/file?one", FileName: "one.bin"));
            await WaitUntil(() => item.Status == DownloadStatus.Downloading, "downloading");
            Check(Calls() == "true", "while it runs: " + Calls());
            await WaitUntil(() => item.Status == DownloadStatus.Completed, "completed");
            await WaitUntil(() => Calls() == "true,false", "the release", seconds: 2);
        });

        await Scenario("paused", async (queue, _) =>
        {
            var item = queue.Add(new AddRequest(server.BaseUrl + "/file?paused", FileName: "paused.bin"));
            await WaitUntil(() => item.Received > 1 * MB, "the first 1 MB");
            await item.PauseAsync();
            await WaitUntil(() => Calls() == "true,false", "the release after a pause", seconds: 2);
        });

        await Scenario("turned off", async (queue, _) =>
        {
            var item = queue.Add(new AddRequest(server.BaseUrl + "/file?off", FileName: "off.bin"));
            await WaitUntil(() => item.Status == DownloadStatus.Completed, "completed");
            Check(Calls() == "", "with the setting off: " + Calls());
        }, enabled: false);

        await Scenario("two in a row", async (queue, _) =>
        {
            var first = queue.Add(new AddRequest(server.BaseUrl + "/file?first", FileName: "first.bin"));
            var second = queue.Add(new AddRequest(server.BaseUrl + "/file?second", FileName: "second.bin"));
            await WaitUntil(() => first.Status == DownloadStatus.Completed && second.Status == DownloadStatus.Completed, "both", seconds: 30);
            await WaitUntil(() => Calls() == "true,false", "one hold and one release for both", seconds: 2);
        });

        await Scenario("exit", async (queue, _) =>
        {
            var item = queue.Add(new AddRequest(server.BaseUrl + "/file?exit", FileName: "exit.bin"));
            await WaitUntil(() => item.Received > 1 * MB, "the first 1 MB");
            await queue.ShutdownAsync();
            Check(Calls() == "true,false" && !KeepAwake.Held, "after exit: " + Calls());
        });
    }
    finally
    {
        KeepAwake.Apply = apply;
        KeepAwake.Reset();
    }
}

static async Task KeepAwakeWithWindows()
{
    // The one test that asks Windows for a real power request; it is released before the test ends.
    static uint State() => Native.CallNtPowerInformation(Native.SystemExecutionState, 0, 0, out var state, sizeof(uint)) == 0 ? state : 0;
    var apply = KeepAwake.Apply;
    KeepAwake.Apply = null;
    KeepAwake.Reset();
    try
    {
        var before = State();
        KeepAwake.Set(true);
        Check(KeepAwake.Held, "Windows refused the request");
        var watch = Stopwatch.StartNew();
        while ((State() & 0x1) == 0 && watch.ElapsedMilliseconds < 500) await Task.Delay(20);
        var held = State();
        Check((held & 0x1) != 0, $"system-required is not set: 0x{held:X}");
        Check((held & 0x2) == 0 || (before & 0x2) != 0, $"the display was asked for: 0x{held:X}");
        KeepAwake.Set(false);
        Check(!KeepAwake.Held, "not released");
    }
    finally
    {
        KeepAwake.Set(false);
        KeepAwake.Apply = apply;
        KeepAwake.Reset();
    }
}

// ---- 1.6.0: the windows and the match ---------------------------------------------------------------

static Task RefreshMatchRules()
{
    const long Size = 5_046_586_573;
    DownloadItem Item(DownloadStatus status = DownloadStatus.Error, bool expired = true) => new(new DownloadRecord
    {
        Url = "https://cdn.example.com/f/movie.mkv?sig=old", FileName = "Movie.mkv", Folder = @"C:\Downloads", Status = status, Size = Size, Received = MB,
        LinkExpired = expired, FirstAddress = "https://files.example.org/get/film.mkv",
    });
    int Score(string url, string? name, long? size, bool open, DownloadItem? d = null) => RefreshMatch.Score(d ?? Item(), new Uri(url), name, size, open);

    // With the window open, one sign is enough.
    Check(Score("https://cdn.example.com/f/movie.mkv?sig=new", "x.bin", null, true) > 0, "the same path on the same host");
    Check(Score("https://files.example.org/get/film.mkv?t=2", "x.bin", null, true) > 0, "the path of the first address");
    Check(Score("https://other.example.net/a", "x.bin", Size, true) > 0, "the same size");
    Check(Score("https://other.example.net/a", "movie (1).MKV", null, true) > 0, "the same name, numbered and in another case");
    Check(Score("https://other.example.net/dl/movie.mkv?x=1", null, null, true) > 0, "no name: the last part of the address");
    Check(Score("https://other.example.net/a", "x.bin", null, true) == 0, "nothing in common");
    Check(Score("https://cdn.example.com/f/movie.mkv", "movie.mkv", Size - 1, true) == 0, "another known size never fits");
    Check(Score("https://cdn.example.com/f/movie.mkv", "movie.mkv", Size, true, Item(DownloadStatus.Completed)) == 0, "a complete download never fits");
    Check(Score("https://cdn.example.com/f/movie.mkv", "movie.mkv", Size, true) > Score("https://other.example.net/a", "x.bin", Size, true), "more signs score higher");

    // Without it: the same host, the same size, and the same name or path, for a download whose link stopped working.
    Check(Score("https://cdn.example.com/f/movie.mkv?sig=new", "x.bin", Size, false) > 0, "host, size and path");
    Check(Score("https://cdn.example.com/other", "movie.mkv", Size, false) > 0, "host, size and name");
    Check(Score("https://cdn7.example.com/f/movie.mkv", "movie.mkv", Size, false) == 0, "another host");
    Check(Score("https://cdn.example.com/f/movie.mkv", "movie.mkv", null, false) == 0, "no size");
    Check(Score("https://cdn.example.com/x", "x.bin", Size, false) == 0, "the size alone");
    Check(Score("https://cdn.example.com/f/movie.mkv", "movie.mkv", Size, false, Item(DownloadStatus.Paused, expired: false)) == 0, "a download whose link works");
    return Task.CompletedTask;
}

static Task HostPassesSize()
{
    static AppCommand Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var message = document.RootElement.Clone();
        return NativeHost.AddCommand(message, message, "https://example.com/a.zip", silent: false);
    }
    Check(Parse("""{"type":"download","url":"https://example.com/a.zip","size":5046586573}""").Size == 5046586573, "a size is passed on");
    foreach (var bad in new[] { "-1", "0", "1.5", "\"12\"", "null", "1e30", "true" })
        Check(Parse($$"""{"size":{{bad}}}""").Size is null, $"size {bad} is not passed on");
    Check(Parse("{}").Size is null, "no size");
    var line = JsonSerializer.Serialize(Parse("""{"size":5046586573,"fileName":"a.zip"}"""), Json.Compact);
    Console.WriteLine("      " + line);
    Check(line.Contains("\"size\":5046586573") && !line.Contains('\n') && JsonSerializer.Deserialize<AppCommand>(line, Json.Compact)!.Size == 5046586573, line);
    Check(JsonSerializer.Deserialize<AppCommand>("""{"type":"add","url":"https://example.com/a.zip"}""", Json.Compact)!.Size is null, "a line from an older host");
    Check(JsonSerializer.Deserialize<AppCommand>("""{"type":"add","url":"https://example.com/a.zip","later":7}""", Json.Compact)!.Url is not null, "a field this app doesn't know");
    return Task.CompletedTask;
}

static Task RefreshWindowOffer() => OnUi((shell, queue, _) =>
{
    var paused = queue.Find("a2")!;
    var window = shell.RefreshWindow(paused);
    ShowOffScreen(window);
    Console.WriteLine("      Refresh address, Tab: " + string.Join(" > ", TabStops(window)));
    var url = Only<TextBox>(window);
    var same = new AddRequest("http://example.com/files/holiday.mp4?sig=2", "holiday.mp4", Headers: new Dictionary<string, string> { ["cookie"] = "session=SECRET" }, Size: 1000L * MB);
    Check(shell.OfferToRefresh(same) && url.Text == same.Url, "a download that fits goes to the window");
    Check(url.AccessibleDescription == "From the browser: example.com.", url.AccessibleDescription);
    Check(window.ActiveControl is Button { Text: "&Continue download" }, $"the focus after an offer from the same site: {window.ActiveControl?.Text}");
    Check(!AllControls(window).Any(c => c.Text.Contains("SECRET", StringComparison.Ordinal)), "the window shows a cookie");
    var other = new AddRequest("http://mirror.example.net/x/holiday.mp4", "holiday.mp4");
    Check(shell.OfferToRefresh(other) && url.AccessibleDescription!.Contains("This is another site than example.com", StringComparison.Ordinal), url.AccessibleDescription);
    Check(window.ActiveControl is Button { Text: "Cancel" }, $"the focus after an offer from another site: {window.ActiveControl?.Text}");
    Check(!shell.OfferToRefresh(new AddRequest("http://example.com/files/else.zip", "else.zip", Size: 5)), "a download that doesn't fit is left alone");
    Check(shell.FindRefreshTarget("http://unrelated.example.net/a", "x.bin", 1000L * MB) == paused, "while the window waits, the size is enough for New download");
    window.Close();
    Check(shell.FindRefreshTarget("http://example.com/files/holiday.mp4", "holiday.mp4", 1000L * MB) is null, "a paused download whose link works is never offered");
    Check(!shell.OfferToRefresh(same), "no window, no offer");
    return Task.CompletedTask;
}, SampleList());

static Task PropertiesWindow() => OnUi((shell, queue, _) =>
{
    var paused = queue.Find("a2")!;
    var properties = new PropertiesForm(shell, paused);
    ShowOffScreen(properties);
    var fields = AllControls(properties).OfType<TextBox>().Where(f => f.Visible).ToList();
    Console.WriteLine("      Properties: " + string.Join(" | ", fields.Select(f => $"{f.AccessibilityObject.Name}: {f.Text}")));
    Check(fields.Count >= 12 && fields.All(f => f.ReadOnly && f.TabStop && !string.IsNullOrWhiteSpace(f.AccessibilityObject.Name)), "a field without a name, or one that can be typed in");
    string Value(string caption) => fields.Single(f => f.AccessibilityObject.Name == caption).Text;
    Check(Value("Address") == paused.Url && Value("File name") == "holiday.mp4" && Value("Status") == "Paused" && Value("Sign-in") == "None", "the fields say what the download knows");
    Check(Value("Size").StartsWith("1000 MB (1,048,576,000 bytes)", StringComparison.Ordinal) || Value("Size").Contains("bytes"), Value("Size"));
    Check(!fields.Any(f => f.AccessibilityObject.Name is "Finished" or "Address refreshed" or "First address" or "Page"), "a row with nothing to say is shown");
    var stops = TabStops(properties);
    Console.WriteLine("      Properties, Tab: " + string.Join(" > ", stops));
    Check(stops.Take(fields.Count).SequenceEqual(fields.Select(f => f.AccessibilityObject.Name!)), "Tab goes through the fields top to bottom");
    Check(stops.Skip(fields.Count).SequenceEqual(["Refresh address…", "Copy address", "Checksum…", "Open folder", "Show progress", "Close"]), "then the buttons, left to right");
    properties.Close();

    return Task.CompletedTask;
}, SampleList());

static Task PropertiesKeepsSecrets() => OnUi((shell, queue, _) =>
{
    var d = queue.Find("p1")!;
    var properties = new PropertiesForm(shell, d);
    ShowOffScreen(properties);
    var fields = AllControls(properties).OfType<TextBox>().Where(f => f.Visible).ToList();
    string Value(string caption) => fields.Single(f => f.AccessibilityObject.Name == caption).Text;
    Check(Value("Sign-in") == "Saved with this download, encrypted for your Windows account", Value("Sign-in"));
    Check(!AllControls(properties).Any(c => c.Text.Contains("SECRET", StringComparison.Ordinal)), "a control shows the cookie");
    Check(Value("First address") == "http://cdn.example.com/f/movie.mkv" && !Value("First address").Contains('?'), Value("First address"));
    Check(Value("Page") == "https://example.com/watch/42", Value("Page"));
    Check(Value("Status").Contains("HTTP 403 from cdn.example.com", StringComparison.Ordinal)
        && Value("Status").Contains("The link may have expired", StringComparison.Ordinal), Value("Status"));
    Check(Value("Address refreshed").Length > 0, "the refresh date is shown");
    properties.Close();
    return Task.CompletedTask;
}, new DownloadRecord
{
    Id = "p1", Url = "http://cdn7.example.com/f/movie.mkv?sig=NEW", FileName = "movie.mkv", Folder = @"C:\Downloads", Status = DownloadStatus.Error,
    Size = 8 * MB, Received = 2 * MB, Resumable = true, Error = "HTTP 403 from cdn.example.com", LinkExpired = true,
    FirstAddress = "http://cdn.example.com/f/movie.mkv", RefreshedAt = new DateTime(2026, 12, 11, 6, 0, 0),
    Headers = new() { ["cookie"] = "session=SECRET", ["referer"] = "https://example.com/watch/42" },
    CreatedAt = new DateTime(2026, 12, 11, 5, 0, 0),
});

static Task PropertiesCommand() => OnUi(async (shell, queue, _) =>
{
    var main = shell.MainWindow;
    ShowOffScreen(main);
    await Task.Delay(700); // the window fills its list from a 500 ms timer
    var list = Only<ListView>(main);
    foreach (ListViewItem row in list.Items) row.Selected = true;
    Check(list.SelectedItems.Count == 6, $"{list.SelectedItems.Count} rows selected");
    MenuItem(main, "Proper&ties").PerformClick();
    var open = (System.Collections.IDictionary)typeof(Shell).GetField("_properties", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(shell)!;
    Check(open.Count == 5, $"{open.Count} Properties windows");
    foreach (var form in open.Values.Cast<Form>().ToList()) form.Dispose();
}, [.. SampleList(), Paused("a5", "one.zip"), Paused("a6", "two.zip")]);

static Task UnfinishedCommands() => OnUi(async (shell, queue, _) =>
{
    var main = shell.MainWindow;
    ShowOffScreen(main);
    await Task.Delay(700); // the window fills its list from a 500 ms timer
    var list = Only<ListView>(main);
    ListViewItem Row(string name) => list.Items.Cast<ListViewItem>().Single(r => r.Text == name);
    bool Enabled() => MenuItem(main, "Refresh &address…").Enabled && MenuItem(main, "Restart from the &beginning…").Enabled;
    Row("setup.iso").Selected = true;
    Check(!Enabled(), "a complete download offers Refresh address or Restart");
    Row("holiday.mp4").Selected = true;
    Check(Enabled(), "a selection with a paused download doesn't offer them");
    Row("setup.iso").Selected = false;
    Row("holiday.mp4").Selected = false;
    Check(!Enabled(), "nothing selected, and still enabled");
}, SampleList());

static Task ExpiredLinkShown() => OnUi(async (shell, queue, _) =>
{
    var expired = queue.Find("e1")!;
    var progress = new ProgressForm(shell, expired);
    ShowOffScreen(progress);
    var status = AllControls(progress).OfType<Label>().Single(l => l.Text.StartsWith("Error:", StringComparison.Ordinal));
    Check(status.Text == "Error: HTTP 403 from cdn.example.com The link may have expired. Refresh the address to carry on with a new one.", status.Text);
    var stops = TabStops(progress);
    Check(stops.SkipWhile(s => s != "Show connections").Take(3).SequenceEqual(["Show connections", "Refresh address…", "Resume"]), string.Join(" > ", stops));
    var letters = AllControls(progress).Where(c => c.Visible && c is ButtonBase or Label).Select(c => c.Text)
        .Select(t => t.IndexOf('&') is var at && at >= 0 && at + 1 < t.Length ? char.ToLowerInvariant(t[at + 1]) : '\0').Where(c => c != '\0').ToList();
    Check(letters.Count(c => c == 'a') == 1, "the letter A is used twice: " + string.Join("", letters));
    progress.Close();
    var paused = new ProgressForm(shell, queue.Find("a2")!);
    ShowOffScreen(paused);
    Check(!AllControls(paused).Any(c => c.Visible && c.Text == "Refresh &address…"), "Refresh address is offered for a download whose link works");
    paused.Close();

    var main = shell.MainWindow;
    ShowOffScreen(main);
    await Task.Delay(700); // the window fills its list from a 500 ms timer
    var row = Only<ListView>(main).Items.Cast<ListViewItem>().Single(r => r.Text == "movie.mkv");
    Check(row.SubItems[5].Text == "Error: HTTP 403 from cdn.example.com", row.SubItems[5].Text);
    Check(row.ToolTipText.Contains("The link may have expired", StringComparison.Ordinal), row.ToolTipText);
}, [.. SampleList(), new DownloadRecord
{
    Id = "e1", Url = "http://cdn.example.com/f/movie.mkv?sig=OLD", FileName = "movie.mkv", Folder = @"C:\Downloads", Category = "Video",
    Status = DownloadStatus.Error, Size = 8 * MB, Received = 2 * MB, Resumable = true, Error = "HTTP 403 from cdn.example.com", LinkExpired = true,
    CreatedAt = new DateTime(2026, 12, 11, 5, 0, 0),
}]);

static async Task NewDownloadOffersMatch()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var other = body.ToArray();
    for (var i = 0; i < other.Length; i += 4096) other[i] ^= 0xFF; // the same size and version tag, other bytes
    var refuse = false;
    using var a = new RangeServer(body) { DelayFor = _ => 25, Accepts = _ => !refuse };
    using var b = new RangeServer(body) { DelayFor = _ => 2 };
    using var c = new RangeServer(other);
    await OnUi(async (shell, queue, _) =>
    {
        async Task<DownloadItem> Expired()
        {
            refuse = false;
            var item = queue.Add(new AddRequest(a.BaseUrl + "/file?sig=old", Connections: 4));
            await WaitUntil(() => item.Received >= 2 * MB, "the first 2 MB");
            await item.PauseAsync();
            refuse = true;
            queue.Resume(item);
            await WaitUntil(() => item.Status == DownloadStatus.Error, "the expired link to fail");
            Check(item.LinkExpired, item.Error);
            return item;
        }
        AddDownloadForm Dialog(RangeServer server)
        {
            var form = new AddDownloadForm(shell.Settings, new AddRequest(server.BaseUrl + "/file"), shell.AppIcon, shell);
            ShowOffScreen(form);
            return form;
        }
        Button UseMatch(Form form) => AllControls(form).OfType<Button>().Single(x => x.Text == "Contin&ue that download");

        var first = await Expired();
        var dialog = Dialog(b);
        await dialog.CheckLinkAsync();
        var note = AllControls(dialog).OfType<Label>().Single(l => l.Text.StartsWith("This looks like the rest of", StringComparison.Ordinal));
        Check(note.Visible && UseMatch(dialog).Visible && note.Text.Contains("\"test file.bin\"", StringComparison.Ordinal), note.Text);
        Check(Only<TextBox>(dialog).AccessibleDescription?.Contains("This looks like the rest of", StringComparison.Ordinal) == true, "the offer is not read with the field");
        UseMatch(dialog).PerformClick();
        await WaitUntil(() => dialog.IsDisposed, "the dialog to close");
        await WaitUntil(() => first.Status is DownloadStatus.Completed or DownloadStatus.Error, "the download to finish", 30);
        Check(first.Status == DownloadStatus.Completed && first.Url == b.BaseUrl + "/file" && Same(body, first.TargetPath!), $"{first.Status}: {first.Error}");
        Check(queue.Items.Count == 1, $"{queue.Items.Count} downloads: one was added");

        var second = await Expired();
        dialog = Dialog(c);
        await dialog.CheckLinkAsync();
        UseMatch(dialog).PerformClick();
        await WaitUntil(() => !UseMatch(dialog).Visible, "the check to refuse");
        note = AllControls(dialog).OfType<Label>().Single(l => l.Text.StartsWith("It is not the same file", StringComparison.Ordinal));
        Check(note.Text.Contains("other bytes", StringComparison.Ordinal) && second.Url.Contains("sig=old", StringComparison.Ordinal), note.Text);
        AllControls(dialog).OfType<Button>().Single(x => x.Text == "&Start download").PerformClick();
        Check(dialog.Result is { } added && added.Url == c.BaseUrl + "/file", "Start download doesn't add it");
    });
}

/// <summary>A paused download of the sample kind, for lists that need more rows.</summary>
static DownloadRecord Paused(string id, string name) => new()
{
    Id = id, Url = "http://example.com/files/" + name, FileName = name, Folder = @"C:\Downloads", Category = "Compressed",
    Status = DownloadStatus.Paused, Size = 10 * MB, Received = MB, Resumable = true, CreatedAt = new DateTime(2026, 12, 11, 4, 0, 0),
};

/// <summary>An item of the main window's Downloads menu, by its text.</summary>
static ToolStripMenuItem MenuItem(Form main, string text) =>
    main.MainMenuStrip!.Items.OfType<ToolStripMenuItem>().Single(m => m.Text == "&Downloads")
        .DropDownItems.OfType<ToolStripMenuItem>().Single(m => m.Text == text);

// ---- 1.6.0: a new address for a download ------------------------------------------------------------

/// <summary>8 MiB at 4 connections, paused with at least 2 MiB on disk.</summary>
static async Task<DownloadItem> PausedWithProgress(RangeServer server, string dir, string path = "/file", Dictionary<string, string>? headers = null)
{
    var d = Tuned(new DownloadItem(new DownloadRecord { Url = server.BaseUrl + path, Folder = dir, Connections = 4, Headers = headers ?? [] }));
    var run = d.StartAsync();
    await WaitUntil(() => d.Received >= 2 * MB, "the first 2 MB");
    await d.PauseAsync();
    await run;
    Check(d.Status == DownloadStatus.Paused && d.Received < 8 * MB, $"paused with progress: {d.Status}, {d.Received}");
    return d;
}

static async Task RebindContinues()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var refuse = false;
    using var a = new RangeServer(body) { DelayFor = _ => 25, Accepts = _ => !refuse };
    using var b = new RangeServer(body) { DelayFor = _ => 2 };
    await WithTemp(async dir =>
    {
        var d = await PausedWithProgress(a, dir, "/file?sig=old");
        refuse = true;
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error?.Contains("403") == true && d.LinkExpired, $"expired: {d.Status}, {d.Error}, {d.LinkExpired}");
        Check(File.Exists(Path.Join(dir, "test file.bin.part")) && File.Exists(Path.Join(dir, "test file.bin.part.dsm")), "the part and its sidecar are kept");

        var statuses = Record(d);
        var watch = Stopwatch.StartNew();
        var result = await d.RebindAsync(new NewAddress(b.BaseUrl + "/file?sig=new"));
        Console.WriteLine($"      a check with {result.Samples} samples took {watch.ElapsedMilliseconds} ms: {result.Message}");
        Check(result.Ok && result.Validators == ValidatorMatch.Same && result.Samples is >= 1 and <= 8 && result.HadProgress, $"{result.Outcome}: {result.Message}");
        Check(d.Status == DownloadStatus.Paused && d.Error is null && !d.LinkExpired && d.Url == b.BaseUrl + "/file?sig=new", $"after the check: {d.Status}, {d.Url}");
        Check(d.FirstAddress == a.BaseUrl + "/file" && d.RefreshedAt is not null, $"first address: {d.FirstAddress}");
        Check(File.ReadAllText(Path.Join(dir, "test file.bin.part.dsm")).Contains("sig=new"), "the sidecar has the new address");

        var compared = b.BytesServed;
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(b.BytesServed - compared < body.Length - MB, $"the new address served {b.BytesServed - compared} bytes: the download started over");
        Check(Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
        lock (statuses)
            Check(statuses.SequenceEqual([DownloadStatus.Paused, DownloadStatus.Connecting, DownloadStatus.Downloading, DownloadStatus.Completed]), string.Join(", ", statuses));
        var done = await d.RebindAsync(new NewAddress(b.BaseUrl + "/file"));
        Check(done.Outcome == RebindOutcome.Completed, $"a complete download takes no new address: {done.Outcome}");
    });
}

static async Task RebindRefuses()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var other = body.Select(b => (byte)(b ^ 0x5A)).ToArray(); // the same size, other bytes everywhere
    var refuse = false;
    using var a = new RangeServer(body) { DelayFor = _ => 25, Accepts = _ => !refuse };
    using var good = new RangeServer(body) { DelayFor = _ => 25 };
    using var smaller = new RangeServer(body[..(6 * MB)]);
    using var otherTag = new RangeServer(body) { ETag = "\"v2\"" };
    using var otherBytes = new RangeServer(other);
    using var portal = new RangeServer(body) { Portal = true };
    using var forbidden = new RangeServer(body) { Accepts = _ => false };
    var fault = Http.ConnectFault;
    Http.ConnectFault = host => host == "gone.invalid" ? SocketError.HostNotFound : null;
    try
    {
        await WithTemp(async dir =>
        {
            var d = await PausedWithProgress(a, dir);
            refuse = true;
            await d.StartAsync();
            var sidecar = Path.Join(dir, "test file.bin.part.dsm");
            string State() => $"{d.Url}|{string.Join(";", d.Headers.OrderBy(h => h.Key))}|{d.Status}|{d.Error}|{d.LinkExpired}|{d.FirstAddress}|{File.ReadAllText(sidecar)}";
            var before = State();
            var cases = new (string Url, RebindOutcome Expect)[]
            {
                (smaller.BaseUrl + "/file", RebindOutcome.DifferentSize),
                (otherTag.BaseUrl + "/file", RebindOutcome.DifferentVersion),
                (otherBytes.BaseUrl + "/file", RebindOutcome.DifferentContent),
                (good.BaseUrl + "/norange", RebindOutcome.NotResumable),
                (portal.BaseUrl + "/file", RebindOutcome.WebPage),
                (forbidden.BaseUrl + "/file", RebindOutcome.Refused),
                ("http://gone.invalid/file", RebindOutcome.Unreachable),
                ("ftp://example.com/file", RebindOutcome.BadAddress),
            };
            foreach (var (url, expect) in cases)
            {
                var result = await d.RebindAsync(new NewAddress(url));
                Console.WriteLine($"      {expect}: {result.Message}");
                Check(result.Outcome == expect, $"{url}: {result.Outcome} ({result.Message}), expected {expect}");
                Check(State() == before, $"{expect}: something changed");
            }

            var ok = await d.RebindAsync(new NewAddress(good.BaseUrl + "/file"));
            Check(ok.Ok, $"a good address afterwards: {ok.Outcome}: {ok.Message}");
            var run = d.StartAsync();
            await WaitUntil(() => d.Status == DownloadStatus.Downloading, "the download to run");
            var busy = await d.RebindAsync(new NewAddress(good.BaseUrl + "/file"));
            Check(busy.Outcome == RebindOutcome.Busy, $"while it runs: {busy.Outcome}");
            await run;
            Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
        });
    }
    finally
    {
        Http.ConnectFault = fault;
    }
}

static async Task RebindWithoutValidators()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var a = new RangeServer(body) { DelayFor = _ => 25 };
    using var bare = new RangeServer(body) { ETag = null };
    using var dated = new RangeServer(body) { ETag = "W/\"v1\"", LastModified = "Tue, 01 Dec 2026 10:00:00 GMT" };
    await WithTemp(async dir =>
    {
        var d = await PausedWithProgress(a, dir);
        var result = await d.RebindAsync(new NewAddress(bare.BaseUrl + "/file"));
        Check(result.Ok && result.Validators == ValidatorMatch.None && result.Samples is > 8 and <= 24, $"{result.Outcome}, {result.Validators}, {result.Samples} samples");
        Check(bare.Log.Count(r => !r.Probe) == result.Samples, $"{bare.Log.Count(r => !r.Probe)} requests for {result.Samples} samples");
        Check(result.SampledBytes <= 24 * 16 * KB, $"{result.SampledBytes} bytes compared");
        // The sidecar keeps what was known ("v1") where the new address says nothing; a weak tag that agrees is no disagreement.
        var weak = await d.RebindAsync(new NewAddress(dated.BaseUrl + "/file"));
        Check(weak.Ok && weak.Validators == ValidatorMatch.None, $"a weak tag that agrees: {weak.Outcome}, {weak.Validators}: {weak.Message}");
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
    });
}

static async Task RebindSession()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var headsA = new System.Collections.Concurrent.ConcurrentQueue<string>();
    var headsB = new System.Collections.Concurrent.ConcurrentQueue<string>();
    using var a = new RangeServer(body) { DelayFor = _ => 25, Accepts = head => { headsA.Enqueue(head); return true; } };
    using var b = new RangeServer(body) { Accepts = head => { headsB.Enqueue(head); return true; } };
    var elsewhere = b.BaseUrl.Replace("127.0.0.1", "localhost"); // another origin
    await WithTemp(async dir =>
    {
        var d = await PausedWithProgress(a, dir, headers: new Dictionary<string, string>
        {
            ["cookie"] = "session=FIRST", ["authorization"] = "Bearer FIRST", ["referer"] = "http://example.com/page", ["user-agent"] = "Probe/1",
        });
        headsA.Clear();
        var same = await d.RebindAsync(new NewAddress(a.BaseUrl + "/file?sig=2"));
        Check(same.Ok && d.Headers.GetValueOrDefault("cookie") == "session=FIRST" && d.Headers.GetValueOrDefault("authorization") == "Bearer FIRST", $"same site keeps the sign-in: {same.Outcome}");
        Check(headsA.Count > 1 && headsA.All(h => h.Contains("Cookie: session=FIRST")), "the same site got the cookie with every request of the check");

        var moved = await d.RebindAsync(new NewAddress(elsewhere + "/file"));
        Check(moved.Ok && !d.Headers.ContainsKey("cookie") && !d.Headers.ContainsKey("authorization"), $"another site gets no sign-in: {moved.Outcome}: {moved.Message}");
        Check(d.Headers.GetValueOrDefault("referer") == "http://example.com/page" && d.Headers.GetValueOrDefault("user-agent") == "Probe/1", "referrer and user agent stay");
        Check(headsB.Count > 1 && headsB.All(h => !h.Contains("Cookie:") && !h.Contains("Authorization:") && h.Contains("Referer: http://example.com/page") && h.Contains("User-Agent: Probe/1")),
            "the other site saw the referrer and user agent, and no sign-in");

        headsB.Clear();
        var fresh = await d.RebindAsync(new NewAddress(elsewhere + "/file?sig=3", new Dictionary<string, string> { ["cookie"] = "session=SECOND" }));
        Check(fresh.Ok && d.Headers.Count == 1 && d.Headers.GetValueOrDefault("cookie") == "session=SECOND", "a fresh sign-in replaces everything: " + string.Join(", ", d.Headers.Keys));
        Check(headsB.All(h => h.Contains("Cookie: session=SECOND") && !h.Contains("Referer:")), "the check used the fresh sign-in");

        var record = d.ToRecord();
        Check(record.Secrets is not null && !JsonSerializer.Serialize(record, Json.Options).Contains("SECOND"), "the record holds no readable secret");
        Check(Secrets.Unprotect(record.Secrets, d.Url)?.GetValueOrDefault("cookie") == "session=SECOND", "sealed for the new site");
        Check(Secrets.Unprotect(record.Secrets, a.BaseUrl + "/file") is null, "and not for the old one");
    });
}

static async Task RebindRaces()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var refuse = false;
    TaskCompletionSource holding = new(), release = new();
    using var a = new RangeServer(body) { DelayFor = _ => 25, Accepts = _ => !refuse };
    using var b = new RangeServer(body)
    {
        HoldFor = async request =>
        {
            if (request.Probe) return;
            holding.TrySetResult(); // the check is in the middle of its samples
            await release.Task;
        },
    };
    await WithTemp(async dir =>
    {
        var d = await PausedWithProgress(a, dir);
        refuse = true;
        var steps = new (string Name, Func<Task> Act)[]
        {
            ("a start that fails at once", () => d.StartAsync()),
            ("a second check", async () => Check((await d.RebindAsync(new NewAddress(b.BaseUrl + "/file"))).Outcome == RebindOutcome.Busy, "a second check runs beside the first")),
            ("a restart", () => { Check(d.StartOver(), "restart refused"); return Task.CompletedTask; }),
            ("a cancel", () => d.CancelAsync()),
        };
        foreach (var (name, act) in steps)
        {
            (holding, release) = (new TaskCompletionSource(), new TaskCompletionSource());
            var url = d.Url;
            var check = d.RebindAsync(new NewAddress(b.BaseUrl + "/file"));
            await holding.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await act();
            release.SetResult();
            var result = await check;
            var expect = name == "a second check" ? RebindOutcome.Accepted : RebindOutcome.Busy;
            Check(result.Outcome == expect, $"{name}: {result.Outcome} ({result.Message})");
            if (expect == RebindOutcome.Busy) Check(d.Url == url, $"{name}: the address changed all the same");
            else
            {
                // put the old address back for the next round
                refuse = false;
                (holding, release) = (new TaskCompletionSource(), new TaskCompletionSource());
                release.SetResult();
                Check((await d.RebindAsync(new NewAddress(a.BaseUrl + "/file"))).Ok, "back to the first address");
                refuse = true;
            }
        }
    });
}

static async Task RebindAfterRestart()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var refuse = false;
    using var a = new RangeServer(body) { DelayFor = _ => 25, Accepts = _ => !refuse };
    using var b = new RangeServer(body) { DelayFor = _ => 2 };
    await WithDataDir(async dir =>
    {
        var list = Path.Join(dir, "data", "downloads.json");
        var first = SecretsQueue(dir);
        var added = first.Add(new AddRequest(a.BaseUrl + "/file?sig=old", Connections: 4));
        await WaitUntil(() => added.Received >= 2 * MB, "the first 2 MB");
        await first.ShutdownAsync();
        refuse = true;

        var queue = SecretsQueue(dir);
        queue.Load();
        var item = queue.Items.Single();
        var result = await queue.RebindAsync(item, new NewAddress(b.BaseUrl + "/file"));
        Check(result.Ok && result.HadProgress, $"{result.Outcome}: {result.Message}");
        var record = Json.Read<List<DownloadRecord>>(list)![0];
        Check(record.Url == b.BaseUrl + "/file" && record.FirstAddress == a.BaseUrl + "/file" && record.RefreshedAt is not null && !record.LinkExpired,
            $"the list at once: {record.Url}, {record.FirstAddress}");
        await WaitUntil(() => item.Status is DownloadStatus.Completed or DownloadStatus.Error, "the download to finish");
        Check(item.Status == DownloadStatus.Completed, item.Error);
        Check(Same(body, item.TargetPath!), "content differs");
        Check(b.BytesServed < body.Length - MB, $"the new address served {b.BytesServed} bytes: the download started over");
        await queue.ShutdownAsync();
    });
}

static async Task RestartFromQueue()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithDataDir(async dir =>
    {
        var queue = SecretsQueue(dir);
        var item = queue.Add(new AddRequest(server.BaseUrl + "/file", Connections: 4));
        await WaitUntil(() => item.Received >= 2 * MB, "the first 2 MB");
        await queue.RestartAsync(item); // pauses the running download, then starts it again
        var servedBefore = server.BytesServed;
        await WaitUntil(() => item.Status is DownloadStatus.Completed or DownloadStatus.Error, "the download to finish", 30);
        Check(item.Status == DownloadStatus.Completed && Same(body, item.TargetPath!), $"{item.Status}: {item.Error}");
        Check(server.BytesServed - servedBefore >= body.Length, $"{server.BytesServed - servedBefore} bytes after the restart: it continued");
        await queue.RestartAsync(item);
        Check(item.Status == DownloadStatus.Completed && File.Exists(item.TargetPath), "a complete download was restarted");
        await queue.ShutdownAsync();
    });
}

static async Task ResumeAsksFirst()
{
    foreach (var variant in new[] { "another size", "another version", "no ranges any more" })
    {
        var bodyA = RandomNumberGenerator.GetBytes(8 * MB);
        var bodyB = RandomNumberGenerator.GetBytes(variant == "another size" ? 6 * MB : 8 * MB);
        var noRanges = false;
        using var server = new RangeServer(bodyA)
        {
            DelayFor = _ => 25,
            FaultFor = _ => noRanges ? RangeServer.Fault.IgnoreRange : RangeServer.Fault.None,
        };
        await WithTemp(async dir =>
        {
            var d = await PausedWithProgress(server, dir);
            var segments = d.SnapshotSegments();
            var part = Path.Join(dir, "test file.bin.part");
            if (variant == "no ranges any more") noRanges = true;
            else server.ReplaceAfter(server.Requests, bodyB, "\"v2\"");

            var again = Tuned(New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName));
            await again.StartAsync();
            var expect = variant == "no ranges any more" ? DownloadItem.NoResume : DownloadItem.AddressChanged;
            Check(again.Status == DownloadStatus.Error && again.Error == expect && again.LinkExpired, $"{variant}: {again.Status}: {again.Error}");
            CheckPart(bodyA, part, segments, variant + ": the part after the refused resume");

            Check(again.StartOver(), variant + ": restart refused");
            server.Down = true;
            again.StartRetries = 0;
            await again.StartAsync();
            Check(again.Status == DownloadStatus.Error, $"{variant}: a restart with the server away: {again.Status}");
            CheckPart(bodyA, part, segments, variant + ": the part after a restart that never began");
            server.Down = false;
            await again.StartAsync();
            Check(again.Status == DownloadStatus.Completed, $"{variant}: after the restart: {again.Error}");
            Check(Same(variant == "no ranges any more" ? bodyA : bodyB, again.TargetPath!), variant + ": the restart gives the file as it is now");
        });
    }
}

static Task SameFileRules()
{
    const string Date1 = "Tue, 01 Dec 2026 10:00:00 GMT", Date2 = "Wed, 02 Dec 2026 10:00:00 GMT";
    var cases = new (string? E1, string? L1, string? E2, string? L2, ValidatorMatch Expect)[]
    {
        ("\"a\"", null, "\"a\"", null, ValidatorMatch.Same),
        ("\"a\"", null, "\"b\"", null, ValidatorMatch.Differ),
        ("\"a\"", null, "W/\"a\"", null, ValidatorMatch.None),
        ("W/\"a\"", null, "W/\"b\"", null, ValidatorMatch.Differ),
        ("W/\"a\"", Date1, "\"a\"", Date1, ValidatorMatch.Same),
        ("\"a\"", Date1, "\"a\"", Date2, ValidatorMatch.Differ),
        (null, Date1, null, Date1, ValidatorMatch.Same),
        (null, Date1, null, Date2, ValidatorMatch.Differ),
        ("\"a\"", null, null, Date1, ValidatorMatch.None),
        (null, null, "\"a\"", Date1, ValidatorMatch.None),
        (null, null, null, null, ValidatorMatch.None),
    };
    foreach (var c in cases)
        Check(Http.CompareValidators(c.E1, c.L1, c.E2, c.L2) == c.Expect, $"({c.E1}, {c.L1}) and ({c.E2}, {c.L2}): {Http.CompareValidators(c.E1, c.L1, c.E2, c.L2)}");

    const int L = 16 * KB;
    // Four ranges of 1 MiB: the first finished, the second half done, the third untouched, the fourth a quarter done.
    SegmentState[] segments = [new(0, MB - 1, MB), new(MB, 2 * MB - 1, MB / 2), new(2 * MB, 3 * MB - 1, 0), new(3 * MB, 4 * MB - 1, MB / 4)];
    (long Start, long End)[] runs = [(0, MB + MB / 2), (3 * MB, 3 * MB + MB / 4)];
    var seed = new Random(7);
    for (var round = 0; round < 50; round++)
    {
        var plan = Segments.SamplePlan(segments, 24, L, seed.NextInt64);
        Check(plan.Count is > 3 and <= 24, $"{plan.Count} samples");
        Check(plan.All(s => runs.Any(r => s.Start >= r.Start && s.Start + s.Length <= r.End)), "a sample lies outside what was downloaded");
        Check(plan.Contains(new Segments.Sample(0, L)), "the head of the file is compared");
        Check(plan.Contains(new Segments.Sample(MB + MB / 2 - L, L)) && plan.Contains(new Segments.Sample(3 * MB + MB / 4 - L, L)), "the ends of the runs are compared");
        Check(!plan.Contains(new Segments.Sample(MB - L, L)) || plan.IndexOf(new Segments.Sample(MB - L, L)) >= 3, "the end of a finished range inside a run is no frontier");
        for (var i = 0; i < plan.Count; i++)
            for (var j = i + 1; j < plan.Count; j++)
                Check(plan[i].Start + plan[i].Length <= plan[j].Start || plan[j].Start + plan[j].Length <= plan[i].Start, "two samples overlap");
    }
    Check(Segments.SamplePlan(segments, 8, L).Count == 8, "never more than asked for");
    Check(Segments.SamplePlan([new(0, MB - 1, 0)], 8, L).Count == 0, "nothing downloaded, nothing to compare");
    var small = Segments.SamplePlan([new(0, MB - 1, 1000)], 8, L);
    Check(small.Count == 1 && small[0] == new Segments.Sample(0, 1000), $"a small part is compared whole: {string.Join(", ", small)}");
    var fixedPlan = Segments.SamplePlan(segments, 8, L, n => n / 2);
    Check(fixedPlan.SequenceEqual(Segments.SamplePlan(segments, 8, L, n => n / 2)), "the same random numbers give the same plan");
    return Task.CompletedTask;
}

static async Task RedirectTargetExpires()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    foreach (var renewed in new[] { true, false })
    {
        var ticket = 1;
        var refuseOld = false;
        using var server = new RangeServer(body)
        {
            DelayFor = start => start >= 4 * MB ? 60 : 10, // the first half finishes early, so its connections go on to help: new requests
            Location = () => $"/file?t={Volatile.Read(ref ticket)}",
            Accepts = head => !(refuseOld && head.StartsWith("GET /file?t=1 ", StringComparison.Ordinal)),
        };
        await WithTemp(async dir =>
        {
            var d = Tuned(New(server.BaseUrl + "/redirect", dir, 4));
            var statuses = Record(d);
            var run = d.StartAsync();
            await WaitUntil(() => d.Received >= 2 * MB, "the first 2 MB");
            if (renewed) Volatile.Write(ref ticket, 2);
            refuseOld = true;
            var watch = Stopwatch.StartNew();
            await run;
            var asked = server.Log.Count(r => r.Path == "/redirect");
            if (renewed)
            {
                Check(d.Status == DownloadStatus.Completed, $"renewed: {d.Status}: {d.Error}");
                NeverFailed(statuses, "renewed");
                Check(Same(body, d.TargetPath!), "renewed: content differs");
                Check(asked >= 2 && server.Log.Any(r => r.Path == "/file?t=2" && !r.Probe), $"renewed: the address was asked {asked} times");
            }
            else
            {
                Check(d.Status == DownloadStatus.Error && d.Error?.Contains("403") == true && d.LinkExpired, $"not renewed: {d.Status}: {d.Error}");
                Check(asked <= 2 + watch.ElapsedMilliseconds / d.RecoverMs, $"not renewed: the address was asked {asked} times in {watch.ElapsedMilliseconds} ms");
            }
        });
    }
}

// ---- Several networks (1.9.0) -------------------------------------------------------------------
// Fake networks: on Windows a socket may bind any address in 127.0.0.0/8, and the server sees it as the client's address.
// The download's own route to 127.0.0.1 is 127.0.0.1.

static NetLink Fake(string name, string address, bool metered = false) =>
    new("test-" + name, name, NetworkInterface.LoopbackInterfaceIndex, IPAddress.Parse(address), metered);

/// <summary>Run with these as every download's extra networks, of any size. Fails when the lane code met something it didn't expect.</summary>
static async Task WithNetworks(Func<IReadOnlyList<NetLink>> links, Func<Task> run)
{
    var previous = NetLinks.Override;
    var (min, seconds) = (DownloadItem.LaneMinBytes, DownloadItem.LaneMinSeconds);
    NetLinks.Override = _ => links();
    DownloadItem.LaneMinBytes = 0;
    DownloadItem.LaneMinSeconds = 0;
    DownloadItem.LaneFault = null;
    try
    {
        await run();
        Check(DownloadItem.LaneFault is null, "the lane code met something unexpected: " + DownloadItem.LaneFault);
    }
    finally
    {
        NetLinks.Override = previous;
        (DownloadItem.LaneMinBytes, DownloadItem.LaneMinSeconds) = (min, seconds);
    }
}

static LaneInfo LaneOf(DownloadItem d, string name) => d.SnapshotLanes().Single(l => l.Name == name);

static async Task PinnedConnections()
{
    var body = RandomNumberGenerator.GetBytes(64 * KB);
    using var server = new RangeServer(body);
    var a = Fake("A", NetA);
    var b = Fake("B", NetB);
    var url = new Uri(server.BaseUrl + "/file");
    var none = new Dictionary<string, string>();
    try
    {
        foreach (var (via, expect) in new (NetLink?, string)[] { (a, NetA), (null, Own), (b, NetB), (a, NetA), (null, Own), (b, NetB) })
        {
            var bytes = await Http.ReadRangeAsync(url, none, 0, 1024, body.Length, null, "\"v1\"", null, default, via: via);
            Check(bytes.AsSpan().SequenceEqual(body.AsSpan(0, 1024)), "the bytes differ");
            Check(server.Log.Last().Remote == expect, $"a request for {via?.Name ?? "the own route"} came from {server.Log.Last().Remote}");
        }
        Check(server.Accepted == 3, $"{server.Accepted} connections for three networks: each keeps its own and uses it again");

        var (response, _) = await Http.GetAsync(new Uri(server.BaseUrl + "/redirect"), none, 0, 0, null, default, via: b);
        response.Dispose();
        Check(server.Log.TakeLast(2).All(r => r.Remote == NetB), "a redirect was followed over another network");

        // An address no adapter of this PC has: refused at once, as the network's trouble and not the server's.
        var gone = Fake("Gone", "192.0.2.1");
        var watch = Stopwatch.StartNew();
        Exception? caught = null;
        try { await Http.ProbeAsync(url, none, default, via: gone); }
        catch (Exception ex) { caught = ex; }
        Check(Http.FindNetLinkError(caught) is not null, $"expected the network's error, got {caught}");
        Check(watch.ElapsedMilliseconds < 1000, $"took {watch.ElapsedMilliseconds} ms");
        Check(Http.Describe(caught!).StartsWith("Gone can't be used", StringComparison.Ordinal), Http.Describe(caught!));
        Http.Retire(gone);

        // A network that went away takes its idle connections with it; the others keep theirs.
        var before = server.Accepted;
        Http.Retire(a);
        await Http.ProbeAsync(url, none, default, via: a);
        await Http.ProbeAsync(url, none, default, via: b);
        Check(server.Accepted == before + 1, $"{server.Accepted - before} new connections after one network was retired");
    }
    finally
    {
        Http.Retire(a);
        Http.Retire(b);
    }
}

static async Task ExtraNetworkCarriesBytes()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 30 };
    await WithNetworks(() => [Fake("A", NetA), Fake("B", NetB, metered: true)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var statuses = Record(d);
        var paid = DownloadItem.MeteredBytes;
        var run = d.StartAsync();
        var most = new int[3]; // the most connections each network had at once, as the download itself counts them
        while (!run.IsCompleted)
        {
            var seen = d.SnapshotLanes();
            for (var i = 0; i < seen.Length; i++) most[i] = Math.Max(most[i], seen[i].Connections);
            await Task.Delay(2);
        }
        await run;
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        foreach (var remote in new[] { Own, NetA, NetB })
            Check(server.BytesFrom(remote) > 512 * KB, $"{remote} carried {server.BytesFrom(remote)} bytes");
        var lanes = d.SnapshotLanes();
        Check(lanes.Length == 3 && lanes[0].Own && lanes.Skip(1).All(l => l.State == LaneState.Active), string.Join(", ", lanes));
        Check(lanes.Sum(l => l.Bytes) == body.Length, $"the networks' bytes add up to {lanes.Sum(l => l.Bytes)}");
        Check(LaneOf(d, "A").Bytes <= server.BytesFrom(NetA), "A is credited with more than it was sent");
        Check(DownloadItem.MeteredBytes - paid == LaneOf(d, "B").Bytes && LaneOf(d, "B").Metered, "the metered network's bytes are not counted as paid data");
        Check(most.SequenceEqual([4, 4, 4]), $"connections at once per network: {string.Join(", ", most)}; each may have 4");
        // The check of a network: one probe, then two samples of 16 KiB the own route had already written.
        var asked = server.Log.Where(r => r.Remote == NetA).Take(3).ToList();
        Check(asked[0].Probe && asked.Skip(1).All(r => r.End - r.Start + 1 == 16 * KB), string.Join("; ", asked.Select(r => $"{r.Start}-{r.End}")));
        Check(Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
        Check(!Http.HasClient(Fake("A", NetA)) && !Http.HasClient(Fake("B", NetB)), "a network's client was kept after the last download let go of it");
        NeverFailed(statuses, "two extra networks");
    }));
}

static async Task FastExtraNetwork()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    // The own route: 4 connections of 320 KiB/s, so 12.8 s alone. The extra network is ten times as fast.
    using var server = new RangeServer(body) { DelayBy = r => r.Remote == Own ? 200 : 20 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(watch.Elapsed.TotalSeconds < 6, $"took {watch.Elapsed.TotalSeconds:F1} s; the own route alone needs 12.8 s");
        Check(LaneOf(d, "A").Bytes > body.Length * 0.6, $"the fast network carried {LaneOf(d, "A").Bytes * 100 / body.Length} %");
    }));
}

static async Task SlowExtraNetwork()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    // The own route alone: 4 connections of 3.2 MiB/s, 1.25 s. The extra network is ten times slower.
    using var server = new RangeServer(body) { DelayBy = r => r.Remote == Own ? 20 : 200 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        // The takeover of slow tails sees a connection's speed after 1.5 s, at a tick of one second: up to about 3 s late.
        Check(watch.Elapsed.TotalSeconds < 1.25 + 3.5, $"took {watch.Elapsed.TotalSeconds:F1} s; the own route alone needs 1.25 s");
        Check(LaneOf(d, "A").Bytes < body.Length * 0.3, $"the slow network carried {LaneOf(d, "A").Bytes * 100 / body.Length} %");
    }));
}

static async Task ExtraNetworkDrops()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 40 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var waited = false;
        d.Progress += item => waited |= item.Waiting != WaitReason.None;
        var run = d.StartAsync();
        await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB, "the extra network's first megabyte");
        server.Drop(NetA);
        await WaitUntil(() => LaneOf(d, "A").State == LaneState.Resting, "the network to be rested", seconds: 5);
        Check(LaneOf(d, "A").Connections == 0, $"{LaneOf(d, "A").Connections} connections still on the dropped network");
        Check(!string.IsNullOrEmpty(LaneOf(d, "A").Reason), "no reason given");
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(!waited, "the download waited for the network although its own route was fine");
        NeverFailed(statuses, "an extra network dropped");
    }));
}

static async Task ExtraNetworkGoesSilent()
{
    var body = RandomNumberGenerator.GetBytes(48 * MB); // long enough for three silent connections in a row to be noticed
    using var server = new RangeServer(body) { DelayFor = _ => 40 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.StallMs = 400;
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB, "the extra network's first megabyte");
        server.Silence(NetA);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(LaneOf(d, "A").State == LaneState.Resting, $"the silent network is {LaneOf(d, "A").State}");
        NeverFailed(statuses, "an extra network went silent");
    }));
}

static async Task ExtraNetworkRefused()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    // A link signed for one address: every request from another one is refused.
    using var server = new RangeServer(body) { DelayFor = _ => 20, FaultFor = r => r.Remote == NetA ? RangeServer.Fault.Forbidden : RangeServer.Fault.None };
    await WithNetworks(() => [Fake("A", NetA), Fake("B", NetB)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var statuses = Record(d);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        var a = LaneOf(d, "A");
        Check(a.State == LaneState.Refused && a.Reason!.Contains("HTTP 403") && a.Bytes == 0, $"{a.State}: {a.Reason}, {a.Bytes} bytes");
        Check(server.Log.Count(r => r.Remote == NetA) == 1, $"{server.Log.Count(r => r.Remote == NetA)} requests over the refused network");
        Check(LaneOf(d, "B").State == LaneState.Active && server.BytesFrom(NetB) > 0, "the other network should have been used");
        NeverFailed(statuses, "a refused network");
    }));
}

static async Task ExtraNetworkRefusedLater()
{
    var body = RandomNumberGenerator.GetBytes(32 * MB);
    var expired = false; // a redirect target whose signature ran out refuses ranges; the download's own address still answers
    using var server = new RangeServer(body)
    {
        DelayFor = _ => 60,
        FaultFor = r => expired && r.Remote == NetA && r.End - r.Start + 1 > 16 * KB ? RangeServer.Fault.Forbidden : RangeServer.Fault.None,
    };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        d.LaneRestMs = 300;
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB, "the extra network's first megabyte");
        expired = true;
        d.OnWake(); // every connection is replaced: the network's new requests meet the refusal
        await WaitUntil(() => LaneOf(d, "A").State == LaneState.Resting, "the network to be rested", seconds: 5);
        Check(LaneOf(d, "A").Reason == "the server stopped accepting it (HTTP 403)", LaneOf(d, "A").Reason);
        var before = LaneOf(d, "A").Bytes;
        expired = false;
        await WaitUntil(() => LaneOf(d, "A").State == LaneState.Active && LaneOf(d, "A").Bytes > before, "the network to be used again", seconds: 5);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        NeverFailed(statuses, "a network that was refused for a while");
    }));
}

static async Task ExtraNetworkOtherBytes()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    var other = RandomNumberGenerator.GetBytes(8 * MB);
    foreach (var (what, etag, etagOther, samples, reason) in new (string, string?, string?, int, string)[]
    {
        ("the same tag, other bytes", "\"v1\"", "\"v1\"", 2, "other bytes"),
        ("no tag, other bytes", null, null, 8, "other bytes"),
        ("another tag", "\"v1\"", "\"v2\"", 0, "another version"),
    })
    {
        // One edge of the server has another build of the file, of the same size.
        using var server = new RangeServer(body)
        {
            ETag = etag, DelayFor = _ => 20,
            BodyBy = r => r.Remote == NetA ? other : null,
            ETagBy = r => r.Remote == NetA ? etagOther : null,
        };
        await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
        {
            var d = New(server.BaseUrl + "/file", dir, 4);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, $"{what}: {d.Error}");
            Check(Same(body, d.TargetPath!), $"{what}: bytes of the other file were written");
            var a = LaneOf(d, "A");
            Check(a.State == LaneState.Refused && a.Reason!.Contains(reason) && a.Bytes == 0, $"{what}: {a.State}, {a.Reason}, {a.Bytes} bytes");
            var asked = server.Log.Where(r => r.Remote == NetA && !r.Probe).ToList();
            Check(asked.Count <= Math.Max(samples, 1) && asked.All(r => r.End - r.Start + 1 <= 16 * KB),
                $"{what}: {asked.Count} requests after the probe, the largest for {asked.Select(r => r.End - r.Start + 1).DefaultIfEmpty().Max()} bytes");
        }));
    }
    // And the same server without the other edge: with no tag to compare, eight samples are read before the network is used.
    using var plain = new RangeServer(body) { ETag = null, DelayFor = _ => 60 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = New(plain.BaseUrl + "/file", dir, 4);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), d.Error ?? "content differs");
        var first = plain.Log.Where(r => r.Remote == NetA).Take(9).ToList();
        Check(first.Count == 9 && first[0].Probe && first.Skip(1).All(r => r.End - r.Start + 1 <= 16 * KB), "expected a probe and eight samples first");
        Check(LaneOf(d, "A").Bytes > 0, "the network was never used");
    }));
}

static async Task SignInOnEveryNetwork()
{
    var body = RandomNumberGenerator.GetBytes(12 * MB);
    // B is another site: another port is another authority, as far as cookies and Authorization go.
    using var b = new RangeServer(body) { DelayFor = _ => 40 };
    using var a = new RangeServer(body) { Location = () => b.BaseUrl + "/file" };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = new DownloadItem(new DownloadRecord
        {
            Url = a.BaseUrl + "/redirect", Folder = dir, Connections = 4,
            Headers = new() { ["cookie"] = "session=SECRET", ["authorization"] = "Bearer SECRET", ["referer"] = "https://example.com/page" },
        });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(b.BytesFrom(NetA) > 512 * KB, $"the extra network carried {b.BytesFrom(NetA)} bytes: the test proves nothing");
        Check(a.Log.Any(r => r.Remote == NetA) && a.Log.All(r => HasHeader(r, "Cookie: session=SECRET") && HasHeader(r, "Authorization: Bearer SECRET")),
            "every request to the download's own site carries its sign-in, over the extra network too");
        var leaked = b.Log.Count(r => HasHeader(r, "Cookie:") || HasHeader(r, "Authorization:"));
        Check(leaked == 0, $"{leaked} of {b.Log.Count} requests to the redirect target carried the sign-in");
        Check(b.Log.All(r => HasHeader(r, "Referer: https://example.com/page")), "the referrer still goes to the target");
    }));
}

static async Task CapPerNetwork()
{
    var body = RandomNumberGenerator.GetBytes(12 * MB);
    using var server = new RangeServer(body) { MaxConnectionsPerRemote = 2, DelayFor = _ => 20 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 6);
        var statuses = Record(d);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.MaxServingFrom(Own) <= 2 && server.MaxServingFrom(NetA) <= 2, $"{server.MaxServingFrom(Own)} and {server.MaxServingFrom(NetA)} at once");
        Check(server.MaxServing > 2, $"{server.MaxServing} at once in all: the cap of one network held the other back");
        Check(LaneOf(d, "A").State == LaneState.Active && LaneOf(d, "A").Bytes > 0, $"A is {LaneOf(d, "A").State}");
        // Each network learns its own cap: four refusals take it from 6 connections to 2, and one more is tried now and then.
        Check(server.RefusedFrom(Own) <= 8 && server.RefusedFrom(NetA) <= 8,
            $"refused {server.RefusedFrom(Own)} times on the own route and {server.RefusedFrom(NetA)} times on the extra network");
        NeverFailed(statuses, "a cap per address");
    }));
}

static async Task LaneKeepsItsOwnValidator()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    // The same file behind two edges: one gives a weak tag, which can't be sent as If-Range, the other a strong one.
    using var server = new RangeServer(body) { ETag = "W/\"v1\"", DelayFor = _ => 40, ETagBy = r => r.Remote == NetA ? "\"v1\"" : null };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        var own = server.Log.Where(r => r.Remote == Own && !r.Probe).ToList();
        var extra = server.Log.Where(r => r.Remote == NetA && !r.Probe && r.End - r.Start + 1 > 16 * KB).ToList();
        Check(extra.Count > 0 && LaneOf(d, "A").Bytes > 0, "the extra network was never used: the test proves nothing");
        Check(own.All(r => r.IfRange is null), "the own route sent a weak tag as If-Range");
        Check(extra.All(r => r.IfRange == "\"v1\""), "the extra network sent " + string.Join(", ", extra.Select(r => r.IfRange ?? "nothing").Distinct()));
        // No strong tag in common: the tags' text agrees, which is no proof, so eight samples were compared first.
        Check(server.Log.Count(r => r.Remote == NetA && !r.Probe && r.End - r.Start + 1 == 16 * KB) == 8, "expected eight samples");
    }));
}

static async Task OwnRouteDies()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 30 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var waited = false;
        d.Progress += item => waited |= item.Waiting != WaitReason.None;
        var run = d.StartAsync();
        await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB && d.Received >= 3 * MB, "both networks at work");
        var ownBefore = server.BytesFrom(Own);
        server.Drop(Own); // the route Windows chose stops carrying anything; Windows itself notices nothing
        await run.WaitAsync(TimeSpan.FromSeconds(40));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.BytesFrom(Own) - ownBefore < 256 * KB, "the dropped route still carried data");
        Check(!waited, "the download parked although a network was delivering");
        NeverFailed(statuses, "the own route died");
    }));
}

static async Task PauseAcrossNetworks()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 30 };
    await WithTemp(async dir =>
    {
        DownloadItem first = null!;
        await WithNetworks(() => [Fake("A", NetA)], async () =>
        {
            first = New(server.BaseUrl + "/file", dir, 4);
            var run = first.StartAsync();
            await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB && first.Received >= 4 * MB, "both networks at work");
            await first.PauseAsync();
            await run;
            Check(first.Status == DownloadStatus.Paused && first.ActiveConnections == 0, $"status {first.Status}, {first.ActiveConnections} connections");
        });
        await Task.Delay(300); // the server counts a chunk when it has handed it to Windows, also for a client that just left
        var served = server.BytesServed;
        var fromA = server.BytesFrom(NetA);
        var requestsA = server.Log.Count(r => r.Remote == NetA);
        var resumed = New(server.BaseUrl + "/file", dir, 4, fileName: first.FileName); // no extra network this time
        await resumed.StartAsync();
        Check(resumed.Status == DownloadStatus.Completed, resumed.Error);
        Check(Same(body, resumed.TargetPath!), "content differs");
        Check(server.BytesServed - served < body.Length - 3 * MB, "the resume downloaded what both networks had already written");
        Check(server.BytesFrom(NetA) == fromA && server.Log.Count(r => r.Remote == NetA) == requestsA, "the paused network was used again");
        Check(Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
    });
}

static async Task SpeedLimitAcrossNetworks()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    await WithNetworks(() => [Fake("A", NetA), Fake("B", NetB)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4, speedLimit: 512 * KB);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        var seconds = watch.Elapsed.TotalSeconds;
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(seconds >= 1.4 && seconds < 6, $"took {seconds:F2}s at 512 KiB/s over three networks");
        Check(server.BytesFrom(NetA) + server.BytesFrom(NetB) > 0, "no extra network was used: the test proves nothing");
    }));
}

static async Task NetworkWithoutAdapter()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 20 };
    await WithNetworks(() => [Fake("Gone", "192.0.2.1")], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => d.SnapshotLanes().Any(l => l.Name == "Gone" && l.State == LaneState.Resting), "the network to be given up", seconds: 2);
        Check(LaneOf(d, "Gone").Reason!.StartsWith("Gone can't be used", StringComparison.Ordinal), LaneOf(d, "Gone").Reason);
        await run;
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), d.Error ?? "content differs");
        Check(server.BytesFrom(Own) == server.BytesServed, "bytes came from somewhere else");
        NeverFailed(statuses, "a network without an adapter");
    }));
}

static async Task NetworksComeAndGo()
{
    var body = RandomNumberGenerator.GetBytes(24 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 40 };
    IReadOnlyList<NetLink> now = [Fake("A", NetA)];
    await WithNetworks(() => now, () => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB, "network A at work");
        Check(LaneOf(d, "A").State == LaneState.Active && Http.HasClient(Fake("A", NetA)), "A should be in use");
        // With less left than a new network is worth, one that is in use stays in use when Windows reports a change.
        DownloadItem.LaneMinBytes = 64 * MB;
        NetworkWatch.RaiseChanged();
        await Task.Delay(300);
        Check(LaneOf(d, "A").State == LaneState.Active, $"A is {LaneOf(d, "A").State}: {LaneOf(d, "A").Reason}");
        DownloadItem.LaneMinBytes = 0;
        now = [Fake("B", NetB)]; // A is unplugged, B is plugged in
        server.Drop(NetA);
        NetworkWatch.RaiseChanged();
        await WaitUntil(() => LaneOf(d, "A").State == LaneState.Gone && LaneOf(d, "A").Connections == 0, "A to be closed", seconds: 3);
        Check(LaneOf(d, "A").Reason == "it is no longer available", LaneOf(d, "A").Reason);
        await WaitUntil(() => server.BytesFrom(NetB) >= 1 * MB, "network B at work", seconds: 5);
        var a = server.BytesFrom(NetA);
        now = []; // and B goes too
        NetworkWatch.RaiseChanged();
        await WaitUntil(() => LaneOf(d, "B").State == LaneState.Gone, "B to be closed", seconds: 3);
        await run.WaitAsync(TimeSpan.FromSeconds(40));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.BytesFrom(NetA) == a, "A carried data after it was gone");
        Check(!Http.HasClient(Fake("A", NetA)) && !Http.HasClient(Fake("B", NetB)), "a client was kept for a network that is gone");
        NeverFailed(statuses, "networks came and went");
    }));
}

static async Task WaitingStopsExtraNetworks()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 30 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithNetwork(set => WithTemp(async dir =>
    {
        var d = Tuned(New(server.BaseUrl + "/file", dir, 4));
        var statuses = Record(d);
        var run = d.StartAsync();
        await WaitUntil(() => server.BytesFrom(NetA) >= 1 * MB, "the extra network at work");
        NetworkGone(server, set);
        await WaitUntil(() => d.Waiting == WaitReason.Network && d.ActiveConnections == 0, "waiting for the network", seconds: 3);
        var accepted = server.Accepted;
        await Task.Delay(1000);
        Check(server.Accepted == accepted, $"{server.Accepted - accepted} connections while the download waited");
        var before = server.BytesFrom(NetA);
        NetworkBack(server, set);
        await run.WaitAsync(TimeSpan.FromSeconds(30));
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.BytesFrom(NetA) > before, "the extra network was not used again after the wait");
        NeverFailed(statuses, "a wait with two networks");
    })));
}

static async Task OneNetworkOnly()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 20 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        // Below the size from which extra networks are worth their check.
        DownloadItem.LaneMinBytes = 16 * MB;
        var small = New(server.BaseUrl + "/file", dir, 4);
        await small.StartAsync();
        Check(small.Status == DownloadStatus.Completed, small.Error);
        Check(server.Log.All(r => r.Remote == Own), "a small download asked over an extra network");
        Check(small.SnapshotLanes().Length == 1, "a small download has an extra lane");

        // Told to use one network.
        DownloadItem.LaneMinBytes = 0;
        var one = New(server.BaseUrl + "/file", dir, 4);
        one.SetOneNetwork(true);
        await one.StartAsync();
        Check(one.Status == DownloadStatus.Completed, one.Error);
        Check(server.Log.All(r => r.Remote == Own), "a download told to use one network used another");
        Check(one.ToRecord().OneNetwork && new DownloadItem(one.ToRecord()).OneNetwork, "the choice is not saved with the download");

        // Nearly done by the own route's speed: the network is checked, and then left alone.
        DownloadItem.LaneMinSeconds = 10;
        using var steady = new RangeServer(RandomNumberGenerator.GetBytes(16 * MB)) { DelayFor = _ => 60 }; // about four seconds in all
        var quick = New(steady.BaseUrl + "/file", dir, 4);
        await quick.StartAsync();
        Check(quick.Status == DownloadStatus.Completed, quick.Error);
        var asked = steady.Log.Where(r => r.Remote == NetA).ToList();
        Check(asked.Count <= 3 && asked.All(r => r.End - r.Start + 1 <= 16 * KB), $"{asked.Count} requests over a network that could not have helped");
        Check(LaneOf(quick, "A").State == LaneState.Resting && LaneOf(quick, "A").Reason == "the download is nearly done", $"{LaneOf(quick, "A").State}: {LaneOf(quick, "A").Reason}");
    }));
}

static Task NetworkRules()
{
    static Adapter A(string id, string name, string description = "Adapter", NetworkInterfaceType type = NetworkInterfaceType.Ethernet, bool up = true,
        string? v4 = null, string? gateway = null, int? connectivity = 0x40, uint? cost = 1, string? mac = null, int index = 5) =>
        new(id, name, description, type, up, index, v4 is null ? null : IPAddress.Parse(v4), gateway is null ? null : IPAddress.Parse(gateway), connectivity, cost, mac);
    var wifi = A("w", "Wi-Fi", "Intel Wi-Fi 6", NetworkInterfaceType.Wireless80211, v4: "192.168.1.20", gateway: "192.168.1.1", mac: "AA");
    var dock = A("e", "Ethernet", "USB Ethernet", v4: "192.168.1.30", gateway: "192.168.1.1", mac: "AA");
    var second = A("e2", "Ethernet 2", "Realtek", v4: "192.168.1.40", gateway: "192.168.1.1", mac: "BB"); // another router with the same address
    var phone = A("p", "Ethernet 3", "Remote NDIS based Internet Sharing Device", v4: "192.168.42.10", gateway: "192.168.42.129");
    var paid = A("m", "Wi-Fi 2", "TP-Link Wireless", NetworkInterfaceType.Wireless80211, v4: "10.0.0.5", gateway: "10.0.0.1", cost: 2);
    var portal = A("h", "Wi-Fi 3", "Hotel", NetworkInterfaceType.Wireless80211, v4: "10.1.0.5", gateway: "10.1.0.1", connectivity: 0x20);
    var wsl = A("v", "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", v4: "172.20.0.1");
    var bare = A("n", "Ethernet 4", "Intel", v4: "10.9.0.5");
    var vpn = A("t", "Office", "WireGuard Tunnel", NetworkInterfaceType.Tunnel, v4: "10.8.0.2", connectivity: null, cost: null);
    var unplugged = A("u", "Ethernet 5", "Intel", up: false);
    var unknown = A("k", "Ethernet 6", "Intel", v4: "10.3.0.5", gateway: "10.3.0.1", connectivity: null, cost: null); // Windows couldn't be asked
    Adapter[] all = [wifi, dock, second, phone, paid, portal, wsl, bare, vpn, unplugged, unknown];
    var everything = all.Select(a => a.Id).ToArray();

    var views = NetLinks.Describe(all, IPAddress.Parse("192.168.1.20"));
    LinkUse Use(string id) => views.Single(v => v.Adapter.Id == id).Use;
    Check(Use("w") == LinkUse.OwnRoute && Use("e") == LinkUse.SameRouter && Use("e2") == LinkUse.Usable, $"{Use("w")}, {Use("e")}, {Use("e2")}");
    Check(Use("p") == LinkUse.Metered && Use("m") == LinkUse.Metered, "a phone and a network Windows calls metered are metered");
    Check(Use("h") == LinkUse.NoInternet && Use("v") == LinkUse.Virtual && Use("n") == LinkUse.NoGateway, $"{Use("h")}, {Use("v")}, {Use("n")}");
    Check(Use("t") == LinkUse.Vpn && Use("u") == LinkUse.Down && Use("k") == LinkUse.Usable, $"{Use("t")}, {Use("u")}, {Use("k")}");
    Check(views.All(v => v.Reason.Length > 0 && !v.Reason.EndsWith('.')), "every network has a reason, written to follow its name");

    string Used(IReadOnlyCollection<string> chosen, bool metered = false, bool limited = false, IPAddress? own = null) =>
        string.Join(",", NetLinks.Extra(NetLinks.Describe(all, own ?? IPAddress.Parse("192.168.1.20")), chosen, metered, limited).Links.Select(l => l.Name));
    Check(Used([]) == "", "nothing chosen, nothing used");
    Check(Used(everything) == "Ethernet,Ethernet 2,Ethernet 6", Used(everything));           // ticked by hand: the same router too
    Check(Used(everything, metered: true) == "Ethernet,Ethernet 2,Ethernet 3,Wi-Fi 2,Ethernet 6", Used(everything, metered: true));
    Check(Used(everything, metered: true, limited: true) == "Ethernet,Ethernet 2,Ethernet 6", "paid data was spent under a speed limit");
    Check(Used(["p"]) == "" && Used(["h"]) == "" && Used(["v"]) == "" && Used(["t"]) == "" && Used(["n"]) == "", "a network that can't be used was");
    // With a VPN on, Windows' own route is the tunnel: nothing may go around it.
    var (none, why) = NetLinks.Extra(NetLinks.Describe(all, IPAddress.Parse("10.8.0.2")), everything, true, false);
    Check(none.Count == 0 && why!.Contains("VPN"), $"{none.Count} networks beside a VPN: {why}");
    // An own route that is no adapter in the list (a tunnel Windows doesn't list): the same.
    Check(NetLinks.Extra(NetLinks.Describe(all, IPAddress.Parse("100.64.0.9")), everything, true, false).Links.Count == 0, "used networks without knowing the own route");
    Check(NetLinks.Extra(NetLinks.Describe(all, null), everything, true, false).Links.Count == 0, "used networks without a route");

    // The link a network gives: its adapter's index and address, and a new address is a new key.
    var link = views.Single(v => v.Adapter.Id == "e2").Link!;
    Check(link.Index == 5 && link.V4.ToString() == "192.168.1.40" && link.Key != (link with { V4 = IPAddress.Parse("192.168.1.41") }).Key, link.Key);
    return Task.CompletedTask;
}

static Task NetworksPage() => OnUi(async (shell, queue, _) =>
{
    static Adapter A(string id, string name, string description, string v4, string? gateway, NetworkInterfaceType type = NetworkInterfaceType.Ethernet,
        int? connectivity = 0x40, uint? cost = 1, string? mac = null) =>
        new(id, name, description, type, true, 7, IPAddress.Parse(v4), gateway is null ? null : IPAddress.Parse(gateway), connectivity, cost, mac);
    var (adapters, route) = (NetLinks.Adapters, NetLinks.Route);
    NetLinks.Adapters = () =>
    [
        A("w", "Wi-Fi", "Intel Wi-Fi 6", "192.168.1.20", "192.168.1.1", NetworkInterfaceType.Wireless80211, mac: "AA"),
        A("e", "Ethernet", "USB Ethernet", "192.168.1.30", "192.168.1.1", mac: "AA"),
        A("e2", "Ethernet 2", "Realtek & Sons", "10.0.0.5", "10.0.0.1"),
        A("p", "Ethernet 3", "Remote NDIS based Internet Sharing Device", "192.168.42.10", "192.168.42.129"),
        A("v", "vEthernet (WSL)", "Hyper-V Virtual Ethernet Adapter", "172.20.0.1", null, connectivity: null, cost: null),
    ];
    NetLinks.Route = _ => IPAddress.Parse("192.168.1.20");
    try
    {
        var options = new OptionsForm(shell, OptionsTab.Networks);
        ShowOffScreen(options);
        await options.NetworksShown;
        var master = AllControls(options).OfType<CheckBox>().Single(c => c.Text.StartsWith("&Use other networks", StringComparison.Ordinal));
        var metered = AllControls(options).OfType<CheckBox>().Single(c => c.Text.StartsWith("Use &metered", StringComparison.Ordinal));
        var list = Only<CheckedListBox>(options);
        var own = AllControls(options).OfType<Label>().Single(l => l.Text.StartsWith("Windows sends downloads over", StringComparison.Ordinal));
        Check(own.Text == "Windows sends downloads over Wi-Fi. That stays as it is.", own.Text);
        Check(!master.Checked && !list.Enabled && !metered.Enabled, "off by default, and the rest follows the box");
        var items = list.Items.Cast<string>().ToArray();
        Check(items.SequenceEqual([
            "Ethernet: same router as Wi-Fi: no extra speed",
            "Ethernet 2: internet access",
            "Ethernet 3: metered (mobile data)",
            "vEthernet (WSL): a virtual network of this PC",
        ]), string.Join(" | ", items));
        Check(list.CheckedIndices.Count == 0, "something is ticked before the user asked");
        Check(list.AccessibilityObject.Name == "Other networks to use", list.AccessibilityObject.Name);
        var second = list.AccessibilityObject.GetChild(1)!;
        Check(second.Name == "Ethernet 2: internet access" && second.Role == AccessibleRole.CheckButton, $"{second.Name}, {second.Role}");

        // Turned on: what can be used as it is gets its tick; the same router, the phone and the virtual adapter don't.
        master.Checked = true;
        Check(list.Enabled && metered.Enabled, "the list stayed unavailable");
        Check(list.CheckedIndices.Cast<int>().SequenceEqual([1]), "ticked: " + string.Join(",", list.CheckedIndices.Cast<int>()));
        Check(list.AccessibilityObject.GetChild(1)!.State.HasFlag(AccessibleStates.Checked), "the tick is not told to a screen reader");
        list.SetItemChecked(2, true); // the phone, by hand
        metered.Checked = true;
        AllControls(options).OfType<Button>().Single(b => b.Text == "OK").PerformClick();
        Check(shell.Settings.UseOtherNetworks && shell.Settings.UseMeteredNetworks, "the boxes were not saved");
        Check(shell.Settings.OtherNetworks.SequenceEqual(["e2", "p"]), string.Join(",", shell.Settings.OtherNetworks));

        // Opened again: the ticks are back. With a VPN as Windows' route, the page says so.
        NetLinks.Adapters = () =>
        [
            A("t", "Office", "WireGuard Tunnel", "10.8.0.2", null, NetworkInterfaceType.Tunnel, connectivity: null, cost: null),
            A("e2", "Ethernet 2", "Realtek & Sons", "10.0.0.5", "10.0.0.1"),
        ];
        NetLinks.Route = _ => IPAddress.Parse("10.8.0.2");
        var again = new OptionsForm(shell, OptionsTab.Networks);
        ShowOffScreen(again);
        await again.NetworksShown;
        var vpn = AllControls(again).OfType<Label>().Single(l => l.Text.StartsWith("Windows sends downloads over", StringComparison.Ordinal));
        Check(vpn.Text.Contains("Office, a VPN") && vpn.Text.Contains("No other network is used"), vpn.Text);
        var shown = Only<CheckedListBox>(again);
        Check(shown.Items.Count == 1 && shown.GetItemChecked(0), "the saved tick is not shown");
        again.Close();

        // The settings file: off unless asked for, and an older version's file reads as off.
        var fresh = new AppSettings();
        Check(!fresh.UseOtherNetworks && !fresh.UseMeteredNetworks && fresh.OtherNetworks.Count == 0, "on by default");
        var json = JsonSerializer.Serialize(shell.Settings, Json.Options);
        Check(json.Contains("\"useOtherNetworks\": true") && json.Contains("\"otherNetworks\""), "names in the settings file");
        var old = JsonSerializer.Deserialize<AppSettings>("{\"downloadFolder\":\"C:\\\\x\"}", Json.Options)!;
        Check(!old.UseOtherNetworks && old.OtherNetworks.Count == 0, "a file from before 1.9.0 turned it on");
    }
    finally
    {
        (NetLinks.Adapters, NetLinks.Route) = (adapters, route);
        // The queue of this test copied the settings into the engine's switches: put them back for the tests that follow.
        NetLinks.Enabled = false;
        NetLinks.Chosen = [];
        NetLinks.UseMetered = false;
    }
}, SampleList());

static async Task NetworkTexts()
{
    var culture = CultureInfo.CurrentCulture;
    CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
    try
    {
        static LaneInfo L(string name, LaneState state, double speed, bool own = false, bool metered = false, long bytes = 0) =>
            new(name, own, metered, state, null, 1, speed, bytes);
        Check(Dsm.Ui.Format.Networks([L("Wi-Fi", LaneState.Active, 3 * MB, own: true), L("Ethernet 2", LaneState.Resting, 0)]) == "",
            "one network in use says nothing");
        var two = Dsm.Ui.Format.Networks([L("Wi-Fi", LaneState.Active, 3 * MB, own: true), L("Ethernet 2", LaneState.Active, 1.5 * MB),
            L("Ethernet 3", LaneState.Active, 0, metered: true, bytes: 180 * MB), L("Ethernet 4", LaneState.Refused, 0)]);
        Check(two == "Wi-Fi 3.00 MB/s, Ethernet 2 1.50 MB/s, Ethernet 3 0 B/s (metered, 180 MB)", two);
        Check(Dsm.Ui.Format.Sentence("it stopped delivering") == "It stopped delivering.", Dsm.Ui.Format.Sentence("it stopped delivering"));
        Check(Dsm.Ui.Format.Sentence("Gone can't be used.") == "Gone can't be used." && Dsm.Ui.Format.Sentence(null) == "", "a sentence twice");
    }
    finally
    {
        CultureInfo.CurrentCulture = culture;
    }

    // A real download over two networks says so in the list.
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 40 };
    await WithNetworks(() => [Fake("A", NetA)], () => WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        Check(Dsm.Ui.Format.Status(d) == "Queued", Dsm.Ui.Format.Status(d));
        var run = d.StartAsync();
        await WaitUntil(() => d.Networks == 2, "the extra network in use");
        var status = Dsm.Ui.Format.Status(d);
        Check(status == "Downloading, 2 networks", status);
        await run;
        Check(d.Status == DownloadStatus.Completed, d.Error);
    }));
}

static Task ProgressNetworks() => OnUi(async (shell, queue, dir) =>
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 20, FaultFor = r => r.Remote == NetA ? RangeServer.Fault.Forbidden : RangeServer.Fault.None };
    DownloadItem d = null!;
    await WithNetworks(() => [Fake("A", NetA), Fake("B", NetB)], async () =>
    {
        d = New(server.BaseUrl + "/file", dir, 4);
        await d.StartAsync();
    });
    Check(d.Status == DownloadStatus.Completed, d.Error);
    var progress = new ProgressForm(shell, d);
    ShowOffScreen(progress);
    var row = AllControls(progress).OfType<Label>().Single(l => l.Text.StartsWith(DownloadItem.OwnRouteName + ":", StringComparison.Ordinal));
    var lines = row.Text.Split('\n');
    Check(lines.Length == 3 && lines[1] == "A: not used. The server refuses this download over it (HTTP 403)." && lines[2].StartsWith("B: ", StringComparison.Ordinal),
        row.Text);
    Check(row.Visible && AllControls(progress).OfType<Label>().Any(l => l.Text == "Networks" && l.Visible), "the Networks row is hidden");
    Check(Only<ListView>(progress).Columns.Cast<ColumnHeader>().Select(c => c.Text).SequenceEqual(["#", "Network", "Downloaded", "Speed", "State"]),
        "the connection list has no Network column");
    progress.Close();

    // One network, as most downloads have: no row, no column.
    var plain = new ProgressForm(shell, queue.Find("a2")!);
    ShowOffScreen(plain);
    Check(!AllControls(plain).OfType<Label>().Any(l => l.Text == "Networks" && l.Visible), "a download on one network shows the row");
    Check(Only<ListView>(plain).Columns.Count == 4, "a download on one network has the Network column");
    plain.Close();
}, SampleList());

static Task StatusBarNetworks() => OnUi(async (shell, queue, dir) =>
{
    var main = shell.MainWindow;
    ShowOffScreen(main);
    await Task.Delay(700); // the window fills its status bar from a 500 ms timer
    var bar = Only<StatusStrip>(main);
    string[] Shown() => [.. bar.Items.Cast<ToolStripItem>().Where(i => i.Available && !(i.AccessibleName ?? i.Text ?? "").StartsWith("Metered", StringComparison.Ordinal))
        .Select(i => i is ToolStripSeparator ? "|" : i.AccessibleName ?? i.Text ?? "")];
    var one = Shown();
    Check(one.Length == 4 && one[2] == "|" && !one.Any(s => s.StartsWith("Speed by network", StringComparison.Ordinal)), string.Join(" ; ", one));

    var body = RandomNumberGenerator.GetBytes(24 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 60 };
    await WithNetworks(() => [Fake("A", NetA)], async () =>
    {
        var item = queue.Add(new AddRequest(server.BaseUrl + "/file", Folder: dir, Connections: 4));
        await WaitUntil(() => item.Networks == 2 && bar.Items.Cast<ToolStripItem>().Any(i => i.Available && i.AccessibleName?.StartsWith("Speed by network: ") == true),
            "the speeds by network in the status bar");
        var shown = bar.Items.Cast<ToolStripItem>().Single(i => i.Available && i.AccessibleName?.StartsWith("Speed by network: ") == true);
        Check(shown.Text!.StartsWith(DownloadItem.OwnRouteName + " ", StringComparison.Ordinal) && shown.Text.Contains(" · A "), shown.Text);
        await item.PauseAsync();
    });
}, SampleList());

static Task NetworkChangesSaidOnce() => OnUi(async (shell, queue, dir) =>
{
    var said = new List<string>();
    var heard = Announcer.Heard;
    Announcer.Heard = (text, important) => { if (!important) said.Add(text); };
    try
    {
        var body = RandomNumberGenerator.GetBytes(32 * MB);
        using var server = new RangeServer(body) { DelayFor = _ => 60 };
        IReadOnlyList<NetLink> now = [Fake("A", NetA)];
        await WithNetworks(() => now, async () =>
        {
            var item = queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "big.bin", Folder: dir, Connections: 4));
            await WaitUntil(() => said.Count > 0, "a sentence about the extra network");
            await Task.Delay(1500); // more ticks: nothing new to say
            Check(said.SequenceEqual(["big.bin now also uses A."]), string.Join(" / ", said));
            now = [];
            NetworkWatch.RaiseChanged();
            await WaitUntil(() => said.Count > 1, "a sentence about the network that went");
            await Task.Delay(1500);
            Check(said.Count == 2 && said[1] == "big.bin no longer uses A. It is no longer available.", string.Join(" / ", said));
            await item.PauseAsync();
        });
    }
    finally
    {
        Announcer.Heard = heard;
    }
}, SampleList());

static Task OneNetworkCommand() => OnUi(async (shell, queue, _) =>
{
    var main = shell.MainWindow;
    ShowOffScreen(main);
    await Task.Delay(700); // the window fills its list from a 500 ms timer
    var downloads = Only<MenuStrip>(main).Items.Cast<ToolStripMenuItem>().Single(i => i.Text == "&Downloads");
    var letters = downloads.DropDownItems.OfType<ToolStripMenuItem>().Select(i => i.Text!).Where(t => t.Contains('&'))
        .Select(t => char.ToLowerInvariant(t[t.IndexOf('&') + 1])).ToList();
    Check(letters.Count(l => l == 'n') == 1, "Alt+N is not the command's alone: " + string.Join("", letters));
    var command = downloads.DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Text == "Use one &network only");
    var row = Only<ListView>(main).Items.Cast<ListViewItem>().Single(r => r.Text == "holiday.mp4");
    row.Selected = true;
    Application.DoEvents();
    Check(command.Enabled && !command.Checked, "the command is unavailable, or ticked, for a download that may use every network");
    command.PerformClick();
    var item = (DownloadItem)row.Tag!;
    Check(item.OneNetwork && command.Checked, "the command didn't keep the download to one network");
    Check(queue.Items.Single(d => d.Id == item.Id).ToRecord().OneNetwork, "the choice is not in the saved list");
    var properties = new PropertiesForm(shell, item);
    ShowOffScreen(properties);
    Check(AllControls(properties).OfType<TextBox>().Any(t => t.Visible && t.Text == "One network only, chosen for this download"), "Properties doesn't say so");
    properties.Close();
    command.PerformClick();
    Check(!item.OneNetwork && !command.Checked, "the command didn't let the download use the other networks again");
    var again = new PropertiesForm(shell, item);
    ShowOffScreen(again);
    Check(!AllControls(again).OfType<Label>().Any(l => l.Visible && l.Text == "Networks"), "Properties shows the row for a download on every network");
    again.Close();
}, SampleList());

/// <summary>Run with a fake "what Windows reports" (starts Online). The previous Override and Http.ConnectFault are restored afterwards.</summary>
static async Task WithNetwork(Func<Action<NetState>, Task> run)
{
    var previous = NetworkWatch.Override;
    var fault = Http.ConnectFault;
    var state = NetState.Online;
    NetworkWatch.Override = () => state;
    try { await run(s => state = s); }
    finally
    {
        NetworkWatch.Override = previous;
        Http.ConnectFault = fault;
    }
}

static async Task Throws<T>(Func<Task> run, string message) where T : Exception
{
    try { await run(); }
    catch (T) { return; }
    throw new Exception(message + " (no exception)");
}

/// <summary>Short retry waits and connection recovery, so failure tests take seconds instead of minutes.</summary>
static DownloadItem Tuned(DownloadItem d)
{
    d.RetryBase = TimeSpan.FromMilliseconds(5);
    d.RetryCap = TimeSpan.FromMilliseconds(40);
    d.RecoverMs = 100;
    d.WaitProbeBase = TimeSpan.FromMilliseconds(30);
    d.WaitProbeCap = TimeSpan.FromMilliseconds(100);
    d.WaitStep = TimeSpan.FromMilliseconds(20);
    d.NetQuietMs = 150;
    d.ChangeStallMs = 300;
    d.RebindRetryWait = TimeSpan.FromMilliseconds(20);
    return d;
}

/// <summary>Every status the download goes through from now on.</summary>
static List<DownloadStatus> Record(DownloadItem d)
{
    var statuses = new List<DownloadStatus>();
    d.StatusChanged += item => { lock (statuses) statuses.Add(item.Status); };
    return statuses;
}

static void NeverFailed(List<DownloadStatus> statuses, string what)
{
    lock (statuses) Check(!statuses.Contains(DownloadStatus.Error), what + ": the download went through Error");
}

static DownloadItem New(string url, string dir, int connections, long speedLimit = 0, string? fileName = null) =>
    new(new DownloadRecord { Url = url, Folder = dir, Connections = connections, SpeedLimit = speedLimit, FileName = fileName });

static void Check(bool ok, string? message)
{
    if (!ok) throw new CheckFailed(message ?? "check failed");
}

static bool Same(byte[] body, string path) => SHA256.HashData(body).SequenceEqual(SHA256.HashData(File.ReadAllBytes(path)));

static string[] Names(string dir) =>
    [.. Directory.GetFiles(dir).Select(f => Path.GetFileName(f)!).OrderBy(n => n, StringComparer.Ordinal)];

static async Task WaitUntil(Func<bool> condition, string what, int seconds = 15)
{
    var deadline = Stopwatch.StartNew();
    while (!condition())
    {
        if (deadline.Elapsed.TotalSeconds > seconds) throw new TimeoutException($"timed out waiting for {what}");
        await Task.Delay(20);
    }
}

static async Task WithTemp(Func<string, Task> run)
{
    var dir = Path.Join(Path.GetTempPath(), "dsm-test-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(dir);
    try { await run(dir); }
    finally
    {
        try { Directory.Delete(dir, recursive: true); } catch { /* best effort */ }
    }
}

// ---- Windows of the app -------------------------------------------------------------------------

/// <summary>
/// Run with the app's shell on a thread that may own windows (single-threaded apartment), on a private data folder,
/// without a notification-area icon or a clipboard listener. The thread pumps messages until <paramref name="run"/> ends.
/// </summary>
static Task OnUi(Func<Shell, DownloadQueue, string, Task> run, params DownloadRecord[] seed) => OnUiFrom(null, run, seed);

/// <summary>The same with a start-up of its own: <paramref name="start"/> runs once the data folder and the list are there,
/// just before the list is loaded, and may return the settings to use.</summary>
static Task OnUiFrom(Func<string, AppSettings?>? start, Func<Shell, DownloadQueue, string, Task> run, params DownloadRecord[] seed) => WithTemp(dir =>
{
    var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        var (data, headless) = (AppPaths.DataDir, Shell.Headless);
        Exception? failure = null;
        try
        {
            AppPaths.DataDir = Path.Join(dir, "data");
            Json.WriteAtomic(Path.Join(AppPaths.DataDir, "downloads.json"), seed.ToList());
            Shell.Headless = true;
            Theme.Use(false);
            var settings = start?.Invoke(dir) ?? new AppSettings
            {
                DownloadFolder = dir, SortByCategory = false, DefaultConnections = 2, ShowCompletionDialog = false, ShowProgressWindow = false,
                MonitorClipboard = false, CheckForUpdates = false, BrowserIntegration = false, KeepAwake = false, MarkDownloads = false,
            };
            var queue = new DownloadQueue(settings);
            queue.Load();
            SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext()); // awaits in the test come back to this thread
            using var shell = new Shell(settings, queue, startHidden: true);
            var work = run(shell, queue, dir);
            var closing = work.ContinueWith(_ => queue.ShutdownAsync(), TaskScheduler.Default).Unwrap(); // stops the save timer before the folder goes
            while (!closing.IsCompleted)
            {
                Application.DoEvents();
                Thread.Sleep(2);
            }
            work.GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        finally
        {
            (AppPaths.DataDir, Shell.Headless) = (data, headless);
        }
        // Only now: the next test starts as soon as this is set, and must not find its data folder put back under it.
        if (failure is null) done.SetResult();
        else done.SetException(failure);
    });
    thread.SetApartmentState(ApartmentState.STA);
    thread.IsBackground = true;
    thread.Start();
    return done.Task;
});

/// <summary>
/// Show a window far off screen without giving it the keyboard: its controls then exist, are laid out and can be asked
/// what Tab would do. Form.Load and Form.Shown are not raised this way (so no window pushes itself to the front).
/// </summary>
static void ShowOffScreen(Form form)
{
    form.StartPosition = FormStartPosition.Manual;
    form.Location = new Point(-20000, -20000);
    form.ShowInTaskbar = false;
    var context = SynchronizationContext.Current;
    ShowWindow(form.Handle, 4); // SW_SHOWNOACTIVATE
    Application.DoEvents();
    // DoEvents takes the thread's synchronization context away when it ends: put it back, or the test's next await
    // would continue on a pool thread and touch the windows from there.
    SynchronizationContext.SetSynchronizationContext(context);

    [DllImport("user32.dll")]
    static extern bool ShowWindow(nint hwnd, int command);
}

static IEnumerable<Control> AllControls(Control parent) => parent.Controls.Cast<Control>().SelectMany(c => AllControls(c).Prepend(c));

static T Only<T>(Control parent) where T : Control => AllControls(parent).OfType<T>().First();

/// <summary>Four downloads in states that stay put (finished, paused, failed): nothing is ever sent anywhere.</summary>
static DownloadRecord[] SampleList(string folder = @"C:\Downloads") =>
[
    new() { Id = "a1", Url = "http://example.com/files/setup.iso", FileName = "setup.iso", Folder = folder, Category = "Software", Status = DownloadStatus.Completed, Size = 4 * MB, Received = 4 * MB, Resumable = true, CreatedAt = new DateTime(2026, 12, 10, 9, 15, 0) },
    new() { Id = "a2", Url = "http://example.com/files/holiday.mp4", FileName = "holiday.mp4", Folder = folder, Category = "Video", Status = DownloadStatus.Paused, Size = 1000 * MB, Received = 450 * MB, Resumable = true, CreatedAt = new DateTime(2026, 12, 11, 5, 0, 0) },
    new() { Id = "a3", Url = "http://example.com/files/report.pdf", FileName = "report.pdf", Folder = folder, Category = "Documents", Status = DownloadStatus.Error, Size = 2 * MB, Received = MB / 2, Error = "The server answered 404 (Not Found).", CreatedAt = new DateTime(2026, 12, 11, 5, 10, 0) },
    new() { Id = "a4", Url = "http://example.com/files/invoice.pdf.exe", FileName = "invoice.pdf.exe", Folder = folder, Category = "Software", Status = DownloadStatus.Completed, Size = 700 * KB, Received = 700 * KB, CreatedAt = new DateTime(2026, 12, 9, 18, 0, 0) },
];

/// <summary>A finished download whose file doesn't match its checksum: two windows look different for it.</summary>
static DownloadItem Unmatched() => new(new DownloadRecord
{
    Id = "x1", Url = "http://example.com/files/wrong.zip", FileName = "wrong.zip", Folder = @"C:\Downloads", Category = "Archives",
    Status = DownloadStatus.Completed, Size = 4 * KB, Received = 4 * KB,
    Checksum = "sha256:" + new string('0', 64), ChecksumFrom = "You", Hashes = new() { ["sha256"] = new string('1', 64) },
});

/// <summary>Every window the app has, built for the sample list.</summary>
static List<Form> AppWindows(Shell shell, DownloadQueue queue)
{
    var paused = queue.Find("a2")!;
    var done = queue.Find("a1")!;
    var windows = new List<Form>
    {
        shell.MainWindow, new ProgressForm(shell, paused), new ProgressForm(shell, queue.Find("a3")!), new ProgressForm(shell, done),
        new AddDownloadForm(shell.Settings, new AddRequest("http://example.com/files/tool.exe"), shell.AppIcon),
        new CompletedForm(shell, done), new CompletedForm(shell, queue.Find("a4")!),
        new PropertiesForm(shell, paused), new PropertiesForm(shell, done), new RefreshAddressForm(shell, paused),
        new CountdownForm(shell, WhenDone.ShutDown, "All downloads have finished.", null, 60), new CountdownForm(shell, WhenDone.ExitApp, "All downloads have finished.", "A note.", 60),
        new CountdownForm(shell, WhenDone.Sleep, "All downloads have finished.", null, 60), new CountdownForm(shell, WhenDone.Hibernate, "All downloads have finished.", null, 60),
        new LimitRuleForm(shell, null), new StartAtForm(shell, [paused]),
        new ChecksumForm(shell, paused), new ChecksumForm(shell, done), new ChecksumForm(shell, Unmatched()), new CompletedForm(shell, Unmatched()),
        new AddDownloadForm(shell.Settings, new AddRequest("http://example.com/files/tool.exe", StartAt: DateTime.Today.AddDays(1).AddHours(1)), shell.AppIcon),
    };
    windows.AddRange(Enum.GetValues<OptionsTab>().Select(tab => new OptionsForm(shell, tab)));
    return windows;
}

// ---- Accessibility -----------------------------------------------------------------------------

static Task AccessibleNames() => OnUi((shell, queue, _) =>
{
    foreach (var form in AppWindows(shell, queue))
    {
        ShowOffScreen(form);
        foreach (var control in AllControls(form))
        {
            var where = $"{form.GetType().Name}: {control.GetType().Name} \"{control.Text}\"";
            var name = control.AccessibilityObject.Name;
            if (control is ButtonBase or TextBoxBase or ComboBox or NumericUpDown or ListView or ListBox or TreeView or PictureBox or ToolStrip or Meter or SegmentBar)
                Check(!string.IsNullOrWhiteSpace(name), $"no name: {where}");
            // A panel has no text of its own; left alone it is named after the label before it.
            else if (control is Panel or SplitContainer or SearchBox)
                Check(control.AccessibleName is not null, $"a panel that borrows a name (\"{name}\"): {where}");
        }
        if (form != shell.MainWindow) form.Close(); // Close, not Dispose: the windows stop their timers when they close
    }
    return Task.CompletedTask;
}, SampleList());

static Task AccessibleValues() => OnUi(async (shell, queue, _) =>
{
    var main = shell.MainWindow;
    ShowOffScreen(main);
    await Task.Delay(700); // the window fills its list from a 500 ms timer
    Check(!main.InvokeRequired, "the test continued off the window's thread");
    var tree = Only<TreeView>(main);
    var list = Only<ListView>(main);

    Check(tree.AccessibleName == "Categories" && list.AccessibleName == "Downloads", $"'{tree.AccessibleName}', '{list.AccessibleName}'");
    Check(tree.Nodes["All"]!.Text == "All downloads, 4 downloads", tree.Nodes["All"]!.Text);
    Check(tree.Nodes["All"]!.Nodes["Video"]!.Text == "Video, 1 download", tree.Nodes["All"]!.Nodes["Video"]!.Text);
    Check(tree.Nodes["All"]!.Nodes["Images"]!.Text == "Images, no downloads", tree.Nodes["All"]!.Nodes["Images"]!.Text);
    Check(tree.Nodes["Unfinished"]!.Text == "Unfinished, 2 downloads", tree.Nodes["Unfinished"]!.Text);

    // A row is read as its cells: the file name is the row's own name, and every other column is real text.
    var row = list.Items.Cast<ListViewItem>().Single(r => r.Text == "holiday.mp4");
    var cells = row.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(c => c.Text).ToArray();
    Check(cells[2] == "45.0%" && cells[5] == "Paused" && cells[1].EndsWith("MB", StringComparison.Ordinal), string.Join(" | ", cells));
    var failed = list.Items.Cast<ListViewItem>().Single(r => r.Text == "report.pdf");
    Check(failed.SubItems[5].Text == "Error: The server answered 404 (Not Found).", failed.SubItems[5].Text);
    var read = list.AccessibilityObject.GetChild(row.Index) ?? throw new CheckFailed("the row has nothing for a screen reader");
    Check(read.Name == "holiday.mp4" && read.GetChildCount() == list.Columns.Count, $"row: '{read.Name}', {read.GetChildCount()} cells");
    Check(read.GetChild(2)?.Name == "45.0%" && read.GetChild(5)?.Name == "Paused", $"cells: '{read.GetChild(2)?.Name}', '{read.GetChild(5)?.Name}'");

    // The message of an empty list is only painted; the list says it as its description.
    var search = Only<SearchBox>(main);
    search.Text = "no such file";
    await Task.Delay(700);
    Check(list.Items.Count == 0 && list.AccessibleDescription?.StartsWith("No downloads match \"no such file\".", StringComparison.Ordinal) == true, $"'{list.AccessibleDescription}'");
    search.Text = "";
    await Task.Delay(700);
    Check(list.Items.Count == 4 && list.AccessibleDescription is null, $"{list.Items.Count} rows, '{list.AccessibleDescription}'");
    Check(Only<StatusStrip>(main).Items.Cast<ToolStripItem>().Any(i => i.AccessibleName == "Download speed 0 B/s"), "the speed in the status bar has no name");

    var progress = new ProgressForm(shell, queue.Find("a2")!);
    ShowOffScreen(progress);
    var meter = Only<Meter>(progress);
    var bar = meter.AccessibilityObject;
    Check(bar.Role == AccessibleRole.ProgressBar && bar.Name == "Progress" && bar.Value == "45.0%", $"{bar.Role} '{bar.Name}' '{bar.Value}'");
    var map = Only<SegmentBar>(progress);
    Check(map.AccessibilityObject.Role == AccessibleRole.Graphic && map.AccessibilityObject.Name!.StartsWith("Parts of the file. ", StringComparison.Ordinal), map.AccessibilityObject.Name);
    Check(!meter.TabStop && !map.TabStop, "the progress bar and the map are stops for Tab");
    Check(progress.Text == "Paused – 45.0% holiday.mp4", progress.Text);
    progress.Close();

    var done = new ProgressForm(shell, queue.Find("a1")!);
    ShowOffScreen(done);
    Check(done.Text == "100.0% setup.iso", done.Text); // simply finished: no state word
    Check(Only<Meter>(done).AccessibilityObject.Value == "100.0%" && Only<SegmentBar>(done).AccessibilityObject.Name == "Parts of the file. The whole file is downloaded.",
        $"{Only<Meter>(done).AccessibilityObject.Value}, {Only<SegmentBar>(done).AccessibilityObject.Name}");
    done.Close();

    var options = new OptionsForm(shell, OptionsTab.Browser);
    ShowOffScreen(options);
    var sections = AllControls(options).OfType<RadioButton>().ToList();
    Check(sections.Count == 7 && sections.All(s => s.AccessibleRole == AccessibleRole.PageTab), "the sections of Options aren't tabs");
    Check(sections.Single(s => s.Checked).Text == "Browser", "the wrong section is selected");
    options.Close();

    Check(Accessible.Parts([], 100, 0, DownloadStatus.Completed) == "The whole file is downloaded.", "parts: complete");
    var parts = Accessible.Parts([new(0, 49, 50), new(50, 99, 10), new(100, 149, 0)], 150, 60, DownloadStatus.Downloading);
    Check(parts == "3 parts: 1 finished, 1 in progress, 1 not started.", parts);
    Check(Accessible.Parts([], null, 0, DownloadStatus.Queued) == "The size of the file isn't known yet.", "parts: unknown size");
}, SampleList());

static Task AmpersandNames()
{
    var records = SampleList();
    records[1] = new DownloadRecord
    {
        Id = "a2", Url = "http://example.com/files/rd.pdf", FileName = "R&D report.pdf", Folder = records[1].Folder, Category = "Documents",
        Status = DownloadStatus.Paused, Size = 2 * MB, Received = MB, Resumable = true, CreatedAt = new DateTime(2026, 12, 11, 5, 0, 0),
    };
    records[0].FileName = "R&D notes.iso";
    return OnUi((shell, queue, _) =>
    {
        // A label and a window take "&" as the mark of an Alt shortcut: "R&D" would show and read as "RD".
        var progress = new ProgressForm(shell, queue.Find("a2")!);
        ShowOffScreen(progress);
        var heading = AllControls(progress).OfType<Label>().Single(l => l.Text == "R&D report.pdf");
        Check(!heading.UseMnemonic && heading.AccessibilityObject.Name == "R&D report.pdf", $"progress heading: '{heading.AccessibilityObject.Name}'");
        Check(progress.AccessibilityObject.Name?.Contains("R&D report.pdf", StringComparison.Ordinal) == true, $"progress window: '{progress.AccessibilityObject.Name}'");
        progress.Close();

        var completed = new CompletedForm(shell, queue.Find("a1")!);
        ShowOffScreen(completed);
        var title = AllControls(completed).OfType<Label>().Single(l => l.Text == "R&D notes.iso");
        Check(!title.UseMnemonic && title.AccessibilityObject.Name == "R&D notes.iso", $"completion heading: '{title.AccessibilityObject.Name}'");
        completed.Close();

        var properties = new PropertiesForm(shell, queue.Find("a2")!);
        ShowOffScreen(properties);
        Check(properties.AccessibilityObject.Name?.Contains("R&D report.pdf", StringComparison.Ordinal) == true, $"properties window: '{properties.AccessibilityObject.Name}'");
        properties.Close();
        return Task.CompletedTask;
    }, records);
}

static async Task WaitingTitle()
{
    var body = RandomNumberGenerator.GetBytes(16 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25 };
    await WithNetwork(set => OnUi(async (shell, _, dir) =>
    {
        var (d, run) = await ParkedDownload(server, dir, set);
        var progress = new ProgressForm(shell, d);
        ShowOffScreen(progress);
        Check(progress.Text.StartsWith("Waiting for the network – ", StringComparison.Ordinal), progress.Text);
        progress.Close();
        await d.PauseAsync();
        await run;
    }));
}

/// <summary>Press Tab, as the form itself would handle it, until it comes round; the names of the stops.</summary>
static List<string> TabStops(Form form)
{
    var stops = new List<string>();
    var seen = new HashSet<Control>();
    Control? current = null;
    for (var i = 0; i < 60; i++)
    {
        if (!form.SelectNextControl(current, forward: true, tabStopOnly: true, nested: true, wrap: false)) break;
        Control? active = form;
        while (active is ContainerControl { ActiveControl: { } inner }) active = inner;
        if (active is null || active == form || !seen.Add(active)) break;
        current = active;
        stops.Add(active.AccessibilityObject.Name ?? "");
    }
    return stops;
}

static Task TabOrders() => OnUi((shell, queue, _) =>
{
    void Expect(Form form, params string[] names)
    {
        ShowOffScreen(form);
        var stops = TabStops(form);
        Check(stops.SequenceEqual(names), $"{form.GetType().Name}: {string.Join(" > ", stops)}");
        if (form != shell.MainWindow) form.Close(); // Close, not Dispose: the windows stop their timers when they close
    }
    Expect(shell.MainWindow, "Categories", "Downloads");
    Expect(new AddDownloadForm(shell.Settings, new AddRequest("http://example.com/files/tool.exe"), shell.AppIcon),
        "Link to download", "File name", "Save to", "Browse…", "Category", "Connections", "Start at", "Checksum", "Paste", "Download later", "Start download", "Cancel");
    Expect(new AddDownloadForm(shell.Settings, new AddRequest("http://example.com/files/tool.exe", StartAt: DateTime.Today.AddDays(1).AddHours(1)), shell.AppIcon),
        "Link to download", "File name", "Save to", "Browse…", "Category", "Connections", "Start at", "Start time", "Checksum", "Paste", "Download later", "Schedule download", "Cancel");
    Expect(new ChecksumForm(shell, queue.Find("a1")!), "Expected checksum", "Paste", "SHA-256 of the file", "Check now", "Close");
    Expect(new ChecksumForm(shell, queue.Find("a2")!), "Expected checksum", "Paste", "SHA-256 of the file", "Save", "Close");
    Expect(new ChecksumForm(shell, Unmatched()), "Expected checksum", "Paste", "SHA-256 of the file", "Copy", "Check now", "Download again…", "Delete file…", "Close");
    Expect(new CompletedForm(shell, Unmatched()), "Don't show this again", "Open", "Open folder", "Download again…", "Delete file…", "Close");
    Expect(new ProgressForm(shell, queue.Find("a2")!),
        "Limit this download to", "Close this window when the download finishes", "Show connections", "Resume", "Stop");
    Expect(new ProgressForm(shell, queue.Find("a1")!),
        "Limit this download to", "Close this window when the download finishes", "Show connections", "Open folder", "Close");
    Expect(new CompletedForm(shell, queue.Find("a1")!), "Don't show this again", "Open", "Open folder", "Close");
    Expect(new CountdownForm(shell, WhenDone.ShutDown, "All downloads have finished.", null, 60), "Shut down now", "Cancel");
    Expect(new OptionsForm(shell, OptionsTab.Scheduler), "Scheduler", "Start downloads at", "Pause all downloads at", "OK", "Cancel");
    Expect(new OptionsForm(shell, OptionsTab.Networks), "Networks", "Use other networks as well for large downloads", "OK", "Cancel");
    Expect(new LimitRuleForm(shell, null), "From", "To", "Days", "Limit (KB/s, 0 = no limit)", "OK", "Cancel");
    Expect(new StartAtForm(shell, [queue.Find("a2")!]), "Start at", "OK", "Cancel");
    Expect(new OptionsForm(shell, OptionsTab.Connection),
        "Connection", "Connections per download", "Downloads at the same time", "Overall speed limit (KB/s, 0 = no limit)",
        "Prefer IPv4 connections (falls back to IPv6 automatically)", "Limits by time of day", "Add…", "OK", "Cancel");
    return Task.CompletedTask;
}, SampleList());

static Task UpdateBarTabOrder() => OnUi((shell, _, _) =>
{
    var main = shell.MainWindow;
    main.ShowUpdate(new UpdateCheck(UpdateState.Available, new UpdateManifest { Version = "1.6.0" }), portable: false);
    ShowOffScreen(main);
    var stops = TabStops(main);
    Check(stops.SequenceEqual(["Install update", "What's new", "Later", "Categories", "Downloads"]), string.Join(" > ", stops));
    return Task.CompletedTask;
}, SampleList());

/// <summary>
/// Alt+letter: no letter twice among what a window shows (a page of Options that isn't shown doesn't answer to its letters),
/// and every button, check box and field caption has one, except OK, Cancel and Close, whose keys are Enter and Esc.
/// </summary>
static Task AltLetters() => OnUi((shell, queue, _) =>
{
    static char? Letter(Control control)
    {
        if (control is Label { UseMnemonic: false } || control is not (Label or ButtonBase)) return null;
        var at = control.Text.IndexOf('&');
        return at >= 0 && at + 1 < control.Text.Length ? char.ToLowerInvariant(control.Text[at + 1]) : null;
    }
    static Control? NextStop(Form form, Control label)
    {
        for (var c = form.GetNextControl(label, true); c is not null; c = form.GetNextControl(c, true))
            if (c.CanSelect && c.TabStop) return c;
        return null;
    }
    var windows = AppWindows(shell, queue);
    var main = shell.MainWindow;
    main.ShowUpdate(new UpdateCheck(UpdateState.Available, new UpdateManifest { Version = "1.6.0" }), portable: false);
    foreach (var form in windows)
    {
        ShowOffScreen(form);
        var shown = AllControls(form).Where(c => c.Visible).ToList();
        var where = form is OptionsForm ? $"Options, {shown.OfType<RadioButton>().Single(r => r.Checked).Text}" : form.GetType().Name;
        var letters = shown.Select(c => (Control: c, Letter: Letter(c))).Where(x => x.Letter is not null).ToList();
        foreach (var clash in letters.GroupBy(x => x.Letter).Where(g => g.Count() > 1))
            Check(false, $"{where}: Alt+{clash.Key} is used by {string.Join(" and ", clash.Select(x => $"\"{x.Control.Text}\""))}");
        foreach (var control in shown)
        {
            var needs = control switch
            {
                RadioButton => false, // the sections of Options: arrows and Ctrl+Tab
                ButtonBase b => b.Text is not ("OK" or "Cancel" or "Close"),
                Label { UseMnemonic: true } label => NextStop(form, label) is TextBoxBase or ComboBox or NumericUpDown,
                _ => false,
            };
            Check(!needs || Letter(control) is not null, $"{where}: \"{control.Text}\" has no letter");
        }
        if (form != main) form.Close();
    }
    return Task.CompletedTask;
}, SampleList());

static async Task Notices()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 5, Accepts = head => !head.Contains("/gone", StringComparison.Ordinal) };
    await OnUi(async (shell, queue, _) =>
    {
        var said = new List<string>();
        var noticed = new List<string>();
        var (heard, shown, quiet) = (Announcer.Heard, Shell.Noticed, Digest.QuietMs);
        Announcer.Heard = (text, _) => said.Add(text);
        Shell.Noticed = (title, text) => noticed.Add($"{title}: {text}");
        Digest.QuietMs = 1500;
        try
        {
            queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "one.bin"));
            queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "two.bin"));
            queue.Add(new AddRequest(server.BaseUrl + "/gone", FileName: "gone.bin"));
            await WaitUntil(() => queue.Items.All(i => i.Status is DownloadStatus.Completed or DownloadStatus.Error), "the downloads to end", seconds: 30);
            await WaitUntil(() => noticed.Count >= 2, "the notices", seconds: 10);
            await Task.Delay(Digest.QuietMs + 500); // nothing more may follow
            Check(noticed.Count == 2, $"{noticed.Count} notices: {string.Join(" / ", noticed)}");
            Check(noticed.Contains("2 downloads complete: one.bin, two.bin") || noticed.Contains("2 downloads complete: two.bin, one.bin"), string.Join(" / ", noticed));
            Check(noticed.Any(n => n.StartsWith("Download failed: gone.bin. ", StringComparison.Ordinal) && n.Contains("403")), string.Join(" / ", noticed));
            Check(said.Count == 0, $"said while no window was active: {string.Join(" / ", said)}"); // and never a percentage
        }
        finally
        {
            (Announcer.Heard, Shell.Noticed, Digest.QuietMs) = (heard, shown, quiet);
        }
    });
}

static Task UpdateBarSaysOnce() => OnUi((shell, _, _) =>
{
    var said = new List<string>();
    var heard = Announcer.Heard;
    Announcer.Heard = (text, _) => said.Add(text);
    try
    {
        var main = shell.MainWindow;
        main.ShowUpdate(new UpdateCheck(UpdateState.Available, new UpdateManifest { Version = "1.6.0" }), portable: false);
        Check(said.Count == 1 && said[0].StartsWith("Version 1.6.0 is available.", StringComparison.Ordinal) && said[0].EndsWith("Press F6 to move to the update bar.", StringComparison.Ordinal),
            string.Join(" / ", said));
        main.ShowUpdateProgress("Downloading the update… 41%");
        main.ShowUpdateProgress("Downloading the update… 42%");
        Check(said.Count == 2 && said[1] == "Downloading the update…", string.Join(" / ", said)); // once, and never the number
        main.ShowUpdateError("The update couldn't be installed: the disk is full.");
        main.ShowUpdateError("The update couldn't be installed: the disk is full.");
        Check(said.Count == 3 && said[2] == "The update couldn't be installed: the disk is full.", string.Join(" / ", said));
    }
    finally
    {
        Announcer.Heard = heard;
    }
    return Task.CompletedTask;
});

static async Task LinkCheckSaidOnce()
{
    using var server = new RangeServer(RandomNumberGenerator.GetBytes(MB));
    await OnUi(async (shell, _, _) =>
    {
        var said = new List<string>();
        var (heard, free) = (Announcer.Heard, DiskSpace.FreeOverride);
        Announcer.Heard = (text, _) => said.Add(text);
        DiskSpace.FreeOverride = _ => 120L * 1024 * MB; // so the line gains its free-space part, as it does on a real drive
        try
        {
            var form = new AddDownloadForm(shell.Settings, new AddRequest(server.BaseUrl + "/file"), shell.AppIcon);
            ShowOffScreen(form); // Shown isn't raised this way, so the test starts the check itself
            await form.CheckLinkAsync();
            await WaitUntil(() => said.Count > 0, "the result of the link check", seconds: 5);
            Check(!form.InvokeRequired, "the test continued off the window's thread");
            await Task.Delay(1000); // nothing more may follow
            Check(said.Count == 1 && said[0].Contains("resume supported", StringComparison.Ordinal) && said[0].Contains(" free on ", StringComparison.Ordinal),
                $"{said.Count} sentences: {string.Join(" / ", said)}");
            form.Close();
        }
        finally
        {
            (Announcer.Heard, DiskSpace.FreeOverride) = (heard, free);
        }
    });
}

/// <summary>WCAG contrast ratio of two colours, 1 to 21.</summary>
static double Contrast(Color a, Color b)
{
    static double Light(Color c)
    {
        static double Linear(int v) => v / 255.0 <= 0.04045 ? v / 255.0 / 12.92 : Math.Pow((v / 255.0 + 0.055) / 1.055, 2.4);
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }
    var (x, y) = (Light(a), Light(b));
    return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05);
}

static Task ThemeContrast()
{
    var problems = new List<string>();
    try
    {
        foreach (var dark in new[] { false, true })
        {
            Theme.Use(dark);
            Color[] backs = [Theme.Window, Theme.Sidebar, Theme.Chrome, Theme.RowHover, Theme.RowSelected, Theme.Selected, Theme.Input];
            string[] backNames = ["window", "sidebar", "toolbar", "hovered row", "selected row", "selected row without focus", "text field"];
            (string Name, Color Color, double Needed)[] inks =
            [
                ("text", Theme.Text, 4.5), ("muted text", Theme.Muted, 4.5), ("green text", Theme.SuccessText, 4.5), ("yellow text", Theme.WarningText, 4.5),
                ("red text", Theme.DangerText, 4.5), ("focus outline", Theme.Accent, 3), ("icon", Theme.Icon, 3),
            ];
            for (var i = 0; i < backs.Length; i++)
                foreach (var (name, color, needed) in inks)
                {
                    // Selected rows draw their details in the text colour.
                    if (name == "muted text" && backNames[i].StartsWith("selected", StringComparison.Ordinal)) continue;
                    var ratio = Contrast(color, backs[i]);
                    if (ratio < needed) problems.Add($"{(dark ? "dark" : "light")}: {name} on {backNames[i]} is {ratio:0.00}, needs {needed}");
                }
            // The marker of a selection while the list doesn't have the keyboard: the grey tint alone is too faint.
            if (Contrast(Theme.Muted, Theme.Selected) < 3) problems.Add($"{(dark ? "dark" : "light")}: the marker of a selection without focus is {Contrast(Theme.Muted, Theme.Selected):0.00}, needs 3");
            if (Contrast(Theme.InputEdge, Theme.Input) < 3) problems.Add($"{(dark ? "dark" : "light")}: the edge of a text field is {Contrast(Theme.InputEdge, Theme.Input):0.00}, needs 3");
            // A menu or toolbar item reached by the keyboard gets an accent edge on its highlight.
            if (Contrast(Theme.Accent, Theme.Hover) < 3) problems.Add($"{(dark ? "dark" : "light")}: the keyboard edge of a menu item is {Contrast(Theme.Accent, Theme.Hover):0.00}, needs 3");
        }
    }
    finally
    {
        Theme.Use(false);
    }
    Check(problems.Count == 0, string.Join("; ", problems));
    return Task.CompletedTask;
}

static Task ContrastTheme()
{
    Theme.HighContrastOverride = true;
    try
    {
        Theme.Use(dark: true);
        Check(Theme.HighContrast && !Theme.IsDark, "a contrast theme wins over the dark theme");
        var colours = typeof(Theme).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static).Where(p => p.PropertyType == typeof(Color));
        foreach (var property in colours)
            Check(((Color)property.GetValue(null)!).IsSystemColor, $"Theme.{property.Name} is not one of the system's colours");
        foreach (var status in Enum.GetValues<DownloadStatus>())
            Check(Theme.ForStatus(status).IsSystemColor && Theme.TextForStatus(status).IsSystemColor, $"{status} has its own colour");
        Check(Theme.OnSelection(Theme.Text) == SystemColors.HighlightText && Theme.Selected == SystemColors.Highlight, "selection colours");
        Check(Theme.TrackOn(SystemColors.Highlight) == SystemColors.Highlight, "the track of a bar on a selected row");
        Check(Glyphs.Accent.IsSystemColor, "icons keep the brand colour");
    }
    finally
    {
        Theme.HighContrastOverride = null;
        Theme.Use(false);
    }
    Check(!Theme.HighContrast && !Theme.Window.IsSystemColor, "the override was left on");
    return Task.CompletedTask;
}

/// <summary>
/// Every colour of the windows comes from Theme (which has a system colour for each, for contrast themes). Drawing code
/// with a colour of its own would stay that colour in a contrast theme. Glyphs.cs draws the logo, which keeps its blue.
/// </summary>
static Task NoColourOutsideThePalette()
{
    var folder = new DirectoryInfo(AppContext.BaseDirectory);
    while (folder is not null && !Directory.Exists(Path.Join(folder.FullName, "windows", "DSM", "Ui"))) folder = folder.Parent;
    Check(folder is not null, "the repository's windows/DSM/Ui folder was not found above " + AppContext.BaseDirectory);
    var banned = new Regex(@"Color\.FromArgb\(|Color\.White\b|Color\.Black\b|\bBrushes\.|\bPens\.|SystemColors\.");
    var found = new List<string>();
    foreach (var file in Directory.GetFiles(Path.Join(folder!.FullName, "windows", "DSM", "Ui"), "*.cs").Where(f => Path.GetFileName(f) is not ("Theme.cs" or "Glyphs.cs")))
    {
        var lines = File.ReadAllLines(file);
        for (var i = 0; i < lines.Length; i++)
            if (banned.IsMatch(lines[i])) found.Add($"{Path.GetFileName(file)}:{i + 1}");
    }
    Check(found.Count == 0, "colours outside Theme.cs: " + string.Join(", ", found));
    return Task.CompletedTask;
}

static Task ContrastSwitchRebuilds() => OnUi(async (shell, queue, _) =>
{
    var old = shell.MainWindow;
    Theme.HighContrastOverride = true;
    try
    {
        Theme.Use(false);
        shell.RebuildWindows(); // what a switch of Windows' contrast theme leads to
        var main = shell.MainWindow;
        Check(main != old && old.IsDisposed, "the main window was not built again");
        ShowOffScreen(main);
        await Task.Delay(700); // the window fills its list from a 500 ms timer
        var list = Only<ListView>(main);
        Check(list.Items.Count == 4 && list.BackColor == SystemColors.Window, $"{list.Items.Count} rows, back {list.BackColor}");

        // The old window let go of the queue: only the new one hears about changes.
        foreach (var name in new[] { "ItemAdded", "ItemRemoved", "ItemChanged" })
        {
            var handlers = (Delegate?)typeof(DownloadQueue).GetField(name, System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(queue);
            Check(handlers?.GetInvocationList().All(h => !ReferenceEquals(h.Target, old)) != false, $"the old window still listens to {name}");
        }
        await queue.RemoveAsync(queue.Find("a4")!, deleteFile: false);
        await Task.Delay(700);
        Check(list.Items.Count == 3, $"{list.Items.Count} rows after a removal");
    }
    finally
    {
        Theme.HighContrastOverride = null;
        Theme.Use(false);
    }
}, SampleList());

/// <summary>
/// Windows' Text size reaches the app as a larger default font; sizes that hold text follow it. The default font can't be
/// changed inside this process (it is fixed once a window exists), so this pins the 100 % case and the arithmetic; the
/// debug capture with DSM_CAPTURE_TEXT=150 shows the rest.
/// </summary>
static Task TextSizes()
{
    Check(Math.Abs(UiKit.TextScale - Control.DefaultFont.SizeInPoints / 9f) < 0.001f, $"text scale {UiKit.TextScale}");
    var context = SynchronizationContext.Current; // making a control gives this thread a Windows Forms context, and nothing here pumps messages
    using var control = new Control();
    SynchronizationContext.SetSynchronizationContext(context);
    if (Math.Abs(UiKit.TextScale - 1f) < 0.001f)
    {
        Check(control.Em(100) == control.LogicalToDeviceUnits(100), $"Em(100) is {control.Em(100)} at the default text size");
        Check(UiKit.Em(100) == control.LogicalToDeviceUnits(100), $"UiKit.Em(100) is {UiKit.Em(100)} at the default text size");
    }
    else
    {
        Check(control.Em(100) > control.LogicalToDeviceUnits(100), "a larger text size doesn't widen what holds text");
    }
    return Task.CompletedTask;
}

static Task DpiModeSetting() => WithTemp(dir =>
{
    // The mode itself is per process and can't be tried here; the setting that picks it can.
    Check(new AppSettings().StartDpiMode == HighDpiMode.SystemAware, "the default must stay SystemAware");
    var file = Path.Join(dir, "settings.json");
    File.WriteAllText(file, """{ "dpiMode": "PerMonitorV2", "theme": "Light" }""");
    var read = Json.Read<AppSettings>(file)!;
    Check(read.DpiMode == "PerMonitorV2" && read.StartDpiMode == HighDpiMode.PerMonitorV2, $"read '{read.DpiMode}'");
    Json.WriteAtomic(file, read);
    Check(File.ReadAllText(file).Contains("\"dpiMode\": \"PerMonitorV2\"", StringComparison.Ordinal), "dpiMode is not written back as it was");
    Check(!File.ReadAllText(file).Contains("startDpiMode", StringComparison.OrdinalIgnoreCase), "a worked-out value was saved as a setting");
    foreach (var odd in new[] { "", "PerMonitor", "Unaware", "nonsense" })
        Check(new AppSettings { DpiMode = odd }.StartDpiMode == HighDpiMode.SystemAware, $"'{odd}' must mean SystemAware");
    return Task.CompletedTask;
});

// ---- Scheduler ---------------------------------------------------------------------------------

/// <summary>A time in December 2026 on the wall clock. The 14th is a Monday.</summary>
static DateTime At(int day, int hour, int minute = 0, int second = 0) => new(2026, 12, day, hour, minute, second);

static Task QueueClock() => WithDataDir(_ =>
{
    var clock = new ManualClock(At(14, 1, 30));
    var queue = new DownloadQueue(new AppSettings(), clock);
    Check(queue.Now == At(14, 1, 30) && queue.Now.Kind == DateTimeKind.Unspecified, $"the queue's time is {queue.Now:o}");
    clock.Advance(TimeSpan.FromMinutes(90));
    Check(queue.Now == At(14, 3), "the clock moves on when told to");
    Check(new DownloadQueue(new AppSettings()).Clock == TimeProvider.System, "the app uses the system's clock");

    // Central European Time: on 28 March 2027 the clock goes from 02:00 to 03:00, on 31 October 2027 from 03:00 back to 02:00.
    var zone = TimeZoneInfo.FindSystemTimeZoneById("Central European Standard Time");
    Check(zone.IsInvalidTime(new DateTime(2027, 3, 28, 2, 30, 0)) && zone.IsAmbiguousTime(new DateTime(2027, 10, 31, 2, 30, 0)), "the zone's rules are not the ones this test expects");
    Check(Schedule.ToUtc(new DateTime(2027, 3, 28, 2, 30, 0), zone) == new DateTime(2027, 3, 28, 1, 0, 0), "a skipped time is the moment of the jump");
    Check(Schedule.ToUtc(new DateTime(2027, 10, 31, 2, 30, 0), zone) == new DateTime(2027, 10, 31, 0, 30, 0), "a time shown twice is the first of the two");
    Check(Schedule.ToUtc(new DateTime(2027, 6, 1, 2, 30, 0), zone) == new DateTime(2027, 6, 1, 0, 30, 0), "an ordinary time");
    var berlin = new ManualClock(new DateTime(2027, 3, 28, 1, 59, 59), zone);
    berlin.Advance(TimeSpan.FromSeconds(1));
    Check(berlin.Local == new DateTime(2027, 3, 28, 3, 0, 0), $"the wall clock jumps: {berlin.Local}");
    return Task.CompletedTask;
});

static Task TestCopyLeavesPowerAlone()
{
    Check(!AppPaths.RealPower, "the tests must run as a test copy");
    Check(PowerActions.Apply is not null && !PowerActions.Simulated, "the test runner must replace the power calls before the first test");
    var apply = PowerActions.Apply;
    try
    {
        var done = new List<WhenDone>();
        PowerActions.Apply = action => { done.Add(action); return true; };
        Check(PowerActions.Do(WhenDone.Hibernate) && done.SequenceEqual([WhenDone.Hibernate]), "the hook stands in for Windows");
        // Without the hook, a copy with a test data folder only pretends. Nothing is "done" here: only the rule is read.
        PowerActions.Apply = null;
        var pretend = PowerActions.Simulated;
        PowerActions.Apply = apply;
        Check(pretend, "a test copy must only pretend");
    }
    finally
    {
        PowerActions.Apply = apply;
    }
    return Task.CompletedTask;
}

static Task WakeTimerRules()
{
    var (apply, battery) = (WakeTimer.Apply, WakeTimer.OnBattery);
    var calls = new List<DateTime?>();
    var (onBattery, works) = (false, true);
    WakeTimer.Apply = at => { calls.Add(at); return works; };
    WakeTimer.OnBattery = () => onBattery;
    WakeTimer.Reset();
    try
    {
        var now = new DateTime(2026, 12, 14, 22, 0, 0, DateTimeKind.Utc);
        var at = now.AddHours(3);
        Check(WakeTimer.Request(at, now) == at && calls.SequenceEqual([at]), "armed");
        for (var i = 0; i < 100; i++) WakeTimer.Request(at, now);
        Check(calls.Count == 1, "Windows is asked only when the wish changes");
        Check(WakeTimer.Request(at.AddHours(1), now) == at.AddHours(1) && calls.Count == 2, "moved");
        onBattery = true;
        Check(WakeTimer.Request(at.AddHours(1), now) is null && calls.Count == 3 && calls[^1] is null, "on battery it is taken back");
        onBattery = false;
        Check(WakeTimer.Request(at.AddHours(1), now) == at.AddHours(1) && calls.Count == 4, "and armed again on mains power");
        Check(WakeTimer.Request(at.AddHours(1), at.AddHours(2)) is null && calls.Count == 5, "a time that has passed");
        Check(WakeTimer.Request(null, now) is null && calls.Count == 5, "already disarmed");
        works = false;
        Check(WakeTimer.Request(at, now) is null && calls.Count == 6, "refused");
        for (var i = 0; i < 100; i++) WakeTimer.Request(at, now);
        Check(calls.Count == 6, "a refusal is not asked again");
        Check(WakeTimer.Request(at.AddMinutes(1), now) is null && calls.Count == 7, "until the wish changes");

        // Without the hook a test copy arms nothing, whatever it is asked: it only notes the time. (No test arms a real timer.)
        Check(!AppPaths.RealPower, "the tests must run as a test copy");
        WakeTimer.Apply = null;
        WakeTimer.Reset();
        var real = DateTime.UtcNow;
        Check(WakeTimer.Request(real.AddHours(1), real) == real.AddHours(1) && WakeTimer.Armed == real.AddHours(1), "a test copy notes the time");
        Check(WakeTimer.Request(null, real) is null, "and forgets it");

        // What Options says about the power plan, and the plan itself, which is only read.
        Check(WakeTimer.Describe(WakePolicy.On, true).StartsWith("Windows allows this on mains power", StringComparison.Ordinal), "allowed");
        Check(WakeTimer.Describe(WakePolicy.Off, true).StartsWith("Windows is set not to allow it", StringComparison.Ordinal), "not allowed");
        Check(WakeTimer.Describe(WakePolicy.WindowsOnly, true).StartsWith("Windows is set to allow only its own", StringComparison.Ordinal), "Windows' own timers only");
        Check(WakeTimer.Describe(WakePolicy.On, false) == "This PC has no sleep or hibernate to be woken from.", "nothing to wake from");
        var (mains, dc) = WakeTimer.Policy();
        Check(Enum.IsDefined(mains) && Enum.IsDefined(dc), "the power plan");
        if (Environment.GetEnvironmentVariable("DSM_TEST_SHOW") == "1") Console.WriteLine($"      this PC: wake timers on mains {mains}, on battery {dc}");
    }
    finally
    {
        (WakeTimer.Apply, WakeTimer.OnBattery) = (apply, battery);
        WakeTimer.Reset();
    }
    return Task.CompletedTask;
}

static Task ScheduleSettingsFile() => WithTemp(dir =>
{
    var file = Path.Join(dir, "settings.json");
    File.WriteAllText(file, """{ "theme": "Light", "globalSpeedLimit": 1024 }"""); // settings from before 1.7.0
    var old = Json.Read<AppSettings>(file)!;
    Check(old.Schedule is { StartEnabled: false, StopEnabled: false, Wake: false, WhenDone: WhenDone.Nothing, Days: Days.All, LateStartMinutes: 60 } && old.Schedule.Limits.Count == 0, "older settings: nothing scheduled");
    File.WriteAllText(file, """{ "schedule": null }""");
    Check(Json.Read<AppSettings>(file)!.Schedule is not null, "a null schedule");

    var settings = new AppSettings
    {
        Schedule = new ScheduleSettings
        {
            StartEnabled = true, StartTime = new(23, 30), StopEnabled = true, StopTime = new(6, 15), Days = Days.Monday | Days.Friday,
            OnceOn = new DateOnly(2026, 12, 15), WhenDone = WhenDone.Hibernate, Wake = true, LastStart = At(14, 23, 30),
            Limits = [new() { Days = Days.Weekdays, From = new(9, 0), To = new(18, 0), BytesPerSecond = MB }],
        },
    };
    Json.WriteAtomic(file, settings);
    var text = File.ReadAllText(file);
    foreach (var expected in new[] { "\"startTime\": \"23:30:00\"", "\"days\": \"Monday, Friday\"", "\"onceOn\": \"2026-12-15\"", "\"whenDone\": \"Hibernate\"", "\"days\": \"Weekdays\"", "\"lastStart\": \"2026-12-14T23:30:00\"" })
        Check(text.Contains(expected, StringComparison.Ordinal), $"the file has no {expected}:\n{text}");
    var read = Json.Read<AppSettings>(file)!.Schedule;
    Check(read is { StartEnabled: true, StopEnabled: true, Days: Days.Monday | Days.Friday, WhenDone: WhenDone.Hibernate, Wake: true }
        && read.StartTime == new TimeOnly(23, 30) && read.StopTime == new TimeOnly(6, 15) && read.OnceOn == new DateOnly(2026, 12, 15)
        && read.LastStart == At(14, 23, 30) && read.LastStart!.Value.Kind == DateTimeKind.Unspecified, "read back as written");
    Check(read.Limits is [{ Days: Days.Weekdays, BytesPerSecond: MB } rule] && rule.From == new TimeOnly(9, 0) && rule.To == new TimeOnly(18, 0), "the limit read back");
    // Shorter forms a person might type are read too.
    File.WriteAllText(file, """{ "schedule": { "startEnabled": true, "startTime": "01:00", "days": "Saturday,Sunday" } }""");
    var typed = Json.Read<AppSettings>(file)?.Schedule;
    Check(typed is { StartEnabled: true, Days: Days.Weekend } && typed.StartTime == new TimeOnly(1, 0), "typed by hand");
    return Task.CompletedTask;
});

static Task ScheduleMath()
{
    Check(At(14, 0).DayOfWeek == DayOfWeek.Monday, "the 14th of December 2026 is a Monday");
    var s = new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0) };
    Check(Schedule.StartDue(s, At(14, 0, 59, 59)) == At(13, 1), "before today's start, the latest is yesterday's");
    Check(Schedule.StartDue(s, At(14, 1)) == At(14, 1), "at the start");
    Check(Schedule.StopFor(s, At(14, 1)) == At(14, 7), "the stop of a start");
    Check(Schedule.StopDue(s, At(14, 6, 59)) == At(13, 7) && Schedule.StopDue(s, At(14, 7)) == At(14, 7), "the latest stop");
    Check(Schedule.NextStart(s, At(14, 1)) == At(15, 1) && Schedule.NextStart(s, At(14, 0, 59)) == At(14, 1), "the next start");
    Check(Schedule.NextStop(s, At(14, 3)) == At(14, 7) && Schedule.NextStop(s, At(14, 8)) == At(15, 7), "the next stop");

    // Past midnight, on weekdays: a stop follows its start into the next day.
    var night = new ScheduleSettings { StartEnabled = true, StartTime = new(23, 0), StopEnabled = true, StopTime = new(6, 0), Days = Days.Weekdays };
    Check(Schedule.StopFor(night, At(18, 23)) == At(19, 6), "Friday's start stops on Saturday");
    Check(Schedule.StartDue(night, At(20, 12)) == At(18, 23), "on Sunday the latest start was Friday's");
    Check(Schedule.StopDue(night, At(19, 5)) == At(18, 6), "Saturday 05:00: the latest stop was Friday morning's");
    Check(Schedule.StopDue(night, At(19, 6)) == At(19, 6), "Saturday 06:00 is a stop");
    Check(Schedule.StopDue(night, At(21, 7)) == At(19, 6), "no stop on Sunday or Monday morning");
    Check(Schedule.NextStart(night, At(19, 0)) == At(21, 23), "after Friday comes Monday");
    Check(Schedule.NextStop(night, At(19, 0)) == At(19, 6) && Schedule.NextStop(night, At(19, 7)) == At(22, 6), "the next stop past midnight");

    var stopOnly = new ScheduleSettings { StopEnabled = true, StopTime = new(7, 0), Days = Days.Monday };
    Check(Schedule.StartDue(stopOnly, At(14, 12)) is null && Schedule.StopDue(stopOnly, At(14, 12)) == At(14, 7), "a stop without a start has the days to itself");
    Check(Schedule.NextStop(stopOnly, At(14, 12)) == At(21, 7) && Schedule.NextStart(stopOnly, At(14, 12)) is null, "the next Monday");

    var once = new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), OnceOn = new DateOnly(2026, 12, 15) };
    Check(Schedule.StartDue(once, At(15, 0, 59)) is null && Schedule.StartDue(once, At(20, 0)) == At(15, 1), "once: due from its time on, on no other day");
    Check(Schedule.NextStart(once, At(14, 0)) == At(15, 1) && Schedule.NextStart(once, At(15, 1)) is null, "once: nothing after it");
    Check(Schedule.NextTime(new(1, 0), At(14, 0, 30)) == At(14, 1) && Schedule.NextTime(new(1, 0), At(14, 1)) == At(15, 1), "a time alone means today if it is still ahead, else tomorrow");

    Check(Schedule.StartDue(new ScheduleSettings { StartEnabled = true, Days = Days.None }, At(14, 12)) is null, "no day chosen");
    Check(Schedule.StartDue(new ScheduleSettings(), At(14, 12)) is null && Schedule.StopDue(new ScheduleSettings(), At(14, 12)) is null, "nothing ticked");

    var work = new LimitRule { Days = Days.Weekdays, From = new(9, 0), To = new(18, 0), BytesPerSecond = MB };
    var nightly = new LimitRule { Days = Days.Friday, From = new(22, 0), To = new(2, 0), BytesPerSecond = 0 };
    var sunday = new LimitRule { Days = Days.Sunday, From = new(0, 0), To = new(0, 0), BytesPerSecond = 2 * MB };
    List<LimitRule> rules = [work, nightly, sunday];
    Check(Schedule.LimitAt(rules, At(14, 8, 59)) is null && Schedule.LimitAt(rules, At(14, 9)) == work
        && Schedule.LimitAt(rules, At(14, 17, 59)) == work && Schedule.LimitAt(rules, At(14, 18)) is null, "work hours: from 09:00, not at 18:00");
    Check(Schedule.LimitAt(rules, At(19, 10)) is null, "not on Saturday");
    Check(Schedule.LimitAt(rules, At(18, 22)) == nightly && Schedule.LimitAt(rules, At(19, 1, 59)) == nightly && Schedule.LimitAt(rules, At(19, 2)) is null,
        "the hours after midnight belong to the day the rule began on");
    Check(Schedule.LimitAt(rules, At(18, 1)) is null, "Friday 01:00 would be Thursday's night, and Thursday has none");
    Check(Schedule.LimitAt(rules, At(20, 0)) == sunday && Schedule.LimitAt(rules, At(20, 23, 59)) == sunday && Schedule.LimitAt(rules, At(21, 0)) is null, "the whole day");
    Check(Schedule.LimitAt([sunday, work], At(14, 10)) == work && Schedule.LimitAt([work, new LimitRule { From = new(8, 0), To = new(20, 0) }], At(14, 10)) == work, "the first rule that covers the time");
    Check(Schedule.LimitChange(rules, At(14, 10)) == At(14, 18) && Schedule.LimitChange(rules, At(14, 19)) == At(15, 9), "when the limit changes next");
    Check(Schedule.LimitChange(rules, At(20, 10)) == At(21, 0), "a whole day ends at midnight");
    Check(Schedule.LimitChange([], At(14, 10)) is null, "no rules, no change");
    List<LimitRule> joined = [new() { From = new(9, 0), To = new(12, 0), BytesPerSecond = MB }, new() { From = new(12, 0), To = new(15, 0), BytesPerSecond = MB }];
    Check(Schedule.LimitChange(joined, At(14, 10)) == At(14, 15), "the same limit in the rule that follows is no change");

    Check(Schedule.Describe(At(14, 1), At(14, 0)) == $"{At(14, 1):t}" && Schedule.Describe(At(15, 1), At(14, 2)) == $"tomorrow {At(15, 1):t}", "today and tomorrow");
    Check(Schedule.Describe(At(18, 1), At(14, 2)) == $"{At(18, 1):ddd} {At(18, 1):t}" && Schedule.Describe(At(28, 1), At(14, 2)).Contains("28", StringComparison.Ordinal), "later days");
    Check(Schedule.Describe(Days.All) == "every day" && Schedule.Describe(Days.Weekdays) == "Monday to Friday" && Schedule.Describe(Days.Weekend) == "Saturday and Sunday", "the usual sets of days");
    Check(Schedule.Describe(Days.Monday | Days.Wednesday | Days.Sunday) == "Mon, Wed, Sun" && Schedule.Describe(Days.Monday | Days.Sunday, DayOfWeek.Sunday) == "Sun, Mon", "chosen days, from the first day of the week");
    return Task.CompletedTask;
}

/// <summary>A queue and its scheduler on a clock the test sets, with a private data folder. Everything said is collected.</summary>
static Task WithScheduler(ScheduleSettings schedule, DateTime now, Func<DownloadQueue, Scheduler, ManualClock, List<string>, string, Task> run, TimeZoneInfo? zone = null) =>
    WithDataDir(async dir =>
    {
        var clock = new ManualClock(now, zone);
        var settings = new AppSettings { DownloadFolder = dir, SortByCategory = false, DefaultConnections = 2, Schedule = schedule };
        var queue = new DownloadQueue(settings, clock);
        using var scheduler = new Scheduler(queue);
        var said = new List<string>();
        scheduler.Said += (text, _) => { lock (said) said.Add(text); };
        try { await run(queue, scheduler, clock, said, dir); }
        finally { await queue.ShutdownAsync(); }
    });

static async Task SchedulerStartsAndStops()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 40 };
    var schedule = new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), LastStart = At(13, 1), LastStop = At(13, 7) };
    await WithScheduler(schedule, At(14, 0, 59, 59), async (queue, scheduler, clock, said, dir) =>
    {
        queue.Settings.MaxConcurrent = 2;
        var items = Enumerable.Range(0, 3).Select(i => queue.Add(new AddRequest(server.BaseUrl + $"/file?n={i}", FileName: $"f{i}.bin", StartNow: false))).ToList();
        scheduler.Tick();
        Check(items.All(i => i.Status == DownloadStatus.Paused) && said.Count == 0 && !scheduler.Running, "a second before the start");
        Check(scheduler.Status() == $"Next start {At(14, 1):t}", scheduler.Status());

        clock.Set(At(14, 1));
        scheduler.Tick();
        Check(said.Count == 1 && said[0] == $"Scheduled start: 3 downloads, until {At(14, 7):t}.", string.Join(" / ", said));
        Check(scheduler.Running && schedule.LastStart == At(14, 1), "the start is recorded");
        await WaitUntil(() => items.Count(i => i.Status == DownloadStatus.Downloading) == 2, "two downloads to run");
        Check(items[2].Status == DownloadStatus.Queued, "the third waits for a slot: " + items[2].Status);
        Check(scheduler.Status() == $"Scheduled downloads run until {At(14, 7):t}", scheduler.Status());
        scheduler.Tick();
        scheduler.Tick();
        Check(said.Count == 1, "a start happens once");
        await WaitUntil(() => items.Any(i => i.Received > 0), "the first bytes");

        clock.Set(At(14, 7));
        scheduler.Tick();
        await WaitUntil(() => items.All(i => i.Status == DownloadStatus.Paused && !i.IsRunning), "everything to be paused");
        Check(said.Count == 2 && said[1] == "Scheduled stop: the downloads are paused.", string.Join(" / ", said));
        Check(!scheduler.Running && schedule.LastStop == At(14, 7), "the stop is recorded");
        Check(items.Any(i => i.Received > 0) && !items.Any(i => i.Status == DownloadStatus.Completed), "the window was too short to finish, and long enough to begin");
        Check(scheduler.Status() == $"Next start tomorrow {At(15, 1):t}", scheduler.Status());

        clock.Set(At(15, 1)); // the next night continues them
        scheduler.Tick();
        await WaitUntil(() => items.All(i => i.Status == DownloadStatus.Completed), "the downloads to finish the next night", seconds: 40);
        foreach (var i in Enumerable.Range(0, 3)) Check(Same(body, Path.Join(dir, $"f{i}.bin")), $"f{i}.bin differs");
    });
}

static async Task SchedulerMissedStarts()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 60 };
    var n = 0;
    DownloadItem Add(DownloadQueue queue, bool start = false) => queue.Add(new AddRequest(server.BaseUrl + $"/file?m={++n}", FileName: $"m{n}.bin", StartNow: start));
    ScheduleSettings Window() => new() { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), LastStart = At(13, 1), LastStop = At(13, 7) };
    ScheduleSettings StartOnly() => new() { StartEnabled = true, StartTime = new(1, 0), LastStart = At(13, 1) };

    // The app starts (or the PC wakes) inside the window: the start runs late.
    await WithScheduler(Window(), At(14, 3), (queue, scheduler, _, said, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused && scheduler.Running, "late, inside the window");
        Check(said.SequenceEqual([$"Scheduled start: 1 download, until {At(14, 7):t}."]), string.Join(" / ", said));
        return Task.CompletedTask;
    });
    // After the window: nothing starts, and that is said, quietly.
    await WithScheduler(Window(), At(14, 9), (queue, scheduler, _, said, _) =>
    {
        var notice = true;
        scheduler.Said += (_, important) => notice = important;
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status == DownloadStatus.Paused && !scheduler.Running, "after the window");
        Check(said.Count == 1 && said[0] == $"The scheduled start at {At(14, 1):t} was missed: the PC was asleep or off, or the app wasn't running." && !notice, string.Join(" / ", said));
        Check(queue.Settings.Schedule.LastStart == At(14, 1) && queue.Settings.Schedule.LastStop == At(14, 7), "both are dealt with");
        scheduler.Tick();
        Check(said.Count == 1, "said once");
        return Task.CompletedTask;
    });
    // No stop time, every day: an hour's grace.
    await WithScheduler(StartOnly(), At(14, 1, 59), (queue, scheduler, _, _, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused, "59 minutes late");
        return Task.CompletedTask;
    });
    await WithScheduler(StartOnly(), At(14, 2, 1), (queue, scheduler, _, said, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status == DownloadStatus.Paused && said.Count == 1 && said[0].Contains("was missed", StringComparison.Ordinal), "61 minutes late");
        return Task.CompletedTask;
    });
    var patient = StartOnly();
    patient.LateStartMinutes = 600;
    await WithScheduler(patient, At(14, 9), (queue, scheduler, _, _, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused, "the grace is a setting");
        return Task.CompletedTask;
    });
    // Once, with no stop time: whenever it is found. Then the schedule unticks itself.
    await WithScheduler(new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), OnceOn = new DateOnly(2026, 12, 14) }, At(16, 9), (queue, scheduler, _, _, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused, "a one-time start found two days late");
        Check(queue.Settings.Schedule is { StartEnabled: false, OnceOn: null }, "once is over");
        scheduler.Tick();
        Check(scheduler.Running, "the run it started is still the schedule's");
        return Task.CompletedTask;
    });
    // Once, with a stop time that has passed: missed, and over.
    await WithScheduler(new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), OnceOn = new DateOnly(2026, 12, 14) }, At(14, 8), (queue, scheduler, _, said, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status == DownloadStatus.Paused && said.Count == 1 && said[0].Contains("was missed", StringComparison.Ordinal), "a one-time window that has passed");
        Check(queue.Settings.Schedule is { StartEnabled: false, StopEnabled: false, OnceOn: null }, "once is over");
        return Task.CompletedTask;
    });
    // Once, inside its window: the start runs, and the boxes stay until the stop has come too.
    await WithScheduler(new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), OnceOn = new DateOnly(2026, 12, 14) }, At(14, 1), async (queue, scheduler, clock, said, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused && queue.Settings.Schedule is { StartEnabled: true, StopEnabled: true }, "the one-time start");
        await WaitUntil(() => item.Status == DownloadStatus.Downloading, "downloading");
        clock.Set(At(14, 7));
        scheduler.Tick();
        await WaitUntil(() => item.Status == DownloadStatus.Paused, "the one-time stop");
        Check(queue.Settings.Schedule is { StartEnabled: false, StopEnabled: false, OnceOn: null }, "once is over after its stop");
    });
    // A stop that passed while the PC slept is carried out when it wakes.
    var handled = Window();
    handled.LastStart = At(14, 1);
    await WithScheduler(handled, At(14, 5), async (queue, scheduler, clock, said, _) =>
    {
        var item = Add(queue, start: true);
        await WaitUntil(() => item.Status == DownloadStatus.Downloading, "downloading");
        scheduler.Tick();
        clock.Set(At(14, 9)); // asleep from 05:00 to 09:00
        scheduler.Tick();
        await WaitUntil(() => item.Status == DownloadStatus.Paused, "the late stop");
        Check(said.SequenceEqual(["Scheduled stop: the downloads are paused."]), string.Join(" / ", said));
    });
    // But not when the app has only just started: what runs then was started after that stop.
    handled = Window();
    handled.LastStart = At(14, 1);
    await WithScheduler(handled, At(14, 9), async (queue, scheduler, _, said, _) =>
    {
        var item = Add(queue, start: true); // as "/s" on the command line does
        await WaitUntil(() => item.Status == DownloadStatus.Downloading, "downloading");
        scheduler.Tick();
        await Task.Delay(200);
        Check(item.Status == DownloadStatus.Downloading && said.Count == 0, "a stop from before the app started stops nothing");
        Check(queue.Settings.Schedule.LastStop == At(14, 7), "it is dealt with all the same");
    });
    // Asleep from one night into the next: the old stop is moot, the new start runs, and what was running keeps running.
    handled = Window();
    handled.LastStart = At(14, 1);
    await WithScheduler(handled, At(14, 5), async (queue, scheduler, clock, said, _) =>
    {
        var running = Add(queue, start: true);
        var paused = Add(queue);
        await WaitUntil(() => running.Status == DownloadStatus.Downloading, "downloading");
        scheduler.Tick();
        clock.Set(At(15, 2));
        scheduler.Tick();
        await Task.Delay(200);
        Check(running.Status is DownloadStatus.Downloading or DownloadStatus.Completed && paused.Status != DownloadStatus.Paused, $"{running.Status}, {paused.Status}");
        Check(said.SequenceEqual([$"Scheduled start: 1 download, until {At(15, 7):t}."]), string.Join(" / ", said));
        Check(queue.Settings.Schedule.LastStop == At(14, 7) && scheduler.Running, "the old stop is dealt with, the new run is on");
    });
    // A start that finds everything running already is still the schedule's run.
    await WithScheduler(Window(), At(14, 0, 59), async (queue, scheduler, clock, said, _) =>
    {
        var item = Add(queue, start: true);
        await WaitUntil(() => item.Status == DownloadStatus.Downloading, "downloading");
        scheduler.Tick();
        clock.Set(At(14, 1));
        scheduler.Tick();
        Check(scheduler.Running && said.SequenceEqual([$"Scheduled start: the downloads were already running, until {At(14, 7):t}."]), string.Join(" / ", said));
    });
    await WithScheduler(Window(), At(14, 1), (queue, scheduler, _, said, _) =>
    {
        scheduler.Tick();
        Check(!scheduler.Running && said.SequenceEqual(["Scheduled start: there was nothing to download."]), string.Join(" / ", said));
        return Task.CompletedTask;
    });
}

static async Task SchedulerEditsAndClockChanges()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 60 };
    var n = 0;
    DownloadItem Add(DownloadQueue queue, bool start = false) => queue.Add(new AddRequest(server.BaseUrl + $"/file?e={++n}", FileName: $"e{n}.bin", StartNow: start));

    // Ticking "Start at 01:00" at 01:30 starts nothing tonight.
    await WithScheduler(new ScheduleSettings(), At(14, 1, 30), (queue, _, clock, _, _) =>
    {
        var saves = 0;
        using var scheduler = new Scheduler(queue, () => saves++); // one of its own, to count what it saves
        var item = Add(queue);
        scheduler.Tick();
        Check(saves == 0, "nothing to save when nothing happened");
        var s = queue.Settings.Schedule;
        (s.StartEnabled, s.StartTime) = (true, new(1, 0)); // what Options does on OK
        scheduler.Tick();
        Check(item.Status == DownloadStatus.Paused && s.LastStart == At(14, 1, 30) && saves == 1, "an edit counts from now");
        clock.Set(At(15, 1));
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused && saves == 2, "and runs at its next time");
        Check(scheduler.Running, "running");
        s.StartTime = new(2, 0); // edited while its downloads run: they are no longer "the schedule's"
        scheduler.Tick();
        Check(!scheduler.Running, "an edit ends the run's claim");
        return Task.CompletedTask;
    });
    // The clock is corrected by ten minutes just after a start: no second start.
    await WithScheduler(new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), LastStart = At(13, 1) }, At(14, 1), (queue, scheduler, clock, said, _) =>
    {
        scheduler.Tick();
        Check(said.Count == 1, "the start");
        clock.Set(At(14, 0, 50));
        scheduler.Tick();
        clock.Set(At(14, 1));
        scheduler.Tick();
        Check(said.Count == 1 && queue.Settings.Schedule.LastStart == At(14, 1), "the same 01:00 again: " + string.Join(" / ", said));
        return Task.CompletedTask;
    });
    // The clock was days ahead and is put right: the schedule doesn't wait for the wrong date to come round.
    await WithScheduler(new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), LastStart = At(13, 1) }, At(19, 1), (queue, scheduler, clock, said, _) =>
    {
        scheduler.Tick();
        Check(said.Count == 1 && queue.Settings.Schedule.LastStart == At(19, 1), "a start on the wrong date");
        clock.Set(At(14, 12));
        scheduler.Tick();
        Check(queue.Settings.Schedule.LastStart == At(14, 12), "what was dealt with 'in the future' is forgotten");
        clock.Set(At(15, 1));
        scheduler.Tick();
        Check(said.Count == 2, "the next real 01:00 runs");
        return Task.CompletedTask;
    });
}

static async Task ScheduleDaylightSaving()
{
    // Central European Time: on 28 March 2027 the clock goes from 02:00 to 03:00, on 31 October 2027 from 03:00 back to 02:00.
    var zone = TimeZoneInfo.FindSystemTimeZoneById("Central European Standard Time");

    // Spring: 02:30 doesn't exist. A window the clock skips whole is missed, and that is said once.
    var spring = new ScheduleSettings { StartEnabled = true, StartTime = new(2, 30), StopEnabled = true, StopTime = new(2, 45), LastStart = new DateTime(2027, 3, 27, 2, 30, 0), LastStop = new DateTime(2027, 3, 27, 2, 45, 0) };
    await WithScheduler(spring, new DateTime(2027, 3, 28, 1, 59, 59), (_, scheduler, clock, said, _) =>
    {
        scheduler.Tick();
        Check(said.Count == 0, "before the jump: " + string.Join(" / ", said));
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(clock.Local == new DateTime(2027, 3, 28, 3, 0, 0), $"the clock shows {clock.Local}");
        scheduler.Tick();
        Check(said.Count == 1 && said[0].Contains("was missed", StringComparison.Ordinal), "a window the clock skipped: " + string.Join(" / ", said));
        return Task.CompletedTask;
    }, zone);
    // A start alone runs as soon as the clock is past it, once.
    var springStart = new ScheduleSettings { StartEnabled = true, StartTime = new(2, 30), LastStart = new DateTime(2027, 3, 27, 2, 30, 0) };
    await WithScheduler(springStart, new DateTime(2027, 3, 28, 1, 59, 59), (_, scheduler, clock, said, _) =>
    {
        scheduler.Tick();
        clock.Advance(TimeSpan.FromSeconds(1));
        scheduler.Tick();
        Check(said.Count == 1 && said[0].StartsWith("Scheduled start", StringComparison.Ordinal), "right after the jump: " + string.Join(" / ", said));
        clock.Advance(TimeSpan.FromHours(1));
        scheduler.Tick();
        Check(said.Count == 1, "once");
        clock.Advance(TimeSpan.FromHours(22.5));
        scheduler.Tick();
        Check(said.Count == 2 && clock.Local == new DateTime(2027, 3, 29, 2, 30, 0), $"and again the next night, at its own time: {clock.Local}");
        return Task.CompletedTask;
    }, zone);

    // Autumn: 02:30 comes twice. The start runs the first time only.
    var autumn = new ScheduleSettings { StartEnabled = true, StartTime = new(2, 30), LastStart = new DateTime(2027, 10, 30, 2, 30, 0) };
    await WithScheduler(autumn, new DateTime(2027, 10, 31, 2, 29, 59), (_, scheduler, clock, said, _) =>
    {
        scheduler.Tick();
        Check(said.Count == 0, "before 02:30");
        clock.Advance(TimeSpan.FromSeconds(1));
        scheduler.Tick();
        Check(said.Count == 1, "the first 02:30");
        clock.Advance(TimeSpan.FromMinutes(29) + TimeSpan.FromSeconds(59));
        Check(clock.Local == new DateTime(2027, 10, 31, 2, 59, 59), $"before the clock goes back: {clock.Local}");
        clock.Advance(TimeSpan.FromSeconds(1));
        Check(clock.Local == new DateTime(2027, 10, 31, 2, 0, 0), $"the clock went back: {clock.Local}");
        scheduler.Tick();
        clock.Advance(TimeSpan.FromMinutes(30));
        Check(clock.Local == new DateTime(2027, 10, 31, 2, 30, 0), $"the second 02:30: {clock.Local}");
        scheduler.Tick();
        Check(said.Count == 1, "the second 02:30 starts nothing: " + string.Join(" / ", said));
        clock.Advance(TimeSpan.FromHours(24));
        scheduler.Tick();
        Check(said.Count == 2, "the next night it runs again");
        return Task.CompletedTask;
    }, zone);
}

static async Task StartAtPerDownload()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 20, Accepts = head => !head.Contains("/gone", StringComparison.Ordinal) };
    await WithScheduler(new ScheduleSettings(), At(14, 22), async (queue, scheduler, clock, said, dir) =>
    {
        var timed = queue.Add(new AddRequest(server.BaseUrl + "/file?timed", FileName: "timed.bin", StartAt: At(15, 3)));
        var later = queue.Add(new AddRequest(server.BaseUrl + "/file?later", FileName: "later.bin", StartNow: false));
        Check(timed.Status == DownloadStatus.Paused && timed.StartAt == At(15, 3), "added paused, with its time");
        scheduler.Tick();
        Check(timed.Status == DownloadStatus.Paused && said.Count == 0, "not before its time");
        Check(queue.ResumeAll() == 1, "Resume all leaves a download that waits for its time");
        await WaitUntil(() => later.Status == DownloadStatus.Completed, "the other download");
        Check(timed.Status == DownloadStatus.Paused && timed.StartAt == At(15, 3), "still waiting");

        queue.Flush();
        var saved = File.ReadAllText(Path.Join(dir, "data", "downloads.json"));
        Check(saved.Contains("\"startAt\": \"2026-12-15T03:00:00\"", StringComparison.Ordinal), saved);
        var again = new DownloadQueue(queue.Settings, clock);
        again.Load();
        Check(again.Find(timed.Id) is { StartAt: { } read, Status: DownloadStatus.Paused } && read == At(15, 3) && read.Kind == DateTimeKind.Unspecified, "read back");
        Check(again.Find(later.Id)!.StartAt is null, "a finished download has none");

        clock.Set(At(15, 2, 59, 59));
        scheduler.Tick();
        Check(timed.Status == DownloadStatus.Paused, "a second early");
        clock.Set(At(15, 3));
        scheduler.Tick();
        Check(timed.StartAt is null, "gone as soon as it starts");
        await WaitUntil(() => timed.Status == DownloadStatus.Completed, "the timed download");
        Check(said.SequenceEqual(["Started timed.bin at its start time."]), string.Join(" / ", said));
        Check(Same(body, timed.TargetPath!), "content differs");

        var early = queue.Add(new AddRequest(server.BaseUrl + "/file?early", FileName: "early.bin", StartAt: At(16, 3)));
        queue.Resume(early); // Resume by hand, before its time
        Check(early.StartAt is null, "Resume forgets the time");
        await WaitUntil(() => early.Status == DownloadStatus.Completed, "the download resumed by hand");

        var running = queue.Add(new AddRequest(server.BaseUrl + "/file?running", FileName: "running.bin"));
        await WaitUntil(() => running.Received > 0, "the first bytes");
        var changes = 0;
        queue.ItemChanged += _ => Interlocked.Increment(ref changes);
        await queue.SetStartAtAsync(running, At(16, 4));
        Check(running.Status == DownloadStatus.Paused && running.StartAt == At(16, 4) && changes > 0, "a running download is paused and waits");
        await queue.SetStartAtAsync(running, null);
        Check(running.Status == DownloadStatus.Paused && running.StartAt is null, "taking the time away leaves it paused");
        await queue.SetStartAtAsync(running, At(16, 4));
        clock.Set(At(18, 9)); // found two days late: the PC was off
        scheduler.Tick();
        await WaitUntil(() => running.Status == DownloadStatus.Completed, "the download found late");
        await queue.SetStartAtAsync(running, At(19, 1));
        Check(running.StartAt is null, "a finished download takes no start time");
        var two = Enumerable.Range(0, 2).Select(i => queue.Add(new AddRequest(server.BaseUrl + $"/file?two{i}", FileName: $"two{i}.bin", StartAt: At(18, 10)))).ToList();
        clock.Set(At(18, 10));
        scheduler.Tick();
        Check(said[^1] == "Started 2 downloads at their start time.", said[^1]);
        await WaitUntil(() => two.All(i => i.Status == DownloadStatus.Completed), "the two");

        var failed = queue.Add(new AddRequest(server.BaseUrl + "/gone", FileName: "gone.bin"));
        await WaitUntil(() => failed.Status == DownloadStatus.Error && !failed.IsRunning, "the failure");
        await queue.SetStartAtAsync(failed, At(19, 1));
        Check(failed.Status == DownloadStatus.Paused && failed.StartAt == At(19, 1), $"a failed download with a start time waits as a paused one: {failed.Status}");
    });
}

static async Task ScheduledLimit()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    var schedule = new ScheduleSettings
    {
        Limits = [new() { From = new(9, 0), To = new(18, 0), BytesPerSecond = 256 * KB }, new() { From = new(22, 0), To = new(23, 0), BytesPerSecond = 0 }],
    };
    await WithScheduler(schedule, At(14, 8, 59, 59), async (queue, scheduler, clock, said, _) =>
    {
        queue.Settings.GlobalSpeedLimit = 2 * MB;
        queue.ApplySettings();
        scheduler.Tick();
        Check(queue.SpeedLimit == 2 * MB && !queue.LimitIsScheduled && said.Count == 0, "before its hours: the overall limit");
        clock.Set(At(14, 9));
        scheduler.Tick();
        Check(queue.SpeedLimit == 256 * KB && queue.LimitIsScheduled, "during its hours: the schedule's");
        Check(said.SequenceEqual(["Scheduled speed limit: 256 KB/s."]), string.Join(" / ", said));

        var item = queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "limited.bin"));
        var watch = Stopwatch.StartNew();
        while (item.Status != DownloadStatus.Completed && watch.Elapsed.TotalSeconds < 20)
        {
            scheduler.Tick(); // as the app does every second: the same limit again must not empty the bucket
            await Task.Delay(50);
        }
        Check(item.Status == DownloadStatus.Completed, item.Error);
        Check(watch.Elapsed.TotalSeconds >= 2.8, $"1 MiB at 256 KiB/s took {watch.Elapsed.TotalSeconds:F2}s");

        queue.ChooseSpeedLimit(0); // "Unlimited" in the menu, during the hours
        scheduler.Tick();
        Check(queue.SpeedLimit == 0 && !queue.LimitIsScheduled && queue.Settings.GlobalSpeedLimit == 0, "a limit chosen by hand holds");
        clock.Set(At(14, 18));
        scheduler.Tick();
        Check(queue.SpeedLimit == 0 && said[^1] == "The scheduled speed limit has ended.", said[^1]);
        clock.Set(At(14, 22));
        scheduler.Tick();
        Check(queue.SpeedLimit == 0 && queue.LimitIsScheduled && said[^1] == "Scheduled: no speed limit now.", said[^1]);
        queue.Settings.GlobalSpeedLimit = MB; // edited in Options during scheduled hours
        queue.ApplySettings();
        Check(queue.SpeedLimit == MB && !queue.LimitIsScheduled, "a limit typed in Options is a choice by hand too");
        clock.Set(At(15, 9));
        scheduler.Tick();
        Check(queue.SpeedLimit == 256 * KB && queue.LimitIsScheduled, "the next day the schedule's limit applies again");
        queue.ApplySettings(); // some other setting was saved
        Check(queue.LimitIsScheduled, "saving other settings leaves the scheduled limit alone");
        Check(said.Count == 4, string.Join(" / ", said));
    });
}

/// <summary>Tick for a moment, as the app's timer does, while downloads run in the background.</summary>
static async Task Ticks(Scheduler scheduler, int ms = 400)
{
    for (var i = 0; i < ms / 20; i++)
    {
        scheduler.Tick();
        await Task.Delay(20);
    }
}

static async Task WhenDoneRules()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 25, Accepts = head => !head.Contains("/gone", StringComparison.Ordinal) };
    using var slow = new RangeServer(RandomNumberGenerator.GetBytes(8 * MB)) { DelayFor = _ => 80 };
    var n = 0;
    DownloadItem Add(DownloadQueue queue, bool start = true, string path = "/file", RangeServer? from = null) =>
        queue.Add(new AddRequest((from ?? server).BaseUrl + $"{path}?w={++n}", FileName: $"w{n}.bin", StartNow: start));
    async Task<List<string>> Scenario(ScheduleSettings schedule, DateTime now, Func<DownloadQueue, Scheduler, ManualClock, List<string>, Task> run)
    {
        var due = new List<string>();
        await WithScheduler(schedule, now, async (queue, scheduler, clock, _, _) =>
        {
            scheduler.ActionDue += (action, why) => { lock (due) due.Add($"{action}: {why}"); };
            await run(queue, scheduler, clock, due);
        });
        return due;
    }
    static bool Ended(DownloadItem d) => d.Status is DownloadStatus.Completed or DownloadStatus.Error && !d.IsRunning;
    static ScheduleSettings Nightly(WhenDone then) => new() { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), WhenDone = then, LastStart = At(13, 1), LastStop = At(13, 7) };

    // Chosen in the menu: due once, when the last download has ended.
    var due = await Scenario(new(), At(14, 12), async (queue, scheduler, _, soFar) =>
    {
        scheduler.Armed = WhenDone.Sleep;
        var (a, b) = (Add(queue), Add(queue));
        Check(scheduler.Status() == "then sleep", scheduler.Status());
        while (!(Ended(a) && Ended(b)))
        {
            scheduler.Tick();
            lock (soFar) Check(soFar.Count == 0 || (a.Status == DownloadStatus.Completed && b.Status == DownloadStatus.Completed), "due while a download was still running");
            await Task.Delay(20);
        }
        await Ticks(scheduler);
        Check(scheduler.Armed == WhenDone.Nothing, "the choice is for one time");
        var c = Add(queue);
        while (!Ended(c)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
    });
    Check(due.SequenceEqual(["Sleep: All downloads have finished."]), "chosen in the menu: " + string.Join(" / ", due));

    // Pausing is not finishing, and neither is deleting.
    due = await Scenario(new(), At(14, 12), async (queue, scheduler, _, soFar) =>
    {
        scheduler.Armed = WhenDone.ShutDown;
        var a = Add(queue, from: slow);
        await WaitUntil(() => a.Received > 0, "the first bytes");
        await a.PauseAsync();
        await Ticks(scheduler);
        lock (soFar) Check(soFar.Count == 0 && scheduler.Armed == WhenDone.ShutDown, "a pause by hand: " + string.Join(" / ", soFar));
        await queue.RemoveAsync(a, deleteFile: false);
        await Ticks(scheduler);
    });
    Check(due.Count == 0, "paused and deleted: " + string.Join(" / ", due));

    // One finishes while another stays paused by hand: nothing is left running, so it is due.
    due = await Scenario(new(), At(14, 12), async (queue, scheduler, _, _) =>
    {
        scheduler.Armed = WhenDone.Hibernate;
        var (kept, done) = (Add(queue, from: slow), Add(queue));
        await WaitUntil(() => kept.Received > 0, "the first bytes");
        await kept.PauseAsync();
        while (!Ended(done)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
    });
    Check(due.SequenceEqual(["Hibernate: All downloads have finished."]), "one paused, one finished: " + string.Join(" / ", due));

    // A download that fails has ended too.
    due = await Scenario(new(), At(14, 12), async (queue, scheduler, _, _) =>
    {
        scheduler.Armed = WhenDone.ExitApp;
        var gone = Add(queue, path: "/gone");
        while (!Ended(gone)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
    });
    Check(due.SequenceEqual(["ExitApp: All downloads have finished."]), "a failure: " + string.Join(" / ", due));

    // Chosen after everything had finished: nothing is due until something finishes again.
    due = await Scenario(new(), At(14, 12), async (queue, scheduler, _, soFar) =>
    {
        var a = Add(queue);
        while (!Ended(a)) await Ticks(scheduler, 100);
        scheduler.Armed = WhenDone.ShutDown;
        await Ticks(scheduler);
    });
    Check(due.Count == 0, "chosen afterwards: " + string.Join(" / ", due));

    // The schedule's own choice applies to runs the schedule started, and to nothing else.
    due = await Scenario(Nightly(WhenDone.Hibernate), At(14, 0, 30), async (queue, scheduler, clock, soFar) =>
    {
        var byHand = Add(queue);
        while (!Ended(byHand)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
        lock (soFar) Check(soFar.Count == 0, "a download started by hand: " + string.Join(" / ", soFar));
        var queued = Add(queue, start: false);
        clock.Set(At(14, 1));
        scheduler.Tick();
        Check(scheduler.Status() == $"Scheduled downloads run until {At(14, 7):t}, then hibernate", scheduler.Status());
        while (!Ended(queued)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
        Check(!scheduler.Running, "the run is over");
        var after = Add(queue);
        while (!Ended(after)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
    });
    Check(due.SequenceEqual(["Hibernate: All downloads have finished."]), "a scheduled run: " + string.Join(" / ", due));

    // The stop time ends a run too: the downloads are paused first, then the action is due.
    due = await Scenario(Nightly(WhenDone.ShutDown), At(14, 1), async (queue, scheduler, clock, soFar) =>
    {
        var big = Add(queue, start: false, from: slow);
        scheduler.Tick();
        await WaitUntil(() => big.Received > 0, "the first bytes");
        clock.Set(At(14, 7));
        scheduler.Tick();
        await WaitUntil(() => { lock (soFar) return soFar.Count > 0; }, "the action after the stop");
        Check(big.Status == DownloadStatus.Paused && !big.IsRunning, "due before the download was paused");
        await Ticks(scheduler);
    });
    Check(due.SequenceEqual(["ShutDown: The scheduled time is over and the downloads are paused."]), "the stop time: " + string.Join(" / ", due));

    // A stop that finds nothing running (everything was paused by hand at 02:00) does nothing.
    due = await Scenario(Nightly(WhenDone.ShutDown), At(14, 1), async (queue, scheduler, clock, _) =>
    {
        var big = Add(queue, start: false, from: slow);
        scheduler.Tick();
        await WaitUntil(() => big.Received > 0, "the first bytes");
        await big.PauseAsync();
        clock.Set(At(14, 7));
        await Ticks(scheduler);
    });
    Check(due.Count == 0, "a stop with nothing to stop: " + string.Join(" / ", due));

    // A scheduled start that found nothing to do is no run: a later download by hand ends without an action.
    due = await Scenario(Nightly(WhenDone.ShutDown), At(14, 1), async (queue, scheduler, _, _) =>
    {
        scheduler.Tick();
        var byHand = Add(queue);
        while (!Ended(byHand)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
    });
    Check(due.Count == 0, "an empty start: " + string.Join(" / ", due));

    // The choice in the menu comes before the schedule's.
    due = await Scenario(Nightly(WhenDone.Hibernate), At(14, 1), async (queue, scheduler, _, _) =>
    {
        var queued = Add(queue, start: false);
        scheduler.Armed = WhenDone.ExitApp;
        scheduler.Tick();
        while (!Ended(queued)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
    });
    Check(due.SequenceEqual(["ExitApp: All downloads have finished."]), "menu before schedule: " + string.Join(" / ", due));
}

static async Task SchedulerRunSurvivesRestart()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 20 };
    var n = 0;
    DownloadItem Add(DownloadQueue queue) => queue.Add(new AddRequest(server.BaseUrl + $"/file?r={++n}", FileName: $"r{n}.bin", StartNow: false));
    static bool Ended(DownloadItem d) => d.Status is DownloadStatus.Completed or DownloadStatus.Error && !d.IsRunning;
    // As settings.json has it after Windows restarted in the middle of a night's run.
    ScheduleSettings CutShort(bool stop = true) => new() { StartEnabled = true, StartTime = new(1, 0), StopEnabled = stop, StopTime = new(7, 0), LastStart = At(14, 1), LastStop = At(13, 7), RunOpen = true, WhenDone = WhenDone.Hibernate };

    // The flag follows the run: set when the schedule starts one, gone when its last download has ended.
    var fresh = CutShort();
    (fresh.LastStart, fresh.RunOpen) = (At(13, 1), false);
    await WithScheduler(fresh, At(14, 1), async (queue, scheduler, _, _, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(scheduler.Running && fresh.RunOpen, "a run is noted in the settings");
        while (!Ended(item)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
        Check(!scheduler.Running && !fresh.RunOpen, "and the note is gone when it is over");
    });

    // The app is back at 03:00, inside the window: what the restart paused goes on, and the run is the schedule's again.
    await WithScheduler(CutShort(), At(14, 3), async (queue, scheduler, _, said, _) =>
    {
        var due = new List<WhenDone>();
        scheduler.ActionDue += (action, _) => { lock (due) due.Add(action); };
        var item = Add(queue); // as the list loads an interrupted download: paused
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused && scheduler.Running, "not continued");
        Check(said.SequenceEqual([$"The scheduled downloads continue, until {At(14, 7):t}."]), string.Join(" / ", said));
        while (!Ended(item)) await Ticks(scheduler, 100);
        await Ticks(scheduler);
        lock (due) Check(due.SequenceEqual([WhenDone.Hibernate]), "the action after the run was lost with the restart");
    });
    // Back after the window: nothing continues, and the note is cleared.
    var late = CutShort();
    await WithScheduler(late, At(14, 8), (queue, scheduler, _, said, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status == DownloadStatus.Paused && !scheduler.Running && !late.RunOpen && said.Count == 0, "continued after its time: " + string.Join(" / ", said));
        return Task.CompletedTask;
    });
    // No stop time: within a day of its start.
    await WithScheduler(CutShort(stop: false), At(14, 20), (queue, scheduler, _, said, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status != DownloadStatus.Paused && said.SequenceEqual(["The scheduled downloads continue."]), string.Join(" / ", said));
        return Task.CompletedTask;
    });
    var stale = CutShort(stop: false);
    stale.LastStart = At(12, 1);
    stale.LateStartMinutes = 1;
    await WithScheduler(stale, At(14, 0, 30), (queue, scheduler, _, _, _) =>
    {
        var item = Add(queue);
        scheduler.Tick();
        Check(item.Status == DownloadStatus.Paused && !stale.RunOpen, "a run from two days ago was continued");
        return Task.CompletedTask;
    });
    // Exit ends a run: the next start of the app continues nothing.
    var exited = CutShort();
    (exited.LastStart, exited.RunOpen) = (At(13, 1), false);
    await WithScheduler(exited, At(14, 1), (queue, _, clock, _, _) =>
    {
        var saves = 0;
        using var scheduler = new Scheduler(queue, () => saves++);
        Add(queue);
        scheduler.Tick();
        Check(exited.RunOpen && saves == 1, "the run");
        scheduler.EndRun();
        Check(!exited.RunOpen && !scheduler.Running && saves == 2, "Exit must end the run, and save that");
        scheduler.EndRun();
        Check(saves == 2, "nothing to save twice");
        return Task.CompletedTask;
    });
}

static Task PowerActionRules()
{
    Check(PowerActions.Decide(WhenDone.ShutDown, true, true, 0, false, 100) is { Action: WhenDone.ShutDown, Refused: null, Note: null }, "alone, on mains power");
    foreach (var action in new[] { WhenDone.Sleep, WhenDone.Hibernate, WhenDone.ShutDown })
        Check(PowerActions.Decide(action, true, true, 1, false, 100) is { Action: WhenDone.Nothing, Refused: { } why } && why.StartsWith("Someone else is signed in to this PC", StringComparison.Ordinal), $"{action} with someone else signed in");
    Check(PowerActions.Decide(WhenDone.ExitApp, false, false, 3, true, 1) is { Action: WhenDone.ExitApp, Refused: null }, "exiting the app concerns nobody else");
    Check(PowerActions.Decide(WhenDone.Sleep, false, true, 0, false, 100) is { Action: WhenDone.Nothing, Refused: { } noSleep } && noSleep.StartsWith("This PC has no sleep that a program can start", StringComparison.Ordinal), "a PC with Modern Standby");
    Check(PowerActions.Decide(WhenDone.Hibernate, true, false, 0, false, 100) is { Action: WhenDone.Nothing, Refused: "Hibernate is turned off on this PC." }, "no hibernate");
    Check(PowerActions.Decide(WhenDone.Sleep, true, true, 0, true, 19) is { Action: WhenDone.Hibernate, Refused: null, Note: "The battery is at 19%, so the PC hibernates instead of sleeping." }, "sleep on a low battery");
    Check(PowerActions.Decide(WhenDone.Sleep, true, true, 0, true, PowerActions.LowBattery).Action == WhenDone.Sleep, "at the threshold");
    Check(PowerActions.Decide(WhenDone.Sleep, true, true, 0, false, 5).Action == WhenDone.Sleep, "low, but charging");
    Check(PowerActions.Decide(WhenDone.Sleep, true, false, 0, true, 5) is { Action: WhenDone.Sleep, Note: null }, "no hibernate to fall back on");
    Check(PowerActions.Decide(WhenDone.ShutDown, true, true, 0, true, 3) is { Action: WhenDone.ShutDown, Note: null }, "shutting down on battery");
    Check(PowerActions.Decide(WhenDone.Hibernate, false, true, 0, true, 3).Action == WhenDone.Hibernate, "hibernating on battery");

    // The real questions only ask, and answer on any PC.
    var (sleep, hibernate) = PowerActions.Can();
    var others = PowerActions.OtherUsers();
    var (onBattery, percent) = PowerActions.Battery();
    Check(others >= 0 && percent is >= 0 and <= 100, $"sleep {sleep}, hibernate {hibernate}, others {others}, battery {onBattery} {percent}%");
    if (Environment.GetEnvironmentVariable("DSM_TEST_SHOW") == "1") Console.WriteLine($"      this PC: sleep {sleep}, hibernate {hibernate}, others signed in {others}, on battery {onBattery}, {percent}%");

    var (can, users, battery) = (PowerActions.CanOverride, PowerActions.OtherUsersOverride, PowerActions.BatteryOverride);
    try
    {
        PowerActions.CanOverride = () => (true, true);
        PowerActions.OtherUsersOverride = () => 0;
        PowerActions.BatteryOverride = () => (true, 10);
        Check(PowerActions.Check(WhenDone.Sleep).Action == WhenDone.Hibernate, "Check asks all three");
        PowerActions.OtherUsersOverride = () => 2;
        Check(PowerActions.Check(WhenDone.ShutDown).Refused is not null && PowerActions.Check(WhenDone.ExitApp).Refused is null, "Check with others signed in");
    }
    finally
    {
        (PowerActions.CanOverride, PowerActions.OtherUsersOverride, PowerActions.BatteryOverride) = (can, users, battery);
    }
    return Task.CompletedTask;
}

static async Task SchedulerWakes()
{
    var apply = WakeTimer.Apply;
    var calls = new List<DateTime?>();
    WakeTimer.Apply = at => { calls.Add(at); return true; };
    WakeTimer.Reset();
    try
    {
        // 30 seconds before the next start, in UTC, and only with the box ticked.
        var zone = TimeZoneInfo.FindSystemTimeZoneById("Central European Standard Time"); // in summer two hours ahead of UTC
        var schedule = new ScheduleSettings { StartEnabled = true, StartTime = new(1, 0), LastStart = new DateTime(2027, 6, 1, 1, 0, 0) };
        await WithScheduler(schedule, new DateTime(2027, 6, 1, 22, 0, 0), async (queue, scheduler, clock, _, _) =>
        {
            scheduler.Tick();
            Check(scheduler.WakeAtUtc is null && calls.Count == 0, "not asked for");
            schedule.Wake = true;
            scheduler.Tick();
            Check(scheduler.WakeAtUtc == new DateTime(2027, 6, 1, 22, 59, 30) && calls.Count == 1, $"woken at {scheduler.WakeAtUtc:u}");
            scheduler.Tick();
            Check(calls.Count == 1, "asked once");
            var timed = queue.Add(new AddRequest("http://127.0.0.1:9/never", FileName: "timed.bin", StartAt: new DateTime(2027, 6, 1, 23, 30, 0)));
            scheduler.Tick();
            Check(scheduler.WakeAtUtc == new DateTime(2027, 6, 1, 21, 29, 30), $"a download's own time comes first: {scheduler.WakeAtUtc:u}");
            await queue.SetStartAtAsync(timed, null);
            clock.Set(new DateTime(2027, 6, 2, 1, 0, 0));
            scheduler.Tick();
            Check(scheduler.WakeAtUtc == new DateTime(2027, 6, 2, 22, 59, 30), $"after a start, the next one: {scheduler.WakeAtUtc:u}");
            schedule.StartEnabled = false;
            scheduler.Tick();
            Check(scheduler.WakeAtUtc is null && calls[^1] is null, "nothing scheduled, nothing armed");
            schedule.StartEnabled = true;
            scheduler.Tick();
            Check(WakeTimer.Armed is not null, "armed again");
            scheduler.Dispose();
            Check(WakeTimer.Armed is null && calls[^1] is null, "an app that exits takes its wake timer back");
        }, zone);
    }
    finally
    {
        WakeTimer.Apply = apply;
        WakeTimer.Reset();
    }
}

static Task CountdownRules() => OnUi((shell, _, _) =>
{
    var said = new List<string>();
    var heard = Announcer.Heard;
    Announcer.Heard = (text, _) => said.Add(text);
    try
    {
        var clock = new ManualClock(At(14, 3));
        CountdownForm New(WhenDone action = WhenDone.ShutDown, string? note = null)
        {
            var form = new CountdownForm(shell, action, "All downloads have finished.", note, 60, clock);
            ShowOffScreen(form); // Shown isn't raised this way: no sound, and nothing comes to the front
            return form;
        }

        var form = New();
        Check(form.Text == "Shutting down in 60 seconds" && Only<Label>(form).Text == "All downloads have finished.", form.Text);
        Check(AllControls(form).OfType<Label>().Any(l => l.Text == "This PC shuts down in 60 seconds."), "the line with the time");
        Check(AllControls(form).OfType<Label>().Any(l => l.Text == "Programs with unsaved work will ask before Windows closes them."), "what happens to unsaved work");
        var cancel = AllControls(form).OfType<Button>().Single(b => b.Text == "Cancel");
        Check(ReferenceEquals(form.AcceptButton, cancel) && ReferenceEquals(form.CancelButton, cancel) && form.ActiveControl == cancel, "Enter, Esc and the first focus must all be Cancel");
        clock.Advance(TimeSpan.FromSeconds(20.2));
        form.Step();
        Check(form.Text == "Shutting down in 40 seconds" && !form.IsDisposed && said.Count == 0, form.Text);
        clock.Advance(TimeSpan.FromSeconds(30));
        form.Step();
        form.Step();
        Check(form.Text == "Shutting down in 10 seconds" && said.SequenceEqual(["10 seconds. Press Escape to cancel."]), $"{form.Text}: {string.Join(" / ", said)}");
        clock.Advance(TimeSpan.FromSeconds(9));
        form.Step();
        Check(form.Text == "Shutting down in 1 second" && said.Count == 1, form.Text);
        clock.Advance(TimeSpan.FromSeconds(1));
        form.Step();
        Check(form.IsDisposed && form.Confirmed, "the time ran out");

        form = New(WhenDone.Hibernate, "The battery is at 12%, so the PC hibernates instead of sleeping.");
        Check(form.Text == "Hibernating in 60 seconds" && AllControls(form).OfType<Label>().Any(l => l.Text.StartsWith("The battery is at 12%", StringComparison.Ordinal)), form.Text);
        var ended = new List<bool>();
        form.Ended += ended.Add;
        AllControls(form).OfType<Button>().Single(b => b.Text == "Cancel").PerformClick();
        Check(form.IsDisposed && !form.Confirmed && ended.SequenceEqual([false]), "cancelled");

        form = New(WhenDone.ExitApp);
        Check(form.Text == "Exiting in 60 seconds", form.Text);
        AllControls(form).OfType<Button>().Single(b => b.Text == "E&xit now").PerformClick();
        Check(form.IsDisposed && form.Confirmed, "now");

        form = New();
        form.Close(); // the X in the corner
        Check(!form.Confirmed, "closing the window must cancel");

        // The PC fell asleep by itself during the minute and is woken hours later: it stays on.
        form = New();
        clock.Advance(TimeSpan.FromHours(6));
        form.Step();
        Check(form.IsDisposed && !form.Confirmed, "a countdown that was slept through shut the PC down");
        // A tick that comes a little late still counts.
        form = New(WhenDone.Sleep);
        clock.Advance(TimeSpan.FromSeconds(63));
        form.Step();
        Check(form.IsDisposed && form.Confirmed, "three seconds late");
    }
    finally
    {
        Announcer.Heard = heard;
    }
    return Task.CompletedTask;
}, SampleList());

static async Task WhenDoneFlow()
{
    using var server = new RangeServer(RandomNumberGenerator.GetBytes(MB)) { DelayFor = _ => 10 };
    await OnUi(async (shell, queue, _) =>
    {
        var (apply, users, can, battery, seconds, noticed, heard) = (PowerActions.Apply, PowerActions.OtherUsersOverride, PowerActions.CanOverride, PowerActions.BatteryOverride, Shell.CountdownSeconds, Shell.Noticed, Announcer.Heard);
        var done = new List<WhenDone>();
        var notices = new List<string>();
        var said = new List<string>();
        PowerActions.Apply = action => { lock (done) done.Add(action); return true; };
        PowerActions.CanOverride = () => (true, true);
        PowerActions.BatteryOverride = () => (false, 100);
        Shell.Noticed = (title, text) => notices.Add($"{title}: {text}");
        Announcer.Heard = (text, _) => said.Add(text);
        var n = 0;
        async Task Download()
        {
            var item = queue.Add(new AddRequest(server.BaseUrl + $"/file?f={++n}", FileName: $"flow{n}.bin"));
            await WaitUntil(() => item.Status == DownloadStatus.Completed, "the download", seconds: 20);
        }
        try
        {
            // Someone else is signed in: no countdown, nothing done, and it is said why.
            PowerActions.OtherUsersOverride = () => 1;
            shell.Scheduler.Armed = WhenDone.Hibernate;
            await Download();
            await WaitUntil(() => notices.Any(t => t.StartsWith("Schedule: All downloads have finished. Someone else is signed in", StringComparison.Ordinal)), "the refusal", seconds: 5);
            Check(shell.Countdown is null && done.Count == 0, "counted down with someone else signed in");

            // Alone: the countdown, and at its end the action.
            PowerActions.OtherUsersOverride = () => 0;
            Shell.CountdownSeconds = 1;
            shell.Scheduler.Armed = WhenDone.Hibernate;
            await Download();
            await WaitUntil(() => { lock (done) return done.Count > 0; }, "the action", seconds: 8);
            Check(done.SequenceEqual([WhenDone.Hibernate]) && shell.Countdown is null && !shell.IsExiting, string.Join(", ", done));
            Check(shell.Scheduler.Armed == WhenDone.Nothing, "the choice is for one time");
            Check(File.Exists(Path.Join(AppPaths.DataDir, "downloads.json")), "the list was not saved before the action");

            // Cancelled: nothing happens, and that is said.
            Shell.CountdownSeconds = 60;
            shell.Scheduler.Armed = WhenDone.Sleep;
            await Download();
            await WaitUntil(() => shell.Countdown is not null, "the countdown", seconds: 5);
            var countdown = shell.Countdown!;
            Check(countdown.Text.StartsWith("Going to sleep in ", StringComparison.Ordinal), countdown.Text);
            ShowOffScreen(countdown);
            AllControls(countdown).OfType<Button>().Single(b => b.Text == "Cancel").PerformClick();
            await Task.Delay(300);
            Check(done.Count == 1 && shell.Countdown is null && said.Contains("Cancelled. The PC stays on."), string.Join(" / ", said));

            // Sleep on a low battery becomes hibernate, and the countdown says so.
            PowerActions.BatteryOverride = () => (true, 8);
            Shell.CountdownSeconds = 1;
            shell.Scheduler.Armed = WhenDone.Sleep;
            await Download();
            await WaitUntil(() => { lock (done) return done.Count > 1; }, "the second action", seconds: 8);
            Check(done[1] == WhenDone.Hibernate, done[1].ToString());
        }
        finally
        {
            (PowerActions.Apply, PowerActions.OtherUsersOverride, PowerActions.CanOverride, PowerActions.BatteryOverride, Shell.CountdownSeconds, Shell.Noticed, Announcer.Heard) = (apply, users, can, battery, seconds, noticed, heard);
        }
    });
}

static Task TimeBoxReads()
{
    static string? Read(string text) => TimeBox.Parse(text)?.ToString("HH:mm", CultureInfo.InvariantCulture);
    var culture = CultureInfo.CurrentCulture;
    try
    {
        foreach (var name in new[] { "en-US", "en-GB", "de-DE", "en-IN", "fr-FR", "ja-JP" })
        {
            CultureInfo.CurrentCulture = new CultureInfo(name);
            foreach (var (typed, means) in new[]
            {
                ("01:00", "01:00"), ("1:00", "01:00"), ("23:59", "23:59"), ("7", "07:00"), ("07", "07:00"), ("730", "07:30"), ("0730", "07:30"),
                ("13.30", "13:30"), (" 9:05 ", "09:05"), ("1:30 pm", "13:30"), ("1:30 PM", "13:30"), ("12:00 am", "00:00"), ("0", "00:00"),
            })
                Check(Read(typed) == means, $"{name}: \"{typed}\" was read as {Read(typed) ?? "nothing"}");
            foreach (var typed in new[] { "", "  ", "24:00", "25", "7:60", "760", "12345", "noon", "1:2:3:4", "-1" })
                Check(Read(typed) is null, $"{name}: \"{typed}\" was read as {Read(typed)}");
            // What the field shows is read back as the same time.
            foreach (var time in new[] { new TimeOnly(0, 0), new TimeOnly(1, 0), new TimeOnly(12, 0), new TimeOnly(13, 45), new TimeOnly(23, 59) })
                Check(TimeBox.Parse(TimeBox.Show(time)) == time, $"{name}: {time:HH:mm} is shown as \"{TimeBox.Show(time)}\" and read back as {Read(TimeBox.Show(time))}");
        }
    }
    finally
    {
        CultureInfo.CurrentCulture = culture;
    }
    return Task.CompletedTask;
}

static Task DaysPickerValues() => OnUi((_, _, _) =>
{
    var culture = CultureInfo.CurrentCulture;
    try
    {
        CultureInfo.CurrentCulture = new CultureInfo("en-US"); // a week that begins on Sunday
        var days = new DaysPicker(once: true);
        Check(days.Value == Days.All && (string)days.Choice.SelectedItem! == "Every day" && !days.List.Visible, "every day by default");
        Check(days.Choice.Items.Cast<string>().SequenceEqual(["Every day", "Monday to Friday", "Saturday and Sunday", "Chosen days", "Only once (the next time)"]), "the choices");
        days.Value = Days.Weekend;
        Check(days.Choice.SelectedIndex == 2 && days.Value == Days.Weekend, "a usual set is chosen from the list");
        days.Value = Days.Monday | Days.Sunday;
        Check(days.Choice.SelectedIndex == 3 && days.List.Visible && days.Value == (Days.Monday | Days.Sunday), "other days are ticked one by one");
        Check((string)days.List.Items[0] == CultureInfo.CurrentCulture.DateTimeFormat.GetAbbreviatedDayName(DayOfWeek.Sunday) && days.List.GetItemChecked(0) && days.List.GetItemChecked(1), "in the order of the user's week");
        for (var i = 0; i < 7; i++) days.List.SetItemChecked(i, false);
        Check(days.Value == Days.None, "none ticked");
        days.Once = true;
        Check(days.Once && days.Value == Days.All && !days.List.Visible, "once");
        Check(!new DaysPicker().Choice.Items.Contains("Only once (the next time)"), "once is only offered when asked for");
    }
    finally
    {
        CultureInfo.CurrentCulture = culture;
    }
    return Task.CompletedTask;
});

static Task SchedulerPage() => OnUi((shell, queue, _) =>
{
    var (can, said, heard) = (PowerActions.CanOverride, new List<string>(), Announcer.Heard);
    PowerActions.CanOverride = () => (false, true); // a PC with Modern Standby: no sleep a program can start
    Announcer.Heard = (text, _) => said.Add(text);
    try
    {
        var settings = shell.Settings;
        settings.Schedule.LastStart = At(13, 1);
        var options = new OptionsForm(shell, OptionsTab.Scheduler);
        ShowOffScreen(options);
        var page = AllControls(options).Single(c => c.AccessibleRole == AccessibleRole.PropertyPage && c.Visible);
        Check(page.AccessibleName == "Scheduler", page.AccessibleName);
        CheckBox Box(string text) => AllControls(page).OfType<CheckBox>().Single(c => c.Text.Replace("&", "") == text);
        var times = AllControls(page).OfType<TimeBox>().ToList();
        var (start, stop) = (Box("Start downloads at"), Box("Pause all downloads at"));
        var combos = AllControls(page).OfType<ComboBox>().ToList();
        var (days, whenDone) = (combos.Single(c => c.AccessibleName == "Days"), combos.Single(c => c.AccessibleName != "Days"));
        var note = AllControls(page).OfType<Label>().First(l => l.Text.StartsWith("Nothing is scheduled", StringComparison.Ordinal));
        void Ok() => AllControls(options).OfType<Button>().Single(b => b.Text == "OK").PerformClick();

        Check(!start.Checked && !stop.Checked && !times[0].Enabled && !times[1].Enabled && !days.Enabled && !whenDone.Enabled, "nothing scheduled: the fields are greyed");
        Check(times[0].Text == TimeBox.Show(new(1, 0)) && times[1].Text == TimeBox.Show(new(7, 0)), "the times that are suggested");
        var choices = whenDone.Items.Cast<string>().ToList();
        Check(choices.SequenceEqual(["Do nothing", "Exit Download Speed Manager", "Hibernate the PC", "Shut down the PC"]), "what this PC can do: " + string.Join(", ", choices));

        start.Checked = true;
        Check(times[0].Enabled && days.Enabled && whenDone.Enabled && note.Text.StartsWith("Next start: ", StringComparison.Ordinal) && note.Text.Contains("isn't set to start with Windows", StringComparison.Ordinal), note.Text);
        times[0].Text = "nonsense";
        Check(note.Text == "Type the time to start at, for example 01:00." && note.ForeColor == Theme.DangerText, note.Text);
        Ok();
        Check(options.DialogResult != DialogResult.OK && !settings.Schedule.StartEnabled, "saved with a time that can't be read");
        Check(said.SequenceEqual(["Type the time to start at, for example 01:00."]) && times[0].AccessibleDescription == said[0], string.Join(" / ", said));

        times[0].Text = "2330";
        stop.Checked = true;
        times[1].Text = "6.15";
        days.SelectedIndex = 1; // Monday to Friday
        whenDone.SelectedIndex = 2;
        Box("Wake the PC from sleep for a start").Checked = true;
        Check(AllControls(page).OfType<Label>().Any(l => l.Text.EndsWith("it goes back to sleep after two minutes.", StringComparison.Ordinal)), "woken without keep-awake: no hint");
        Check(note.Text.Contains($"Everything still running is paused at {TimeBox.Show(new(6, 15))}.", StringComparison.Ordinal), note.Text);
        Ok();
        var s = settings.Schedule;
        Check(options.DialogResult == DialogResult.OK, "not saved");
        Check(s is { StartEnabled: true, StopEnabled: true, Days: Days.Weekdays, OnceOn: null, WhenDone: WhenDone.Hibernate, Wake: true } && s.StartTime == new TimeOnly(23, 30) && s.StopTime == new TimeOnly(6, 15),
            $"{s.StartEnabled} {s.StartTime} {s.StopEnabled} {s.StopTime} {s.Days} {s.WhenDone} {s.Wake}");
        Check(s.LastStart == At(13, 1), "Options must leave what the scheduler keeps alone");

        // Opened again it shows what was saved. "Only once" becomes the next day that time comes.
        options = new OptionsForm(shell, OptionsTab.Scheduler);
        ShowOffScreen(options);
        page = AllControls(options).Single(c => c.AccessibleRole == AccessibleRole.PropertyPage && c.Visible);
        times = AllControls(page).OfType<TimeBox>().ToList();
        days = AllControls(page).OfType<ComboBox>().Single(c => c.AccessibleName == "Days");
        Check(times[0].Text == TimeBox.Show(new(23, 30)) && times[1].Text == TimeBox.Show(new(6, 15)) && days.SelectedIndex == 1, "read back into the page");
        days.SelectedIndex = days.Items.Count - 1;
        Check((string)days.SelectedItem! == "Only once (the next time)", (string)days.SelectedItem!);
        Ok();
        var expected = DateOnly.FromDateTime(Schedule.NextTime(new(23, 30), queue.Now));
        Check(settings.Schedule.OnceOn == expected && settings.Schedule.Days == Days.Weekdays, $"once on {settings.Schedule.OnceOn}, expected {expected}; days {settings.Schedule.Days}");

        // Chosen days: the seven boxes appear, and none ticked is refused.
        options = new OptionsForm(shell, OptionsTab.Scheduler);
        ShowOffScreen(options);
        page = AllControls(options).Single(c => c.AccessibleRole == AccessibleRole.PropertyPage && c.Visible);
        days = AllControls(page).OfType<ComboBox>().Single(c => c.AccessibleName == "Days");
        var seven = AllControls(page).OfType<CheckedListBox>().Single();
        Check(!seven.Visible, "the seven boxes show without being asked for");
        days.SelectedIndex = 3;
        Check(seven.Visible && seven.Items.Count == 7 && seven.AccessibilityObject.Name == "Chosen days", $"'{seven.AccessibilityObject.Name}'");
        for (var i = 0; i < 7; i++) seven.SetItemChecked(i, false);
        said.Clear();
        Ok();
        Check(options.DialogResult != DialogResult.OK && said.SequenceEqual(["Choose at least one day."]), string.Join(" / ", said));
        seven.SetItemChecked(0, true);
        seven.SetItemChecked(2, true);
        Ok();
        var first = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        var two = (Days)(1 << (int)first) | (Days)(1 << (((int)first + 2) % 7));
        Check(options.DialogResult == DialogResult.OK && settings.Schedule.Days == two && settings.Schedule.OnceOn is null, $"{settings.Schedule.Days}");
    }
    finally
    {
        (PowerActions.CanOverride, Announcer.Heard) = (can, heard);
    }
    return Task.CompletedTask;
}, SampleList());

static Task LimitsInOptions() => OnUi((shell, _, _) =>
{
    var (said, heard) = (new List<string>(), Announcer.Heard);
    Announcer.Heard = (text, _) => said.Add(text);
    try
    {
        // The list is a copy until OK.
        var settings = shell.Settings;
        settings.Schedule.Limits = [new() { Days = Days.Weekdays, From = new(9, 0), To = new(18, 0), BytesPerSecond = MB }, new() { From = new(22, 0), To = new(2, 0) }];
        var options = new OptionsForm(shell, OptionsTab.Connection);
        ShowOffScreen(options);
        var list = AllControls(options).OfType<ListView>().Single(l => l.AccessibleName == "Limits by time of day");
        var rows = list.Items.Cast<ListViewItem>().Select(r => string.Join(" | ", r.SubItems.Cast<ListViewItem.ListViewSubItem>().Select(c => c.Text))).ToList();
        Check(rows.SequenceEqual([$"Monday to Friday | {TimeBox.Show(new(9, 0))} | {TimeBox.Show(new(18, 0))} | 1 MB/s", $"Every day | {TimeBox.Show(new(22, 0))} | {TimeBox.Show(new(2, 0))} | No limit"]), string.Join(" / ", rows));
        var remove = AllControls(options).OfType<Button>().Single(b => b.Text == "&Remove");
        list.Items[0].Selected = true;
        Check(remove.Enabled, "Remove with a row selected");
        remove.PerformClick();
        Check(list.Items.Count == 1 && settings.Schedule.Limits.Count == 2 && said.SequenceEqual(["Speed limit removed"]), "removed from the settings before OK");
        options.Close(); // Cancel
        Check(settings.Schedule.Limits.Count == 2, "Cancel changed the limits");

        // OK saves the list as it is in the window.
        options = new OptionsForm(shell, OptionsTab.Connection);
        ShowOffScreen(options);
        list = AllControls(options).OfType<ListView>().Single(l => l.AccessibleName == "Limits by time of day");
        list.Items[1].Selected = true;
        AllControls(options).OfType<Button>().Single(b => b.Text == "&Remove").PerformClick();
        AllControls(options).OfType<Button>().Single(b => b.Text == "OK").PerformClick();
        Check(settings.Schedule.Limits is [{ Days: Days.Weekdays, BytesPerSecond: MB }], "saved on OK");

        // A limit that can't be read is not added: the dialog says what is missing.
        var form = new LimitRuleForm(shell, null);
        ShowOffScreen(form);
        var times = AllControls(form).OfType<TimeBox>().ToList();
        Check(times[0].Text == TimeBox.Show(new(9, 0)) && times[1].Text == TimeBox.Show(new(18, 0)), "the hours suggested");
        times[0].Text = "soon";
        said.Clear();
        AllControls(form).OfType<Button>().Single(b => b.Text == "OK").PerformClick();
        Check(form.Result is null && !form.IsDisposed && said.SequenceEqual(["Type the time the limit begins, for example 09:00."]) && times[0].AccessibleDescription == said[0], string.Join(" / ", said));
        times[0].Text = "2200";
        times[1].Text = "6";
        AllControls(form).OfType<NumericUpDown>().Single().Value = 512;
        AllControls(form).OfType<Button>().Single(b => b.Text == "OK").PerformClick();
        Check(form.Result is { Days: Days.All, BytesPerSecond: 512 * KB } rule && rule.From == new TimeOnly(22, 0) && rule.To == new TimeOnly(6, 0), "the limit as typed");
    }
    finally
    {
        Announcer.Heard = heard;
    }
    return Task.CompletedTask;
}, SampleList());

static Task StartAtShown()
{
    var records = SampleList();
    var at = DateTime.Today.AddDays(1).AddHours(3);
    records[1].StartAt = at; // holiday.mp4, paused: starts tomorrow at 03:00
    return OnUi(async (shell, queue, _) =>
    {
        var main = shell.MainWindow;
        ShowOffScreen(main);
        await Task.Delay(700); // the window refreshes from a 500 ms timer
        var list = AllControls(main).OfType<ListView>().Single(l => l.AccessibleName == "Downloads");
        var row = list.Items.Cast<ListViewItem>().Single(r => r.Text == "holiday.mp4");
        Check(row.SubItems[5].Text == $"Starts tomorrow {at:t}", row.SubItems[5].Text);
        var holiday = queue.Find("a2")!;
        Check(Format.Status(holiday) == $"Starts tomorrow {at:t}" && Format.Status(queue.Find("a1")!) == "Complete", Format.Status(holiday));
        var progress = new ProgressForm(shell, holiday);
        ShowOffScreen(progress);
        Check(progress.Text == $"Starts tomorrow {at:t} – 45.0% holiday.mp4", progress.Text);
        progress.Close();
        var properties = new PropertiesForm(shell, holiday);
        ShowOffScreen(properties);
        Check(AllControls(properties).OfType<TextBox>().Any(f => f.Text == $"{at:f}"), "Properties shows when it starts");
        properties.Close();

        // Start at shows the time that is set, the day it means, and takes it away with No start time.
        var form = new StartAtForm(shell, [holiday]);
        ShowOffScreen(form);
        var time = Only<TimeBox>(form);
        var next = Schedule.NextTime(new(3, 0), queue.Now);
        var day = next.Date == queue.Now.Date ? "today" : $"tomorrow, {next:M}";
        Check(time.Value == new TimeOnly(3, 0) && time.AccessibleDescription == day && AllControls(form).OfType<Label>().Any(l => l.Text == day), $"'{time.Text}', '{time.AccessibleDescription}'");
        Check(AllControls(form).OfType<Button>().Single(b => b.Text == "&No start time").Enabled, "No start time with a time set");
        time.Text = "later";
        Check(time.AccessibleDescription == "Type a time, for example 01:00.", time.AccessibleDescription);
        AllControls(form).OfType<Button>().Single(b => b.Text == "OK").PerformClick();
        Check(!form.IsDisposed && form.DialogResult != DialogResult.OK, "OK with a time that can't be read");
        time.Text = "0130";
        AllControls(form).OfType<Button>().Single(b => b.Text == "OK").PerformClick();
        Check(form.DialogResult == DialogResult.OK && form.Result == Schedule.NextTime(new(1, 30), queue.Now), $"{form.Result}");
        form = new StartAtForm(shell, [holiday]);
        ShowOffScreen(form);
        AllControls(form).OfType<Button>().Single(b => b.Text == "&No start time").PerformClick();
        Check(form.DialogResult == DialogResult.OK && form.Result is null, "no start time");
        form = new StartAtForm(shell, [queue.Find("a3")!]);
        ShowOffScreen(form);
        Check(!AllControls(form).OfType<Button>().Single(b => b.Text == "&No start time").Enabled && Only<TimeBox>(form).Value == new TimeOnly(1, 0), "a download without a time: 01:00 is suggested");
        form.Close();
    }, records);
}

static Task NewDownloadStartAt() => OnUi((shell, queue, _) =>
{
    var (said, heard) = (new List<string>(), Announcer.Heard);
    Announcer.Heard = (text, _) => said.Add(text);
    try
    {
        AddDownloadForm Open()
        {
            var form = new AddDownloadForm(shell.Settings, new AddRequest("http://127.0.0.1:9/files/tool.exe"), shell.AppIcon, shell);
            ShowOffScreen(form);
            return form;
        }
        Button Green(Form form) => AllControls(form).OfType<Button>().Single(b => b.Text is "&Start download" or "S&chedule download");

        var form = Open();
        var box = AllControls(form).OfType<CheckBox>().Single(c => c.Text == "Start &at");
        var time = Only<TimeBox>(form);
        Check(!box.Checked && !time.Enabled && Green(form).Text == "&Start download", "not scheduled until asked");
        box.Checked = true;
        Check(time.Enabled && Green(form).Text == "S&chedule download" && !string.IsNullOrEmpty(time.AccessibleDescription), Green(form).Text);
        time.Text = "whenever";
        Green(form).PerformClick();
        Check(form.Result is null && said.SequenceEqual(["Type a time, for example 01:00."]), string.Join(" / ", said));
        time.Text = "0215";
        var next = Schedule.NextTime(new(2, 15), queue.Now);
        Check(time.AccessibleDescription == (next.Date == queue.Now.Date ? "today" : $"tomorrow, {next:M}"), time.AccessibleDescription);
        Green(form).PerformClick();
        Check(form.Result is { StartNow: true } request && request.StartAt == next, $"{form.Result?.StartAt}");

        // Download later leaves the row alone: the download waits for Resume or a scheduled start.
        form = Open();
        AllControls(form).OfType<CheckBox>().Single(c => c.Text == "Start &at").Checked = true;
        AllControls(form).OfType<Button>().Single(b => b.Text == "Download &later").PerformClick();
        Check(form.Result is { StartNow: false, StartAt: null }, $"{form.Result}");
    }
    finally
    {
        Announcer.Heard = heard;
    }
    return Task.CompletedTask;
}, SampleList());

static Task ScheduleShown() => OnUi(async (shell, queue, _) =>
{
    var (said, heard) = (new List<string>(), Announcer.Heard);
    Announcer.Heard = (text, _) => said.Add(text);
    try
    {
        var main = shell.MainWindow;
        ShowOffScreen(main);
        var strip = Only<StatusStrip>(main);
        string Bar() => string.Join(" | ", strip.Items.Cast<ToolStripItem>().Where(i => i is ToolStripStatusLabel && i.Visible && !string.IsNullOrEmpty(i.Text)).Select(i => i.Text));
        await Task.Delay(700); // the window refreshes from a 500 ms timer
        Check(!Bar().Contains("start", StringComparison.OrdinalIgnoreCase) && Bar().EndsWith("No speed limit", StringComparison.Ordinal), Bar());

        // A schedule and a limit of the hour show in the status bar.
        var s = shell.Settings.Schedule;
        (s.StartEnabled, s.StartTime) = (true, TimeOnly.FromDateTime(DateTime.Now.AddHours(2)));
        var from = TimeOnly.FromDateTime(DateTime.Now.AddHours(-1));
        s.Limits = [new() { From = from, To = from.AddHours(3), BytesPerSecond = 512 * KB }];
        shell.Scheduler.Tick();
        await Task.Delay(700);
        Check(Bar().Contains("Next start ", StringComparison.Ordinal) && Bar().Contains("Limit 512 KB/s until ", StringComparison.Ordinal) && Bar().EndsWith("(schedule)", StringComparison.Ordinal), Bar());

        // The speed menu shows the limit in force first; the presets are not ticked while it applies.
        using var menu = new ToolStripMenuItem();
        MainForm.FillSpeedMenu(menu.DropDownItems, shell);
        var first = (ToolStripMenuItem)menu.DropDownItems[0];
        Check(first.Text!.StartsWith("Limit 512 KB/s until ", StringComparison.Ordinal) && first.Checked && !first.Enabled, first.Text);
        Check(!menu.DropDownItems.OfType<ToolStripMenuItem>().Skip(1).Any(i => i.Checked), "a preset is ticked while the schedule's limit applies");

        // When downloads finish: only what this PC can do, the choice ticked, and said.
        var can = PowerActions.CanOverride;
        PowerActions.CanOverride = () => (false, true);
        try
        {
            MainForm.FillWhenDoneMenu(menu.DropDownItems, shell);
            var texts = menu.DropDownItems.OfType<ToolStripMenuItem>().Select(i => i.Text).ToList();
            Check(texts.SequenceEqual(["Do nothing", "Exit Download Speed Manager", "Hibernate the PC", "Shut down the PC"]), string.Join(", ", texts));
            menu.DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Text == "Shut down the PC").PerformClick();
            Check(shell.Scheduler.Armed == WhenDone.ShutDown && said[^1] == "When downloads finish: Shut down the PC", said.LastOrDefault());
            MainForm.FillWhenDoneMenu(menu.DropDownItems, shell);
            Check(menu.DropDownItems.OfType<ToolStripMenuItem>().Single(i => i.Checked).Text == "Shut down the PC", "the choice is ticked");
        }
        finally
        {
            PowerActions.CanOverride = can;
        }
        await Task.Delay(700);
        Check(Bar().Contains(", then shut down", StringComparison.Ordinal), Bar());

        shell.SetGlobalSpeedLimit(MB); // chosen in the menu during the scheduled hours
        await Task.Delay(700);
        Check(Bar().EndsWith("Limit 1 MB/s", StringComparison.Ordinal) && shell.Settings.GlobalSpeedLimit == MB && queue.SpeedLimit == MB, Bar());
        shell.Scheduler.Armed = WhenDone.Nothing;
    }
    finally
    {
        Announcer.Heard = heard;
    }
}, SampleList());

// ---- Checksums (1.8.0) --------------------------------------------------------------------------

static string Sha(ReadOnlySpan<byte> body) => Convert.ToHexString(SHA256.HashData(body)).ToLowerInvariant();

static Task ChecksumReading()
{
    var sha = Sha("test"u8);
    var want = new Checksum("sha256", sha);
    const string base64 = "n4bQgYhMfWWaL+qgxVrQFaO/TxsrC4Is0V1sFbDwCgg=";
    static Checksum? Read(string text) => Checksums.Parse(text, out _);
    static string? Why(string text)
    {
        Checksums.Parse(text, out var problem);
        return problem;
    }
    Check(sha == "9f86d081884c7d659a2feaa0c55ad015a3bf4f1b2b0b822cd15d6c15b0f00a08", "the test's own value");
    foreach (var text in new[]
    {
        sha, sha.ToUpperInvariant(), $"  {sha}\r\n", $"sha256:{sha}", $"SHA-256={sha}", $"SHA256: {sha}", $"sha2-256:{sha}", $"`{sha}`",
        $"{sha}  tool.zip", $"{sha} *tool.zip", $"SHA256 (tool.zip) = {sha}",
        string.Join(' ', Enumerable.Range(0, 32).Select(i => sha.Substring(i * 2, 2))),
        string.Join(':', Enumerable.Range(0, 32).Select(i => sha.Substring(i * 2, 2).ToUpperInvariant())),
        $"sha256-{base64}", $"sha-256=:{base64}:", $"SHA-256={base64}",
        $"SHA256 hash of tool.zip:\r\n{sha}\r\nCertUtil: -hashfile command completed successfully.",
    }) Check(Read(text) == want, $"not read: {text}");
    var md5 = Convert.ToHexString(MD5.HashData("test"u8)).ToLowerInvariant();
    Check(Read(md5) is { Algorithm: "md5", Legacy: true } && Read($"MD5 (x.iso) = {md5}") is { Algorithm: "md5" }, "MD5 by its length and by its name");
    Check(Read(new string('a', 40)) is { Algorithm: "sha1", Legacy: true, Label: "SHA-1" }, "SHA-1 by its length");
    Check(Read(new string('b', 96)) is { Algorithm: "sha384" } && Read(new string('c', 128)) is { Algorithm: "sha512", Legacy: false }, "SHA-384 and SHA-512 by their length");
    Check(Read($"SHA={Convert.ToBase64String(SHA1.HashData("test"u8))}") is { Algorithm: "sha1" }, "SHA means SHA-1 in a Digest header");
    Check(Read("") is null && Why("") is null && Why("   ") is null, "nothing typed is no problem");
    Check(Read("hello") is null && Why("hello")!.Contains("isn't a checksum"), Why("hello"));
    Check(Why(sha[..63])!.Contains("this has 63"), Why(sha[..63]));
    Check(Why($"md5:{sha}")!.Contains("MD5 checksums have 32"), Why($"md5:{sha}"));
    Check(Why($"sha3-256:{sha}")!.Contains("can't check sha3-256"), Why($"sha3-256:{sha}"));
    Check(Why("https://example.com/files/tool.zip")!.Contains("isn't a checksum"), Why("https://example.com/files/tool.zip"));
    Check(Why($"{sha}\n{Sha("other"u8)}")!.Contains("more than one"), "two different checksums");
    Check(Read($"{sha}\n{sha}") == want, "the same checksum twice is one");
    Check(Checksums.FromSaved(want.ToString()) == want && Checksums.FromSaved("sha256:XYZ") is null && Checksums.FromSaved("crc32:00000000") is null, "the saved form");

    var other = Sha("other"u8);
    var list = $"{other}  first.iso\n{sha} *tool.zip\n{other}  ./sub/tool.zip.sig\n";
    string[] name = ["tool.zip"];
    Check(Checksums.FromSumsFile(list, name, "sha256", false) == want, "a list in sha256sum's form");
    Check(Checksums.FromSumsFile($"SHA256 (tool.zip) = {sha}\nSHA512 (tool.zip) = {new string('a', 128)}\n", name, "sha256", false) == want, "a list in the BSD form");
    Check(Checksums.FromSumsFile($"{sha}  ./pool/main/tool.zip\n", name, "sha256", false) == want, "a name with its folder");
    Check(Checksums.FromSumsFile(list, ["missing.zip"], "sha256", false) is null, "a file the list doesn't name");
    Check(Checksums.FromSumsFile($"{sha}  tool.zip\n{other}  tool.zip\n", name, "sha256", false) is null, "two values for one name");
    Check(Checksums.FromSumsFile(sha, name, "sha256", true) == want, "a file with nothing but the checksum");
    Check(Checksums.FromSumsFile(sha, name, "sha256", false) is null, "a checksum without a name in a list");
    Check(Checksums.FromSumsFile($"{sha}  built-under-another-name.zip\n", name, "sha256", true) == want, "the file's own checksum file with another name inside");
    Check(Checksums.FromSumsFile($"{sha}  a.zip\n{other}  b.zip\n", name, "sha256", true) is null, "a list posing as the file's own");
    Check(Checksums.FromSumsFile($"-----BEGIN PGP SIGNED MESSAGE-----\nHash: SHA256\n\n{sha}  tool.zip\n-----BEGIN PGP SIGNATURE-----\nabc\n", name, "sha256", false) == want, "a signed list");
    byte[] utf16 = [0xFF, 0xFE, .. Encoding.Unicode.GetBytes($"{sha} *tool.zip\r\n")];
    Check(Checksums.FromSumsFile(ChecksumFiles.Decode(utf16), name, "sha256", false) == want, "UTF-16 with a byte order mark");
    Check(Checksums.FromSumsFile("<html><body>Not found</body></html>", name, "sha256", true) is null, "a web page");
    Check(Checksums.FromSumsFile($"SHA256 hash of tool.zip:\r\n{sha}\r\nCertUtil: -hashfile command completed successfully.\r\n", name, "sha256", true) == want, "certutil's output as the file's own");

    static HttpResponseMessage Reply(int code, params (string Name, string Value)[] headers)
    {
        var reply = new HttpResponseMessage((HttpStatusCode)code) { Content = new ByteArrayContent([]) };
        foreach (var (header, value) in headers)
            if (!reply.Headers.TryAddWithoutValidation(header, value)) reply.Content.Headers.TryAddWithoutValidation(header, value);
        return reply;
    }
    var md5Base64 = Convert.ToBase64String(MD5.HashData("test"u8));
    Check(Checksums.FromHeaders(Reply(206, ("Repr-Digest", $"sha-512=:{Convert.ToBase64String(SHA512.HashData("test"u8))}:, sha-256=:{base64}:")), false) == want, "Repr-Digest, SHA-256 first");
    Check(Checksums.FromHeaders(Reply(206, ("Digest", $"MD5={md5Base64}"), ("Digest", $"SHA-256={base64}")), false) == want, "Digest on two lines");
    Check(Checksums.FromHeaders(Reply(206, ("x-goog-hash", "crc32c=O77zAQ=="), ("x-goog-hash", $"md5={md5Base64}")), false) is { Algorithm: "md5" }, "x-goog-hash: its MD5, not its CRC");
    Check(Checksums.FromHeaders(Reply(206, ("Content-Digest", $"sha-256=:{base64}:"), ("Content-MD5", md5Base64)), false) is null, "what describes one part's content says nothing about the file");
    Check(Checksums.FromHeaders(Reply(200, ("Content-MD5", md5Base64)), true) is { Algorithm: "md5" }, "Content-MD5 on a reply with the whole file");
    Check(Checksums.FromHeaders(Reply(200, ("Content-Digest", $"sha-256=:{base64}:")), true) == want, "Content-Digest on a reply with the whole file");
    Check(Checksums.FromHeaders(Reply(206, ("Repr-Digest", "sha-256=:AAAA:")), false) is null, "a value of the wrong length");
    Check(Checksums.FromHeaders(Reply(206), false) is null, "no such header");
    Check(Checksums.Of("sha256", "test"u8) == sha, "the value of some bytes");
    return Task.CompletedTask;
}

static Task FileHashing() => WithTemp(dir =>
{
    var body = RandomNumberGenerator.GetBytes(3 * MB + 123);
    var path = Path.Join(dir, "data.bin");
    File.WriteAllBytes(path, body);
    var steps = new List<(long At, long Length)>();
    var hashes = FileHasher.Hash(path, ["sha256", "md5", "sha256"], (at, length) => steps.Add((at, length)), CancellationToken.None);
    Check(hashes.Count == 2 && hashes["sha256"] == Sha(body) && hashes["md5"] == Convert.ToHexString(MD5.HashData(body)).ToLowerInvariant(), "two algorithms in one pass");
    Check(steps.Count == 5 && steps[0] == (0, body.Length) && steps[^1] == (body.Length, body.Length), $"progress: {string.Join(", ", steps)}");
    Check(FileHasher.Stamp(path)?.Size == body.Length && FileHasher.Stamp(Path.Join(dir, "missing.bin")) is null, "a file's size and time");

    var (tries, wait) = (FileHasher.OpenTries, FileHasher.OpenWait);
    FileHasher.OpenWait = TimeSpan.FromMilliseconds(10);
    try
    {
        using var stop = new CancellationTokenSource();
        var blocks = 0;
        FileHasher.AfterBlock = (_, _) => { if (++blocks == 2) stop.Cancel(); };
        try
        {
            FileHasher.Hash(path, ["sha256"], null, stop.Token);
            Check(false, "a stopped pass went on to the end");
        }
        catch (OperationCanceledException) { /* expected: the pass was stopped */ }
        Check(blocks == 2, $"the pass stops between two blocks: {blocks} blocks");
        FileHasher.AfterBlock = null;

        var opens = 0;
        FileHasher.OpenFault = _ => { if (++opens <= 3) throw new IOException("in use", unchecked((int)0x80070020)); };
        Check(FileHasher.Hash(path, ["sha256"], null, CancellationToken.None)["sha256"] == Sha(body) && opens == 4, $"three refusals, then read: {opens} tries");
        opens = 0;
        FileHasher.OpenFault = _ =>
        {
            opens++;
            throw new IOException("locked", unchecked((int)0x80070021));
        };
        try
        {
            FileHasher.Hash(path, ["sha256"], null, CancellationToken.None);
            Check(false, "a file that is never free was read");
        }
        catch (IOException ex) when (ex.Message == "locked") { /* expected: the file never came free */ }
        Check(opens == FileHasher.OpenTries, $"tried {opens} times");
        FileHasher.OpenFault = null;

        FileHasher.AfterBlock = (file, at) =>
        {
            if (at != MB) return;
            using var more = new FileStream(file, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            more.Write(new byte[10]);
        };
        try
        {
            FileHasher.Hash(path, ["sha256"], null, CancellationToken.None);
            Check(false, "a file that grew during the pass was hashed");
        }
        catch (IOException ex) when (ex.Message.Contains("changed")) { /* expected: the file grew */ }
    }
    finally
    {
        FileHasher.AfterBlock = null;
        FileHasher.OpenFault = null;
        (FileHasher.OpenTries, FileHasher.OpenWait) = (tries, wait);
    }
    return Task.CompletedTask;
});

static Task ChecksumRecord() => WithDataDir(async dir =>
{
    var (sha, zeros) = (Sha("test"u8), new string('0', 64));
    var written = new DateTime(2026, 12, 11, 8, 0, 0, DateTimeKind.Utc);
    DownloadRecord Finished(string id, string? verify, string? note = null) => new()
    {
        Id = id, Url = $"http://example.com/{id}.zip", FileName = $"{id}.zip", Folder = dir, Status = DownloadStatus.Completed, Size = 4, Received = 4,
        Checksum = "sha256:" + zeros, ChecksumFrom = "You", Hashes = new() { ["sha256"] = sha }, Verify = verify, VerifyNote = note,
        CheckedSize = 4, CheckedWrite = written,
    };
    var item = new DownloadItem(Finished("c1", "Mismatch"));
    Check(item.Expected == new Checksum("sha256", zeros) && item is { ExpectedFrom: ChecksumFrom.You, Verify: VerifyState.Mismatch, VerifyNote: null }
        && item.Sha256 == sha && item.CheckedStamp == (4, written), $"a finished download: {item.Verify}");
    Check(new DownloadItem(Finished("c2", "Verified")).Verify == VerifyState.Mismatch, "the result is worked out from the hash, not taken as saved");
    var stopped = new DownloadItem(Finished("c3", "Unknown", "The check was stopped before it finished."));
    Check(stopped is { Verify: VerifyState.Unknown, VerifyNote: "The check was stopped before it finished." }, $"not checked, and why: {stopped.Verify}");

    var paused = new DownloadItem(new DownloadRecord
    {
        Id = "c4", Url = "http://example.com/c4.zip", Folder = dir, Status = DownloadStatus.Paused,
        Checksum = "sha256:" + sha, ChecksumFrom = "Server", ChecksumWhere = "example.com", Hashes = new() { ["sha256"] = sha }, Verify = "Verified",
    });
    Check(paused is { ExpectedFrom: ChecksumFrom.Server, ExpectedWhere: "example.com", Verify: VerifyState.None } && paused.Hashes.Count == 0,
        "an unfinished download keeps only what is expected");
    var record = paused.ToRecord();
    Check(record is { Checksum: not null, ChecksumFrom: "Server", Hashes: null, Verify: null, CheckedSize: null }, "and saves only that");
    Check(new DownloadItem(new DownloadRecord { Id = "c5", Url = "http://example.com/c5.zip", Checksum = "sha256:XYZ", ChecksumFrom = "You" }).Expected is null,
        "a saved value that can't be read is no value");

    // A later version's words in the list must not make this version lose the list.
    var path = Path.Join(AppPaths.DataDir, "downloads.json");
    Json.WriteAtomic(path, new List<DownloadRecord> { item.ToRecord(), record });
    var text = File.ReadAllText(path);
    Check(text.Contains("\"verify\": \"Mismatch\"") && text.Contains("\"checksumFrom\": \"You\""), "saved as text: " + text);
    File.WriteAllText(path, text.Replace("\"verify\": \"Mismatch\"", "\"verify\": \"SomethingNew\"").Replace("\"checksumFrom\": \"You\"", "\"checksumFrom\": \"AnOracle\""));
    var queue = new DownloadQueue(new AppSettings { DownloadFolder = dir });
    queue.Load();
    Check(queue.Items.Count == 2, "the list was read");
    var loaded = queue.Find("c1")!;
    Check(loaded is { Verify: VerifyState.Mismatch, ExpectedFrom: ChecksumFrom.File },
        $"a result this version doesn't know is worked out again; a source it doesn't know is the least trusted: {loaded.Verify}, {loaded.ExpectedFrom}");
    await queue.ShutdownAsync();
});

/// <summary>A download whose file should hash to this, said by the user.</summary>
static DownloadItem Expecting(string url, string dir, int connections, string checksum) => new(new DownloadRecord
{
    Url = url, Folder = dir, Connections = connections, Checksum = Checksums.Parse(checksum, out _)!.ToString(), ChecksumFrom = "You",
});

static async Task VerifyMatches()
{
    var body = RandomNumberGenerator.GetBytes(6 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var d = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
        var seen = new List<(DownloadStatus Status, bool Verifying, string[] Files)>();
        d.DetailsChanged += i => { lock (seen) seen.Add((i.Status, i.Verifying, Names(dir))); };
        var early = false;
        d.StatusChanged += i => { if (i.Status == DownloadStatus.Completed && i.Verify != VerifyState.Verified) early = true; };
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Error is null, $"{d.Status}: {d.Error}");
        Check(d.Verify == VerifyState.Verified && d.Sha256 == Sha(body), $"{d.Verify}, {d.Sha256}");
        Check(!early, "the download was complete before the check had its answer");
        lock (seen) Check(seen.Any(s => s is { Status: DownloadStatus.Downloading, Verifying: true } && s.Files.Contains("test file.bin.part")),
            "the file is checked under its .part name, while the download still runs");
        Check(!d.Verifying && d.VerifyFraction is null, "nothing is left running");
        Check(d.HashIsCurrent(), "the hash belongs to the file as it is now");
        Check(Names(dir).SequenceEqual(["test file.bin"]), "files: " + string.Join(", ", Names(dir)));
        var record = d.ToRecord();
        Check(record.Verify == "Verified" && record.Hashes?["sha256"] == Sha(body) && record.Checksum == "sha256:" + Sha(body)
            && record.ChecksumFrom == "You" && record.CheckedSize == body.Length, "what is saved");
    });
}

static async Task VerifyMismatch()
{
    var body = RandomNumberGenerator.GetBytes(3 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var d = Expecting(server.BaseUrl + "/file", dir, 4, Sha("another file"u8));
        var statuses = Record(d);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Error is null, $"a mismatch is a result, not a failure: {d.Status}: {d.Error}");
        NeverFailed(statuses, "mismatch");
        Check(d.Verify == VerifyState.Mismatch && d.Sha256 == Sha(body), $"{d.Verify}");
        Check(Names(dir).SequenceEqual(["test file.bin"]) && Same(body, d.TargetPath!), "the file is kept, whole, under its name");
        d.Expect(new Checksum("sha256", Sha(body))); // the user pasted the wrong value, and corrects it
        Check(d.Verify == VerifyState.Verified, "a corrected value is compared at once, without reading the file again");
        d.Expect(null);
        Check(d.Verify == VerifyState.None && d.Expected is null && d.Sha256 == Sha(body), "nothing expected: nothing to say, the hash stays");
    });
}

static async Task VerifyStopped()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    FileHasher.AfterBlock = (_, _) =>
    {
        entered.TrySetResult();
        Thread.Sleep(300); // four blocks: a pass of more than a second
    };
    try
    {
        await WithTemp(async dir =>
        {
            var d = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
            var run = d.StartAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            Check(d is { Status: DownloadStatus.Downloading, Verifying: true, IsRunning: true, KeepsAwake: true }, "being checked is part of the run");
            Check(d.VerifyFraction is > 0 and < 1, $"progress: {d.VerifyFraction}");
            var watch = Stopwatch.StartNew();
            await d.PauseAsync();
            await run;
            Check(watch.Elapsed.TotalSeconds < 1, $"stopping the check took {watch.Elapsed.TotalSeconds:F1} s");
            Check(d.Status == DownloadStatus.Completed, $"a stopped check leaves a finished download: {d.Status}");
            Check(d.Verify == VerifyState.Unknown && d.VerifyNote!.Contains("stopped") && d.Sha256 is null, $"{d.Verify}: {d.VerifyNote}");
            Check(Names(dir).SequenceEqual(["test file.bin"]), "files: " + string.Join(", ", Names(dir)));
            FileHasher.AfterBlock = null;
            Check(await d.CheckNowAsync() == VerifyState.Verified && d.VerifyNote is null, "checked later, by hand");

            // Delete during the check: as with the security check, the download is finished and its file stays.
            entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            FileHasher.AfterBlock = (_, _) =>
            {
                entered.TrySetResult();
                Thread.Sleep(300);
            };
            var second = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
            var secondRun = second.StartAsync();
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await second.CancelAsync();
            await secondRun;
            Check(second.Status == DownloadStatus.Completed && File.Exists(second.TargetPath), $"cancel during the check: {second.Status}");
        });
    }
    finally { FileHasher.AfterBlock = null; }
}

static async Task VerifyUnreadable()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    var (tries, wait) = (FileHasher.OpenTries, FileHasher.OpenWait);
    FileHasher.OpenWait = TimeSpan.FromMilliseconds(20);
    try
    {
        await WithTemp(async dir =>
        {
            var opens = 0;
            FileHasher.OpenFault = _ =>
            {
                if (Interlocked.Increment(ref opens) <= 3) throw new IOException("in use", unchecked((int)0x80070020));
            };
            var d = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
            await d.StartAsync();
            Check(d.Verify == VerifyState.Verified && opens == 4, $"a file in use for a moment is tried again: {d.Verify} after {opens} tries");

            FileHasher.OpenFault = _ => throw new IOException("in use", unchecked((int)0x80070020));
            var held = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
            await held.StartAsync();
            Check(held.Status == DownloadStatus.Completed && held.Error is null, $"a file that can't be read is still a finished download: {held.Status}");
            Check(held.Verify == VerifyState.Unknown && held.VerifyNote!.Contains("Another program"), $"{held.Verify}: {held.VerifyNote}");
            Check(Same(body, held.TargetPath!), "the file is there");

            FileHasher.OpenFault = _ => throw new UnauthorizedAccessException("Access to the path is denied.");
            Check(await held.CheckNowAsync() == VerifyState.Unknown && held.VerifyNote!.Contains("denied"), $"another reason is said as it is: {held.VerifyNote}");
            FileHasher.OpenFault = null;
            Check(await held.CheckNowAsync() == VerifyState.Verified, "and checked once it can be read");
        });
    }
    finally
    {
        FileHasher.OpenFault = null;
        (FileHasher.OpenTries, FileHasher.OpenWait) = (tries, wait);
    }
}

static async Task VerifyOtherKinds()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var md5 = Expecting(server.BaseUrl + "/file", dir, 4, Convert.ToHexString(MD5.HashData(body)));
        await md5.StartAsync();
        Check(md5.Verify == VerifyState.Verified && md5.Expected is { Legacy: true } && md5.Sha256 == Sha(body), $"MD5: {md5.Verify}; the SHA-256 is worked out in the same pass");
        var sha512 = Expecting(server.BaseUrl + "/file", dir, 4, "sha512:" + Convert.ToHexString(SHA512.HashData(body)));
        await sha512.StartAsync();
        Check(sha512.Verify == VerifyState.Verified && sha512.Hashes.Count == 2, $"SHA-512: {sha512.Verify}");
        var sha1 = Expecting(server.BaseUrl + "/file", dir, 4, new string('0', 40));
        await sha1.StartAsync();
        Check(sha1.Verify == VerifyState.Mismatch, $"SHA-1: {sha1.Verify}");
    });
}

static async Task VerifyThenMark()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    DownloadItem? item = null;
    (string Path, VerifyState Verify, bool Part)? asked = null;
    await WithMark(() => WithTemp(async dir =>
    {
        var d = item = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Verify == VerifyState.Verified, $"{d.Status}, {d.Verify}");
        Check(asked is { Verify: VerifyState.Verified, Part: false } && asked.Value.Path == Path.GetFullPath(d.TargetPath!),
            "the checksum is compared first, then Windows looks at the file under its real name");
        Check(d.HashIsCurrent(), "writing the mark changes the file's time: the stamp is taken after it");
    }), services: (path, _, _) =>
    {
        asked = (path, item!.Verify, path.EndsWith(".part", StringComparison.Ordinal));
        return 0;
    });

    // Security software removes the file after a good check: the download failed, as before.
    await WithMark(() => WithTemp(async dir =>
    {
        var d = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Mark == MarkResult.Blocked, $"{d.Status}, {d.Mark}");
        Check(!d.HashIsCurrent(), "no hash is claimed for a file that is gone");
    }), services: (path, _, _) =>
    {
        File.Delete(path);
        return unchecked((int)0x80004005);
    });
}

static async Task VerifyResumed()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body) { DelayFor = _ => 15 };
    async Task<DownloadItem> Run(string dir, bool damage)
    {
        var d = Expecting(server.BaseUrl + "/file", dir, 4, Sha(body));
        var run = d.StartAsync();
        await WaitUntil(() => d.Received > 2 * MB, "some progress");
        await d.PauseAsync();
        await run;
        Check(d.Status == DownloadStatus.Paused, $"{d.Status}");
        if (damage)
        {
            // One byte of what the first run wrote goes wrong on the disk. No reply of the second run can show it.
            var written = d.SnapshotSegments().First(s => s.Received > 0);
            using var part = new FileStream(d.TargetPath + ".part", FileMode.Open, FileAccess.ReadWrite);
            part.Position = written.Start;
            var value = part.ReadByte();
            part.Position = written.Start;
            part.WriteByte((byte)(value ^ 0xFF));
        }
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        return d;
    }
    await WithTemp(async dir =>
    {
        var whole = await Run(dir, damage: false);
        Check(whole.Verify == VerifyState.Verified, $"a download made in two runs: {whole.Verify}");
        var damaged = await Run(dir, damage: true);
        Check(damaged.Verify == VerifyState.Mismatch, $"the check reads the disk, not the network: {damaged.Verify}");
    });
}

static async Task VerifyLater()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        var changes = 0;
        d.DetailsChanged += _ => Interlocked.Increment(ref changes);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Verify == VerifyState.None && d.Sha256 is null, "nothing expected: nothing is read again");
        Check(await d.CheckNowAsync() == VerifyState.None && d.Sha256 == Sha(body) && d.HashIsCurrent(), "asked for: the SHA-256 of a finished file");
        Check(changes >= 2, "a check starting and ending is told");
        d.Expect(new Checksum("sha256", Sha(body)));
        Check(d.Verify == VerifyState.Verified, "a value given afterwards is compared with the hash that is known");

        // The file changes on disk after it was checked.
        File.AppendAllText(d.TargetPath!, "x");
        Check(!d.HashIsCurrent(), "a changed file is noticed by its size or time");
        d.Expect(new Checksum("sha256", Sha(body)));
        Check(d.Verify == VerifyState.None && d.Sha256 is null, "a hash of the file as it was says nothing about the file as it is");
        Check(await d.CheckNowAsync() == VerifyState.Mismatch, "checked again, it no longer matches");

        // Stopping a check keeps what was known before.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        FileHasher.AfterBlock = (_, _) =>
        {
            entered.TrySetResult();
            Thread.Sleep(200);
        };
        try
        {
            var check = d.CheckNowAsync();
            Check(ReferenceEquals(check, d.CheckNowAsync()), "a second request joins the first");
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(d.Verifying && d.Status == DownloadStatus.Completed, "a check of a finished file leaves it finished");
            d.StopChecking();
            Check(await check == VerifyState.Mismatch && !d.Verifying, "stopped: the last result stands");
        }
        finally { FileHasher.AfterBlock = null; }

        File.Delete(d.TargetPath!);
        Check(await d.CheckNowAsync() == VerifyState.Unknown && d.VerifyNote!.Contains("no longer"), $"a file that is gone: {d.VerifyNote}");

        var paused = New(server.BaseUrl + "/file", dir, 4);
        Check(await paused.CheckNowAsync() == VerifyState.None && !paused.Verifying, "a download that hasn't finished has nothing to check");
    });
}

static async Task VerifySingleConnection()
{
    var body = RandomNumberGenerator.GetBytes(3 * MB);
    using var server = new RangeServer(body);
    var passes = 0;
    FileHasher.AfterBlock = (_, _) => Interlocked.Increment(ref passes);
    try
    {
        await WithTemp(async dir =>
        {
            var d = Expecting(server.BaseUrl + "/norange", dir, 8, Sha(body));
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed && !d.Resumable, $"{d.Status}: {d.Error}");
            Check(d.Verify == VerifyState.Verified && d.Sha256 == Sha(body), $"{d.Verify}");
            Check(passes == 0, "one connection writes the file in order: it is hashed on the way, and not read again");
            Check(d.HashIsCurrent(), "the hash belongs to the finished file");

            var md5 = Expecting(server.BaseUrl + "/norange", dir, 8, new string('0', 32));
            await md5.StartAsync();
            Check(md5.Verify == VerifyState.Mismatch && md5.Sha256 == Sha(body) && passes == 0, $"another kind, wrong: {md5.Verify}");

            var plain = New(server.BaseUrl + "/norange", dir, 8);
            await plain.StartAsync();
            Check(plain.Verify == VerifyState.None && plain.Sha256 == Sha(body) && passes == 0, "nothing expected: the SHA-256 is there all the same");
        });
    }
    finally { FileHasher.AfterBlock = null; }
}

static async Task ChecksumsInTheList()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    await WithDataDir(async dir =>
    {
        var settings = new AppSettings { DownloadFolder = dir, SortByCategory = false, MaxConcurrent = 1, DefaultConnections = 2 };
        var queue = new DownloadQueue(settings);
        Check(!ChecksumFiles.Enabled, "the test runner holds the search off, whatever the settings say");
        try
        {
            queue.Add(new AddRequest(server.BaseUrl + "/file", Checksum: "sha256:abc"));
            throw new Exception("a checksum that can't be read was accepted");
        }
        catch (ArgumentException ex) { Check(ex.Message.Contains("this has 3"), ex.Message); }
        Check(queue.Items.Count == 0, "nothing was added");

        var good = queue.Add(new AddRequest(server.BaseUrl + "/file", "good.bin", Checksum: $"{Sha(body)} *good.bin"));
        var bad = queue.Add(new AddRequest(server.BaseUrl + "/file", "bad.bin", Checksum: "SHA256: " + Sha("another file"u8)));
        await WaitUntil(() => good.Status == DownloadStatus.Completed && bad.Status == DownloadStatus.Completed, "both downloads");
        Check(good.Verify == VerifyState.Verified && bad.Verify == VerifyState.Mismatch, $"{good.Verify}, {bad.Verify}");
        await queue.ShutdownAsync();

        // A later version's words in the list must not make this version lose the list.
        var path = Path.Join(AppPaths.DataDir, "downloads.json");
        var text = File.ReadAllText(path);
        Check(text.Contains("\"verify\": \"Verified\"") && text.Contains("\"verify\": \"Mismatch\"") && text.Contains("\"checksumFrom\": \"You\""), "what the list holds: " + text);
        File.WriteAllText(path, text.Replace("\"verify\": \"Mismatch\"", "\"verify\": \"SomethingNew\"").Replace("\"checksumFrom\": \"You\"", "\"checksumFrom\": \"AnOracle\""));
        var again = new DownloadQueue(settings);
        again.Load();
        Check(again.Items.Count == 2, "the list was read");
        var (good2, bad2) = (again.Items.First(i => i.DisplayName == "good.bin"), again.Items.First(i => i.DisplayName == "bad.bin"));
        Check(good2.Verify == VerifyState.Verified && good2.Sha256 == Sha(body) && good2.HashIsCurrent(), $"after a restart: {good2.Verify}");
        Check(bad2.Verify == VerifyState.Mismatch && bad2.ExpectedFrom == ChecksumFrom.File,
            $"a result this version doesn't know is worked out again from what is saved; a source it doesn't know is the least trusted: {bad2.Verify}, {bad2.ExpectedFrom}");

        bad2.Expect(bad2.Expected); // the user's own again
        var replaced = await again.DownloadAgainAsync(bad2, replace: true);
        await WaitUntil(() => replaced.Status == DownloadStatus.Completed, "the second try");
        Check(again.Items.Count == 2 && replaced.FileName == "bad.bin" && replaced.Verify == VerifyState.Mismatch && replaced.ExpectedFrom == ChecksumFrom.You,
            $"downloaded again under the same name, with the user's value: {replaced.FileName}, {replaced.Verify}, {replaced.ExpectedFrom}");
        await again.ShutdownAsync();
    });
}

static async Task VerifyingFreesItsPlace()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body);
    var release = new ManualResetEventSlim();
    int inside = 0, most = 0;
    FileHasher.AfterBlock = (_, at) =>
    {
        if (at != MB) return; // the first block of each pass
        var now = Interlocked.Increment(ref inside);
        if (now > Volatile.Read(ref most)) Volatile.Write(ref most, now);
        release.Wait(TimeSpan.FromSeconds(20));
        Interlocked.Decrement(ref inside);
    };
    try
    {
        await WithDataDir(async dir =>
        {
            var queue = new DownloadQueue(new AppSettings { DownloadFolder = dir, SortByCategory = false, MaxConcurrent = 1, DefaultConnections = 2 });
            var first = queue.Add(new AddRequest(server.BaseUrl + "/file", "one.bin", Checksum: Sha(body)));
            var second = queue.Add(new AddRequest(server.BaseUrl + "/file", "two.bin", Checksum: Sha(body)));
            var third = queue.Add(new AddRequest(server.BaseUrl + "/file", "three.bin"));
            await WaitUntil(() => first.Verifying && Volatile.Read(ref inside) == 1, "the first download being checked");
            await WaitUntil(() => second.Verifying && third.Status == DownloadStatus.Completed, "the next downloads, started while the first is checked");
            Check(first.Status == DownloadStatus.Downloading && second.Status == DownloadStatus.Downloading, "both wait for their check");
            Check(Volatile.Read(ref most) == 1, "one file is read at a time");
            release.Set();
            await WaitUntil(() => first.Status == DownloadStatus.Completed && second.Status == DownloadStatus.Completed, "both checks");
            Check(first.Verify == VerifyState.Verified && second.Verify == VerifyState.Verified && Volatile.Read(ref most) == 1, $"{first.Verify}, {second.Verify}, {most} at once");
            await queue.ShutdownAsync();
        });
    }
    finally
    {
        release.Set();
        FileHasher.AfterBlock = null;
    }
}

static async Task CheckIsNotAnEnd()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    await WithScheduler(new(), At(14, 12), async (queue, scheduler, _, _, _) =>
    {
        var due = new List<string>();
        scheduler.ActionDue += (action, _) => { lock (due) due.Add(action.ToString()); };
        var d = queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "checked.bin", Checksum: Sha(body)));
        await WaitUntil(() => d.Status == DownloadStatus.Completed && !d.IsRunning, "the download");
        await Ticks(scheduler);
        scheduler.Armed = WhenDone.ShutDown;
        Check(await d.CheckNowAsync() == VerifyState.Verified, "checked again by hand");
        d.Expect(null);
        await Ticks(scheduler);
        lock (due) Check(due.Count == 0, "a finished file checked again is not a download that ended: " + string.Join(", ", due));
        scheduler.Armed = WhenDone.Nothing;
    });
}

static async Task DigestHeaders()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    var right = Convert.ToBase64String(SHA256.HashData(body));
    var wrong = Convert.ToBase64String(SHA256.HashData("another file"u8));
    async Task<DownloadItem> Run(Func<RangeServer.Request, string> extra, string path = "/file", string? own = null)
    {
        using var server = new RangeServer(body) { Extra = extra };
        DownloadItem? item = null;
        await WithTemp(async dir =>
        {
            var d = item = own is null ? New(server.BaseUrl + path, dir, 4) : Expecting(server.BaseUrl + path, dir, 4, own);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, d.Error);
            Check(Same(body, d.TargetPath!), "content differs");
        });
        return item!;
    }

    var good = await Run(_ => $"Repr-Digest: sha-256=:{right}:\r\n");
    Check(good.Verify == VerifyState.Verified && good.ExpectedFrom == ChecksumFrom.Server && good.ExpectedWhere == "127.0.0.1", $"Repr-Digest: {good.Verify} from {good.ExpectedFrom} ({good.ExpectedWhere})");
    var old = await Run(_ => $"Digest: SHA-256={right}\r\n");
    Check(old.Verify == VerifyState.Verified, $"Digest: {old.Verify}");
    var bad = await Run(_ => $"Repr-Digest: sha-256=:{wrong}:\r\n");
    Check(bad.Verify == VerifyState.Mismatch && bad.Status == DownloadStatus.Completed, $"a file that isn't what its server says: {bad.Verify}");
    // A server that takes "Digest" to mean "of this reply": the probe's reply carries one byte.
    var misread = await Run(r => $"Digest: SHA-256={Convert.ToBase64String(SHA256.HashData(body.AsSpan((int)r.Start, (int)((r.End ?? body.Length - 1) - r.Start + 1))))}\r\n");
    Check(misread.Verify == VerifyState.None && misread.Expected is null && misread.Sha256 == Sha(body), $"a digest of the reply is not held against the file: {misread.Verify}");
    var part = await Run(_ => $"Content-MD5: {Convert.ToBase64String(MD5.HashData("x"u8))}\r\nContent-Digest: sha-256=:{wrong}:\r\n");
    Check(part.Expected is null && part.Verify == VerifyState.None, "headers about one part's content are not used");
    var whole = await Run(_ => $"Content-MD5: {Convert.ToBase64String(MD5.HashData(body))}\r\n", "/norange");
    Check(whole.Verify == VerifyState.Verified && whole.Expected is { Algorithm: "md5", Legacy: true }, $"Content-MD5 with the whole file: {whole.Verify}");
    var own = await Run(_ => $"Repr-Digest: sha-256=:{wrong}:\r\n", own: Sha(body));
    Check(own.Verify == VerifyState.Verified && own.ExpectedFrom == ChecksumFrom.You, "the user's own value is never replaced by the server's");

    // The link's own site names the checksum and sends the download on to another server (Metalink/HTTP, as MirrorBrain does).
    using var mirror = new RangeServer(body);
    using var site = new RangeServer(body) { Location = () => mirror.BaseUrl + "/file", Extra = _ => $"Digest: SHA-256={right}\r\n" };
    await WithTemp(async dir =>
    {
        var d = New(site.BaseUrl + "/redirect", dir, 4);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Verify == VerifyState.Verified, $"{d.Status}, {d.Verify}: {d.Error}");
        Check(d.ExpectedFrom == ChecksumFrom.Site && d.ExpectedWhere == "127.0.0.1", $"said by the site, not by the mirror: {d.ExpectedFrom} ({d.ExpectedWhere})");
    });
}

/// <summary>Run with the search for checksum files on, as the app has it; ordinary tests send no such requests.</summary>
static async Task WithLookup(Func<Task> run)
{
    var (enabled, budget) = (ChecksumFiles.Enabled, ChecksumFiles.Budget);
    ChecksumFiles.Enabled = true;
    try { await run(); }
    finally { (ChecksumFiles.Enabled, ChecksumFiles.Budget) = (enabled, budget); }
}

static async Task ChecksumFileLookup()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    var sha = Sha(body);
    var other = Sha("another file"u8);
    static (int, string, byte[])? Missing() => (404, "text/plain", []);
    static (int, string, byte[])? Text(string text, string type = "text/plain") => (200, type, Encoding.UTF8.GetBytes(text));
    async Task<(DownloadItem Item, List<RangeServer.Request> Asked)> Run(Func<string, (int, string, byte[])?> pages, string name = "tool.zip", string? own = null)
    {
        using var server = new RangeServer(body) { Disposition = $"attachment; filename=\"{name}\"", Pages = path => path.StartsWith($"/dir/{name}?", StringComparison.Ordinal) ? null : pages(path) };
        DownloadItem? item = null;
        await WithLookup(() => WithTemp(async dir =>
        {
            var record = new DownloadRecord
            {
                Url = $"{server.BaseUrl}/dir/{name}?token=SECRET", Folder = dir, Connections = 2,
                Headers = new() { ["cookie"] = "session=SECRET", ["authorization"] = "Bearer SECRET", ["referer"] = "http://example.com/page", ["user-agent"] = "TestBrowser/1.0" },
            };
            if (own is not null) (record.Checksum, record.ChecksumFrom) = ("sha256:" + own, "You");
            var d = item = new DownloadItem(record);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed, d.Error);
        }));
        return (item!, [.. server.Log.Where(r => !r.Path.StartsWith($"/dir/{name}?", StringComparison.Ordinal))]);
    }

    var (mine, asked) = await Run(path => path == "/dir/tool.zip.sha256" ? Text(sha + "\n") : Missing());
    Check(mine.Verify == VerifyState.Verified && mine.ExpectedFrom == ChecksumFrom.File && mine.ExpectedWhere!.EndsWith("/dir/tool.zip.sha256", StringComparison.Ordinal),
        $"the file's own checksum file: {mine.Verify} from {mine.ExpectedFrom} ({mine.ExpectedWhere})");
    Check(asked.Count is > 0 and <= 5, $"{asked.Count} extra requests");
    Check(asked.All(r => !r.Head.Contains("SECRET") && !r.Head.Contains("example.com/page") && r.Head.Contains("TestBrowser/1.0")),
        "the search carries the browser's name, and neither the sign-in, the link's token nor the page");

    var (listed, _) = await Run(path => path == "/dir/SHA256SUMS" ? Text($"{other}  first.iso\n{sha} *tool.zip\n") : Missing());
    Check(listed.Verify == VerifyState.Verified && listed.ExpectedWhere!.EndsWith("/dir/SHA256SUMS", StringComparison.Ordinal), $"a list in the same folder: {listed.Verify}");

    var (wrong, _) = await Run(path => path == "/dir/checksums.txt" ? Text($"{other}  tool.zip\n") : Missing());
    Check(wrong.Verify == VerifyState.Mismatch && wrong.Status == DownloadStatus.Completed, $"a file that isn't what the list says: {wrong.Verify}");

    var (none, all) = await Run(_ => Missing());
    Check(none.Expected is null && none.Verify == VerifyState.None && none.Sha256 is null, "nothing published: nothing to check, and the file isn't read again");
    Check(all.Select(r => r.Path).Order().SequenceEqual(new[] { "/dir/SHA256SUMS", "/dir/SHA256SUMS.txt", "/dir/checksums.txt", "/dir/tool.zip.sha256", "/dir/tool.zip.sha512" }.Order()),
        "asked: " + string.Join(", ", all.Select(r => r.Path)));

    var (page, _) = await Run(_ => Text($"<html><body>Page not found. {sha}</body></html>", "text/html"));
    Check(page.Expected is null, "a web page sent for every address is not a checksum file");
    var (huge, _) = await Run(path => path == "/dir/SHA256SUMS" ? (200, "text/plain", Encoding.UTF8.GetBytes($"{sha}  tool.zip\n" + new string('#', 2 * MB))) : Missing());
    Check(huge.Expected is null, "a list of more than a megabyte is left alone");

    var (picture, extra) = await Run(_ => Text(sha), name: "photo.jpg");
    Check(picture.Expected is null && extra.Count == 0, $"a picture: no search at all ({extra.Count} requests)");
    var (own, quiet) = await Run(_ => Text(other), own: sha);
    Check(own.Verify == VerifyState.Verified && own.ExpectedFrom == ChecksumFrom.You && quiet.Count == 0, "the user's own value: no search");

    // A server that never answers those requests doesn't hold the download for longer than the search may take.
    using var slow = new RangeServer(body)
    {
        Disposition = "attachment; filename=\"tool.zip\"",
        Pages = path =>
        {
            if (path == "/dir/tool.zip") return null;
            Thread.Sleep(3000);
            return Missing();
        },
    };
    await WithLookup(() => WithTemp(async dir =>
    {
        ChecksumFiles.Budget = TimeSpan.FromMilliseconds(300);
        var d = New(slow.BaseUrl + "/dir/tool.zip", dir, 2);
        var watch = Stopwatch.StartNew();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && d.Expected is null, $"{d.Status}: {d.Error}");
        Check(watch.Elapsed.TotalSeconds < 2.5, $"the search held the download for {watch.Elapsed.TotalSeconds:F1} s");
    }));

    var places = ChecksumFiles.Candidates(new Uri("https://example.com/a%20b/tool.zip?x=1#top")).Select(c => c.Address.AbsoluteUri).ToList();
    Check(places.SequenceEqual(["https://example.com/a%20b/tool.zip.sha256", "https://example.com/a%20b/SHA256SUMS", "https://example.com/a%20b/checksums.txt",
        "https://example.com/a%20b/SHA256SUMS.txt", "https://example.com/a%20b/tool.zip.sha512"]), string.Join(" ", places));
    Check(ChecksumFiles.Candidates(new Uri("https://example.com/")).Count == 0 && ChecksumFiles.Candidates(new Uri("https://example.com/folder/")).Count == 0, "an address that names no file");
    Check(ChecksumFiles.Worth("setup.exe") && ChecksumFiles.Worth("disc.iso") && !ChecksumFiles.Worth("film.mkv") && !ChecksumFiles.Worth("page"), "which files are worth a search");
}

static DownloadRecord[] ChecksumList(string folder, string sha)
{
    DownloadRecord Done(string id, string name) => new()
    {
        Id = id, Url = $"http://example.org/files/{name}", FileName = name, Folder = folder, Category = "Archives", Status = DownloadStatus.Completed,
        Size = 4 * KB, Received = 4 * KB, CreatedAt = new DateTime(2026, 12, 11, 9, 0, 0), CompletedAt = new DateTime(2026, 12, 11, 9, 1, 0),
    };
    var other = new string('0', 64);
    var md5 = new string('a', 32);
    var verified = Done("v1", "verified.zip");
    (verified.Checksum, verified.ChecksumFrom, verified.Hashes, verified.Verify) = ("sha256:" + sha, "You", new() { ["sha256"] = sha }, "Verified");
    var mismatch = Done("m1", "mismatch.zip");
    (mismatch.Checksum, mismatch.ChecksumFrom, mismatch.Hashes, mismatch.Verify) = ("sha256:" + other, "You", new() { ["sha256"] = sha }, "Mismatch");
    var listed = Done("s1", "listed.zip");
    (listed.Checksum, listed.ChecksumFrom, listed.ChecksumWhere, listed.Hashes) = ("sha256:" + sha, "File", "https://example.org/files/SHA256SUMS", new() { ["sha256"] = sha });
    var old = Done("l1", "old.zip");
    (old.Checksum, old.ChecksumFrom, old.Hashes) = ("md5:" + md5, "You", new() { ["md5"] = md5, ["sha256"] = sha });
    var unknown = Done("u1", "unknown.zip");
    (unknown.Checksum, unknown.ChecksumFrom, unknown.Verify, unknown.VerifyNote) = ("sha256:" + sha, "You", "Unknown", "Another program was using the file, so it couldn't be read.");
    var paused = new DownloadRecord
    {
        Id = "p1", Url = "http://example.org/files/later.zip", FileName = "later.zip", Folder = folder, Category = "Archives", Status = DownloadStatus.Paused,
        Size = 8 * MB, Received = MB, Resumable = true, Checksum = "sha256:" + sha, ChecksumFrom = "You", CreatedAt = new DateTime(2026, 12, 11, 9, 5, 0),
    };
    return [verified, mismatch, listed, old, unknown, Done("n1", "plain.zip"), paused];
}

static Task ChecksumShown()
{
    var sha = Sha("the file"u8);
    return OnUi(async (shell, queue, _) =>
    {
        DownloadItem Item(string id) => queue.Find(id)!;
        string[] ids = ["v1", "m1", "s1", "l1", "u1", "n1", "p1"];
        var status = ids.Select(id => Format.Status(Item(id))).ToArray();
        Check(status.SequenceEqual(["Complete, verified", "Checksum doesn't match", "Complete, intact", "Complete, intact", "Complete, not verified", "Complete", "Paused"]),
            string.Join(" | ", status));
        Check(Theme.TextForStatus(Item("v1")) == Theme.SuccessText && Theme.TextForStatus(Item("n1")) == Theme.SuccessText, "green: verified, and nothing to verify");
        Check(Theme.TextForStatus(Item("m1")) == Theme.DangerText && Theme.ForStatus(Item("m1")) == Theme.Danger, "red: it isn't the file it should be");
        Check(Theme.TextForStatus(Item("u1")) == Theme.WarningText, "yellow: not checked");

        var said = ids.Select(id => Format.Checksum(Item(id))).ToArray();
        foreach (var line in said) Console.WriteLine("      " + (line.Length > 0 ? line : "(nothing)"));
        Check(said[0] == "Verified: the file matches the SHA-256 you gave.", said[0]);
        Check(said[1].StartsWith("The file does not match the SHA-256 you gave.", StringComparison.Ordinal), said[1]);
        Check(said[2] == "Intact: the file matches the SHA-256 published next to it (SHA256SUMS on example.org).", said[2]);
        Check(said[3].StartsWith("Intact: the file matches the MD5 you gave. MD5 is an old kind of checksum", StringComparison.Ordinal), said[3]);
        Check(said[4] == "Not checked against the SHA-256 you gave. Another program was using the file, so it couldn't be read.", said[4]);
        Check(said[5] == "" && said[6] == "It will be checked against the SHA-256 you gave when it has finished.", said[6]);

        // Properties: three rows, there only when they have something to say.
        string[] rows = ["Checksum", "Expected checksum", "SHA-256"];
        Dictionary<string, string> Fields(string id)
        {
            var form = new PropertiesForm(shell, Item(id));
            ShowOffScreen(form);
            var fields = AllControls(form).OfType<TextBox>().Where(f => f.Visible).ToDictionary(f => f.AccessibilityObject.Name!, f => f.Text);
            form.Close();
            return fields;
        }
        var shown = Fields("v1");
        Check(shown["Checksum"] == said[0] && shown["Expected checksum"] == "SHA-256: " + sha && shown["SHA-256"] == sha, "Properties of a verified download");
        Check(!Fields("n1").Keys.Any(rows.Contains), "Properties shows empty checksum rows");
        Check(Fields("p1").Keys.Intersect(rows).SequenceEqual(["Checksum", "Expected checksum"]), "an unfinished download: what is expected, no hash yet");

        // The completion dialog of a file that doesn't match: a warning, and Enter doesn't open the file.
        var warning = new CompletedForm(shell, Item("m1"));
        ShowOffScreen(warning);
        var buttons = AllControls(warning).OfType<Button>().Where(b => b.Visible).Select(b => b.Text).ToList();
        Check(warning.Text == "Download finished, checksum doesn't match" && buttons.Contains("Download &again…") && buttons.Contains("De&lete file…"), warning.Text + ": " + string.Join(", ", buttons));
        Check(((Button)warning.AcceptButton!).Text == "Open &folder", "Enter opens a file that doesn't match its checksum");
        Check(AllControls(warning).OfType<Label>().Any(l => l.Text == said[1] && l.ForeColor == Theme.DangerText), "the warning is in the dialog, in red");
        Check(AllControls(warning).OfType<PictureBox>().Single().AccessibleName == "Warning", "the picture says Done");
        warning.Close();
        var fine = new CompletedForm(shell, Item("v1"));
        ShowOffScreen(fine);
        Check(fine.Text == "Download complete" && ((Button)fine.AcceptButton!).Text == "&Open", "a verified download is an ordinary finished one");
        Check(AllControls(fine).OfType<Label>().Any(l => l.Text == said[0] && l.ForeColor == Theme.SuccessText), "and its dialog says so, in green");
        Check(!AllControls(fine).OfType<Button>().Any(b => b.Text.Contains("again")), "no second download is offered for it");
        fine.Close();

        // The list: the Status column and the row's tooltip.
        var main = shell.MainWindow;
        ShowOffScreen(main);
        await Task.Delay(700); // the window fills its list from a 500 ms timer
        var list = Only<ListView>(main);
        var row = list.Items.Cast<ListViewItem>().Single(r => r.Text == "mismatch.zip");
        Check(row.SubItems[5].Text == "Checksum doesn't match" && row.ToolTipText.StartsWith(said[1], StringComparison.Ordinal), $"{row.SubItems[5].Text} / {row.ToolTipText}");
        Check(MenuItem(main, "Chec&ksum…") is { } item && !item.Enabled, "Checksum… with nothing selected");
        row.Selected = true;
        Check(MenuItem(main, "Chec&ksum…").Enabled, "Checksum… with a download selected");
    }, ChecksumList(@"C:\Downloads", sha));
}

static Task ChecksumWindow() => WithTemp(async folder =>
{
    var body = RandomNumberGenerator.GetBytes(3 * MB);
    var sha = Sha(body);
    foreach (var name in new[] { "plain.zip", "mismatch.zip" }) File.WriteAllBytes(Path.Join(folder, name), body);
    var (heard, copied) = (new List<string>(), new List<string>());
    string? clipboard = null;
    Announcer.Heard = (text, _) => heard.Add(text);
    Shell.ClipboardOverride = () => clipboard;
    Shell.CopyOverride = copied.Add;
    Shell.ConfirmOverride = (_, _) => true;
    try
    {
        await OnUi(async (shell, queue, _) =>
        {
            var plain = queue.Find("n1")!;
            var form = shell.ShowChecksum(plain);
            Check(ReferenceEquals(form, shell.ShowChecksum(plain)), "one Checksum window per download");
            ShowOffScreen(form);
            TextBox Box(string name) => AllControls(form).OfType<TextBox>().Single(b => b.AccessibilityObject.Name == name);
            Button Press(string text) => AllControls(form).OfType<Button>().Single(b => b.Text == text);
            Label Line(Color color) => AllControls(form).OfType<Label>().Where(l => l.Visible && l.ForeColor == color).Last();
            var (expected, actual) = (Box("Expected checksum"), Box("SHA-256 of the file"));
            Check(actual.Text == "Not worked out yet" && actual.ReadOnly && !Press("&Copy").Enabled, actual.Text);

            expected.Text = "hello";
            Check(expected.AccessibleDescription!.Contains("isn't a checksum") && Line(Theme.DangerText).Text == expected.AccessibleDescription, "what is wrong with the text is under the field, and read with it");
            Press("Check &now").PerformClick();
            Check(plain.Expected is null && !plain.Verifying && heard.Last().Contains("isn't a checksum"), "text that isn't a checksum was accepted");

            // Nothing expected: Check now works out the SHA-256, for showing and copying.
            expected.Text = "";
            Press("Check &now").PerformClick();
            await WaitUntil(() => !plain.Verifying && plain.Sha256 is not null, "the hash");
            form.ShowState();
            Check(actual.Text == sha && heard.Last() == "The SHA-256 is worked out.", $"{actual.Text} / {heard.Last()}");
            Press("&Copy").PerformClick();
            Check(copied.SequenceEqual([sha]) && heard.Last() == "SHA-256 copied", "Copy");

            // Paste reads what people copy, and a known hash answers at once.
            clipboard = "a picture of a cat";
            Press("&Paste").PerformClick();
            Check(expected.Text == "" && heard.Last() == "The clipboard doesn't hold a checksum.", heard.Last());
            clipboard = $"{sha.ToUpperInvariant()} *plain.zip\r\n";
            Press("&Paste").PerformClick();
            Check(expected.Text == sha && expected.AccessibleDescription == "Read as SHA-256.", $"{expected.Text} / {expected.AccessibleDescription}");
            var passes = 0;
            FileHasher.AfterBlock = (_, _) => Interlocked.Increment(ref passes);
            Press("Check &now").PerformClick();
            Check(plain.Verify == VerifyState.Verified && passes == 0, "a known hash is compared without reading the file again");
            Check(Line(Theme.SuccessText).Text == "Verified: the file matches the SHA-256 you gave." && heard.Last() == Line(Theme.SuccessText).Text, heard.Last());
            FileHasher.AfterBlock = null;

            // An old kind of checksum says what it can and can't show.
            expected.Text = new string('a', 32);
            Check(Line(Theme.WarningText).Text.StartsWith("Read as MD5. MD5 is an old kind of checksum", StringComparison.Ordinal), "MD5 without a word of caution");

            // A wrong value: red, with what can be done about it.
            expected.Text = new string('0', 64);
            Check(!Press("Download &again…").Visible, "a second download is offered before anything is wrong");
            Press("Check &now").PerformClick();
            Check(plain.Verify == VerifyState.Mismatch && Line(Theme.DangerText).Text.StartsWith("The file does not match", StringComparison.Ordinal), $"{plain.Verify}");
            Check(Press("Download &again…").Visible && Press("&Delete file…").Visible, "nothing is offered for a file that doesn't match");
            Check(File.Exists(plain.TargetPath), "the file is never deleted by itself");

            // The file is changed behind the app's back: what was known is forgotten when the window opens.
            form.Close();
            File.AppendAllText(plain.TargetPath!, "x");
            form = shell.ShowChecksum(plain);
            ShowOffScreen(form);
            await WaitUntil(() => plain.Sha256 is null, "the old hash to be forgotten");
            Check(plain.Verify == VerifyState.None && Format.Checksum(plain).Contains("changed after it was checked"), Format.Checksum(plain));
            form.Close();

            // Delete file…, after a question.
            var mismatch = queue.Find("m1")!;
            form = shell.ShowChecksum(mismatch);
            ShowOffScreen(form);
            Press("&Delete file…").PerformClick();
            await WaitUntil(() => queue.Find("m1") is null && !File.Exists(Path.Join(folder, "mismatch.zip")), "the file and its entry to go");
            Check(form.IsDisposed, "the window of a deleted download stays open");

            // An unfinished download: the value is saved, and compared when the download ends.
            var paused = queue.Find("p1")!;
            paused.Expect(null);
            form = shell.ShowChecksum(paused);
            ShowOffScreen(form);
            Check(Press("&Save").Visible && Box("SHA-256 of the file").Text == "Known when the download has finished", "an unfinished download");
            Box("Expected checksum").Text = $"sha512:{new string('c', 128)}";
            Press("&Save").PerformClick();
            Check(paused.Expected is { Algorithm: "sha512" } && form.IsDisposed && heard.Last().StartsWith("Saved. It will be checked against the SHA-512 you gave", StringComparison.Ordinal), heard.Last());
        }, ChecksumList(folder, sha));
    }
    finally
    {
        (Announcer.Heard, Shell.ClipboardOverride, Shell.CopyOverride, Shell.ConfirmOverride, FileHasher.AfterBlock) = (null, null, null, null, null);
    }
});

static async Task ChecksumNotices()
{
    var body = RandomNumberGenerator.GetBytes(1 * MB);
    using var server = new RangeServer(body);
    var notices = new List<(string Title, string Text)>();
    var quiet = Digest.QuietMs;
    Digest.QuietMs = 150;
    Shell.Noticed = (title, text) => { lock (notices) notices.Add((title, text)); };
    try
    {
        await OnUi(async (shell, queue, _) =>
        {
            var good = shell.Add(new AddRequest(server.BaseUrl + "/file", "good.bin", Checksum: Sha(body)), quiet: false)!;
            await WaitUntil(() => { lock (notices) return notices.Count == 1; }, "the first notice");
            var bad = shell.Add(new AddRequest(server.BaseUrl + "/file", "bad.bin", Checksum: new string('0', 64)), quiet: false)!;
            await WaitUntil(() => { lock (notices) return notices.Count == 2; }, "the second notice");
            Check(good.Verify == VerifyState.Verified && bad.Verify == VerifyState.Mismatch, $"{good.Verify}, {bad.Verify}");
            lock (notices)
            {
                Check(notices[0] == ("Download complete", "good.bin. Verified: the file matches the SHA-256 you gave."), $"{notices[0]}");
                Check(notices[1].Title == "Checksum doesn't match" && notices[1].Text.StartsWith("bad.bin. The file does not match the SHA-256 you gave.", StringComparison.Ordinal), $"{notices[1]}");
            }
            await Task.Delay(400);
            lock (notices) Check(notices.Count == 2, "a download that doesn't match is told once, and not also as a failure or a completion");
        });
    }
    finally
    {
        Shell.Noticed = null;
        Digest.QuietMs = quiet;
    }
}

static Task NewDownloadChecksum()
{
    var heard = new List<string>();
    string? clipboard = null;
    Announcer.Heard = (text, _) => heard.Add(text);
    Shell.ClipboardOverride = () => clipboard;
    var sha = Sha("the file"u8);
    return OnUi((shell, _, _) =>
    {
        try
        {
            var form = new AddDownloadForm(shell.Settings, new AddRequest("http://example.com/files/tool.exe"), shell.AppIcon);
            ShowOffScreen(form);
            var box = AllControls(form).OfType<TextBox>().Single(b => b.AccessibilityObject.Name == "Checksum");
            Button Press(string text) => AllControls(form).OfType<Button>().Single(b => b.Text == text);
            box.Text = sha[..40] + "zz";
            Press("&Start download").PerformClick();
            Check(form.Result is null && !form.IsDisposed && heard.Last().Contains("isn't a checksum"), "a download was added with a checksum that can't be read");
            clipboard = $"SHA256 ({"tool.exe"}) = {sha}";
            Press("&Paste").PerformClick();
            Check(box.Text == sha && box.AccessibleDescription == "Read as SHA-256. The file is checked when it has finished.", $"{box.Text} / {box.AccessibleDescription}");
            Press("&Start download").PerformClick();
            Check(form.Result is { Checksum: not null } result && Checksums.Parse(result.Checksum, out _) == new Checksum("sha256", sha), "the checksum goes with the request");

            var none = new AddDownloadForm(shell.Settings, new AddRequest("http://example.com/files/tool.exe", Checksum: "md5:" + new string('a', 32)), shell.AppIcon);
            ShowOffScreen(none);
            var filled = AllControls(none).OfType<TextBox>().Single(b => b.AccessibilityObject.Name == "Checksum");
            Check(filled.Text.StartsWith("md5:", StringComparison.Ordinal) && filled.AccessibleDescription!.Contains("old kind of checksum"), "a checksum handed over with the link is shown, with its caution");
            filled.Text = "";
            AllControls(none).OfType<Button>().Single(b => b.Text == "Download &later").PerformClick();
            Check(none.Result is { Checksum: null, StartNow: false }, "an empty field asks for no check");
        }
        finally { (Announcer.Heard, Shell.ClipboardOverride) = (null, null); }
        return Task.CompletedTask;
    });
}

// ---- Files that can't be read for a moment -------------------------------------------------------

/// <summary>Hold a file as another program can: nobody else may open it, or (<paramref name="reads"/>) others may read it but not replace it.</summary>
static FileStream Hold(string path, bool reads = false) =>
    new(path, FileMode.Open, FileAccess.Read, reads ? FileShare.ReadWrite : FileShare.None);

/// <summary>Files are given up on after this long instead of two seconds, while <paramref name="run"/> runs.</summary>
static async Task WithPatience(int ms, Func<Task> run)
{
    var before = Json.Patience;
    Json.Patience = TimeSpan.FromMilliseconds(ms);
    try { await run(); }
    finally { Json.Patience = before; }
}

/// <summary>A download of /file that was paused with at least <paramref name="bytes"/> on disk.</summary>
static async Task<DownloadItem> PausedDownload(RangeServer server, string dir, long bytes)
{
    var d = New(server.BaseUrl + "/file", dir, 4);
    var run = d.StartAsync();
    await WaitUntil(() => d.Received >= bytes, $"{bytes} bytes");
    await d.PauseAsync();
    await run;
    Check(d.Status == DownloadStatus.Paused, $"the first run ended as {d.Status}: {d.Error}");
    return d;
}

/// <summary>What is on disk for a download that isn't finished: to see that nothing was touched.</summary>
static string OnDisk(DownloadItem d) => string.Join("\n", new[] { ".part", ".part.dsm" }
    .Select(end => d.TargetPath + end).Select(path => File.Exists(path) ? Sha(File.ReadAllBytes(path)) : "none"));

/// <summary>A slow server: an 8 MB file takes about a second over four connections.</summary>
static RangeServer SlowServer(byte[] body) => new(body) { DelayFor = _ => 25 };

static async Task ProgressLockedForAMoment()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(async dir =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        var (had, sent, asked) = (d.Received, server.BytesServed, server.Requests);
        Task run;
        using (Hold(d.TargetPath + ".part.dsm"))
        {
            d = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName); // as after a restart of the app
            run = d.StartAsync();
            await Task.WhenAny(run, WaitUntil(() => server.Requests > asked, "a request"), Task.Delay(500)); // a run that doesn't wait asks at once
            Check(server.Requests == asked, "the server was asked before the progress could be read");
            Check(!run.IsCompleted, $"the run ended while the file was in use: {d.Error}");
        }
        await run;
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        var again = server.BytesServed - sent;
        Check(again < body.Length - had + 2 * MB, $"{had} bytes were on disk, yet {again} were downloaded");
    });
}

static async Task ProgressLockedForLong()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        foreach (var end in new[] { ".part.dsm", ".part" })
        {
            var (had, asked, disk) = (d.Received, server.Requests, OnDisk(d));
            using (Hold(d.TargetPath + end))
            {
                await d.StartAsync();
                Check(d.Status == DownloadStatus.Error && d.Error!.StartsWith("Another program is using", StringComparison.Ordinal) && d.Error.EndsWith("Nothing was lost: resume to try again.", StringComparison.Ordinal), $"{end} in use: {d.Status}, {d.Error}");
            }
            Check(d.Error!.Contains(end == ".part" ? "the part already downloaded" : "this download's progress file"), d.Error);
            Check(server.Requests == asked, "the server was asked although the progress couldn't be read");
            Check(OnDisk(d) == disk, $"{end} in use: something on disk changed");
            Check(d.Received == had, $"the download shows {d.Received} bytes instead of {had}");
        }
        var (before, served) = (d.Received, server.BytesServed);
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        var again = server.BytesServed - served;
        Check(again < body.Length - before + 2 * MB, $"{before} bytes were on disk, yet {again} were downloaded");
    }));
}

static async Task ProgressLockedUntilPause()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        using (Hold(d.TargetPath + ".part.dsm"))
        {
            var run = d.StartAsync();
            await WaitUntil(() => run.IsCompleted || (d.Status == DownloadStatus.Downloading && d.Received > 256 * KB), "an end or some bytes");
            await d.PauseAsync();
            await run;
        }
        var last = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName);
        await last.StartAsync();
        Check(last.Status == DownloadStatus.Completed, last.Error);
        Check(Same(body, last.TargetPath!), "the finished file has wrong bytes");
    }));
}

static async Task StartOverWithReader()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        foreach (var end in new[] { ".part.dsm", ".part" })
        {
            var (had, disk) = (d.Received, OnDisk(d));
            using (Hold(d.TargetPath + end, reads: true)) // an ordinary reader: the file can be read, not removed
            {
                Check(d.StartOver(), "start over");
                var run = d.StartAsync();
                await WaitUntil(() => run.IsCompleted || (d.Status == DownloadStatus.Downloading && d.Received > 256 * KB), "an end or some bytes");
                await d.PauseAsync();
                await run;
            }
            // What 1.9.1 did wrong shows in the file: a later resume must never finish with other bytes.
            Check(OnDisk(d) == disk, $"{end} in use: something on disk changed");
            Check(d.Received == had && d.Size == body.Length, $"the download shows {d.Received} of {d.Size} bytes instead of {had}");
        }
        // The old progress is still good: a copy of it is continued, as after a restart of the app.
        await WithTemp(async copy =>
        {
            foreach (var end in new[] { ".part.dsm", ".part" }) File.Copy(d.TargetPath + end, Path.Join(copy, d.FileName + end));
            var (had, before) = (d.Received, server.BytesServed);
            var kept = New(server.BaseUrl + "/file", copy, 4, fileName: d.FileName);
            await kept.StartAsync();
            Check(kept.Status == DownloadStatus.Completed && Same(body, kept.TargetPath!), $"the old progress continued: {kept.Status}, {kept.Error}");
            Check(server.BytesServed - before < body.Length - had + 2 * MB, $"{had} bytes were kept, yet {server.BytesServed - before} were downloaded");
        });
        var sent = server.BytesServed;
        await d.StartAsync(); // the same object still starts over, as it was told to
        Check(d.Status == DownloadStatus.Completed, d.Error);
        Check(Same(body, d.TargetPath!), "content differs");
        Check(server.BytesServed - sent >= body.Length, "the download was to start from the beginning");
        Check(d.FileName == "test file.bin" && Names(dir).SequenceEqual(["test file.bin"]), "leftover files: " + string.Join(", ", Names(dir)));
    }));
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        using (Hold(d.TargetPath + ".part.dsm", reads: true))
        {
            d.StartOver();
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Error && d.Error == "The old progress file can't be removed because another program is using it. Nothing was changed: resume to try again.", $"{d.Status}: {d.Error}");
        }
        var again = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName);
        await again.StartAsync();
        Check(again.Status == DownloadStatus.Completed && Same(body, again.TargetPath!), $"{again.Status}, {again.Error}: wrong bytes, or no file");
    }));
}

static async Task StartOverThatFails()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    var other = RandomNumberGenerator.GetBytes(6 * MB);
    await WithTemp(async dir =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        var (had, disk) = (d.Received, OnDisk(d));
        server.ReplaceAfter(server.Requests, other, "\"v2\""); // another file is there now, and it doesn't fit on the drive
        DiskSpace.FreeOverride = _ => 0;
        try
        {
            d.StartOver();
            await d.StartAsync();
        }
        finally { DiskSpace.FreeOverride = _ => null; }
        Check(d.Status == DownloadStatus.Error && d.Error!.Contains("free space"), $"{d.Status}: {d.Error}");
        Check(OnDisk(d) == disk, "a start over that failed before it began changed the disk");
        Check(d.Received == had && d.Size == body.Length, $"the download shows {d.Received} of {d.Size} bytes instead of {had} of {body.Length}");
        await d.StartAsync(); // still told to start over
        Check(d.Status == DownloadStatus.Completed && Same(other, d.TargetPath!), $"{d.Status}: {d.Error}");
    });
}

static async Task ProgressDamaged()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    foreach (var text in new[] { "{ \"version\": 1, \"size\": 83", "null", "", "{\"version\":1,\"size\":8388608,\"segments\":[{\"start\":0,\"end\":99,\"received\":50}]}" })
    {
        using var server = SlowServer(body);
        await WithTemp(async dir =>
        {
            var d = await PausedDownload(server, dir, 2 * MB);
            var had = d.Received;
            File.WriteAllText(d.TargetPath + ".part.dsm", text);
            var (disk, asked) = (OnDisk(d), server.Requests);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Error && d.Error == "This download's progress file is damaged, so the download can't continue where it stopped. Restart it from the beginning.", $"'{text}': {d.Status}, {d.Error}");
            Check(OnDisk(d) == disk && server.Requests == asked && d.Received == had, $"'{text}': something changed");
            d.StartOver();
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"'{text}': restarted, {d.Status}, {d.Error}");
        });
    }
}

static async Task StaleProgressOfOldVersion()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(async dir =>
    {
        // As 1.9.1 left it: the part was emptied and partly filled again, and the progress file is still the one from before.
        var d = await PausedDownload(server, dir, 6 * MB);
        var old = File.ReadAllBytes(d.TargetPath + ".part.dsm");
        d.StartOver();
        var run = d.StartAsync();
        await WaitUntil(() => d.Status == DownloadStatus.Downloading && d.Received > 512 * KB, "some bytes of the second run");
        await d.PauseAsync();
        await run;
        File.WriteAllBytes(d.TargetPath + ".part.dsm", old);
        var last = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName);
        await last.StartAsync();
        Check(last.Status == DownloadStatus.Completed, last.Error);
        Check(Same(body, last.TargetPath!), "the finished file has places that were never downloaded");
    });
}

static async Task OnlyWhatWasWritten()
{
    // The arithmetic: units of 64 KB, and the last one before a hole may be half written.
    const long U = 64 * KB;
    var saved = new List<SegmentState> { new(0, 10 * U - 1, 5 * U + 100), new(10 * U, 20 * U - 1, 3 * U), new(20 * U, 30 * U - 1, 0) };
    string Kept(params (long, long)[] written) => string.Join(" ", Segments.OnlyWritten(saved, written, (_, _) => true).Select(s => s.Received));
    var all = $"{5 * U + 100} {3 * U} 0";
    Check(Kept((0, 6 * U), (10 * U, 13 * U)) == all, "everything was written");
    Check(Kept((0, 13 * U)) == all, "one run over two ranges");
    Check(Kept((0, 3 * U), (4 * U, 6 * U), (10 * U, 13 * U)) == $"{2 * U} {2 * U} 0", "a hole in the first range: " + Kept((0, 3 * U), (4 * U, 6 * U), (10 * U, 13 * U)));
    Check(Kept((10 * U, 13 * U)) == $"0 {2 * U} 0", "the first range was never written: " + Kept((10 * U, 13 * U)));
    Check(Kept() == "0 0 0", "nothing was written");
    Check(ReferenceEquals(Segments.OnlyWritten(saved, [], (_, _) => false), saved), "a \"hole\" that holds data: the file system's answer is not used");

    // A file full of zeros: a zero that was written is a byte that is there.
    var body = new byte[8 * MB];
    using var server = SlowServer(body);
    await WithTemp(async dir =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        Check(File.GetAttributes(d.TargetPath + ".part").HasFlag(FileAttributes.SparseFile), "this test needs a drive with sparse files");
        var (had, sent) = (d.Received, server.BytesServed);
        var resumed = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName);
        long first = -1;
        resumed.StatusChanged += i => { if (i.Status == DownloadStatus.Downloading) first = i.Received; };
        await resumed.StartAsync();
        Check(resumed.Status == DownloadStatus.Completed && Same(body, resumed.TargetPath!), $"{resumed.Status}: {resumed.Error}");
        Check(first == had, $"{had} bytes of zeros were on disk, and the resume began at {first}");
        Check(server.BytesServed - sent < body.Length - had + 2 * MB, "the zeros were downloaded again");
    });
}

static async Task OrphanSidecar()
{
    var body = RandomNumberGenerator.GetBytes(2 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        var orphan = Path.Join(dir, "test file.bin.part.dsm");
        File.WriteAllText(orphan, "left behind");
        using (Hold(orphan, reads: true))
        {
            var d = New(server.BaseUrl + "/file", dir, 4);
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
            Check(Names(dir).SequenceEqual(["test file (1).bin", "test file.bin.part.dsm"]), "a name with a progress file nobody can remove: " + string.Join(", ", Names(dir)));
            Check(File.ReadAllText(orphan) == "left behind", "the progress file in use was changed");
        }
        var next = New(server.BaseUrl + "/file", dir, 4);
        await next.StartAsync();
        Check(next.FileName == "test file.bin" && Names(dir).SequenceEqual(["test file (1).bin", "test file.bin"]), "once it can be removed the name is free: " + string.Join(", ", Names(dir)));
    });
}

static async Task RebindWithLockedProgress()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        var (url, disk) = (d.Url, OnDisk(d));
        var address = new NewAddress(server.BaseUrl + "/file?sig=new");
        using (Hold(d.TargetPath + ".part.dsm"))
        {
            var refused = await d.RebindAsync(address);
            Check(refused.Outcome == RebindOutcome.Unreadable && refused.Message.StartsWith("Another program is using this download's progress file.", StringComparison.Ordinal), $"{refused.Outcome}: {refused.Message}");
            Check(d.Url == url, "a refused address was taken");
        }
        Check(OnDisk(d) == disk, "a refusal changed the disk");
        var taken = await d.RebindAsync(address);
        Check(taken.Ok && taken.HadProgress, $"{taken.Outcome}: {taken.Message}");

        File.WriteAllText(d.TargetPath + ".part.dsm", "{");
        disk = OnDisk(d);
        var unsure = await d.RebindAsync(new NewAddress(server.BaseUrl + "/file?sig=third"));
        Check(unsure.Ok && unsure.NeedsRestart && unsure.Message.Contains("Restart it from the beginning"), $"{unsure.Outcome}: {unsure.Message}");
        Check(OnDisk(d) == disk, "a damaged progress file was changed");
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && OnDisk(d) == disk, $"after a damaged progress file: {d.Status}, {d.Error}");
        d.StartOver();
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
    }));
}

static async Task PauseSavesThroughALock()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        d.SaveIntervalMs = long.MaxValue; // no save while it runs: the one that is seen below is the pause's own
        var run = d.StartAsync();
        await WaitUntil(() => d.Received >= 4 * MB, "4 MB");
        var sidecar = d.TargetPath + ".part.dsm";
        Check(!File.Exists(sidecar + ".tmp"), "a save before the pause");
        Task pause;
        using (Hold(sidecar, reads: true))
        {
            pause = d.PauseAsync();
            await WaitUntil(() => File.Exists(sidecar + ".tmp"), "the save that finds the file in use");
            Check(!pause.IsCompleted, "the pause gave up on its save at once");
        }
        await pause;
        await run;
        var saved = JsonDocument.Parse(File.ReadAllText(sidecar)).RootElement.GetProperty("segments").EnumerateArray().Sum(s => s.GetProperty("received").GetInt64());
        Check(saved == d.Received, $"{d.Received} bytes are on disk, and the progress file says {saved}");
    });
}

static async Task FileStates()
{
    await WithTemp(async dir =>
    {
        var file = Path.Join(dir, "some.json");
        Check(Json.TryRead<List<string>>(file).State == ReadState.Missing, "no such file");
        Check(Json.TryRead<List<string>>(Path.Join(dir, "none", "some.json")).State == ReadState.Missing, "no such folder");
        Check(Json.TryRead<List<string>>(dir).State == ReadState.Unreadable, "a folder can't be read as a file, and isn't missing");
        File.WriteAllText(file, "[\"a\"]");
        Check(Json.TryRead<List<string>>(file) is { State: ReadState.Read, Value: ["a"] }, "a file like the app's own");
        using (Hold(file, reads: true)) Check(Json.TryRead<List<string>>(file).State == ReadState.Read, "an ordinary reader gets in nobody's way");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite)) Check(Json.TryRead<List<string>>(file).State == ReadState.Read, "nor does a writer that shares");
        foreach (var bad in new[] { "", "null", "[\"a\"", "{}", "\0\0\0\0" })
        {
            File.WriteAllText(file, bad);
            Check(Json.TryRead<List<string>>(file) is { State: ReadState.Damaged, Error: not null }, $"'{bad}' is not what the app writes");
        }
        await WithPatience(300, async () =>
        {
            using var held = Hold(file);
            var read = await Json.ReadAsync<List<string>>(file);
            Check(read.State == ReadState.Unreadable && Json.InUse(read.Error), $"in use: {read.State}, {read.Error}");
            Check(Json.Why(read.Error, "some.json") == "Another program is using some.json.", Json.Why(read.Error, "some.json"));
        });
        // Another program writes the file: what is half written is never called damaged.
        var looks = 0;
        var written = await Json.PatientlyAsync(() => new ReadResult<List<string>>(++looks < 5 ? ReadState.Damaged : ReadState.Read) { Text = new string('x', looks) });
        Check(written.State == ReadState.Read && looks == 5, $"a file being written: {written.State} after {looks} looks");
        looks = 0;
        var broken = await Json.PatientlyAsync(() => new ReadResult<List<string>>(ReadState.Damaged) { Text = ++looks == 1 ? "x" : "y" });
        Check(broken.State == ReadState.Damaged && looks == 4, $"three equal answers: {broken.State} after {looks} looks");
    });
}

/// <summary>Run with a data folder of its own, as an app that was just started finds it.</summary>
static Task WithData(Func<string, Task> run) => WithTemp(async dir =>
{
    var before = AppPaths.DataDir;
    AppPaths.DataDir = Path.Join(dir, "data");
    Directory.CreateDirectory(AppPaths.DataDir);
    try { await run(dir); }
    finally { AppPaths.DataDir = before; }
});

static string ListFile() => Path.Join(AppPaths.DataDir, "downloads.json");

static string[] DataFiles(string start) => [.. Names(AppPaths.DataDir).Where(n => n.StartsWith(start, StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal))];

static DownloadQueue NewQueue(string dir) => new(new AppSettings { DownloadFolder = dir, SortByCategory = false, KeepAwake = false });

static Task ListLockedAtStart() => WithData(async dir =>
{
    Json.WriteAtomic(ListFile(), SampleList(dir).ToList());
    var saved = File.ReadAllText(ListFile());
    for (var session = 1; session <= 2; session++) // twice in a row: the first one's downloads are not lost to the second
    {
        var hold = Hold(ListFile());
        try
        {
            var queue = NewQueue(dir);
            queue.Load();
            if (session == 1) hold.Dispose(); // free again by the time the app saves: it still hasn't read the list
            var added = queue.Add(new AddRequest($"http://127.0.0.1:9/added{session}.bin", StartNow: false, StartAt: DateTime.Now.AddMinutes(-1)));
            // The schedule waits for the list: a run that Windows cut short is not taken for one that is over.
            (queue.Settings.Schedule.RunOpen, queue.Settings.Schedule.LastStart) = (true, DateTime.Now);
            using (var scheduler = new Scheduler(queue)) scheduler.Tick();
            Check(queue.Settings.Schedule.RunOpen, "the scheduled run was ended before its downloads were known");
            Check(added.StartAt is null, "what was added meanwhile keeps its own start time");
            await queue.ShutdownAsync();
        }
        finally { hold.Dispose(); }
        Check(File.ReadAllText(ListFile()) == saved, $"session {session}: the list was written over by a session that never read it");
    }
    var again = NewQueue(dir);
    again.Load();
    Check(again.Items.Count == 6, $"{again.Items.Count} downloads instead of 4 and the 2 that were added");
    Check(again.Items.Take(4).Select(i => i.Id).SequenceEqual(["a1", "a2", "a3", "a4"]), "the saved downloads come first");
    await again.ShutdownAsync();
    Check(DataFiles("downloads").SequenceEqual(["downloads.json"]), "files left: " + string.Join(", ", DataFiles("downloads")));
    var last = NewQueue(dir);
    last.Load();
    Check(last.Items.Select(i => i.Id).SequenceEqual(again.Items.Select(i => i.Id)), "the added downloads are in the list for good");
});

static async Task ListReadLater()
{
    FileStream? hold = null;
    var told = new List<(string Title, string Text)>();
    Shell.Noticed = (title, text) => told.Add((title, text));
    try
    {
        await WithPatience(300, () => OnUiFrom(_ =>
        {
            hold = Hold(ListFile());
            return null;
        }, async (shell, queue, _) =>
        {
            Check(queue.Items.Count == 0, "the list is in use");
            var list = Only<ListView>(shell.MainWindow);
            await WaitUntil(() => told.Count > 0, "the notice");
            Check(told[0] is ("Your download list can't be read right now", "Another program is using downloads.json. The list appears as soon as it can be read, and what you add meanwhile is kept."), $"{told[0]}");
            await WaitUntil(() => list.AccessibleDescription == $"{told[0].Title}. {told[0].Text}", "the empty list to say why");
            var added = queue.Add(new AddRequest("http://127.0.0.1:9/added.bin", StartNow: false));
            await WaitUntil(() => list.Items.Count == 1, "the added download in the window");
            await WaitUntil(() => DataFiles("downloads-unsaved").Length == 1, "the added download on disk");
            hold!.Dispose();
            await WaitUntil(() => list.Items.Count == 5, "the list in the window");
            Check(!queue.Unread, "the list was read");
            Check(queue.Items.Select(i => i.Id).SequenceEqual(["a1", "a2", "a3", "a4", added.Id]), "the saved downloads come first: " + string.Join(" ", queue.Items.Select(i => i.Id)));
            Check(DataFiles("downloads").SequenceEqual(["downloads.json"]), "files left: " + string.Join(", ", DataFiles("downloads")));
            Check(Json.Read<List<DownloadRecord>>(ListFile())!.Count == 5, "the whole list is saved");
            Check(told.Count == 1, "said more than once: " + string.Join("; ", told));
        }, SampleList()));
    }
    finally
    {
        Shell.Noticed = null;
        hold?.Dispose();
    }
}

static async Task ListDamaged()
{
    const string Broken = "[ { \"id\": \"a1\", \"url\": \"http://exa";
    var told = new List<(string Title, string Text)>();
    Shell.Noticed = (title, text) => told.Add((title, text));
    try
    {
        await OnUiFrom(_ =>
        {
            File.WriteAllText(ListFile(), Broken);
            return null;
        }, async (shell, queue, _) =>
        {
            queue.Add(new AddRequest("http://127.0.0.1:9/added.bin", StartNow: false));
            await WaitUntil(() => told.Count > 0, "the notice");
            var kept = DataFiles("downloads-damaged");
            Check(kept.Length == 1 && File.ReadAllText(Path.Join(AppPaths.DataDir, kept[0])) == Broken, "the damaged list was not kept as it was");
            Check(told.SequenceEqual([("Your download list was damaged", $"It was kept as {kept[0]} in the app's data folder. The list starts empty.")]), string.Join("; ", told));
            Check(queue.Items.Count == 1 && !queue.Unread, "the session goes on with what was added");
            Check(Json.Read<List<DownloadRecord>>(ListFile())!.Count == 1 && DataFiles("downloads").Length == 2, "files: " + string.Join(", ", DataFiles("downloads")));
        });
    }
    finally { Shell.Noticed = null; }
}

static Task ListSaveRetried() => WithData(async dir =>
{
    bool Saved(int count) => Json.TryRead<List<DownloadRecord>>(ListFile()).Value?.Count == count;
    Json.WriteAtomic(ListFile(), new List<DownloadRecord>());
    var queue = NewQueue(dir);
    queue.Load();
    using (Hold(ListFile(), reads: true)) // it can be read, not replaced
    {
        queue.Add(new AddRequest("http://127.0.0.1:9/one.bin", StartNow: false));
        await WaitUntil(() => File.Exists(ListFile() + ".tmp"), "the save that finds the list in use");
    }
    await WaitUntil(() => Saved(1), "the next try", 6);

    Task exit;
    File.Delete(ListFile() + ".tmp");
    using (Hold(ListFile(), reads: true))
    {
        queue.Add(new AddRequest("http://127.0.0.1:9/two.bin", StartNow: false));
        exit = queue.ShutdownAsync();
        await WaitUntil(() => File.Exists(ListFile() + ".tmp"), "the last save that finds the list in use");
    }
    await exit;
    Check(Saved(2), "the last download was lost at exit");
});

static async Task ResumeAfterUpdateWaits()
{
    var body = RandomNumberGenerator.GetBytes(MB);
    using var server = new RangeServer(body);
    FileStream? hold = null;
    string Resume() => Path.Join(AppPaths.DataDir, "resume-after-update.json");
    try
    {
        await WithPatience(300, () => OnUiFrom(dir =>
        {
            Json.WriteAtomic(ListFile(), new List<DownloadRecord> { new() { Id = "u1", Url = server.BaseUrl + "/file", Folder = dir, Status = DownloadStatus.Paused } });
            Json.WriteAtomic(Resume(), new List<string> { "u1" });
            hold = Hold(ListFile());
            return null;
        }, async (shell, queue, _) =>
        {
            shell.ResumeAfterUpdate();
            Check(File.Exists(Resume()), "forgotten while the list couldn't be read");
            hold!.Dispose();
            await WaitUntil(() => queue.Find("u1") is not null, "the list");
            await WaitUntil(() => queue.Find("u1")!.Status == DownloadStatus.Completed, "the download that the update interrupted");
            Check(!File.Exists(Resume()), "used once");
        }));
    }
    finally { hold?.Dispose(); }
}

/// <summary>Settings unlike the defaults in every kind of value.</summary>
static AppSettings OddSettings(string dir) => new()
{
    DownloadFolder = dir, SortByCategory = false, DefaultConnections = 5, MaxConcurrent = 7, GlobalSpeedLimit = 12345 * KB, PreferIPv4 = false,
    OtherNetworks = ["x"], MarkDownloads = false, FindChecksums = false, MonitorClipboard = false, ShowProgressWindow = false,
    ShowCompletionDialog = false, CloseToTray = false, KeepAwake = false, BrowserIntegration = false, Theme = "Light", CheckForUpdates = false,
    AutoInstallUpdates = true, UpdateCheckHours = 24, LastUpdateCheck = new DateTime(2026, 12, 1, 10, 0, 0), DpiMode = "PerMonitorV2",
    Schedule = new() { StartEnabled = true, StartTime = new(3, 15), LateStartMinutes = 5, LastStart = DateTime.Now, Wake = false },
};

static string SettingsFile() => Path.Join(AppPaths.DataDir, "settings.json");

static Task SettingsLockedAtStart() => WithData(async dir =>
{
    OddSettings(dir).Save();
    var saved = File.ReadAllText(SettingsFile());
    // In use for a moment: waited for.
    Task<AppSettings> load;
    using (Hold(SettingsFile()))
    {
        load = Task.Run(AppSettings.Load);
        await Task.WhenAny(load, Task.Delay(300)); // a start that doesn't wait is over at once
        Check(!load.IsCompleted, "the settings were given up on at once");
    }
    var settings = await load;
    Check(settings is { MaxConcurrent: 7, Unread: false } && JsonSerializer.Serialize(settings, Json.Options) == saved, "the settings after a short wait");

    // In use for longer: the defaults, which are never saved over the file.
    await WithPatience(300, async () =>
    {
        using (Hold(SettingsFile()))
        {
            settings = AppSettings.Load();
            Check(settings is { Unread: true, MaxConcurrent: 3 }, "the defaults while the file is in use");
            Check(!await settings.ReadAgainAsync(() => false) && settings.Unread, "still in use");
        }
        settings.MaxConcurrent = 1; // changed meanwhile, and refused
        var refused = "";
        try { settings.Save(); }
        catch (IOException ex) { refused = ex.Message; }
        Check(refused == "Another program is using settings.json. Changes to Options aren't saved until it can be read.", $"refused with '{refused}'");
        Check(File.ReadAllText(SettingsFile()) == saved, "the settings were written over");
        Check(!await settings.ReadAgainAsync(() => true) && settings is { Unread: true, MaxConcurrent: 1 }, "nothing changes under an open Options window");
        var schedule = settings.Schedule;
        Check(await settings.ReadAgainAsync(() => false) && !settings.Unread, "read as soon as it can be");
        Check(JsonSerializer.Serialize(settings, Json.Options) == saved, "every setting is the file's:\n" + JsonSerializer.Serialize(settings, Json.Options));
        Check(!ReferenceEquals(settings.Schedule, schedule), "the schedule is the file's");
        settings.Save();
        Check(File.ReadAllText(SettingsFile()) == saved, "saved again as they were");
    });
});

static async Task SettingsReadLater()
{
    FileStream? hold = null;
    var told = new List<(string Title, string Text)>();
    Shell.Noticed = (title, text) => told.Add((title, text));
    try
    {
        await WithPatience(300, () => OnUiFrom(dir =>
        {
            OddSettings(dir).Save();
            hold = Hold(SettingsFile());
            return AppSettings.Load();
        }, async (shell, queue, _) =>
        {
            Check(shell.Settings.MaxConcurrent == 3, "the settings are in use");
            await WaitUntil(() => told.Count > 0, "the notice");
            Check(told[0] is ("Your settings can't be read right now", "Another program is using settings.json. The app uses its default settings until it can be read. Changes to Options aren't saved until then."), $"{told[0]}");
            shell.Scheduler.Tick();
            Check(queue.SpeedLimit == 0 && shell.Scheduler.Status() == "", "the defaults meanwhile");
            hold!.Dispose();
            await WaitUntil(() => !shell.Settings.Unread, "the settings");
            Check(queue.SpeedLimit == 12345 * KB && queue.Settings.MaxConcurrent == 7, $"the limit in force is {queue.SpeedLimit}");
            await WaitUntil(() => shell.Scheduler.Status().StartsWith("Next start", StringComparison.Ordinal), "the schedule");
            Check(new OptionsForm(shell, OptionsTab.Scheduler) is { } options && AllControls(options).OfType<TimeBox>().First().Value == new TimeOnly(3, 15), "Options shows the file's schedule");
            Check(Json.Read<AppSettings>(SettingsFile()) is { MaxConcurrent: 7, Schedule.StartEnabled: true }, "the file kept its values");
            Check(told.Count == 1, "said more than once: " + string.Join("; ", told));
        }));
    }
    finally
    {
        Shell.Noticed = null;
        hold?.Dispose();
        Http.PreferIPv4 = true; // the odd settings were in force for a moment
        (NetLinks.Chosen, MarkOfTheWeb.Enabled, ChecksumFiles.Enabled) = ([], false, false);
    }
}

static async Task SettingsDamaged()
{
    const string Broken = "{ \"maxConcurrent\": 7, ";
    var told = new List<(string Title, string Text)>();
    Shell.Noticed = (title, text) => told.Add((title, text));
    try
    {
        await OnUiFrom(dir =>
        {
            File.WriteAllText(SettingsFile(), Broken);
            var settings = AppSettings.Load();
            (settings.DownloadFolder, settings.CheckForUpdates, settings.MarkDownloads) = (dir, false, false);
            return settings;
        }, async (shell, _, _) =>
        {
            Check(!shell.Settings.Unread && shell.Settings.MaxConcurrent == 3, "the defaults, which may be saved");
            var kept = DataFiles("settings-damaged");
            Check(kept.Length == 1 && File.ReadAllText(Path.Join(AppPaths.DataDir, kept[0])) == Broken, "the damaged settings were not kept as they were");
            await WaitUntil(() => told.Count > 0, "the notice");
            Check(told.SequenceEqual([("Your settings were damaged", $"They were kept as {kept[0]} in the app's data folder. The app uses its default settings.")]), string.Join("; ", told));
            shell.Settings.Save();
            Check(Json.Read<AppSettings>(SettingsFile()) is { MaxConcurrent: 3 }, "new settings are saved");
        });
    }
    finally { Shell.Noticed = null; }
}

static async Task FilesOfOldVersion()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = new RangeServer(body);
    await WithData(async dir =>
    {
        var folder = JsonSerializer.Serialize(dir);
        // Written out as 1.9.1 saves them, so that a change of the format shows here.
        File.WriteAllText(SettingsFile(), $$"""
            { "downloadFolder": {{folder}}, "sortByCategory": false, "defaultConnections": 6, "maxConcurrent": 2, "globalSpeedLimit": 0,
              "preferIPv4": true, "useOtherNetworks": false, "otherNetworks": [], "useMeteredNetworks": false, "markDownloads": false, "findChecksums": false,
              "monitorClipboard": false, "launchOnStartup": false, "showProgressWindow": false, "showCompletionDialog": false, "closeToTray": true,
              "keepAwake": false, "browserIntegration": false, "theme": "Light", "checkForUpdates": false, "autoInstallUpdates": false, "updateCheckHours": 6,
              "lastUpdateCheck": "2026-12-20T10:00:00.1234567+05:30",
              "schedule": { "startEnabled": false, "startTime": "01:00:00", "stopEnabled": false, "stopTime": "07:00:00", "days": "All", "onceOn": null, "whenDone": "Nothing",
                "wake": false, "limits": [], "lateStartMinutes": 60, "lastStart": null, "lastStop": null, "runOpen": false }, "dpiMode": "SystemAware" }
            """);
        File.WriteAllText(ListFile(), $$"""
            [ { "id": "f1", "url": "{{server.BaseUrl}}/file", "fileName": "old.bin", "suggestedName": null, "folder": {{folder}}, "category": "Other", "status": "Paused",
                "size": {{body.Length}}, "received": {{3 * MB}}, "connections": 2, "speedLimit": 0, "resumable": true, "error": null, "createdAt": "2026-12-20T10:00:00+05:30",
                "completedAt": null, "lastTryAt": null, "headers": {}, "firstAddress": null, "refreshedAt": null, "linkExpired": false, "startAt": null, "checksum": null,
                "checksumFrom": null, "checksumWhere": null, "hashes": null, "verify": null, "verifyNote": null, "checkedSize": null, "checkedWrite": null, "oneNetwork": false, "secrets": null } ]
            """);
        var part = body.ToArray();
        Array.Clear(part, 3 * MB, MB);
        File.WriteAllBytes(Path.Join(dir, "old.bin.part"), part);
        File.WriteAllText(Path.Join(dir, "old.bin.part.dsm"), $$"""
            { "version": 1, "url": "{{server.BaseUrl}}/file", "size": {{body.Length}}, "eTag": "\u0022v1\u0022", "lastModified": null,
              "segments": [ { "start": 0, "end": {{2 * MB - 1}}, "received": {{2 * MB}} }, { "start": {{2 * MB}}, "end": {{4 * MB - 1}}, "received": {{MB}} } ] }
            """);
        var settings = AppSettings.Load();
        Check(settings is { DefaultConnections: 6, MaxConcurrent: 2, Theme: "Light", LastUpdateCheck: not null, Unread: false }, "the settings");
        var queue = new DownloadQueue(settings);
        queue.Load();
        var d = queue.Items.Single();
        Check(d is { Id: "f1", Status: DownloadStatus.Paused, Received: 3 * MB }, "the list");
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
        Check(server.BytesServed < MB + 512 * KB, $"{server.BytesServed} bytes were downloaded for the missing 1 MB");
        await queue.ShutdownAsync();
    });
}

static async Task SilentConnectionHandedOver()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    foreach (var quiet in new long[] { 0, 2 * MB, 6 * MB }) // the first, a middle and the last of four ranges
    {
        var asked = 0;
        using var server = new RangeServer(body)
        {
            // The connection for this range gets headers and no byte. The one that takes the range over is slow, so the pause comes before its end.
            FaultFor = r => !r.Probe && r.Start == quiet && Interlocked.Increment(ref asked) == 1 ? RangeServer.Fault.HeadersOnly : RangeServer.Fault.None,
            DelayBy = r => r.Start / (2 * MB) == quiet / (2 * MB) ? 150 : 40,
        };
        await WithTemp(async dir =>
        {
            var d = New(server.BaseUrl + "/file", dir, 4);
            var run = d.StartAsync();
            await WaitUntil(() => Volatile.Read(ref asked) >= 2, "another connection to take the whole range over");
            var before = d.Received;
            await WaitUntil(() => d.Received > before + 128 * KB, "some bytes of it");
            Check(d.SnapshotSegments().All(s => s.End >= s.Start), "the map shows a range without a byte in it");
            await d.PauseAsync();
            await run;
            Check(d.Status == DownloadStatus.Paused, $"{d.Status}: {d.Error}");
            var saved = Json.TryRead<ResumeState>(d.TargetPath + ".part.dsm").Value!.Segments;
            Check(saved.All(s => s.End >= s.Start) && saved.Sum(s => s.Received) == d.Received, $"range at {quiet}: saved as {string.Join(" ", saved)}");
            var (had, sent) = (d.Received, server.BytesServed);
            var resumed = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName);
            await resumed.StartAsync();
            Check(resumed.Status == DownloadStatus.Completed, $"range at {quiet}: {resumed.Status}, {resumed.Error}");
            Check(Same(body, resumed.TargetPath!), "content differs");
            Check(server.BytesServed - sent < body.Length - had + 2 * MB, $"{had} bytes were on disk, yet {server.BytesServed - sent} were downloaded");
        });
    }
}

static async Task EmptyRangesOfOldVersion()
{
    // 1.9.1 wrote the ranges that a silent connection had handed over whole: no length, nothing received.
    SegmentState Empty(long at) => new(at, at - 1, 0);
    List<SegmentState> plain = [new(0, 99, 99), new(100, 199, 100), new(200, 299, 0)];
    List<SegmentState> odd = [Empty(0), Empty(0), plain[0], Empty(100), plain[1], plain[2], Empty(200), Empty(300)];
    Check(Segments.AreValid(odd, 300), "ranges without a byte say nothing wrong");
    Check(Segments.Tidy(odd).SequenceEqual(plain), "without them: " + string.Join(" ", Segments.Tidy(odd)));
    Check(!Segments.AreValid([Empty(0)], 300) && !Segments.AreValid([Empty(0), Empty(300)], 300), "nothing but empty ranges");
    Check(!Segments.AreValid([new(0, 99, 0), Empty(100), new(150, 299, 0)], 300), "a gap behind an empty range");
    Check(!Segments.AreValid([new(0, 199, 0), Empty(100), new(100, 299, 0)], 300), "an overlap beside an empty range");
    Check(!Segments.AreValid([new(0, 299, 0), new(100, 98, 0)], 300) && !Segments.AreValid([new(0, 299, 0), new(100, 99, -1)], 300)
        && !Segments.AreValid([new(0, 299, 0), Empty(301)], 300) && !Segments.AreValid([Empty(-1), new(0, 299, 0)], 300), "ranges that no version wrote");
    // It could also count the last write of a range that had just handed it over.
    List<SegmentState> twice = [new(0, 99, 100 + 64 * KB), new(100, 99, 64 * KB), new(100, 299, 7)];
    Check(Segments.AreValid(twice, 300) && Segments.Tidy(twice).SequenceEqual([new(0, 99, 100), new(100, 299, 7)]), "a little more than its length: " + string.Join(" ", Segments.Tidy(twice)));
    Check(!Segments.AreValid([new(0, 99, 101 + 64 * KB), new(100, 299, 7)], 300), "much more than its length");
    Check(Segments.SamplePlan(odd, 8, 16, _ => 0).SequenceEqual(Segments.SamplePlan(plain, 8, 16, _ => 0)), "the bytes compared with another address");
    Check(Segments.OnlyWritten(odd, [(0, 300)], (_, _) => true).SequenceEqual(odd), "no hole");

    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    await WithTemp(async dir =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        var sidecar = d.TargetPath + ".part.dsm";
        var state = Json.TryRead<ResumeState>(sidecar).Value!;
        state.Segments = [Empty(0), .. state.Segments.SelectMany(s => new[] { s, Empty(s.End + 1) })];
        File.WriteAllText(sidecar, JsonSerializer.Serialize(state, Json.Options));
        var (had, sent) = (d.Received, server.BytesServed);
        var resumed = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName);
        await resumed.StartAsync();
        Check(resumed.Status == DownloadStatus.Completed, $"{resumed.Status}: {resumed.Error}");
        Check(Same(body, resumed.TargetPath!), "content differs");
        Check(server.BytesServed - sent < body.Length - had + 2 * MB, $"{had} bytes were on disk, yet {server.BytesServed - sent} were downloaded");
    });
}

static async Task FinishedFileInUse()
{
    var body = RandomNumberGenerator.GetBytes(4 * MB);
    using var server = SlowServer(body);
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        d.SetSpeedLimit(512 * KB); // not finished before everything is in place
        var run = d.StartAsync();
        await WaitUntil(() => d.Received > 256 * KB, "some bytes");
        // Another download of the same name, paused: it holds "test file (1).bin".
        var other = New(server.BaseUrl + "/file", dir, 4);
        var second = other.StartAsync();
        await WaitUntil(() => other.Received > 256 * KB, "some bytes of the other download");
        await other.PauseAsync();
        await second;
        Check(!run.IsCompleted && other.FileName == "test file (1).bin", $"the test came too late: {other.FileName}");
        var disk = OnDisk(other);
        File.WriteAllText(d.TargetPath!, "someone else's"); // the name is taken before the end
        using (Hold(d.TargetPath + ".part", reads: true)) // it can be written, not renamed
        {
            d.SetSpeedLimit(0);
            await run;
        }
        Check(d.Status == DownloadStatus.Error && d.Error == "The finished file can't get its name because another program is using it. Nothing was lost: resume to try again.", $"{d.Status}: {d.Error}");
        Check(d.FileName == "test file.bin", $"the file is still test file.bin.part, and the download is called {d.FileName}");
        Check(OnDisk(other) == disk, "the other download's part was touched");

        var sent = server.BytesServed;
        var again = New(server.BaseUrl + "/file", dir, 4, fileName: d.FileName); // the app was restarted
        await again.StartAsync();
        Check(again.Status == DownloadStatus.Completed && Same(body, again.TargetPath!), $"{again.Status}: {again.Error}");
        Check(server.BytesServed - sent < 256 * KB, $"{server.BytesServed - sent} bytes of a finished part were downloaded again");
        Check(again.FileName == "test file (2).bin" && File.ReadAllText(d.TargetPath!) == "someone else's", $"the name {again.FileName}");
        Check(OnDisk(other) == disk, "the other download's part was touched");
        await other.StartAsync();
        Check(other.Status == DownloadStatus.Completed && other.FileName == "test file (1).bin" && Same(body, other.TargetPath!), $"{other.Status}: {other.Error}");
        Check(Names(dir).SequenceEqual(["test file (1).bin", "test file (2).bin", "test file.bin"]), "files: " + string.Join(", ", Names(dir)));
    }));
    await WithTemp(async dir =>
    {
        var d = New(server.BaseUrl + "/file", dir, 4);
        d.SetSpeedLimit(512 * KB);
        var run = d.StartAsync();
        await WaitUntil(() => d.Received > 256 * KB, "some bytes");
        using (Hold(d.TargetPath + ".part", reads: true))
        {
            d.SetSpeedLimit(0);
            await WaitUntil(() => run.IsCompleted || d.Received == body.Length, "the last byte");
            await Task.WhenAny(run, Task.Delay(500)); // a run that doesn't wait is over at once
            Check(!run.IsCompleted, $"given up at once: {d.Status}, {d.Error}");
        }
        await run;
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!) && Names(dir).Length == 1, $"{d.Status}: {d.Error}");
    });
}

static async Task PartInUseBeforeTransfer()
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    // As Properties opens it while it looks at the progress: the part can be read, but not taken over for writing.
    static Microsoft.Win32.SafeHandles.SafeFileHandle Look(DownloadItem d) =>
        File.OpenHandle(d.TargetPath + ".part", FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
    await WithTemp(async dir =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        var (had, sent, asked) = (d.Received, server.BytesServed, server.Requests);
        Task run;
        using (Look(d))
        {
            run = d.StartAsync();
            await WaitUntil(() => run.IsCompleted || server.Requests > asked, "the first request");
            await Task.WhenAny(run, Task.Delay(500)); // a run that doesn't wait is over by now
            Check(!run.IsCompleted, $"given up at once: {d.Status}, {d.Error}");
        }
        await run;
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
        Check(server.BytesServed - sent < body.Length - had + 2 * MB, "what was on disk was downloaded again");
    });
    await WithTemp(dir => WithPatience(300, async () =>
    {
        var d = await PausedDownload(server, dir, 5 * MB);
        var (had, disk) = (d.Received, OnDisk(d));
        using (Look(d)) await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error == "Another program is using the part already downloaded. Nothing was lost: resume to try again.", $"{d.Status}: {d.Error}");
        Check(OnDisk(d) == disk && d.Received == had, "a run that never began changed something");
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
    }));
}

static async Task DriveNotConnected()
{
    var letter = "ZYXWVUTSRQPONM".First(c => DriveInfo.GetDrives().All(d => d.Name[0] != c));
    var file = $@"{letter}:\AppData\downloads.json";
    Check(Json.TryRead<List<string>>(file) is { State: ReadState.Unreadable, Error: DirectoryNotFoundException }, "a drive that isn't there says nothing about the file");
    var kept = "";
    try { Json.Remove(file); }
    catch (DirectoryNotFoundException) { kept = "not confirmed"; }
    Check(kept == "not confirmed", "a file on a drive that isn't there counts as removed");
    var root = Path.GetPathRoot(Path.GetTempPath())!;
    Check(Json.TryRead<List<string>>(Path.Join(root, "no such folder", Path.GetRandomFileName(), "downloads.json")).State == ReadState.Missing, "a folder that isn't there, on a drive that is");

    // A download whose drive is unplugged: nothing is asked, and what the list shows stays.
    using var server = new RangeServer(new byte[MB]);
    await WithPatience(300, async () =>
    {
        var d = new DownloadItem(new DownloadRecord { Url = server.BaseUrl + "/file", Folder = $@"{letter}:\Downloads", FileName = "a.bin", Size = MB, Received = MB / 2, Resumable = true, Status = DownloadStatus.Paused });
        await d.StartAsync();
        Check(d.Status == DownloadStatus.Error && d.Error!.StartsWith("The part already downloaded can't be read", StringComparison.Ordinal) && d.Error.EndsWith("Nothing was lost: resume to try again.", StringComparison.Ordinal), $"{d.Status}: {d.Error}");
        Check(server.Requests == 0 && d.Received == MB / 2, $"{server.Requests} requests, and the download shows {d.Received} bytes");
    });
}

static async Task HolesOnShares()
{
    Check(Native.IsLocal(Path.GetTempPath()), "the drive of the temporary folder");
    Check(!Native.IsLocal(@"\\server\share\a.part") && !Native.IsLocal(@"\\?\UNC\server\share\a.part"), "a share");
    var letter = "ZYXWVUTSRQPONM".First(c => DriveInfo.GetDrives().All(d => d.Name[0] != c));
    Check(!Native.IsLocal($@"{letter}:\a.part"), "a drive that isn't there");

    await WithTemp(async dir =>
    {
        // The same folder as a share on this PC. Windows offers that to administrators only.
        var share = $@"\\127.0.0.1\{dir[0]}${dir[2..]}";
        if (!Directory.Exists(share))
        {
            Console.WriteLine("      (no share to try the rest of this test with)");
            return;
        }
        // Zeros that were received, and a part that says they were never written: on a drive of this PC that is believed, on a share not.
        var body = new byte[4 * MB];
        using var server = new RangeServer(body) { DelayFor = _ => 5 };
        foreach (var (folder, begins) in new[] { (dir, 0L), (share, 3L * MB) })
        {
            var part = Path.Join(dir, "a.bin.part");
            using (var file = new FileStream(part, FileMode.Create, FileAccess.ReadWrite))
            {
                Native.TryMarkSparse(file.SafeFileHandle);
                file.SetLength(body.Length);
            }
            Check(File.GetAttributes(part).HasFlag(FileAttributes.SparseFile), "this test needs a drive with sparse files");
            Json.WriteAtomic(part + ".dsm", new ResumeState { Url = server.BaseUrl + "/file", Size = body.Length, ETag = "\"v1\"", Segments = [new(0, body.Length - 1, 3 * MB)] });
            var d = New(server.BaseUrl + "/file", folder, 1, fileName: "a.bin");
            long first = -1;
            d.StatusChanged += i => { if (i.Status == DownloadStatus.Downloading) first = i.Received; };
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed && Same(body, Path.Join(dir, "a.bin")), $"{folder}: {d.Status}, {d.Error}");
            Check(first == begins, $"{folder}: the transfer began at {first} instead of {begins}");
            File.Delete(Path.Join(dir, "a.bin"));
        }
    });
}

/// <summary>An app started and closed again: load the list, do something, exit. Returns the ids it had after loading.</summary>
static async Task<string> Session(string dir, Func<DownloadQueue, Task> run, bool wait = false)
{
    var queue = NewQueue(dir);
    queue.Load();
    if (wait) await queue.ReadAgainAsync();
    var ids = string.Join(" ", queue.Items.Select(i => i.Id));
    await run(queue);
    await queue.ShutdownAsync();
    return ids;
}

static AddRequest Later(string name) => new($"http://127.0.0.1:9/{name}.bin", StartNow: false);

static Task ListNeverWritable() => WithData(dir => WithPatience(200, async () =>
{
    Json.WriteAtomic(ListFile(), SampleList(dir).ToList());
    var saved = File.ReadAllText(ListFile());
    string x = "", y = "", z = "";
    var hold = Hold(ListFile(), reads: true); // it can be read, not replaced
    try
    {
        await Session(dir, async queue =>
        {
            await queue.RemoveAsync(queue.Find("a2")!, false);
            queue.SetOneNetwork(queue.Find("a3")!, true);
            x = queue.Add(Later("x")).Id;
        });
        Check(File.ReadAllText(ListFile()) == saved && DataFiles("downloads-").Length == 1, "files after the first exit: " + string.Join(", ", DataFiles("downloads")));
        // The list still can't be written: the second session goes on from the first one's list, and leaves its own.
        var had = await Session(dir, async queue =>
        {
            Check(queue.Find("a3")!.OneNetwork, "a newer fact was lost");
            await queue.RemoveAsync(queue.Find(x)!, false);
            y = queue.Add(Later("y")).Id;
        });
        Check(had == $"a1 a3 a4 {x}", $"the second session had {had}");
        Check(DataFiles("downloads-").Length == 1, "files after the second exit: " + string.Join(", ", DataFiles("downloads")));
        // And a third one can't even read it.
        hold.Dispose();
        hold = Hold(ListFile());
        had = await Session(dir, queue => Task.FromResult(z = queue.Add(Later("z")).Id));
        Check(had == "", $"the third session had {had}");
    }
    finally { hold.Dispose(); }
    var last = "";
    for (var i = 0; i < 2; i++)
    {
        last = await Session(dir, queue => Task.FromResult(queue.Find("a3")!.OneNetwork ? 0 : throw new CheckFailed("a newer fact was lost")));
        Check(last == $"a1 a3 a4 {y} {z}", $"the list in the end: {last}");
        Check(DataFiles("downloads").SequenceEqual(["downloads.json"]), "files left: " + string.Join(", ", DataFiles("downloads")));
    }
}));

static Task WholeListOutOfDate() => WithData(dir => WithPatience(200, async () =>
{
    string x = "", y = "";
    async Task Unwritable(Func<DownloadQueue, Task> run)
    {
        using (Hold(ListFile(), reads: true)) await Session(dir, run);
    }
    void Fresh()
    {
        foreach (var file in DataFiles("downloads")) File.Delete(Path.Join(AppPaths.DataDir, file));
        Json.WriteAtomic(ListFile(), SampleList(dir).ToList());
    }

    // The list was written since by a version that doesn't know the file: what it says wins, and what it lacks is added.
    Fresh();
    await Unwritable(queue =>
    {
        queue.SetOneNetwork(queue.Find("a3")!, true);
        return Task.FromResult(x = queue.Add(Later("x")).Id);
    });
    Json.WriteAtomic(ListFile(), SampleList(dir).Skip(2).ToList());
    var had = await Session(dir, queue => Task.FromResult(queue.Find("a3")!.OneNetwork ? throw new CheckFailed("an older fact won") : 0));
    Check(had.Split(' ').Order().SequenceEqual(new[] { "a1", "a2", "a3", "a4", x }.Order()), $"a list written since: {had}");

    // In use at the next start: the older downloads.json isn't taken for the list, and the session goes on when it can be read.
    Fresh();
    await Unwritable(queue => queue.RemoveAsync(queue.Find("a2")!, false));
    var whole = Path.Join(AppPaths.DataDir, DataFiles("downloads-whole").Single());
    var later = NewQueue(dir);
    using (Hold(whole))
    {
        later.Load();
        Check(later.Unread && later.Items.Count == 0 && later.UnreadWhy.Contains(Path.GetFileName(whole)), $"read past the newer list: {later.Items.Count} downloads, {later.UnreadWhy}");
        await later.ReadAgainAsync();
        Check(later.Unread, "still in use");
    }
    await later.ReadAgainAsync();
    Check(!later.Unread && later.Items.Select(i => i.Id).SequenceEqual(["a1", "a3", "a4"]), "read later: " + string.Join(" ", later.Items.Select(i => i.Id)));
    await later.ShutdownAsync();

    // It was taken in and can't be deleted: nothing in it comes back once it was removed.
    foreach (var kind in new[] { "whole", "unsaved" })
    {
        Fresh();
        if (kind == "whole") await Unwritable(queue => Task.FromResult(y = queue.Add(Later("y")).Id));
        else using (Hold(ListFile())) await Session(dir, queue => Task.FromResult(y = queue.Add(Later("y")).Id));
        var file = Path.Join(AppPaths.DataDir, DataFiles("downloads-" + kind).Single());
        using (Hold(file, reads: true)) had = await Session(dir, queue => queue.RemoveAsync(queue.Find(y)!, false));
        Check(had == $"a1 a2 a3 a4 {y}", $"{kind}: {had}");
        had = await Session(dir, _ => Task.CompletedTask);
        Check(had == "a1 a2 a3 a4", $"{kind}: a removed download came back: {had}");
        Check(DataFiles("downloads").SequenceEqual(["downloads.json"]), $"{kind}: files left: " + string.Join(", ", DataFiles("downloads")));
    }

    // Damaged: it is put away, and downloads.json is what is left.
    Fresh();
    File.WriteAllText(Path.Join(AppPaths.DataDir, "downloads-whole-20261222-184500.json"), "{ \"instead\": ");
    had = await Session(dir, _ => Task.CompletedTask, wait: true);
    Check(had == "a1 a2 a3 a4" && DataFiles("downloads-damaged").Length == 1 && DataFiles("downloads").Length == 2, $"damaged: {had}; {string.Join(", ", DataFiles("downloads"))}");
}));

static Task RemovedWhileUnread() => WithData(async dir =>
{
    Json.WriteAtomic(ListFile(), SampleList(dir).ToList());
    var queue = NewQueue(dir);
    DownloadItem added;
    using (Hold(ListFile()))
    {
        queue.Load();
        added = queue.Add(Later("x"));
        await WaitUntil(() => DataFiles("downloads-unsaved").Length == 1, "the added download on disk");
        await queue.RemoveAsync(added, false); // the file still has it for half a second
    }
    await queue.ReadAgainAsync();
    var ids = string.Join(" ", queue.Items.Select(i => i.Id));
    await queue.ShutdownAsync();
    Check(ids == "a1 a2 a3 a4", $"a removed download came back from this session's own file: {ids}");
    Check(DataFiles("downloads").SequenceEqual(["downloads.json"]), "files left: " + string.Join(", ", DataFiles("downloads")));
});

static Task DamagedListAtExit() => WithData(async dir =>
{
    const string Broken = "[ { \"id\": \"a1\", \"url\": \"http://exa";
    File.WriteAllText(ListFile(), Broken);
    var queue = NewQueue(dir);
    queue.Load();
    var look = queue.ReadAgainAsync(); // takes three looks before it says "damaged"
    await queue.ShutdownAsync();
    await look;
    Check(File.ReadAllText(ListFile()) == Broken && DataFiles("downloads").Length == 1, "put away while the app was closing, and nobody was told: " + string.Join(", ", DataFiles("downloads")));
    var next = NewQueue(dir);
    next.Load();
    await next.ReadAgainAsync();
    Check(next.DamagedCopy is not null && DataFiles("downloads-damaged").SequenceEqual([next.DamagedCopy]), "the next start puts it away and can say so");
    await next.ShutdownAsync();
});

static Task ScheduleWithoutList() => WithData(async dir =>
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    static DateTime At(int hour, int minute, int second = 0) => new(2026, 12, 22, hour, minute, second);

    // The app starts at a time with a list in use that has one paused download, and ticks once.
    async Task Case(DateTime begins, ScheduleSettings schedule, Func<ManualClock, DownloadQueue, Scheduler, List<string>, Func<Task<DownloadItem>>, Task> run)
    {
        Json.WriteAtomic(ListFile(), new List<DownloadRecord> { new() { Id = "s1", Url = server.BaseUrl + "/file", Folder = dir, SpeedLimit = 200 * KB, Status = DownloadStatus.Paused } });
        var clock = new ManualClock(begins);
        var queue = new DownloadQueue(new AppSettings { DownloadFolder = dir, SortByCategory = false, KeepAwake = false, Schedule = schedule }, clock);
        var hold = Hold(ListFile());
        var said = new List<string>();
        try
        {
            queue.Load();
            using var scheduler = new Scheduler(queue);
            scheduler.Said += (text, _) => said.Add(text);
            scheduler.Tick();
            await run(clock, queue, scheduler, said, async () =>
            {
                hold.Dispose();
                await queue.ReadAgainAsync();
                Check(!queue.Unread, "the list was read");
                scheduler.Tick();
                return queue.Find("s1")!;
            });
            await queue.ShutdownAsync();
        }
        finally { hold.Dispose(); }
    }

    // A stop, a limit and the wake timer need no list.
    await Case(At(6, 59, 50), new() { StartEnabled = true, StartTime = new(1, 0), LastStart = At(1, 0), StopEnabled = true, StopTime = new(7, 0), LastStop = At(7, 0).AddDays(-1), Wake = true,
        Limits = [new() { From = new(6, 0), To = new(6, 59, 55), BytesPerSecond = 300 * KB }, new() { From = new(6, 59, 55), To = new(8, 0), BytesPerSecond = 400 * KB }] }, async (clock, queue, scheduler, said, read) =>
    {
        Check(queue.SpeedLimit == 300 * KB, $"the limit of the hour: {queue.SpeedLimit}");
        Check(scheduler.WakeAtUtc == At(1, 0).AddDays(1) - Scheduler.WakeLead, $"the PC is woken at {scheduler.WakeAtUtc}");
        var added = queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "added.bin"));
        await WaitUntil(() => added.Received > 0, "bytes of the added download");
        clock.Set(At(7, 0, 5));
        scheduler.Tick();
        Check(queue.SpeedLimit == 400 * KB, $"the limit of the next hour: {queue.SpeedLimit}");
        await WaitUntil(() => added.Status == DownloadStatus.Paused, "the scheduled stop");
        Check(said.Contains("Scheduled stop: the downloads are paused."), string.Join("; ", said));
        var saved = await read();
        clock.Set(At(7, 0, 6));
        scheduler.Tick();
        Check(saved.Status == DownloadStatus.Paused && added.Status == DownloadStatus.Paused && !scheduler.Running, $"after the list was read: {saved.Status}, {added.Status}");
        Check(said.Count(t => t.StartsWith("Scheduled stop", StringComparison.Ordinal)) == 1, "stopped twice: " + string.Join("; ", said));
    });

    // A start waits for the list, and happens once.
    await Case(At(0, 59, 50), new() { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), LastStop = At(0, 0), LastStart = At(0, 0) }, async (clock, queue, scheduler, said, read) =>
    {
        clock.Set(At(1, 0, 5));
        scheduler.Tick();
        Check(queue.Settings.Schedule.LastStart == At(0, 0) && said.Count == 0, $"a start without a list was noted as done: {queue.Settings.Schedule.LastStart}, {string.Join("; ", said)}");
        clock.Set(At(1, 40));
        var saved = await read();
        Check(scheduler.Running && saved.Status != DownloadStatus.Paused && queue.Settings.Schedule.LastStart == At(1, 0), $"the start that waited: {saved.Status}, {string.Join("; ", said)}");
        await WaitUntil(() => saved.Received > 0, "bytes");
        await saved.PauseAsync();
        clock.Set(At(1, 41));
        scheduler.Tick();
        Check(saved.Status == DownloadStatus.Paused && said.Count == 1, $"started twice: {saved.Status}, {string.Join("; ", said)}");
    });

    // Its stop has passed too when the list is there: it is over.
    await Case(At(0, 59, 50), new() { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(1, 30), LastStop = At(0, 0), LastStart = At(0, 0) }, async (clock, queue, scheduler, said, read) =>
    {
        foreach (var time in new[] { At(1, 0, 5), At(1, 30, 5) })
        {
            clock.Set(time);
            scheduler.Tick();
        }
        var saved = await read();
        Check(saved.Status == DownloadStatus.Paused && !scheduler.Running, $"started after its stop: {saved.Status}");
        Check(said is [var one] && one.EndsWith("was missed: the download list couldn't be read.", StringComparison.Ordinal), string.Join("; ", said));
    });

    // A run that a restart of Windows cut short continues when the list is there, unless its stop has passed meanwhile.
    foreach (var over in new[] { false, true })
        await Case(At(6, 0), new() { StartEnabled = true, StartTime = new(1, 0), StopEnabled = true, StopTime = new(7, 0), LastStop = At(0, 0), LastStart = At(1, 0), RunOpen = true }, async (clock, queue, scheduler, said, read) =>
        {
            Check(queue.Settings.Schedule.RunOpen && !scheduler.Running, "the run was ended before its downloads were known");
            clock.Set(over ? At(7, 0, 5) : At(6, 1));
            scheduler.Tick();
            Check(queue.Settings.Schedule.RunOpen, "the run was ended before its downloads were known");
            var saved = await read();
            Check(scheduler.Running == !over && queue.Settings.Schedule.RunOpen == !over && saved.Status == DownloadStatus.Paused == over, $"stop passed: {over}; {saved.Status}, {string.Join("; ", said)}");
        });
});

static Task KeptNamesUsedOnce() => WithData(dir => WithPatience(100, async () =>
{
    // The clock stands still, as in one second: the name of a file that was taken in and deleted must not be used again.
    var clock = new ManualClock(new DateTime(2026, 12, 22, 18, 45, 0));
    async Task<string> Run(Func<DownloadQueue, Task> run)
    {
        var queue = new DownloadQueue(new AppSettings { DownloadFolder = dir, SortByCategory = false, KeepAwake = false }, clock);
        queue.Load();
        var had = string.Join(" ", queue.Items.Select(i => i.Id));
        await run(queue);
        await queue.ShutdownAsync();
        return had;
    }
    string x = "", y = "";
    Json.WriteAtomic(ListFile(), new List<DownloadRecord>());
    using (Hold(ListFile())) await Run(queue => Task.FromResult(x = queue.Add(Later("x")).Id));
    var first = DataFiles("downloads-unsaved").Single();
    using (Hold(ListFile(), reads: true)) Check(await Run(_ => Task.CompletedTask) == x, "the second session"); // its whole list holds the first file
    using (Hold(ListFile())) await Run(queue => Task.FromResult(y = queue.Add(Later("y")).Id));
    Check(DataFiles("downloads-unsaved").Single() != first, "a name was used twice: " + first);
    var had = await Run(_ => Task.CompletedTask);
    Check(had == $"{x} {y}", $"added in a session that couldn't read the list, and lost: {had} instead of {x} {y}");
    var early = Path.GetFileName(Json.Fresh(ListFile(), "whole", clock.Local));
    var late = Path.GetFileName(Json.Fresh(ListFile(), "whole", clock.Local.AddMilliseconds(1)));
    Check(string.CompareOrdinal(early, late) < 0 && Regex.IsMatch(early, "^downloads-whole-20261222-184500-000-[a-z0-9]{6}\\.json$"), $"{early}, {late}");
}));

static Task NoSharedParts() => WithData(dir => WithPatience(200, async () =>
{
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = SlowServer(body);
    async Task<DownloadItem> Part(DownloadQueue queue)
    {
        var d = queue.Add(new AddRequest(server.BaseUrl + "/file", FileName: "x.bin", Folder: dir));
        await WaitUntil(() => d.Received > 2 * MB, "bytes");
        await d.PauseAsync();
        return d;
    }
    foreach (var kind in new[] { "whole", "unsaved" })
    {
        foreach (var file in DataFiles("downloads")) File.Delete(Path.Join(AppPaths.DataDir, file));
        Json.WriteAtomic(ListFile(), new List<DownloadRecord>());
        using (Hold(ListFile(), reads: kind == "whole")) await Session(dir, async queue => await Part(queue));
        var kept = Path.Join(AppPaths.DataDir, DataFiles("downloads-" + kind).Single());
        var second = "";
        using (new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.Read)) // it can be neither deleted nor emptied
            await Session(dir, async queue =>
            {
                await queue.RemoveAsync(queue.Items.Single(), false);
                var d = await Part(queue); // the same link again: the name is free
                Check(d.FileName == "x.bin", $"{kind}: {d.FileName}");
                second = d.Id;
            });
        await Session(dir, async queue =>
        {
            Check(queue.Items.Count == 2, $"{kind}: {queue.Items.Count} entries"); // the file couldn't be told that the first was removed
            var d = queue.Find(second)!;
            var ghost = queue.Items.Single(i => i != d);
            Check(ghost is { FileName: null, Received: 0, DisplayName: "x.bin" } && d.FileName == "x.bin", $"{kind}: both have {ghost.FileName}, {ghost.Received} bytes");
            var disk = OnDisk(d);
            await queue.RemoveAsync(ghost, false);
            Check(OnDisk(d) == disk && disk.Split('\n').All(f => f != "none"), $"{kind}: removing one deleted the other's part");
            var sent = server.BytesServed;
            var had = d.Received;
            await d.StartAsync();
            Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!) && server.BytesServed - sent < body.Length - had + 2 * MB, $"{kind}: {d.Status}, {d.Error}");
        });
        File.Delete(Path.Join(dir, "x.bin"));
    }

    // Who keeps the name: a finished download and an unfinished one can both have it, and a cancelled one has no part.
    var folder = dir.ToUpperInvariant() + Path.DirectorySeparatorChar;
    DownloadRecord Entry(string id, string name, DownloadStatus status, string? at = null) =>
        new() { Id = id, Url = "http://127.0.0.1:9/" + id, FileName = name, Folder = at ?? dir, Status = status, Size = 10, Received = 5 };
    Json.WriteAtomic(ListFile(), new List<DownloadRecord> { Entry("l1", "done.bin", DownloadStatus.Completed), Entry("l2", "part.bin", DownloadStatus.Error), Entry("l3", "gone.bin", DownloadStatus.Cancelled) });
    Json.WriteAtomic(Path.Join(AppPaths.DataDir, "downloads-unsaved-20261222-184500.json"), new List<DownloadRecord>
    {
        Entry("k1", "done.bin", DownloadStatus.Paused), Entry("k2", "PART.bin", DownloadStatus.Paused, folder), Entry("k3", "gone.bin", DownloadStatus.Paused), Entry("k4", "own.bin", DownloadStatus.Paused),
    });
    await Session(dir, queue =>
    {
        var names = string.Join(" ", queue.Items.Select(i => $"{i.Id}:{i.FileName ?? "-"}:{i.Received}"));
        Check(names == "l1:done.bin:5 l2:part.bin:5 l3:-:0 k1:done.bin:5 k2:-:0 k3:gone.bin:5 k4:own.bin:5", names);
        return Task.CompletedTask;
    });
}));

static Task KeptFilePutAwayAtExit() => WithData(async dir =>
{
    // In use until the app closes: the exit waits for it, or the next start would bring back what was removed.
    Json.WriteAtomic(ListFile(), new List<DownloadRecord>());
    var kept = Path.Join(AppPaths.DataDir, "downloads-unsaved-20261222-184500.json");
    Json.WriteAtomic(kept, SampleList(dir).Take(1).ToList());
    Task exit;
    using (new FileStream(kept, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        var queue = NewQueue(dir);
        queue.Load();
        await queue.RemoveAsync(queue.Items.Single(), false);
        exit = queue.ShutdownAsync();
        await Task.WhenAny(exit, Task.Delay(300)); // an exit that doesn't wait is over by now
        Check(!exit.IsCompleted, "the app closed while the file was in use");
    }
    await exit;
    Check(DataFiles("downloads").SequenceEqual(["downloads.json"]), "files left: " + string.Join(", ", DataFiles("downloads")));
    Check(await Session(dir, _ => Task.CompletedTask) == "", "a removed download came back");
});

static async Task EveryByteCountsOnce()
{
    // A range is split again and again while its connection writes, so that a split meets every moment of a write.
    var body = RandomNumberGenerator.GetBytes(8 * MB);
    using var server = new RangeServer(body);
    await WithTemp(async dir =>
    {
        for (var round = 0; round < 30; round++)
        {
            var d = New(server.BaseUrl + "/file", Path.Join(dir, round.ToString(CultureInfo.InvariantCulture)), 1);
            d.SetSpeedLimit(64 * MB);
            var run = d.StartAsync();
            var more = Task.Run(() =>
            {
                while (!run.IsCompleted && d.Received == 0) Thread.Yield();
                for (var count = 2; count <= 32 && !run.IsCompleted; count++)
                {
                    d.SetConnections(count); // each of them takes a part of what the others have left
                    for (var i = 0; i < 200; i++) d.SnapshotConnections(); // keeps the lock busy: the writers have to wait for it
                }
            });
            await Task.WhenAll(run, more);
            Check(d.Status == DownloadStatus.Completed && Same(body, d.TargetPath!), $"{d.Status}: {d.Error}");
            Check(d.Received == body.Length, $"round {round}: {d.Received} bytes counted for a file of {body.Length}");
        }
    });
}

/// <summary>A check in a test that did not hold: its message says what was found instead.</summary>
internal sealed class CheckFailed(string message) : Exception(message);
