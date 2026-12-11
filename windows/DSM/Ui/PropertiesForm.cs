using Dsm.Engine;

namespace Dsm.Ui;

/// <summary>What a download knows about itself, in fields that can be read, copied and reached with Tab.</summary>
internal sealed class PropertiesForm : Form
{
    private readonly Shell _shell;
    private readonly DownloadItem _item;
    private readonly TableLayoutPanel _grid = UiKit.Grid(0, 100);
    private readonly Dictionary<string, (Label Caption, TextBox Value)> _rows = [];
    private readonly HashSet<string> _hidden = []; // kept here: Visible reads false for every control until the window is shown
    private readonly Button _refresh;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 500 };
    private (string? ETag, string? LastModified)? _validators; // read once, off the UI thread

    public PropertiesForm(Shell shell, DownloadItem item)
    {
        _shell = shell;
        _item = item;
        UiKit.Dialog(this, $"Properties – {item.DisplayName}");
        AccessibleName = Text;
        Icon = shell.AppIcon;

        foreach (var caption in new[]
        {
            "File name", "Status", "Address", "First address", "Page", "Saved to", "Size", "Downloaded", "Can resume", "Version tag",
            "Changed on the server", "Connections", "Speed limit", "Networks", "Starts", "Sign-in", "Checksum", "Expected checksum", "SHA-256", "Added", "Last started", "Address refreshed", "Finished",
        }) Row(caption);

        _refresh = UiKit.Button("&Refresh address…", (_, _) => _shell.ShowRefresh(_item));
        var copy = UiKit.Button("&Copy address", (_, _) =>
        {
            _shell.CopyToClipboard(_item.Url);
            Announcer.Say("Address copied");
        });
        var folder = UiKit.Button("Open &folder", (_, _) => Shell.Reveal(_item));
        var progress = UiKit.Button("Show pro&gress", (_, _) => _shell.ShowProgress(_item));
        var checksum = UiKit.Button("Chec&ksum…", (_, _) => _shell.ShowChecksum(_item));
        var close = UiKit.Button("Close", (_, _) => Close());
        Theme.Tint(close, ButtonRole.Primary);
        Controls.Add(_grid);
        Controls.Add(UiKit.ButtonRow(close, progress, folder, checksum, copy, _refresh));
        CancelButton = close;
        ActiveControl = close;

        _timer.Tick += (_, _) => ShowValues();
        _timer.Start();
        ShowValues();
        FormClosed += (_, _) => _timer.Dispose();
        _ = LoadValidatorsAsync();
    }

    private void Row(string caption)
    {
        var label = UiKit.Caption(caption, muted: true, data: true); // no letter: eighteen fields can't each have one, and Tab reaches them all
        label.Anchor = AnchorStyles.Left | AnchorStyles.Top;
        var value = UiKit.Field(this.Em(440));
        _grid.Controls.Add(label);
        _grid.Controls.Add(value); // right after its label: Windows Forms names the field after it
        _rows[caption] = (label, value);
    }

    /// <summary>Set a row's text, and hide the row when there is nothing to say. Only a changed text is written, so a
    /// selection in a field survives the timer.</summary>
    private void Set(string caption, string? text)
    {
        var (label, value) = _rows[caption];
        var show = !string.IsNullOrEmpty(text);
        if (show == _hidden.Contains(caption))
        {
            label.Visible = value.Visible = show;
            if (show) _hidden.Remove(caption);
            else _hidden.Add(caption);
        }
        if (show && value.Text != text) value.Text = text;
    }

    private async Task LoadValidatorsAsync()
    {
        var found = await Task.Run(_item.Validators); // reads the sidecar
        if (IsDisposed) return;
        _validators = found;
        ShowValues();
    }

    private void ShowValues()
    {
        var d = _item;
        var pct = Format.Percent(d);
        var known = d.Size is not null || d.Status == DownloadStatus.Completed;
        Set("File name", d.DisplayName);
        Set("Status", d.Status == DownloadStatus.Error ? $"Error: {d.Error} {Format.Advice(d)}".TrimEnd() : Format.Status(d));
        Set("Address", d.Url);
        Set("First address", d.FirstAddress);
        Set("Page", Shell.AsHttpUrl(d.Headers.GetValueOrDefault("referer")));
        Set("Saved to", d.TargetPath ?? (d.Folder.Length > 0 ? d.Folder : "Chosen when the download starts"));
        Set("Size", d.Size is long size ? $"{Format.Bytes(size)} ({size:N0} bytes)" : "Unknown");
        Set("Downloaded", pct.Length > 0 ? $"{Format.Bytes(d.Received)} ({pct})" : Format.Bytes(d.Received));
        Set("Can resume", !known ? "Not known yet" : d.Resumable ? "Yes" : "No (one connection, restarts if interrupted)");
        var (etag, modified) = _validators is { } v && d.ETag is null && d.LastModified is null ? v : (d.ETag, d.LastModified);
        var none = _validators is null || !known ? "Not known yet" : "The server sends none";
        Set("Version tag", etag ?? none);
        Set("Changed on the server", DateTimeOffset.TryParse(modified, out var when) ? when.LocalDateTime.ToString("g") : modified ?? none);
        Set("Connections", d.IsRunning ? $"{d.Connections}, {d.ActiveConnections} in use" : d.Connections.ToString());
        Set("Speed limit", d.SpeedLimit > 0 ? Format.Limit(d.SpeedLimit) : "None");
        Set("Networks", d.OneNetwork ? "One network only, chosen for this download" : null); // hidden otherwise
        Set("Starts", d.StartAt is { } at ? $"{at:f}" : null); // the row exists only while a start time is set
        Set("Sign-in", d.SecretsUnreadable ? "Saved, but it can't be read on this PC or Windows account"
            : d.Headers.Keys.Any(Dsm.Platform.Secrets.IsSecret) ? "Saved with this download, encrypted for your Windows account" : "None");
        Set("Checksum", d.Verifying ? Format.Verifying(d) : Format.Checksum(d));
        Set("Expected checksum", d.Expected is { } expected ? $"{expected.Label}: {expected.Hex}" : null);
        Set("SHA-256", d.Sha256);
        Set("Added", Format.Date(d.CreatedAt));
        Set("Last started", Format.Date(d.LastTryAt));
        Set("Address refreshed", Format.Date(d.RefreshedAt));
        Set("Finished", Format.Date(d.CompletedAt));
        var open = d.Status != DownloadStatus.Completed;
        if (_refresh.Enabled != open) _refresh.Enabled = open;
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
        Close();
        return true;
    }
}
