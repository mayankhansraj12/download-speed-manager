# Getting help

- **Something doesn't work?** Check the [open issues](https://github.com/mayankhansraj12/download-speed-manager/issues)
  first, then [report a bug](https://github.com/mayankhansraj12/download-speed-manager/issues/new?template=bug_report.yml).
  Include the version from **Help → About** and, if the app showed an error, the end of
  `%APPDATA%\DownloadSpeedManager\errors.log`.
- **Have an idea?** [Suggest a feature](https://github.com/mayankhansraj12/download-speed-manager/issues/new?template=feature_request.yml).
- **Found a security problem?** Please don't post it publicly; follow [SECURITY.md](SECURITY.md).
- **Want to contribute?** Start with [CONTRIBUTING.md](CONTRIBUTING.md).

## Common questions

**Windows says "Windows protected your PC" when I run the installer.**
Releases aren't code-signed yet. Choose **More info → Run anyway**. You can check the file against
`SHA256SUMS.txt` on the release page, and updates after the first install don't show this warning.

**The browser extension says "App not found".**
Make sure Download Speed Manager is installed and **Options → Browser → Catch downloads** is on, then
reload the extension in `chrome://extensions` or `edge://extensions`.

**The extension shows an older version than the app.**
It updates itself within about a minute of an app update; opening its menu does it at once. If the menu
says the browser loads it from another folder, remove the extension on the browser's extensions page and
add the folder that **Options → Browser → Open extension folder** opens. If the app's **Options → Browser**
says the browser still runs the background part of an older version, open the extension's menu once.
In Chrome the extension only runs while **Developer mode** is on.

**A download is stuck or slower than expected.**
Some servers limit connections. The app lowers the connection count automatically when a server refuses
extra connections; you can also set it per download in the New download dialog.

**My download says "Waiting for the network" or "Waiting for the server".**
The connection or the server went away. The download continues by itself when it is back, also after
the PC wakes from sleep. It gives up after 24 hours without a network or 10 minutes without the server,
and keeps what it downloaded, so **Resume** continues from there. If you are on a network with a sign-in
page (hotels, trains), sign in in your browser.

**A download says "Another program is using this download's progress file".**
The app keeps what it has downloaded in a file next to the download (its name ends in `.part.dsm`), and
another program, often a backup, sync or antivirus program, has that file open for itself alone. The app
waits about two seconds, then stops instead of starting over. Nothing was lost: press **Resume** when the
other program is done. If it happens often, exclude the download folder in that program.

**It says my download list or my settings can't be read right now.**
Another program is using `downloads.json` or `settings.json` in the app's data folder. The app leaves the file
alone and reads it as soon as it can. Downloads you add meanwhile are kept; changes to Options are not. A
file that was damaged is kept in the same folder with `-damaged-` in its name.

**A download says HTTP 403 (or 401, 404, 410) and won't resume.**
The link has probably expired: many sites hand out links that work for minutes or hours. Choose **Refresh
address…** on the download and paste a new link, or keep that window open and start the same download again
in your browser: it appears in the window instead of as a new download. Adding the new link as usual works
too, when it is on the same site: *New download* offers **Continue that download**.

**Refresh address says "another version of the file".**
The new link reports a different version tag (ETag) or date than the part already downloaded. The app never
joins two versions of a file, because the result would look complete and be wrong. Use a link to the same
version, or choose **Restart from the beginning…**.

**Resume says the address gives a different file.**
Since 1.6.0, Resume no longer throws away what is downloaded when the address now gives another file. Give
the download a new link with **Refresh address…**, or choose **Restart from the beginning…** to download the
file as it is now.

**The browser's download didn't appear in the Refresh address window.**
The extension only takes downloads it would catch anyway: catching must be on, the file type in its list and
the file above its minimum size, and Alt must not be held. Otherwise paste the link (the browser's downloads
page has *Copy download link*), or right-click the link and choose **Download with Download Speed Manager**.
A download that doesn't fit the waiting one (another size and name) opens *New download* instead.

**The PC went to sleep anyway.**
**Options → General → Keep the PC awake** only stops the sleep that follows inactivity. Closing the lid,
the power button and **Start → Sleep** still put the PC to sleep, and a laptop on battery may sleep a few
minutes after its usual time. It also lets the PC sleep while battery saver is on, and after a download
has waited 5 minutes for the network. Downloads continue when the PC wakes up.

**A scheduled start didn't happen.**
The app must be running at that time: turn on **Options → General → Start Download Speed Manager when
Windows starts**. If the PC was asleep, the start runs when it wakes, as long as the pause time has not
passed (or within an hour, when there is no pause time). **Options → Scheduler** shows the next start.

**The PC didn't wake up for a scheduled start.**
**Wake the PC from sleep for a start** asks Windows; Windows decides. The line under the box says what
your power plan allows. Wake timers are usually off on battery, a PC that is shut down is never woken,
and some laptops (Modern Standby) don't wake for programs at all. The app must be running when the PC
goes to sleep.

**The PC didn't shut down after the downloads.**
It doesn't when someone else is signed in, when a program had unsaved work (Windows then asks, and
waits), when you paused the downloads yourself, or when a download is still waiting for the network.
The choice in **Tools → When downloads finish** is for one time.

**There is no "Sleep" in the list.**
Your PC uses Modern Standby, which a program can't start. Choose **Hibernate**, or let the PC go to
standby by itself: nothing keeps it awake once the downloads have ended.

**A download says "Checksum doesn't match".**
The file was kept; nothing was deleted. The row's tooltip and **Downloads → Checksum…** say whose
checksum it was compared with. If you typed or pasted it, check that it is the one for this exact file
and version, then correct it in the Checksum window: the file isn't read again. If it came from the
server or from a file such as SHA256SUMS, the list on the server may be out of date. If the checksum is
right, the file is damaged or is not the file you wanted: use **Download again…**.

**What is the difference between "verified" and "intact"?**
"Verified" is said when the file matches a SHA-256, SHA-384 or SHA-512 that you gave, or that the
download's own site named when it sent the download on to another server. "Intact" is said when it
matches what the server that sent the file says about it, or an MD5 or SHA-1: the file arrived
undamaged, which is worth knowing, but the same server could have changed both.

**Verifying takes a long time.**
The whole file is read once. On a hard disk or a network drive a large file takes minutes. **Pause** (in
the progress window: **Skip check**) ends the check and keeps the finished file; **Downloads →
Checksum… → Check now** does it later.

**How do I get the SHA-256 of a file I downloaded?**
Select it, **Downloads → Checksum…**, press Enter, then **Copy**. Properties shows it too once it is
known.

**I turned on "Use other networks" and downloads are no faster.**
Open the progress window: the row **Networks** says what each network is doing. Two connections to the
same router share one line, and the page in Options says so. A server may limit the speed per account,
or refuse a second address: the row then reads "not used" with the reason. Downloads under 16 MB and
downloads that can't be resumed use one network.

**A network is listed as "metered".**
Phones, mobile modems and networks Windows calls metered cost money per megabyte for many people. They
are used only when **Use metered networks too** is ticked, and never while a speed limit is set. If a
network is not metered for you, say so in Windows: **Settings → Network & internet**, the network,
**Metered connection**. A phone is always treated as metered.

**It says a VPN is on and no other network is used.**
A connection sent over another network would not go through the VPN. The app never does that. Turn the
VPN off for the download, or leave it at one network.

**A site logged me out, or complains about my address.**
Some sites tie a sign-in to one address. Select the download, **Downloads → Use one network only**, or
turn the feature off in **Options → Networks**.

**"Not enough free space".**
The file doesn't fit on the drive of the download folder. Free up space and press **Resume**, or remove
the download and add it again with a folder on another drive. The app keeps 200 MB free on the drive
Windows runs from.

**The app doesn't talk to my screen reader the way I expect.**
It was checked with Narrator and NVDA. The app speaks only for a finished or failed download, an update, and
the result of a key you pressed, never for progress. When a window of the app is in front, the sentence is
spoken; otherwise Windows shows a notification, which your screen reader reads if its notifications are on.
To report a problem, say which screen reader and version you use, and paste what it said: in NVDA,
**Tools → Speech viewer** shows it as text.

**Text looks soft on my second screen.**
The app draws for the scale of the main screen, and Windows stretches it on a screen with another scale. Two
ways to get sharp text: in the app's **Properties → Compatibility → Change high DPI settings**, tick
**Override high DPI scaling behavior** and choose **Application**; or add `"dpiMode": "PerMonitorV2"` to
`settings.json` in the app's data folder and restart the app. Both are being tried: if a window then looks
wrong (rows, columns or icons of the wrong size), please report it with a picture.

**I installed an update but still see the old version.**
Only one copy of the app runs at a time. If an older copy is still running from another folder, exit it
from its notification-area icon, then start the app from the Start menu.
