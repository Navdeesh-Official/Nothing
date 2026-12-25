using System.Runtime.InteropServices;

namespace Nothing.ComputerUse;

internal sealed class ElementRefTable
{
    private readonly object _lock = new();
    private readonly Dictionary<string, SemanticElement> _byRef = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _runtimeToRef = new(StringComparer.Ordinal);
    private int _nextId = 1;
    private int _nextWebId = 1;

    public nint CurrentHwnd { get; private set; }
    public Func<Func<(bool Ok, ScreenRect Bounds, bool Enabled, bool Focused, bool IsPwd, string? Name)>,
        (bool Ok, ScreenRect Bounds, bool Enabled, bool Focused, bool IsPwd, string? Name)>? MtaRunner { get; set; }

    public void Reset(nint hwnd)
    {
        lock (_lock)
        {
            CurrentHwnd = hwnd;
            _byRef.Clear();
            _runtimeToRef.Clear();
            _nextId = 1;
            _nextWebId = 1;
        }
    }

    public string AssignRef(ElementSource source, string? stableKey)
    {
        lock (_lock)
        {
            if (!string.IsNullOrEmpty(stableKey) && _runtimeToRef.TryGetValue(stableKey, out string? existing))
                return existing;
            string id = source == ElementSource.Cdp ? $"w{_nextWebId++}" : (_nextId++).ToString();
            if (!string.IsNullOrEmpty(stableKey)) _runtimeToRef[stableKey] = id;
            return id;
        }
    }

    public void Put(SemanticElement element)
    {
        lock (_lock)
        {
            _byRef[element.RefId] = element;
            if (!string.IsNullOrEmpty(element.RuntimeKey))
                _runtimeToRef[element.RuntimeKey] = element.RefId;
        }
    }

    public SemanticElement? Get(string? refId)
    {
        if (string.IsNullOrWhiteSpace(refId)) return null;
        string normalized = NormalizeRef(refId);
        lock (_lock)
        {
            if (_byRef.TryGetValue(normalized, out SemanticElement? element)) return element;
            // Accept legacy "e4" syntax transparently when numeric refs are active.
            if (normalized.StartsWith('e') && normalized.Length > 1 && char.IsDigit(normalized[1]) &&
                _byRef.TryGetValue(normalized[1..], out SemanticElement? numEl))
                return numEl;
            return null;
        }
    }

    public static string NormalizeRef(string raw) => raw.Trim().TrimStart('[').TrimEnd(']');

    public SemanticElement[] All()
    {
        lock (_lock) return _byRef.Values.ToArray();
    }

    public SemanticElement[] ReplaceSource(ElementSource source, IEnumerable<SemanticElement> elements)
    {
        lock (_lock)
        {
            foreach (string key in _byRef.Where(p => p.Value.Source == source).Select(p => p.Key).ToArray())
            {
                if (_byRef.Remove(key, out SemanticElement? removed) && !string.IsNullOrEmpty(removed.RuntimeKey))
                    _runtimeToRef.Remove(removed.RuntimeKey);
            }
            var list = elements.ToArray();
            foreach (SemanticElement item in list)
            {
                _byRef[item.RefId] = item;
                if (!string.IsNullOrEmpty(item.RuntimeKey))
                    _runtimeToRef[item.RuntimeKey] = item.RefId;
            }
            return list;
        }
    }

    public bool TryResolveFresh(string? refId, out SemanticElement? fresh, out string? error)
    {
        SemanticElement? cached = Get(refId);
        if (cached is null)
        {
            fresh = null;
            error = $"Element ref '{refId}' is unknown or expired. Use a ref shown in the current screen map.";
            return false;
        }
        if (cached.Hwnd != 0 && !IsWindowAlive(cached.Hwnd))
        {
            fresh = null;
            error = $"Target window for [{cached.RefId}] has closed.";
            return false;
        }

        if (cached.Uia3Handle is { } handle)
        {
            (bool Ok, ScreenRect Bounds, bool Enabled, bool Focused, bool IsPwd, string? Name) Read()
            {
                int hrRect = handle.get_CurrentBoundingRectangle(out TAGRECT r);
                ScreenRect b = hrRect >= 0 && r.right > r.left && r.bottom > r.top
                    ? new ScreenRect(r.left, r.top, r.right - r.left, r.bottom - r.top) : cached.Bounds;
                bool en = handle.get_CurrentIsEnabled(out int enV) >= 0 ? enV != 0 : cached.IsEnabled;
                bool foc = handle.get_CurrentHasKeyboardFocus(out int focV) >= 0 ? focV != 0 : cached.IsFocused;
                bool pwd = handle.get_CurrentIsPassword(out int pwdV) >= 0 ? pwdV != 0 : cached.IsPassword;
                string? nm = handle.get_CurrentName(out string n) >= 0 ? n : cached.Name;
                bool alive = hrRect >= 0 && r.right > r.left && r.bottom > r.top &&
                    handle.get_CurrentIsOffscreen(out int offscreen) >= 0 && offscreen == 0;
                return (alive, b, en, foc, pwd, nm);
            }

            try
            {
                var res = MtaRunner is not null ? MtaRunner(Read) : Read();
                if (!res.Ok)
                {
                    fresh = null;
                    error = $"Element [{cached.RefId}] is stale (no longer in UI tree).";
                    return false;
                }
                bool redact = cached.IsRedacted || PrivacyRedactor.IsSensitiveField(
                    res.Name, cached.AutomationId, cached.Role, cached.ClassName, res.IsPwd);
                fresh = cached with
                {
                    Name = redact ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(res.Name ?? cached.Name),
                    Value = redact ? PrivacyRedactor.Mask : cached.Value,
                    Bounds = res.Bounds,
                    IsEnabled = res.Enabled,
                    IsFocused = res.Focused,
                    IsPassword = res.IsPwd,
                    IsRedacted = redact,
                };
                Put(fresh);
                error = null;
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or COMException)
            {
                fresh = null;
                error = $"Element [{cached.RefId}] could not be refreshed.";
                return false;
            }
        }

        fresh = cached;
        error = null;
        return true;
    }

    public static bool IsWindowAlive(nint hwnd) => hwnd != 0 && IsWindow(hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);
}
