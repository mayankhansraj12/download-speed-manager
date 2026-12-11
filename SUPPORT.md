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

**A download is stuck or slower than expected.**
Some servers limit connections. The app lowers the connection count automatically when a server refuses
extra connections; you can also set it per download in the New download dialog.

**My download says "Waiting for the network" or "Waiting for the server".**
The connection or the server went away. The download continues by itself when it is back, also after
the PC wakes from sleep. It gives up after 24 hours without a network or 10 minutes without the server,
and keeps what it downloaded, so **Resume** continues from there. If you are on a network with a sign-in
page (hotels, trains), sign in in your browser.

**The PC went to sleep anyway.**
**Options → General → Keep the PC awake** only stops the sleep that follows inactivity. Closing the lid,
the power button and **Start → Sleep** still put the PC to sleep, and a laptop on battery may sleep a few
minutes after its usual time. It also lets the PC sleep while battery saver is on, and after a download
has waited 5 minutes for the network. Downloads continue when the PC wakes up.

**"Not enough free space".**
The file doesn't fit on the drive of the download folder. Free up space and press **Resume**, or remove
the download and add it again with a folder on another drive. The app keeps 200 MB free on the drive
Windows runs from.

**I installed an update but still see the old version.**
Only one copy of the app runs at a time. If an older copy is still running from another folder, exit it
from its notification-area icon, then start the app from the Start menu.
