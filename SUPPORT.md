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

**I installed an update but still see the old version.**
Only one copy of the app runs at a time. If an older copy is still running from another folder, exit it
from its notification-area icon, then start the app from the Start menu.
