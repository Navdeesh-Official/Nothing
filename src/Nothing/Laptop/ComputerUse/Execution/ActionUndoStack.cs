using System.Runtime.InteropServices;

namespace Nothing.ComputerUse;

internal sealed record FileUndoEntry(string FullPath, bool ExistedBefore, byte[]? OriginalBytes);

internal sealed record WindowUndoEntry(nint Hwnd, ScreenRect OriginalBounds);

internal sealed class RunUndoSnapshot
{
    public string RunLabel { get; init; } = "";
    public DateTimeOffset CreatedUtc { get; init; } = DateTimeOffset.UtcNow;
    public List<FileUndoEntry> Files { get; } = [];
    public HashSet<string> CapturedFilePaths { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool ClipboardCaptured { get; set; }
    public string? OriginalClipboardText { get; set; }
    public List<WindowUndoEntry> Windows { get; } = [];
    public HashSet<nint> CapturedWindows { get; } = [];
    public bool HasAnyChanges => Files.Count > 0 || ClipboardCaptured || Windows.Count > 0;
}

/// <summary>
/// Bounded undo stack snapshotting overwritten/created workspace files, prior clipboard text,
/// and window positions before an agent run so the user can revert in one click ("Undo last run").
/// </summary>
internal sealed class ActionUndoStack
{
    private const int MaxRuns = 10;
    private const long MaxFileBytes = 10L * 1024 * 1024;
    private readonly object _lock = new();
    private readonly LinkedList<RunUndoSnapshot> _runs = new();
    private RunUndoSnapshot? _active;

    public bool CanUndo { get { lock (_lock) return _runs.Count > 0; } }
    public int RunCount { get { lock (_lock) return _runs.Count; } }

    public void BeginRun(string label)
    {
        lock (_lock)
        {
            _active = new RunUndoSnapshot { RunLabel = label };
        }
    }

    public void CommitRun()
    {
        lock (_lock)
        {
            if (_active is { HasAnyChanges: true } snap)
            {
                _runs.AddLast(snap);
                while (_runs.Count > MaxRuns) _runs.RemoveFirst();
            }
            _active = null;
        }
    }

    public void SnapshotFileBeforeWrite(string fullPath)
    {
        if (string.IsNullOrWhiteSpace(fullPath)) return;
        lock (_lock)
        {
            if (_active is null) return;
            try
            {
                string norm = Path.GetFullPath(fullPath);
                if (!_active.CapturedFilePaths.Add(norm)) return;
                if (File.Exists(norm))
                {
                    var fi = new FileInfo(norm);
                    if (fi.Length <= MaxFileBytes)
                        _active.Files.Add(new FileUndoEntry(norm, ExistedBefore: true, File.ReadAllBytes(norm)));
                }
                else
                {
                    _active.Files.Add(new FileUndoEntry(norm, ExistedBefore: false, OriginalBytes: null));
                }
            }
            catch { }
        }
    }

    public void SnapshotClipboardBeforeWrite(string? priorText)
    {
        lock (_lock)
        {
            if (_active is null || _active.ClipboardCaptured) return;
            _active.ClipboardCaptured = true;
            _active.OriginalClipboardText = priorText;
        }
    }

    public void SnapshotWindowBeforeMove(nint hwnd)
    {
        if (hwnd == 0) return;
        lock (_lock)
        {
            if (_active is null || !_active.CapturedWindows.Add(hwnd)) return;
            ScreenRect b = UiaGroundingEngine.GetWindowBounds(hwnd);
            if (!b.IsEmpty) _active.Windows.Add(new WindowUndoEntry(hwnd, b));
        }
    }

    public bool UndoLastRun(out string summary) =>
        UndoLastRun(setClipboard: SetClipboardTextSta, moveWindow: MoveWindowSafe, out summary);

    internal bool UndoLastRun(Action<string> setClipboard, Action<nint, ScreenRect> moveWindow, out string summary)
    {
        RunUndoSnapshot? snap;
        lock (_lock)
        {
            if (_runs.Last is null)
            {
                summary = "Nothing to undo.";
                return false;
            }
            snap = _runs.Last.Value;
            _runs.RemoveLast();
        }

        int filesRestored = 0, filesDeleted = 0, winsRestored = 0;
        bool clipRestored = false;

        for (int i = snap.Files.Count - 1; i >= 0; i--)
        {
            FileUndoEntry entry = snap.Files[i];
            try
            {
                if (entry.ExistedBefore && entry.OriginalBytes is not null)
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(entry.FullPath)!);
                    File.WriteAllBytes(entry.FullPath, entry.OriginalBytes);
                    filesRestored++;
                }
                else if (!entry.ExistedBefore && File.Exists(entry.FullPath))
                {
                    File.Delete(entry.FullPath);
                    filesDeleted++;
                }
            }
            catch { }
        }

        if (snap.ClipboardCaptured && snap.OriginalClipboardText is not null)
        {
            try { setClipboard(snap.OriginalClipboardText); clipRestored = true; } catch { }
        }

        for (int i = snap.Windows.Count - 1; i >= 0; i--)
        {
            var w = snap.Windows[i];
            if (ElementRefTable.IsWindowAlive(w.Hwnd))
            {
                try { moveWindow(w.Hwnd, w.OriginalBounds); winsRestored++; } catch { }
            }
        }

        var parts = new List<string>(4);
        if (filesRestored > 0) parts.Add($"restored {filesRestored} file(s)");
        if (filesDeleted > 0) parts.Add($"removed {filesDeleted} created file(s)");
        if (clipRestored) parts.Add("restored clipboard");
        if (winsRestored > 0) parts.Add($"restored {winsRestored} window(s)");
        summary = parts.Count > 0 ? $"Undid last run ({string.Join(", ", parts)})." : "Last run had no reversible changes.";
        return parts.Count > 0;
    }

    private static void SetClipboardTextSta(string text)
    {
        var t = new Thread(() =>
        {
            try { System.Windows.Clipboard.SetText(text); } catch { }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join(1200);
    }

    private static void MoveWindowSafe(nint hwnd, ScreenRect b) =>
        SetWindowPos(hwnd, 0, b.X, b.Y, b.Width, b.Height, 0x0014 /* SWP_NOZORDER | SWP_NOACTIVATE */);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
}
