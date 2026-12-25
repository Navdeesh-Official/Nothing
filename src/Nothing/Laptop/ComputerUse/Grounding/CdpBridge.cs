using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace Nothing.ComputerUse;

internal sealed class CdpBridge : IAsyncDisposable
{
    private static readonly int[] CommonPorts = [9222, 9223, 9333, 9229, 9515];
    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        UseProxy = false,
        AllowAutoRedirect = false,
        ConnectTimeout = TimeSpan.FromMilliseconds(60),
    }) { Timeout = TimeSpan.FromMilliseconds(100) };

    // Recheck the live DOM inside the action, including changes made by focus handlers.
    private static readonly string PrivacyChecks = $$"""
        const pagePattern = new RegExp({{JsonSerializer.Serialize(PrivacyRedactor.SensitiveWindowPattern().ToString())}}, 'i');
        const sensitivePage = () => pagePattern.test(document.title + ' ' + location.href);
        const fieldPattern = new RegExp({{JsonSerializer.Serialize(PrivacyRedactor.SensitiveFieldPattern().ToString())}}, 'i');
        const boundary = new RegExp({{JsonSerializer.Serialize(PrivacyRedactor.IdentifierBoundary().ToString())}}, 'g');
        const sensitiveField = (el, label = '') => {
          const labels = [...(el.labels || [])].map(l => l.innerText);
          const linked = (el.getAttribute('aria-labelledby') || '').split(/\s+/)
            .map(id => el.ownerDocument.getElementById(id)?.innerText);
          const metadata = [label, el.id, el.name, el.placeholder, el.autocomplete, el.className,
            el.getAttribute('aria-label'), ...labels, ...linked].join(' ');
          return el.type === 'password' || fieldPattern.test(metadata.replaceAll('_', ' ').replace(boundary, ' '));
        };
        """;

    private readonly ElementRefTable _refs;
    private ClientWebSocket? _ws;
    private CdpTarget? _connectedTarget;
    private int _nextMessageId = 1;
    private readonly SemaphoreSlim _sendLock = new(1);
    private DateTimeOffset _lastEmptyDiscovery = DateTimeOffset.MinValue;

    public CdpTarget? ConnectedTarget => _connectedTarget;
    public bool IsConnected => _ws is { State: WebSocketState.Open };

    public CdpBridge(ElementRefTable refs)
    {
        _refs = refs;
    }

    public static bool IsBrowserProcess(string processName) =>
        processName.ToLowerInvariant() is "chrome" or "msedge" or "brave" or "arc" or "chromium" or "vivaldi" or "opera" or "electron" or "msedgewebview2";

    internal static CdpTarget? MatchPage(IEnumerable<CdpTarget> targets, string? windowTitle)
    {
        var pages = targets.Where(t => t.Type == "page" &&
            (string.IsNullOrWhiteSpace(windowTitle) || (!string.IsNullOrWhiteSpace(t.Title) &&
             (windowTitle.Equals(t.Title, StringComparison.OrdinalIgnoreCase) ||
              windowTitle.StartsWith(t.Title + " - ", StringComparison.OrdinalIgnoreCase) ||
              windowTitle.StartsWith(t.Title + " — ", StringComparison.OrdinalIgnoreCase))))).Take(2).ToArray();
        return pages.Length == 1 ? pages[0] : null;
    }

    public async Task<CdpTarget[]> DiscoverTargetsAsync(int[]? extraPorts = null, CancellationToken cancellation = default)
    {
        IEnumerable<int> ports = extraPorts is { Length: > 0 } ? CommonPorts.Concat(extraPorts).Distinct() : CommonPorts;
        Task<CdpTarget[]>[] probes = ports.Select(port => ProbePortAsync(port, cancellation)).ToArray();
        CdpTarget[][] batches = await Task.WhenAll(probes).ConfigureAwait(false);
        return batches.SelectMany(b => b).ToArray();
    }

    internal static async Task<CdpTarget[]> ProbePortAsync(int port, CancellationToken cancellation)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts.CancelAfter(TimeSpan.FromMilliseconds(95));
            string json = await Http.GetStringAsync($"http://127.0.0.1:{port}/json/list", cts.Token).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var targets = new List<CdpTarget>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                string? type = ComputerUseJson.GetString(item, "type");
                string? wsUrl = ComputerUseJson.GetString(item, "webSocketDebuggerUrl");
                if (string.IsNullOrWhiteSpace(wsUrl) || !IsLoopbackWs(wsUrl)) continue;
                if (type is not ("page" or "webview" or "iframe")) continue;
                targets.Add(new CdpTarget(
                    Id: ComputerUseJson.GetString(item, "id") ?? "",
                    Title: ComputerUseJson.GetString(item, "title") ?? "",
                    Url: ComputerUseJson.GetString(item, "url") ?? "",
                    Type: type,
                    WebSocketDebuggerUrl: wsUrl,
                    Port: port,
                    BrowserName: $"cdp:{port}"));
            }
            return targets.ToArray();
        }
        catch { return []; }
    }

    public async Task<bool> TryAttachAsync(string? titleHint = null, int[]? extraPorts = null, CancellationToken cancellation = default)
    {
        if (extraPorts is not { Length: > 0 } && !IsConnected &&
            (DateTimeOffset.UtcNow - _lastEmptyDiscovery).TotalSeconds < 45)
            return false;

        CdpTarget[] targets = await DiscoverTargetsAsync(extraPorts, cancellation).ConfigureAwait(false);
        if (targets.Length == 0)
        {
            _lastEmptyDiscovery = DateTimeOffset.UtcNow;
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }
        if (MatchPage(targets, titleHint) is not { } chosen)
        {
            await DisconnectAsync().ConfigureAwait(false);
            return false;
        }

        if (IsConnected && _connectedTarget?.WebSocketDebuggerUrl == chosen.WebSocketDebuggerUrl)
        {
            _connectedTarget = chosen;
            return true;
        }

        return await ConnectTargetAsync(chosen, cancellation).ConfigureAwait(false);
    }

    public async Task<bool> ConnectTargetAsync(CdpTarget target, CancellationToken cancellation = default)
    {
        if (!IsLoopbackWs(target.WebSocketDebuggerUrl)) return false;
        await DisconnectAsync().ConfigureAwait(false);
        var ws = new ClientWebSocket();
        ws.Options.Proxy = null;
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            cts.CancelAfter(TimeSpan.FromSeconds(3));
            await ws.ConnectAsync(new Uri(target.WebSocketDebuggerUrl), cts.Token).ConfigureAwait(false);
            _ws = ws;
            _connectedTarget = target;
            await SendCommandAsync("DOM.enable", null, cts.Token).ConfigureAwait(false);
            await SendCommandAsync("Page.enable", null, cts.Token).ConfigureAwait(false);
            await SendCommandAsync("Accessibility.enable", null, cts.Token).ConfigureAwait(false);
            return true;
        }
        catch
        {
            ws.Dispose();
            _ws = null;
            _connectedTarget = null;
            return false;
        }
    }

    public async Task<SemanticElement[]> CaptureWebElementsAsync(nint browserHwnd, int maxElements = 60, CancellationToken cancellation = default)
    {
        if (!IsConnected) return [];

        // Read viewport metrics once for this snapshot, including browser zoom.
        using var metrics = await SendCommandAsync("Runtime.evaluate", new
        {
            expression = "[document.hasFocus(),devicePixelRatio,innerWidth,innerHeight,document.title,location.href]",
            returnByValue = true
        }, cancellation).ConfigureAwait(false);
        if (metrics is null || !metrics.RootElement.TryGetProperty("result", out var result) ||
            !result.TryGetProperty("value", out var viewport) || viewport.ValueKind != JsonValueKind.Array ||
            viewport.GetArrayLength() != 6 || viewport[0].ValueKind != JsonValueKind.True)
        {
            await DisconnectAsync().ConfigureAwait(false);
            return [];
        }
        string currentUrl = viewport[5].GetString() ?? "";
        bool sensitiveTab = PrivacyRedactor.IsSensitiveWindow(viewport[4].GetString(), "", currentUrl);
        double dpi = viewport[1].GetDouble();
        var client = ScreenCaptureEngine.GetClientScreenBounds(browserHwnd);
        int height = (int)Math.Round(viewport[3].GetDouble() * dpi);
        ScreenRect winRect = new(client.X, client.Bottom - height, (int)Math.Round(viewport[2].GetDouble() * dpi), height);
        using JsonDocument? axDoc = await SendCommandAsync("Accessibility.getFullAXTree", new { depth = 8 }, cancellation).ConfigureAwait(false);
        var results = new List<SemanticElement>(maxElements);
        if (axDoc is not null && axDoc.RootElement.TryGetProperty("nodes", out JsonElement nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            // Chromium can repeat an input value in a StaticText descendant under ignored nodes.
            var byId = nodes.EnumerateArray().ToDictionary(n => n.GetProperty("nodeId").GetString()!);
            var maskedDescendants = new HashSet<string>();
            foreach (JsonElement node in nodes.EnumerateArray())
            {
                if (results.Count >= maxElements) break;
                if (maskedDescendants.Contains(node.GetProperty("nodeId").GetString()!)) continue;
                if (ComputerUseJson.GetBool(node, "ignored")) continue;
                string role = AxValue(node, "role")?.ToLowerInvariant() ?? "";
                if (!IsUsefulWebRole(role)) continue;
                string name = AxValue(node, "name") ?? "";
                string? val = AxValue(node, "value");
                if (string.IsNullOrWhiteSpace(name) && string.IsNullOrWhiteSpace(val) && role is "generic" or "statictext")
                    continue;
                int? backendId = ComputerUseJson.GetInt(node, "backendDOMNodeId");
                bool isPassword = AxBoolProperty(node, "protected") ||
                                  PrivacyRedactor.IsSensitiveField(name, "", role, "", false);
                if (!isPassword && !sensitiveTab && role is "textbox" or "searchbox" or "combobox" or "spinbutton")
                    isPassword = backendId is null || await IsSensitiveInputAsync(backendId.Value, cancellation).ConfigureAwait(false);
                if (isPassword && role is "textbox" or "searchbox" or "combobox" or "spinbutton")
                    MarkDescendants(node, byId, maskedDescendants);
                bool focused = AxBoolProperty(node, "focused");
                bool disabled = AxBoolProperty(node, "disabled");
                bool? checkedState = AxTriState(node, "checked");
                string safeName = isPassword || sensitiveTab ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(name);
                string? safeVal = PrivacyRedactor.RedactElementValue(val, isPassword, sensitiveTab || isPassword);

                string stableKey = $"cdp:{_connectedTarget?.Id}:{backendId ?? results.Count}:{role}:{safeName}";
                string refId = _refs.AssignRef(ElementSource.Cdp, stableKey);
                ScreenRect bounds = ScreenRect.Empty;
                if (backendId is > 0 && IsInteractiveWebRole(role) && results.Count < 35)
                {
                    bounds = await TryGetScreenBoundsAsync(backendId.Value, winRect, dpi, cancellation).ConfigureAwait(false);
                }

                results.Add(new SemanticElement(
                    RefId: refId,
                    Source: ElementSource.Cdp,
                    Role: role,
                    Name: safeName,
                    Value: safeVal,
                    Bounds: bounds,
                    Hwnd: browserHwnd,
                    RuntimeKey: stableKey,
                    Depth: 1,
                    HasChildren: false,
                    IsExpanded: true,
                    IsEnabled: !disabled,
                    IsFocused: focused,
                    IsChecked: checkedState,
                    IsPassword: isPassword,
                    IsRedacted: isPassword || sensitiveTab,
                    IsInteractive: IsInteractiveWebRole(role),
                    Patterns: ["cdp"],
                    CdpBackendNodeId: backendId,
                    CdpUrl: sensitiveTab ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(currentUrl)));
            }
        }

        return _refs.ReplaceSource(ElementSource.Cdp, results);
    }

    public async Task<ToolExecutionResult> ClickTextAsync(string text, CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        if (string.IsNullOrWhiteSpace(text)) return new(false, "Provide text to click.");
        string lit = JsonSerializer.Serialize(text.Trim().ToLowerInvariant());
        string js = $$"""
            (() => {
              {{PrivacyChecks}}
              if (sensitivePage()) return '';
              const q = {{lit}};
              const els = [...document.querySelectorAll('a,button,input[type=submit],input[type=button],[role=button],[role=link],[role=tab],[role=menuitem],label,summary')];
              const hit = els.find(e => ((e.innerText || e.value || e.getAttribute('aria-label') || '').trim().toLowerCase() === q))
                       || els.find(e => ((e.innerText || e.value || e.getAttribute('aria-label') || '').trim().toLowerCase().includes(q)));
              if (!hit || (hit.control && sensitiveField(hit.control))) return '';
              hit.scrollIntoView({block:'center'});
              hit.click();
              return (hit.innerText || hit.value || hit.getAttribute('aria-label') || 'element').trim().slice(0, 60);
            })()
            """;
        using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new { expression = js, returnByValue = true }, cancellation).ConfigureAwait(false);
        string matched = res is not null && res.RootElement.TryGetProperty("result", out JsonElement r) ? ComputerUseJson.GetString(r, "value") ?? "" : "";
        return string.IsNullOrEmpty(matched)
            ? new(false, $"No clickable web text matching \"{text}\".")
            : new(true, $"Clicked \"{matched}\" via CDP.");
    }

    public async Task<ToolExecutionResult> FillByTextAsync(string targetHint, string value, bool clearFirst = true,
        bool submit = false, CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        string qLit = JsonSerializer.Serialize((targetHint ?? "").Trim().ToLowerInvariant());
        string vLit = JsonSerializer.Serialize(value ?? "");
        string js = $$"""
            (() => {
              {{PrivacyChecks}}
              const q = {{qLit}};
              const v = {{vLit}};
              const inputs = [...document.querySelectorAll('input:not([type=hidden]):not([type=submit]):not([type=button]),textarea,[contenteditable=true]')];
              const matches = inputs.filter(e => q
                ? [e.placeholder, e.getAttribute('aria-label'), e.name, e.id].some(s => (s||'').toLowerCase().includes(q))
                : e === document.activeElement);
              if (matches.length !== 1) return false;
              const el = matches[0];
              if (sensitivePage() || sensitiveField(el) || el.readOnly || el.matches(':disabled') || !el.checkVisibility()) return false;
              el.scrollIntoView({block:'center'});
              el.focus();
              if (document.activeElement !== el || sensitivePage() || sensitiveField(el)) return false;
              const next = {{(clearFirst ? "v" : "(el.value || el.innerText || '') + v")}};
              const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(el), 'value')?.set;
              if (setter) setter.call(el, next); else if ('value' in el) el.value = next; else el.innerText = next;
              el.dispatchEvent(new Event('input', {bubbles:true}));
              el.dispatchEvent(new Event('change', {bubbles:true}));
              return el.isConnected && document.activeElement === el && (el.value ?? el.innerText) === next;
            })()
            """;
        using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new { expression = js, returnByValue = true }, cancellation).ConfigureAwait(false);
        bool ok = res is not null && res.RootElement.TryGetProperty("result", out JsonElement r) &&
                  r.TryGetProperty("value", out JsonElement val) && val.ValueKind == JsonValueKind.True;
        if (!ok) return new(false, $"Could not find web input matching \"{targetHint}\".");
        if (submit)
        {
            if (!await PressEnterAsync(cancellation).ConfigureAwait(false))
                return new(false, "Enter was not confirmed.");
        }
        string valStr = value ?? "";
        return new(true, $"Filled web input \"{targetHint}\" ({valStr.Length} chars{(submit ? " + Enter" : "")}).");
    }

    private async Task<bool> PressEnterAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        bool pressed;
        bool released;
        try
        {
            using var down = await SendCommandAsync("Input.dispatchKeyEvent",
                new { type = "keyDown", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13 }, cancellation).ConfigureAwait(false);
            pressed = down is not null;
        }
        finally
        {
            using var timeout = new CancellationTokenSource(1000);
            using var up = await SendCommandAsync("Input.dispatchKeyEvent",
                new { type = "keyUp", key = "Enter", code = "Enter", windowsVirtualKeyCode = 13 }, timeout.Token).ConfigureAwait(false);
            released = up is not null;
        }
        return pressed && released;
    }

    public async Task<ToolExecutionResult> NavigateAsync(string url, CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri.Scheme is not ("http" or "https" or "file"))
            return new(false, "Only http://, https://, or file:// URLs are allowed.");
        await SendCommandAsync("Page.navigate", new { url = uri.ToString() }, cancellation).ConfigureAwait(false);
        // Wait for document readyState === 'complete' (up to 6s) instead of blind 350ms sleep.
        var deadline = DateTime.UtcNow.AddSeconds(6);
        while (DateTime.UtcNow < deadline)
        {
            await Task.Delay(180, cancellation).ConfigureAwait(false);
            using JsonDocument? state = await SendCommandAsync("Runtime.evaluate",
                new { expression = "document.readyState", returnByValue = true }, cancellation).ConfigureAwait(false);
            string? rs = state is not null && state.RootElement.TryGetProperty("result", out JsonElement r)
                ? ComputerUseJson.GetString(r, "value") : null;
            if (rs == "complete") break;
        }
        if (_connectedTarget is not null) _connectedTarget = _connectedTarget with { Url = uri.ToString() };
        return new(true, $"Navigated to {uri}.");
    }

    public async Task<ToolExecutionResult> ExtractFormFieldsAsync(CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        string js = $$"""
            (() => {
              {{PrivacyChecks}}
              if (sensitivePage()) return '{{PrivacyRedactor.Mask}}';
              const out = [];
              const norm = s => (s || '').replace(/\s+/g, ' ').trim();
              const labelFor = (el) => {
                if (el.getAttribute('aria-label')) return norm(el.getAttribute('aria-label'));
                const lby = el.getAttribute('aria-labelledby');
                if (lby) {
                  const txt = lby.split(/\s+/).map(id => norm(document.getElementById(id)?.innerText)).filter(Boolean).join(' ');
                  if (txt) return txt;
                }
                if (el.id) {
                  const lbl = document.querySelector(`label[for="${CSS.escape(el.id)}"]`);
                  if (lbl) return norm(lbl.innerText);
                }
                const card = el.closest('[role="listitem"], .freebirdFormviewerViewNumberedItemContainer, [data-params], fieldset, .form-group, .field');
                if (card) {
                  const h = card.querySelector('[role="heading"], legend, label, .M7eMe');
                  if (h) return norm(h.innerText);
                }
                return norm(el.placeholder || el.name || el.type || 'Field');
              };
              const seen = new Set();
              document.querySelectorAll('input:not([type=hidden]):not([type=submit]):not([type=button]), textarea, select, [role="radio"], [role="checkbox"], [role="listbox"], [role="combobox"]').forEach((el, idx) => {
                const r = el.getBoundingClientRect();
                if (r.width === 0 && r.height === 0) return;
                const role = el.getAttribute('role') || el.tagName.toLowerCase();
                const type = el.type || role;
                const fullLabel = labelFor(el);
                if (sensitiveField(el, fullLabel)) {
                  out.push(`${out.length + 1}. {{PrivacyRedactor.Mask}}`);
                  return;
                }
                const label = fullLabel.slice(0, 80);
                const req = el.required || el.getAttribute('aria-required') === 'true' || label.includes('*');
                const val = 'value' in el ? String(el.value || '') : (el.getAttribute('aria-checked') || (el.checked ? 'checked' : ''));
                let extra = '';
                if (el.tagName === 'SELECT') extra = ' options=[' + [...el.options].slice(0, 12).map(o => norm(o.text)).join(', ') + ']';
                const key = type + '|' + label + '|' + val;
                if (seen.has(key)) return;
                seen.add(key);
                out.push(`${out.length + 1}. [${type}${req ? ', required' : ''}] "${label}"${val ? ` = "${val.slice(0, 40)}"` : ' (empty)'}${extra}`);
              });
              const hasSubmit = !![...document.querySelectorAll('button, input[type=submit], [role=button]')].find(b => /submit|send|next|continue/i.test(b.innerText || b.value || ''));
              return (document.title ? `FORM: "${document.title}" (${location.href})\n` : '') +
                     (out.length ? out.slice(0, 30).join('\n') : 'No interactive form fields detected.') +
                     (hasSubmit ? '\n[Submit / Next button present]' : '');
            })()
            """;
        using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new { expression = js, returnByValue = true }, cancellation).ConfigureAwait(false);
        string text = res is not null && res.RootElement.TryGetProperty("result", out JsonElement r)
            ? ComputerUseJson.GetString(r, "value") ?? "" : "";
        return new(!string.IsNullOrWhiteSpace(text), "Extracted form fields via CDP.", StateMayHaveChanged: false, ExtractedData: PrivacyRedactor.RedactSecrets(text));
    }

    public Task<ToolExecutionResult> ClickRefAsync(string refId, CancellationToken cancellation = default) =>
        InvokeNodeAsync(refId, null, false, false, cancellation);

    public Task<ToolExecutionResult> FillRefAsync(string refId, string text, bool clearFirst = true,
        bool pressEnter = false, CancellationToken cancellation = default) =>
        InvokeNodeAsync(refId, text, clearFirst, pressEnter, cancellation);

    private async Task<ToolExecutionResult> InvokeNodeAsync(string refId, string? text, bool clear, bool enter, CancellationToken cancellation)
    {
        var element = _refs.Get(refId);
        if (_connectedTarget is not { } target || element?.CdpBackendNodeId is not { } backendId ||
            element.RuntimeKey?.StartsWith($"cdp:{target.Id}:", StringComparison.Ordinal) != true ||
            !element.IsEnabled || element.IsPassword || element.IsRedacted)
            return new(false, "Web target unavailable. Refresh the current page map.");

        string? objectId = await ResolveObjectIdAsync(backendId, cancellation).ConfigureAwait(false);
        if (objectId is null) return new(false, "Web element expired.");
        string act = $$"""
            function(value, clear) {
              {{PrivacyChecks}}
              if (!this.isConnected || !this.ownerDocument.hasFocus() || this.disabled || sensitivePage()) return false;
              const editable = this.matches('input:not([type=button],[type=submit],[type=reset]),textarea,select,[role=textbox],[role=searchbox],[role=combobox],[role=spinbutton]') || this.isContentEditable;
              if (editable && sensitiveField(this)) return false;
              this.scrollIntoView({block:'nearest'});
              const r = this.getBoundingClientRect();
              if (!r.width || !r.height) return false;
              const hit = this.getRootNode().elementFromPoint(r.left+r.width/2, r.top+r.height/2);
              if (!hit || !this.contains(hit)) return false;
              if (value == null) {
                if (typeof this.click !== 'function') return false;
                this.click();
                return true;
              }
              if (this.readOnly || (!this.matches('input,textarea,select') && !this.isContentEditable)) return false;
              this.focus();
              if (!this.matches(':focus') || sensitivePage() || sensitiveField(this)) return false;
              const key = this.isContentEditable ? 'innerText' : 'value';
              const expected = clear ? value : this[key] + value;
              const setter = Object.getOwnPropertyDescriptor(Object.getPrototypeOf(this), key)?.set;
              if (setter) setter.call(this, expected);
              else this[key] = expected;
              this.dispatchEvent(new Event('input',{bubbles:true}));
              this.dispatchEvent(new Event('change',{bubbles:true}));
              return this[key] === expected && this.matches(':focus');
            }
            """;
        try
        {
            using var response = await SendCommandAsync("Runtime.callFunctionOn", new
            {
                objectId, functionDeclaration = act,
                arguments = new object[] { new { value = JsonSerializer.SerializeToElement(text) }, new { value = clear } },
                returnByValue = true
            }, cancellation).ConfigureAwait(false);
            if (response is null || !response.RootElement.TryGetProperty("result", out var result) ||
                !ComputerUseJson.GetBool(result, "value"))
                return new(false, "Web interaction failed verification. Refresh the page map.");
            if (enter)
            {
                if (!await PressEnterAsync(cancellation).ConfigureAwait(false))
                    return new(false, "Enter was not confirmed.");
            }
            return new(true, $"Applied web action to [{element.RefId}].");
        }
        finally
        {
            using var timeout = new CancellationTokenSource(500);
            try { using var release = await SendCommandAsync("Runtime.releaseObject", new { objectId }, timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException) { }
        }
    }

    public async Task<ToolExecutionResult> ExtractTextAsync(int maxChars = 12000, CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new
        {
            expression = $$"""
                (() => {
                  {{PrivacyChecks}}
                  if (sensitivePage()) return '{{PrivacyRedactor.Mask}}';
                  const header = document.title ? 'TITLE: ' + document.title + '\nURL: ' + location.href + '\n\n' : '';
                  return header + (document.body?.innerText || '');
                })()
                """,
            returnByValue = true,
        }, cancellation).ConfigureAwait(false);

        string text = "";
        if (res is not null && res.RootElement.TryGetProperty("result", out JsonElement r))
            text = ComputerUseJson.GetString(r, "value") ?? "";

        text = PrivacyRedactor.RedactSecrets(text);
        if (text.Length > maxChars) text = text[..maxChars] + "\n[Truncated]";
        return new(true, $"Extracted {text.Length} chars from active web page.", StateMayHaveChanged: false, ExtractedData: text);
    }

    public async Task<ToolExecutionResult> ScrollAsync(string direction, int amount = 4, CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        int px = Math.Clamp(amount, 1, 20) * 180;
        (int dx, int dy) = direction.ToLowerInvariant() switch
        {
            "up" => (0, -px),
            "left" => (-px, 0),
            "right" => (px, 0),
            _ => (0, px),
        };
        await SendCommandAsync("Runtime.evaluate", new
        {
            expression = $"window.scrollBy({dx}, {dy}); true;",
            returnByValue = true,
        }, cancellation).ConfigureAwait(false);
        return new(true, $"Scrolled {direction} by {px}px.");
    }

    public async Task<ToolExecutionResult> WaitForSelectorAsync(string selector, int timeoutMs = 5000, CancellationToken cancellation = default)
    {
        if (!IsConnected) return new(false, "CDP is not connected.");
        string escaped = JsonSerializer.Serialize(selector);
        var deadline = DateTime.UtcNow.AddMilliseconds(Math.Clamp(timeoutMs, 200, 15000));
        while (DateTime.UtcNow < deadline)
        {
            cancellation.ThrowIfCancellationRequested();
            using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new
            {
                expression = $"Boolean(document.querySelector({escaped}))",
                returnByValue = true,
            }, cancellation).ConfigureAwait(false);
            if (res is not null && res.RootElement.TryGetProperty("result", out JsonElement r) &&
                r.TryGetProperty("value", out JsonElement v) && v.ValueKind == JsonValueKind.True)
                return new(true, $"Selector '{selector}' appeared.", StateMayHaveChanged: false);
            await Task.Delay(120, cancellation).ConfigureAwait(false);
        }
        return new(false, $"Timed out waiting for selector '{selector}'.", StateMayHaveChanged: false);
    }

    public async Task<string?> ActivePageUrlAsync(CancellationToken cancellation = default)
    {
        if (!IsConnected) return _connectedTarget?.Url;
        try
        {
            using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new
            {
                expression = "location.href",
                returnByValue = true,
            }, cancellation).ConfigureAwait(false);
            if (res is not null && res.RootElement.TryGetProperty("result", out JsonElement r))
                return ComputerUseJson.GetString(r, "value");
        }
        catch { }
        return _connectedTarget?.Url;
    }

    /// <summary>
    /// Optional read-only accessibility/DOM chess hint when CDP is attached (orientation, visible turn/game-over banner,
    /// promotion dialog detection). Never reads hidden engine state or opponent secrets; falls back silently to null.
    /// </summary>
    public async Task<string?> TryReadChessDomHintAsync(CancellationToken cancellation = default)
    {
        if (!IsConnected) return null;
        const string js = """
            (() => {
              const board = document.querySelector('wc-chess-board, cg-board, .chessboard, #board, [data-board], [role="grid"][aria-label*="chess" i]');
              if (!board) return '';
              const flipped = board.classList.contains('flipped') ||
                              !!board.closest('.orientation-black, .flipped, [data-orientation="black"]');
              const bodyTxt = (document.body?.innerText || '').slice(0, 2500);
              const statusMatch = bodyTxt.match(/(checkmate|stalemate|draw\b|white wins|black wins|you win|you lose|your turn|white to move|black to move|opponent['’]s turn|game over)/i);
              const promo = !!document.querySelector('.promotion-window, .promotion-square, #promotion-choice, [data-promotion]');
              const parts = ['DOM: board=' + board.tagName.toLowerCase(), 'flipped=' + flipped];
              if (statusMatch) parts.push('status="' + statusMatch[0] + '"');
              if (promo) parts.push('PROMOTION_DIALOG_OPEN=true');
              return parts.join(', ');
            })()
            """;
        try
        {
            using JsonDocument? res = await SendCommandAsync("Runtime.evaluate", new { expression = js, returnByValue = true }, cancellation).ConfigureAwait(false);
            string s = res is not null && res.RootElement.TryGetProperty("result", out JsonElement r)
                ? ComputerUseJson.GetString(r, "value") ?? "" : "";
            return string.IsNullOrWhiteSpace(s) ? null : s;
        }
        catch { return null; }
    }

    private static void MarkDescendants(JsonElement node, Dictionary<string, JsonElement> byId, HashSet<string> masked)
    {
        if (!node.TryGetProperty("childIds", out var children)) return;
        foreach (var child in children.EnumerateArray())
        {
            string id = child.GetString()!;
            if (masked.Add(id) && byId.TryGetValue(id, out var descendant))
                MarkDescendants(descendant, byId, masked);
        }
    }

    private async Task<bool> IsSensitiveInputAsync(int backendNodeId, CancellationToken cancellation)
    {
        using var description = await SendCommandAsync("DOM.describeNode", new { backendNodeId, depth = 0 }, cancellation).ConfigureAwait(false);
        if (description is null || !description.RootElement.TryGetProperty("node", out var node) ||
            !node.TryGetProperty("attributes", out var attributes)) return true;

        for (int i = 0; i + 1 < attributes.GetArrayLength(); i += 2)
        {
            if (attributes[i].GetString() is "id" or "name" or "class" or "type" or "autocomplete" or "placeholder" or "aria-label")
            {
                if (PrivacyRedactor.IsSensitiveField(attributes[i + 1].GetString(), "", "textbox", "", false))
                    return true;
            }
        }
        return false;
    }

    private async Task<string?> ResolveObjectIdAsync(int backendNodeId, CancellationToken cancellation)
    {
        using JsonDocument? doc = await SendCommandAsync("DOM.resolveNode", new { backendNodeId }, cancellation).ConfigureAwait(false);
        if (doc is not null && doc.RootElement.TryGetProperty("object", out JsonElement obj))
            return ComputerUseJson.GetString(obj, "objectId");
        return null;
    }

    private async Task<ScreenRect> TryGetScreenBoundsAsync(int backendNodeId, ScreenRect winRect, double dpi, CancellationToken cancellation)
    {
        try
        {
            using JsonDocument? doc = await SendCommandAsync("DOM.getBoxModel", new { backendNodeId }, cancellation).ConfigureAwait(false);
            if (doc is null || !doc.RootElement.TryGetProperty("model", out JsonElement model) ||
                !model.TryGetProperty("content", out JsonElement quad) || quad.GetArrayLength() < 8)
                return ScreenRect.Empty;
            double x0 = quad[0].GetDouble() * dpi;
            double y0 = quad[1].GetDouble() * dpi;
            double x2 = quad[4].GetDouble() * dpi;
            double y2 = quad[5].GetDouble() * dpi;
            int w = Math.Max(0, (int)Math.Round(x2 - x0));
            int h = Math.Max(0, (int)Math.Round(y2 - y0));
            if (w == 0 || h == 0) return ScreenRect.Empty;
            return new ScreenRect(winRect.X + (int)Math.Round(x0), winRect.Y + (int)Math.Round(y0), w, h);
        }
        catch { return ScreenRect.Empty; }
    }

    private async Task<JsonDocument?> SendCommandAsync(string method, object? parameters, CancellationToken cancellation)
    {
        if (_ws is not { State: WebSocketState.Open } ws) return null;
        int id = Interlocked.Increment(ref _nextMessageId);
        var payload = parameters is null
            ? JsonSerializer.SerializeToUtf8Bytes(new { id, method }, ComputerUseJson.Compact)
            : JsonSerializer.SerializeToUtf8Bytes(new { id, method, @params = parameters }, ComputerUseJson.Compact);

        await _sendLock.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await ws.SendAsync(payload, WebSocketMessageType.Text, true, cancellation).ConfigureAwait(false);
            var buffer = new byte[16 * 1024];
            while (true)
            {
                using var ms = new MemoryStream();
                WebSocketReceiveResult received;
                do
                {
                    received = await ws.ReceiveAsync(buffer, cancellation).ConfigureAwait(false);
                    if (received.MessageType == WebSocketMessageType.Close) return null;
                    ms.Write(buffer, 0, received.Count);
                } while (!received.EndOfMessage);

                JsonDocument doc = JsonDocument.Parse(ms.ToArray());
                if (doc.RootElement.TryGetProperty("id", out JsonElement msgId) && msgId.TryGetInt32(out int parsedId) && parsedId == id)
                {
                    if (doc.RootElement.TryGetProperty("result", out JsonElement result))
                    {
                        JsonDocument cloned = JsonDocument.Parse(result.GetRawText());
                        doc.Dispose();
                        return cloned;
                    }
                    doc.Dispose();
                    return null;
                }
                doc.Dispose();
            }
        }
        finally { _sendLock.Release(); }
    }

    private static bool IsLoopbackWs(string wsUrl) =>
        Uri.TryCreate(wsUrl, UriKind.Absolute, out Uri? uri) &&
        uri.Scheme == "ws" &&
        (uri.Host is "127.0.0.1" or "localhost" or "::1");

    private static bool IsUsefulWebRole(string role) => role is
        "link" or "button" or "textbox" or "searchbox" or "combobox" or "checkbox" or "radio" or
        "switch" or "tab" or "menuitem" or "option" or "slider" or "spinbutton" or "heading" or "statictext";

    private static bool IsInteractiveWebRole(string role) => role is
        "link" or "button" or "textbox" or "searchbox" or "combobox" or "checkbox" or "radio" or
        "switch" or "tab" or "menuitem" or "option" or "slider" or "spinbutton";

    private static string? AxValue(JsonElement node, string prop) =>
        node.TryGetProperty(prop, out JsonElement p) && p.ValueKind == JsonValueKind.Object
            ? ComputerUseJson.GetString(p, "value") : null;

    private static bool AxBoolProperty(JsonElement node, string propName)
    {
        if (!node.TryGetProperty("properties", out JsonElement props) || props.ValueKind != JsonValueKind.Array) return false;
        foreach (JsonElement prop in props.EnumerateArray())
        {
            if (ComputerUseJson.GetString(prop, "name") == propName &&
                prop.TryGetProperty("value", out JsonElement val) &&
                val.TryGetProperty("value", out JsonElement inner) &&
                inner.ValueKind == JsonValueKind.True) return true;
        }
        return false;
    }

    private static bool? AxTriState(JsonElement node, string propName)
    {
        if (!node.TryGetProperty("properties", out JsonElement props) || props.ValueKind != JsonValueKind.Array) return null;
        foreach (JsonElement prop in props.EnumerateArray())
        {
            if (ComputerUseJson.GetString(prop, "name") != propName) continue;
            string? s = prop.TryGetProperty("value", out JsonElement val) ? ComputerUseJson.GetString(val, "value") : null;
            if (s == "true") return true;
            if (s == "false") return false;
        }
        return null;
    }

    public async Task DisconnectAsync()
    {
        ClientWebSocket? ws = Interlocked.Exchange(ref _ws, null);
        _connectedTarget = null;
        _refs.ReplaceSource(ElementSource.Cdp, []);
        if (ws is null) return;
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                using var timeout = new CancellationTokenSource(500);
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Done", timeout.Token).ConfigureAwait(false);
            }
        }
        catch { }
        finally { ws.Dispose(); }
    }

    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _sendLock.Dispose();
    }
}
