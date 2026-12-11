using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using Accessibility;

namespace Dsm.Tools;

/// <summary>
/// What a screen reader is given, as text. Reads another process's windows through UI Automation
/// (the tree Narrator and NVDA use) and through MSAA (IAccessible), and can log the events a window raises.
///   UiaDump tree  (--pid N | --hwnd 0xH) [--raw] [--depth N]
///   UiaDump msaa  --hwnd 0xH [--depth N]
///   UiaDump watch (--pid N | --hwnd 0xH) --seconds N
///   UiaDump check (--pid N | --hwnd 0xH)        exit code 1 when a control has no name
/// </summary>
internal static class Program
{
    private static int Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        if (args.Length == 0) return Usage();
        string? Arg(string name) { var i = Array.IndexOf(args, name); return i >= 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var raw = args.Contains("--raw");
        var depth = int.TryParse(Arg("--depth"), out var d) ? d : 40;
        var windows = new List<nint>();
        if (Arg("--hwnd") is { } h) windows.AddRange(h.Split(',').Select(one => (nint)Convert.ToInt64(one.Replace("0x", ""), 16)));
        else if (int.TryParse(Arg("--pid"), out var pid)) windows.AddRange(TopLevelWindows(pid));
        if (windows.Count == 0) return Usage();

        switch (args[0])
        {
            case "tree":
                foreach (var hwnd in windows) Tree(hwnd, raw, depth);
                return 0;
            case "msaa":
                foreach (var hwnd in windows) Msaa(hwnd, depth);
                return 0;
            case "check":
                return windows.Sum(Check) == 0 ? 0 : 1;
            case "watch":
                return Watch(windows, int.TryParse(Arg("--seconds"), out var s) ? s : 10);
            default:
                return Usage();
        }
    }

    private static int Usage()
    {
        Console.Error.WriteLine("UiaDump tree|msaa|watch|check (--pid N | --hwnd 0xH) [--raw] [--depth N] [--seconds N]");
        return 2;
    }

    // ---- UI Automation tree -------------------------------------------------------------------

    private static void Tree(nint hwnd, bool raw, int maxDepth)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); }
        catch (Exception ex) { Console.WriteLine($"# 0x{hwnd:X}: {ex.Message}"); return; }
        Console.WriteLine($"# window 0x{hwnd:X} ({(IsWindowVisible(hwnd) ? "visible" : "hidden")}), {(raw ? "raw" : "control")} view");
        var walker = raw ? TreeWalker.RawViewWalker : TreeWalker.ControlViewWalker;
        Walk(root, walker, 0, maxDepth, e => Console.WriteLine(Line(e)));
    }

    private static void Walk(AutomationElement element, TreeWalker walker, int depth, int maxDepth, Action<(AutomationElement Element, int Depth)> visit)
    {
        visit((element, depth));
        if (depth >= maxDepth) return;
        AutomationElement? child;
        try { child = walker.GetFirstChild(element); } catch { return; }
        while (child is not null)
        {
            Walk(child, walker, depth + 1, maxDepth, visit);
            try { child = walker.GetNextSibling(child); } catch { return; }
        }
    }

    private static string Line((AutomationElement Element, int Depth) item)
    {
        var e = item.Element;
        var text = new StringBuilder(new string(' ', item.Depth * 2));
        try
        {
            var c = e.Current;
            text.Append(c.ControlType.ProgrammaticName.Replace("ControlType.", "")).Append(' ').Append(Quote(c.Name));
            if (c.AutomationId.Length > 0 && !c.AutomationId.All(char.IsDigit)) text.Append($" id={c.AutomationId}");
            if (c.LocalizedControlType.Length > 0 && !string.Equals(c.LocalizedControlType.Replace(" ", ""), c.ControlType.ProgrammaticName.Replace("ControlType.", ""), StringComparison.OrdinalIgnoreCase))
                text.Append($" type=\"{c.LocalizedControlType}\"");
            if (e.TryGetCurrentPattern(ValuePattern.Pattern, out var v)) text.Append($" value={Quote(((ValuePattern)v).Current.Value)}");
            if (e.TryGetCurrentPattern(RangeValuePattern.Pattern, out var r))
            {
                var range = ((RangeValuePattern)r).Current;
                text.Append($" range={range.Value:0.##} of {range.Minimum:0.##}..{range.Maximum:0.##}");
            }
            if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var t)) text.Append($" toggle={((TogglePattern)t).Current.ToggleState}");
            if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var s)) text.Append(((SelectionItemPattern)s).Current.IsSelected ? " selected" : " unselected");
            if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var x)) text.Append($" {((ExpandCollapsePattern)x).Current.ExpandCollapseState}");
            if (e.TryGetCurrentPattern(GridPattern.Pattern, out var g)) text.Append($" grid={((GridPattern)g).Current.RowCount}x{((GridPattern)g).Current.ColumnCount}");
            if (e.TryGetCurrentPattern(TableItemPattern.Pattern, out var ti))
            {
                var headers = ((TableItemPattern)ti).Current.GetColumnHeaderItems();
                if (headers.Length > 0) text.Append($" column={Quote(string.Join("|", headers.Select(header => header.Current.Name)))}");
            }
            if (e.TryGetCurrentPattern(InvokePattern.Pattern, out _)) text.Append(" invoke");
            if (c.HelpText.Length > 0) text.Append($" help={Quote(c.HelpText)}");
            if (c.ItemStatus.Length > 0) text.Append($" status={Quote(c.ItemStatus)}");
            if (c.AccessKey.Length > 0) text.Append($" key={c.AccessKey}");
            if (c.AcceleratorKey.Length > 0) text.Append($" accel={c.AcceleratorKey}");
            if (c.LabeledBy is { } label) text.Append($" labeledBy={Quote(label.Current.Name)}");
            if (c.IsKeyboardFocusable) text.Append(" focusable");
            if (c.HasKeyboardFocus) text.Append(" FOCUS");
            if (!c.IsEnabled) text.Append(" disabled");
            if (!c.IsControlElement) text.Append(" (not a control)");
            var live = e.GetCurrentPropertyValue(AutomationElementIdentifiers.LiveSettingProperty, true);
            if (live is AutomationLiveSetting setting && setting != AutomationLiveSetting.Off) text.Append($" live={setting}");
        }
        catch (Exception ex)
        {
            text.Append($" !! {ex.GetType().Name}: {ex.Message}");
        }
        return text.ToString();
    }

    private static string Quote(string? value) => value is null ? "null" : "\"" + value.Replace("\r", "").Replace("\n", "\\n") + "\"";

    // ---- Problems a screen-reader user would meet ---------------------------------------------

    private static readonly ControlType[] NeedName =
    [
        ControlType.Button, ControlType.CheckBox, ControlType.ComboBox, ControlType.Edit, ControlType.List, ControlType.ListItem,
        ControlType.MenuItem, ControlType.ProgressBar, ControlType.RadioButton, ControlType.Slider, ControlType.Spinner,
        ControlType.SplitButton, ControlType.Tab, ControlType.TabItem, ControlType.Tree, ControlType.TreeItem, ControlType.Image,
        ControlType.DataGrid, ControlType.Table, ControlType.Hyperlink, ControlType.Window,
    ];

    private static int Check(nint hwnd)
    {
        AutomationElement root;
        try { root = AutomationElement.FromHandle(hwnd); }
        catch { return 0; }
        var problems = 0;
        var path = new List<string>();
        Walk(root, TreeWalker.ControlViewWalker, 0, 40, item =>
        {
            try
            {
                var c = item.Element.Current;
                while (path.Count > item.Depth) path.RemoveAt(path.Count - 1);
                path.Add($"{c.ControlType.ProgrammaticName.Replace("ControlType.", "")} {Quote(c.Name)}");
                if (!NeedName.Contains(c.ControlType) || !string.IsNullOrWhiteSpace(c.Name)) return;
                if (c.ControlType == ControlType.Image && !c.IsKeyboardFocusable && !c.IsContentElement) return;
                problems++;
                Console.WriteLine($"no name: {string.Join(" > ", path)}");
            }
            catch { /* the element went away */ }
        });
        Console.WriteLine($"# window 0x{hwnd:X}: {problems} control(s) without a name");
        return problems;
    }

    // ---- MSAA (IAccessible) -------------------------------------------------------------------

    private static void Msaa(nint hwnd, int maxDepth)
    {
        var iid = typeof(IAccessible).GUID;
        if (AccessibleObjectFromWindow(hwnd, 0xFFFFFFFC /* OBJID_CLIENT */, ref iid, out var obj) != 0 || obj is not IAccessible acc)
        {
            Console.WriteLine($"# 0x{hwnd:X}: no IAccessible");
            return;
        }
        Console.WriteLine($"# window 0x{hwnd:X}, MSAA");
        MsaaWalk(acc, 0, 0, maxDepth);
    }

    private static void MsaaWalk(IAccessible acc, int childId, int depth, int maxDepth)
    {
        string? Try(Func<string?> read) { try { return read(); } catch { return null; } }
        object id = childId;
        var role = Try(() => acc.get_accRole(id) is int r ? RoleText(r) : acc.get_accRole(id)?.ToString());
        var state = Try(() => acc.get_accState(id) is int s ? StateText(s) : "");
        var line = new StringBuilder(new string(' ', depth * 2)).Append(role ?? "?").Append(' ').Append(Quote(Try(() => acc.get_accName(id))));
        if (Try(() => acc.get_accValue(id)) is { Length: > 0 } value) line.Append($" value={Quote(value)}");
        if (Try(() => acc.get_accDescription(id)) is { Length: > 0 } description) line.Append($" description={Quote(description)}");
        if (Try(() => acc.get_accKeyboardShortcut(id)) is { Length: > 0 } key) line.Append($" key={key}");
        if (Try(() => acc.get_accDefaultAction(id)) is { Length: > 0 } action) line.Append($" action={Quote(action)}");
        if (Try(() => acc.get_accHelp(id)) is { Length: > 0 } help) line.Append($" help={Quote(help)}");
        if (state is { Length: > 0 }) line.Append($" [{state}]");
        Console.WriteLine(line);
        if (childId != 0 || depth >= maxDepth) return;
        int count;
        try { count = acc.accChildCount; } catch { return; }
        if (count <= 0) return;
        var children = new object[count];
        if (AccessibleChildren(acc, 0, count, children, out var got) != 0 && got == 0) return;
        for (var i = 0; i < got; i++)
        {
            if (children[i] is IAccessible child) MsaaWalk(child, 0, depth + 1, maxDepth);
            else if (children[i] is int simple) MsaaWalk(acc, simple, depth + 1, maxDepth);
        }
    }

    private static string RoleText(int role)
    {
        var text = new StringBuilder(64);
        GetRoleText((uint)role, text, (uint)text.Capacity);
        return text.ToString();
    }

    private static string StateText(int state)
    {
        var parts = new List<string>();
        for (var bit = 1; bit != 0 && bit <= 0x40000000; bit <<= 1)
        {
            if ((state & bit) == 0) continue;
            var text = new StringBuilder(64);
            GetStateText((uint)bit, text, (uint)text.Capacity);
            parts.Add(text.ToString());
        }
        return string.Join(",", parts);
    }

    // ---- Events -------------------------------------------------------------------------------

    private static int Watch(List<nint> windows, int seconds)
    {
        var counts = new Dictionary<string, int>();
        var gate = new object();
        var started = DateTime.UtcNow;
        void Log(string kind, string text)
        {
            lock (gate)
            {
                counts[kind] = counts.GetValueOrDefault(kind) + 1;
                Console.WriteLine($"{(DateTime.UtcNow - started).TotalSeconds,7:0.00}s {kind}: {text}");
            }
        }
        string Who(object sender)
        {
            try { return sender is AutomationElement e ? $"{e.Current.ControlType.ProgrammaticName.Replace("ControlType.", "")} {Quote(e.Current.Name)}" : "?"; }
            catch { return "(gone)"; }
        }
        AutomationProperty[] properties =
        [
            AutomationElement.NameProperty, ValuePattern.ValueProperty, RangeValuePattern.ValueProperty, AutomationElement.ItemStatusProperty,
            AutomationElement.HelpTextProperty, AutomationElement.IsEnabledProperty, TogglePattern.ToggleStateProperty,
            SelectionItemPattern.IsSelectedProperty, ExpandCollapsePattern.ExpandCollapseStateProperty,
        ];
        var notifications = new List<NotificationWatch>();
        foreach (var hwnd in windows)
        {
            AutomationElement root;
            try { root = AutomationElement.FromHandle(hwnd); } catch { continue; }
            Automation.AddAutomationPropertyChangedEventHandler(root, TreeScope.Subtree,
                (sender, e) => Log("property", $"{e.Property.ProgrammaticName.Replace("Identifiers", "")} = {Quote(e.NewValue?.ToString())} on {Who(sender)}"), properties);
            Automation.AddStructureChangedEventHandler(root, TreeScope.Subtree, (sender, e) => Log("structure", $"{e.StructureChangeType} on {Who(sender)}"));
            foreach (var (name, id) in new[] { ("liveRegion", AutomationElementIdentifiers.LiveRegionChangedEvent), ("invoked", InvokePattern.InvokedEvent),
                         ("selected", SelectionItemPattern.ElementSelectedEvent), ("menuOpened", AutomationElement.MenuOpenedEvent), ("windowOpened", WindowPattern.WindowOpenedEvent) })
            {
                try { Automation.AddAutomationEventHandler(id, root, TreeScope.Subtree, (sender, _) => Log(name, Who(sender))); }
                catch (Exception ex) { Console.WriteLine($"# {name} events not available: {ex.Message}"); }
            }
            try { notifications.Add(new NotificationWatch(hwnd, (kind, processing, text, activity, who) => Log("notification", $"{Quote(text)} kind={kind} processing={processing} activity={activity} on {who}"))); }
            catch (Exception ex) { Console.WriteLine($"# notification events not available: {ex.Message}"); }
        }
        Automation.AddAutomationFocusChangedEventHandler((sender, _) => Log("focus", Who(sender)));
        Console.WriteLine($"# watching {windows.Count} window(s) for {seconds} s");
        Thread.Sleep(TimeSpan.FromSeconds(seconds));
        try { Automation.RemoveAllEventHandlers(); } catch { /* the process is ending anyway */ }
        foreach (var watch in notifications) watch.Dispose();
        lock (gate)
        {
            Console.WriteLine("# totals: " + (counts.Count == 0 ? "no events" : string.Join(", ", counts.OrderBy(c => c.Key).Select(c => $"{c.Key} {c.Value}"))));
        }
        return 0;
    }

    // ---- Windows ------------------------------------------------------------------------------

    private static List<nint> TopLevelWindows(int pid)
    {
        var found = new List<nint>();
        EnumWindows((hwnd, _) =>
        {
            GetWindowThreadProcessId(hwnd, out var owner);
            if (owner != pid) return true;
            var name = new StringBuilder(256);
            GetClassName(hwnd, name, name.Capacity);
            var cls = name.ToString();
            // Forms and their menus; not the hidden helper windows every WinForms app has.
            if (cls.Contains(".Window.") && (IsWindowVisible(hwnd) || GetWindowTextLength(hwnd) > 0)) found.Add(hwnd);
            return true;
        }, 0);
        return found;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc callback, nint lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int processId);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder text, int max);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint hwnd, uint id, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out object? acc);
    [DllImport("oleacc.dll")] private static extern int AccessibleChildren(IAccessible container, int start, int count, [Out] object[] children, out int obtained);
    [DllImport("oleacc.dll", CharSet = CharSet.Unicode)] private static extern uint GetRoleText(uint role, StringBuilder text, uint max);
    [DllImport("oleacc.dll", CharSet = CharSet.Unicode)] private static extern uint GetStateText(uint state, StringBuilder text, uint max);
}
