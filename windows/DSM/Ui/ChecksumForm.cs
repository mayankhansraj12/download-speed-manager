using Dsm.Engine;

namespace Dsm.Ui;

/// <summary>A download's checksum: what the file should hash to, what it hashes to, and the check itself.</summary>
internal sealed class ChecksumForm : Form
{
    private readonly Shell _shell;
    private readonly DownloadItem _item;
    private readonly TextBox _expected = new();
    private readonly TextBox _actual;
    private readonly Label _note = UiKit.Caption("", muted: true, data: true);   // what the typed text was read as, or why it wasn't
    private readonly Label _result = UiKit.Caption("", data: true);              // what the check found
    private readonly Button _check;
    private readonly Button _copy;
    private readonly Button _again;
    private readonly Button _delete;
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 300 };
    private Task<VerifyState>? _asked; // the check this window started, until its end has been said
    private bool? _offered; // kept here: Visible reads false for every control until the window is shown
    private string _saved = "";

    public ChecksumForm(Shell shell, DownloadItem item)
    {
        _shell = shell;
        _item = item;
        UiKit.Dialog(this, $"Checksum – {item.DisplayName}");
        AccessibleName = Text; // as it is: a window's default name drops the "&" of a file name
        Icon = shell.AppIcon;

        var width = this.Em(440);
        _expected.Width = width;
        _actual = UiKit.Field(width);
        _note.MaximumSize = _result.MaximumSize = new Size(width + this.Em(100), 0);
        _note.Visible = false;

        var grid = UiKit.Grid(0, 100, 0);
        grid.Controls.Add(UiKit.Caption("E&xpected checksum"), 0, 0);
        grid.Controls.Add(_expected, 1, 0);
        grid.Controls.Add(UiKit.Button("&Paste", (_, _) => Paste()), 2, 0);
        grid.Controls.Add(_note, 1, 1);
        grid.SetColumnSpan(_note, 2);
        grid.Controls.Add(UiKit.Caption("SHA-256 of the file", data: true), 0, 2); // no letter: the field can't be typed in, and Tab reaches it
        grid.Controls.Add(_actual, 1, 2);
        _copy = UiKit.Button("&Copy", (_, _) => Copy());
        grid.Controls.Add(_copy, 2, 2);
        grid.Controls.Add(_result, 0, 3);
        grid.SetColumnSpan(_result, 3);

        _check = UiKit.Button("Check &now", (_, _) => CheckOrStop());
        Theme.Tint(_check, ButtonRole.Go);
        _again = UiKit.Button("Download &again…", (_, _) => _shell.DownloadAgain(_item, this));
        _delete = UiKit.Button("&Delete file…", (_, _) => _shell.DeleteFile(_item, this));
        var close = UiKit.Button("Close", (_, _) => Close());
        Controls.Add(grid);
        Controls.Add(UiKit.ButtonRow(close, _delete, _again, _check));
        AcceptButton = _check;
        CancelButton = close;

        _saved = _expected.Text = AsTyped(item.Expected);
        _expected.TextChanged += (_, _) => ShowNote();
        _timer.Tick += (_, _) => ShowState();
        _timer.Start();
        ShowNote();
        ShowState();
        ActiveControl = _expected;
        FormClosed += (_, _) => _timer.Dispose();
        _ = ForgetIfChangedAsync();
    }

    public DownloadItem Item => _item;

    /// <summary>SHA-256 as its letters and digits alone; another kind with its name in front, so it is read back the same.</summary>
    private static string AsTyped(Checksum? sum) => sum is null ? "" : sum.Algorithm == "sha256" ? sum.Hex : sum.ToString();

    /// <summary>A file that was changed after it was hashed: what is known about it is forgotten before anything is shown as true.</summary>
    private async Task ForgetIfChangedAsync()
    {
        var changed = await Task.Run(_item.ForgetIfChanged); // asks the disk
        if (changed && !IsDisposed) ShowState();
    }

    /// <summary>Under the field: what the text is read as, a word about old kinds of checksum, or why it can't be read.</summary>
    private void ShowNote()
    {
        var sum = Checksums.Parse(_expected.Text, out var problem);
        var text = problem ?? (sum is null ? "" : sum.Legacy
            ? $"Read as {sum.Label}. {sum.Label} is an old kind of checksum: a match shows the file arrived undamaged, not that nobody replaced it on purpose. Use SHA-256 when the publisher gives one."
            : $"Read as {sum.Label}.");
        _note.Text = text;
        _note.ForeColor = problem is not null ? Theme.DangerText : sum is { Legacy: true } ? Theme.WarningText : Theme.Muted;
        _note.Visible = text.Length > 0;
        _expected.AccessibleDescription = text.Length > 0 ? text : null; // read with the field
    }

    internal void ShowState()
    {
        var d = _item;
        var done = d.Status == DownloadStatus.Completed;
        var actual = d.Sha256 ?? (d.Verifying ? Format.Verifying(d) : done ? "Not worked out yet" : "Known when the download has finished");
        if (_actual.Text != actual) _actual.Text = actual;
        if (_copy.Enabled != (d.Sha256 is not null)) _copy.Enabled = d.Sha256 is not null;
        var result = d.Verifying ? "" : Format.Checksum(d);
        if (_result.Text != result) _result.Text = result;
        _result.ForeColor = d.Verify switch
        {
            VerifyState.Verified => Theme.SuccessText,
            VerifyState.Mismatch => Theme.DangerText,
            _ => d.Expected is null ? Theme.Muted : Theme.WarningText,
        };
        var text = done && d.Verifying ? "&Stop" : done ? "Check &now" : "&Save";
        if (_check.Text != text) _check.Text = text;
        var mismatch = done && d.Verify == VerifyState.Mismatch && !d.Verifying;
        if (_offered != mismatch) _again.Visible = _delete.Visible = (_offered = mismatch).Value;
        // The result appears without the focus moving: say it once, when the check this window asked for ends.
        if (_asked is not { IsCompleted: true }) return;
        _asked = null;
        Announcer.Say(result.Length > 0 ? result : d.Sha256 is not null ? "The SHA-256 is worked out." : "The check was stopped.", important: d.Verify == VerifyState.Mismatch);
    }

    /// <summary>Save what was typed, and hash the finished file unless a current hash already answers.</summary>
    private void CheckOrStop()
    {
        var d = _item;
        if (d.Status == DownloadStatus.Completed && d.Verifying)
        {
            d.StopChecking();
            return;
        }
        var sum = Checksums.Parse(_expected.Text, out var problem);
        if (problem is not null)
        {
            ShowNote();
            _expected.Focus();
            Announcer.Say(problem, important: true);
            return;
        }
        if (_expected.Text.Trim() != _saved || sum != d.Expected)
        {
            d.Expect(sum);
            _saved = _expected.Text.Trim();
        }
        if (d.Status != DownloadStatus.Completed)
        {
            Announcer.Say(sum is null ? "No checksum is expected." : $"Saved. {Format.Checksum(d)}");
            Close();
            return;
        }
        if (sum is not null && d.Verify != VerifyState.None) // the hash was known: the answer is there at once
        {
            ShowState();
            Announcer.Say(Format.Checksum(d), important: d.Verify == VerifyState.Mismatch);
            return;
        }
        _asked = d.CheckNowAsync();
        ShowState();
    }

    private void Copy()
    {
        if (_item.Sha256 is not { } hex) return;
        _shell.CopyToClipboard(hex);
        Announcer.Say("SHA-256 copied");
    }

    private void Paste()
    {
        var text = Shell.ClipboardText();
        if (Checksums.Parse(text, out _) is not { } sum)
        {
            Announcer.Say("The clipboard doesn't hold a checksum.");
            return;
        }
        _expected.Text = AsTyped(sum);
        _expected.Focus();
    }

    /// <summary>Esc closes the window, as its close button does. A check that is running carries on.</summary>
    protected override bool ProcessDialogKey(Keys keyData)
    {
        if (keyData != Keys.Escape) return base.ProcessDialogKey(keyData);
        Close();
        return true;
    }
}
