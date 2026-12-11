using Dsm.Engine;

namespace Dsm.Ui;

/// <summary>"Refresh address": give a download a new link, pasted or handed over by the browser.
/// While this window is open the download waits for one; closing it ends the wait.</summary>
internal sealed class RefreshAddressForm : Form
{
    private readonly Shell _shell;
    private readonly TextBox _url = new() { AccessibleName = "New address" };
    private readonly Label _info = UiKit.Caption("", muted: true, data: true);
    private readonly Button _continue;
    private readonly Button _addNew;
    private readonly Button _cancel;
    private AddRequest? _found;          // what the browser handed over: its cookies travel with it and are never shown
    private CancellationTokenSource? _check;
    private bool _setting;

    public RefreshAddressForm(Shell shell, DownloadItem item)
    {
        _shell = shell;
        Item = item;
        UiKit.Dialog(this, $"Refresh address – {item.DisplayName}");
        AccessibleName = Text; // as it is: a window's default name drops the "&" of a file name
        Icon = shell.AppIcon;

        var width = this.Em(460);
        var icon = new PictureBox
        {
            Image = Glyphs.Render(Glyphs.Link, LogicalToDeviceUnits(32), Glyphs.Accent),
            SizeMode = PictureBoxSizeMode.CenterImage,
            Size = new Size(LogicalToDeviceUnits(40), LogicalToDeviceUnits(40)),
        }.Picture("Refresh address");
        var name = new Label { Text = item.DisplayName, UseMnemonic = false, AutoSize = true, MaximumSize = new Size(width, 0),
            Font = new Font(Font.FontFamily, 11f * UiKit.TextScale, FontStyle.Bold) };
        var state = UiKit.Caption(State(item), muted: true, data: true);
        var how = UiKit.Caption("Paste the new link here. Or start the same download again in your browser: " +
            "it appears here instead of starting as a new download.", muted: true);
        state.MaximumSize = how.MaximumSize = _info.MaximumSize = new Size(width, 0);
        _url.Width = width;

        var grid = UiKit.Grid(0, 100);
        grid.Controls.Add(icon, 0, 0);
        grid.SetRowSpan(icon, 2);
        grid.Controls.Add(name, 1, 0);
        grid.Controls.Add(state, 1, 1);
        grid.Controls.Add(UiKit.Caption("New &address"), 0, 2);
        grid.Controls.Add(_url, 1, 2);
        grid.Controls.Add(_info, 1, 3);
        grid.Controls.Add(how, 1, 4);

        var referrer = Shell.AsHttpUrl(item.Headers.GetValueOrDefault("referer")); // text from outside: a web address or nothing
        var page = UiKit.Button("Open the &page it came from", (_, _) => { if (referrer is not null) Shell.Open(referrer); });
        page.Visible = referrer is not null;
        _continue = UiKit.Button("&Continue download", async (_, _) => await ContinueAsync());
        Theme.Tint(_continue, ButtonRole.Go);
        _addNew = UiKit.Button("Add as a &new download", (_, _) => AddAsNew());
        _addNew.Visible = false;
        _cancel = UiKit.Button("Cancel", (_, _) => Close());
        Controls.Add(grid);
        Controls.Add(UiKit.ButtonRow(_cancel, _continue, _addNew, page));
        AcceptButton = _continue;
        CancelButton = _cancel;

        _url.TextChanged += (_, _) =>
        {
            if (!_setting) _found = null; // typed or pasted over: the browser's headers belonged to the other address
            ShowAddress();
        };
        ShowAddress();
        Shown += (_, _) => ComeForward();
        FormClosed += (_, _) => _check?.Cancel();
    }

    public DownloadItem Item { get; }

    /// <summary>A new address is being checked: a download from the browser must not replace it now.</summary>
    public bool Checking => _check is not null;

    /// <summary>A download that fits arrived from the browser: show it with the site it comes from. The user decides.</summary>
    public void Offer(AddRequest found)
    {
        _found = found;
        _setting = true;
        _url.Text = found.Url;
        _setting = false;
        _addNew.Visible = false;
        ShowAddress();
        ComeForward();
        ActiveControl = OtherSite(found.Url) ? _cancel : _continue; // a download from another site is not continued by reflex
        Announcer.Say(_info.Text, important: true);
    }

    private void ComeForward()
    {
        if (Shell.Headless) return; // tests: no window takes the keyboard
        TopMost = true; // the user is in the browser: don't open behind it
        Activate();
        TopMost = false;
    }

    private static string State(DownloadItem d)
    {
        var done = d.Size is long size ? $"{Format.Bytes(d.Received)} of {Format.Bytes(size)} downloaded." : $"{Format.Bytes(d.Received)} downloaded.";
        return d.Status == DownloadStatus.Error && d.Error is { Length: > 0 } error ? $"{done} {error}" : done;
    }

    private bool OtherSite(string url) =>
        !string.Equals(new Uri(url).Host, new Uri(Item.Url).Host, StringComparison.OrdinalIgnoreCase);

    /// <summary>The line under the address: where it leads, before anything is asked of it.</summary>
    private void ShowAddress()
    {
        var text = _url.Text.Trim();
        var url = Shell.AsHttpUrl(text);
        _continue.Enabled = url is not null;
        if (text.Length == 0) Info("", Theme.Muted);
        else if (url is null) Info("That doesn't look like an http or https link.", Theme.DangerText);
        else
        {
            var host = new Uri(url).Host;
            var from = _found is not null ? $"From the browser: {host}." : host;
            if (OtherSite(url))
                Info($"{from}{(_found is null ? "." : "")} This is another site than {new Uri(Item.Url).Host}. " +
                     "Continue only if you started this download there yourself.", Theme.WarningText);
            else Info(from, Theme.Muted);
        }
    }

    private void Info(string text, Color color)
    {
        _info.Text = text;
        _info.ForeColor = color;
        _url.AccessibleDescription = text.Length > 0 ? text : null; // read with the field, as in New download
    }

    private async Task ContinueAsync()
    {
        if (Shell.AsHttpUrl(_url.Text) is not { } url || _check is not null) return;
        var check = _check = new CancellationTokenSource();
        _continue.Enabled = _url.Enabled = false;
        Info("Checking that it is the same file…", Theme.Muted);
        try
        {
            var result = await _shell.RefreshAsync(Item, new NewAddress(url, _found?.Headers), check.Token);
            if (IsDisposed) return;
            if (result.Ok)
            {
                Close(); // the shell has said what was found
                return;
            }
            Info(result.Message, Theme.DangerText);
            Announcer.Say(result.Message, important: true);
            // What the browser handed over was cancelled there. If it isn't this file, it must not be lost.
            _addNew.Visible = _found is not null && result.Outcome is not (RebindOutcome.Busy or RebindOutcome.NotSaved or RebindOutcome.Unreadable);
        }
        catch (OperationCanceledException)
        {
            // The window was closed during the check.
        }
        finally
        {
            _check = null;
            check.Dispose();
            if (!IsDisposed) _continue.Enabled = _url.Enabled = true;
        }
    }

    private void AddAsNew()
    {
        if (_found is { } found) _shell.ShowAddDialog(found);
        Close();
    }

    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
        Close();
        return true;
    }
}
