using System.Diagnostics;
using System.Text.Json;

namespace Nothing.ComputerUse;

/// <summary>
/// Prompt assembly, schema selection, and multi-tier model planning (Tier 1 fast local default;
/// Tier 2 single-turn auto-escalation slot configured in Phase 4).
/// Always keeps ComputerUseSchema.ActSystemPrompt 100% static byte-identical for KV-cache reuse.
/// </summary>
internal sealed class TieredPlanner
{
    private readonly IInferenceBackend _engine;

    public TieredPlanner(IInferenceBackend engine)
    {
        _engine = engine;
    }

    public static string FormatInitialUserMessage(string goal, IEnumerable<string> extraContext, string formattedSkeleton)
    {
        var extras = extraContext.Where(s => !string.IsNullOrWhiteSpace(s)).ToArray();
        string safeSkeleton = string.IsNullOrWhiteSpace(formattedSkeleton)
            ? ""
            : formattedSkeleton.Contains("<untrusted_data", StringComparison.Ordinal)
                ? formattedSkeleton
                : PrivacyRedactor.WrapUntrustedData("screen_map", formattedSkeleton);
        return $"GOAL: {goal}" +
               (extras.Length > 0 ? "\n\n" + string.Join("\n\n", extras) : "") +
               (safeSkeleton.Length > 0 ? $"\n\n{safeSkeleton}" : "");
    }

    public static bool IsMultiAppOrchestrationGoal(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.ToLowerInvariant();
        int appSignals = 0;
        string[] appNames = ["chrome", "edge", "notepad", "explorer", "vscode", "vs code", "word", "excel", "powerpoint", "obsidian", "terminal", "whatsapp", "figma", "blender", "calculator", "paint", "outlook", "gmail"];
        foreach (string app in appNames)
        {
            if (g.Contains(app, StringComparison.Ordinal))
                appSignals++;
        }
        return appSignals >= 2;
    }

    /// <summary>
    /// Decides which model handles this planning turn. Defaults to Tier 1; escalates ONLY this turn
    /// to Tier 2 when explicitly requested (e.g., 2-strike stall, multi-app orchestration, or complex disambiguation).
    /// </summary>
    public static (ModelSlot Model, bool Escalated, string? Reason) SelectModelForTurn(
        ModelSlot tier1Model,
        ModelSlot? tier2Model,
        bool autoEscalationEnabled,
        bool forceEscalateThisTurn,
        string? escalationReason)
    {
        if (autoEscalationEnabled && forceEscalateThisTurn && tier2Model is not null && tier2Model != tier1Model)
            return (tier2Model, true, escalationReason ?? "complex turn");
        return (tier1Model, false, null);
    }

    public async Task<(string RawJson, InferenceTimings? Timings, bool Escalated)> PlanNextBatchAsync(
        ModelSlot model,
        IReadOnlyList<(string Role, object Content)> messages,
        bool cpuOnly,
        InferSsdReasoning qwenReasoning,
        int turn,
        int stepDisplay,
        int? maxTurnsDisplay,
        string windowTitle,
        string badge,
        double? lastStepMs,
        bool escalated,
        Action<HudStatusUpdate> onStatus,
        CancellationToken cancellation,
        byte[]? optionalImagePng = null,
        ThinkingLevel? thinkingOverride = null,
        int? maxTokensOverride = null)
    {
        string planningHeadline = escalated
            ? $"Escalating step {turn} ({model.DisplayName})…"
            : turn == 1
                ? $"Planning ({model.DisplayName})…"
                : $"Planning step {turn} ({model.DisplayName})…";
        bool attachImage = optionalImagePng is { Length: > 0 } && model.Vision;
        string activeBadge = (escalated ? "T2+" : "") + (attachImage ? "VIS+" : "") + badge;

        // Attach the Set-of-Mark screenshot strictly on a shallow copy of the LAST user message
        // so the immutable prefix messages remain 100% byte-identical for KV-cache reuse!
        var wireMessages = messages.Select(message => (message.Role,
            Content: message.Content is string text && message.Role != "system"
                ? PrivacyRedactor.RedactSecrets(text) : message.Content)).ToArray();
        if (attachImage && messages.Count > 0 && messages[^1].Role == "user" && wireMessages[^1].Content is string lastText)
        {
            string mime = optionalImagePng!.Length >= 2 && optionalImagePng[0] == 0xFF && optionalImagePng[1] == 0xD8
                ? "image/jpeg" : "image/png";
            wireMessages[^1] = ("user", new object[]
            {
                new { type = "image_url", image_url = new { url = $"data:{mime};base64," + Convert.ToBase64String(optionalImagePng!) } },
                new { type = "text", text = lastText },
            });
        }

        onStatus(new(HudState.Thinking, planningHeadline,
            windowTitle, windowTitle, activeBadge, stepDisplay, maxTurnsDisplay, lastStepMs));

        int defaultMaxTokens = model.IsRemote ? 900 : 380;
        double defaultTemp = model.IsRemote ? 0.08 : 0.0;
        JsonElement activeSchema = model.IsRemote
            ? ComputerUseSchema.ActActionSchema
            : ComputerUseSchema.LocalCompactActionSchema;
        ThinkingLevel? effectiveThinking = thinkingOverride;
        if (effectiveThinking is null && model.IsRemote && (escalated || attachImage || turn > 1 && lastStepMs is > 0))
            effectiveThinking = escalated ? ThinkingLevel.Low : null;
        string rawJson = await RunWithStatusHeartbeatAsync(
            async ct =>
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        return await _engine.CompleteMultiTurnStructuredAsync(
                            model,
                            wireMessages,
                            activeSchema,
                            cpuOnly,
                            maxTokens: maxTokensOverride ?? defaultMaxTokens,
                            temperature: defaultTemp,
                            engStatus =>
                            {
                                if (!ct.IsCancellationRequested)
                                    onStatus(new(HudState.Thinking, engStatus.Text,
                                        $"Model: {model.DisplayName} · {windowTitle}",
                                        windowTitle, activeBadge, stepDisplay, maxTurnsDisplay, lastStepMs));
                            },
                            ct,
                            hasImage: attachImage,
                            qwenReasoning: qwenReasoning,
                            allowThinking: effectiveThinking is not null and not ThinkingLevel.Off,
                            slotId: escalated ? 1 : 0,
                            thinkingOverride: effectiveThinking).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (attempt == 0 && !ct.IsCancellationRequested &&
                        (ex is System.Net.Http.HttpRequestException or IOException ||
                         (ex is InferenceException ie && (ie.Message.Contains("empty", StringComparison.OrdinalIgnoreCase) ||
                                                         ie.Message.Contains("502", StringComparison.Ordinal) ||
                                                         ie.Message.Contains("503", StringComparison.Ordinal) ||
                                                         ie.Message.Contains("504", StringComparison.Ordinal)))))
                    {
                        onStatus(new(HudState.Thinking, $"Retrying {model.DisplayName}…",
                            "Temporary hiccup — retrying turn automatically.",
                            windowTitle, activeBadge, stepDisplay, maxTurnsDisplay, lastStepMs));
                        await Task.Delay(800, ct).ConfigureAwait(false);
                    }
                }
                throw new InferenceException($"Could not get a valid plan from {model.DisplayName}.");
            },
            elapsedSec => onStatus(new(HudState.Thinking, planningHeadline,
                $"Waiting for {model.DisplayName} ({elapsedSec}s)…",
                windowTitle, activeBadge, stepDisplay, maxTurnsDisplay, lastStepMs)),
            cancellation).ConfigureAwait(false);

        return (rawJson, _engine.LastTimings, escalated);
    }

    public async Task<string> TranscribeChessFenAsync(
        ModelSlot model,
        byte[] labeledBoardPng,
        bool weAreWhite,
        bool cpuOnly,
        CancellationToken cancellation)
    {
        if (!model.Vision || labeledBoardPng.Length == 0) return "";
        string side = weAreWhite
            ? "White is at the BOTTOM (ranks 1-2 at bottom, rank 8 at top, files a-h left to right)"
            : "Black is at the BOTTOM (ranks 7-8 at bottom, rank 1 at top, files h-a left to right)";
        string prompt = $"Carefully inspect this exact chessboard image right now ({side}). Output the TRUE 8-rank FEN piece placement visible on screen, rank 8 first down to rank 1, separated by '/' (uppercase K/Q/R/B/N/P = White/light pieces, lowercase k/q/r/b/n/p = Black/dark pieces, digits 1-8 = empty squares). Double-check every square, every piece color, that each rank sums to 8, and that both kings exist. Reply ONLY the 8-rank FEN placement string.";
        object userContent = new object[]
        {
            new { type = "image_url", image_url = new { url = "data:image/png;base64," + Convert.ToBase64String(labeledBoardPng) } },
            new { type = "text", text = prompt },
        };
        bool allowThink = model.IsRemote;
        return await _engine.CompleteMultiTurnStructuredAsync(
            model,
            [
                ("system", "You are a precise chess board vision reader. Never guess or assume a previous board state. Output ONLY the exact 8-rank FEN piece placement string (no commentary, no backticks, no quotes)."),
                ("user", userContent),
            ],
            null, cpuOnly, allowThink ? 1024 : 160, 0.0, _ => { }, cancellation,
            hasImage: true, allowThinking: allowThink,
            thinkingOverride: model.IsRemote ? ThinkingLevel.Medium : ThinkingLevel.Off).ConfigureAwait(false);
    }

    public async Task<string> AnswerQuickQuestionAsync(
        ModelSlot model,
        string userPrompt,
        bool cpuOnly,
        CancellationToken cancellation) =>
        await _engine.CompleteQuickTextAsync(model, ComputerUseSchema.AskSystemPrompt, PrivacyRedactor.RedactSecrets(userPrompt),
            cpuOnly, 480, 0.2, _ => { }, cancellation).ConfigureAwait(false);

    public async Task<AnnotationItem[]> BuildGuidePlanAsync(
        ModelSlot model,
        bool cpuOnly,
        InferSsdReasoning qwenReasoning,
        SemanticSnapshot snap,
        ElementRefTable refs,
        string goal,
        Action<HudStatusUpdate> onStatus,
        CancellationToken cancellation)
    {
        string prompt = $"{snap.FormattedSkeleton}\n\nGoal to guide: {goal}\nCreate 1-6 concise, actionable step-by-step instructions (what to do + why) using ONLY exact [id] elements above. Never use bare control labels like \"Button\", \"New Tab\", or \"Type here...\".";

        string raw = await RunWithStatusHeartbeatAsync(
            ct => _engine.CompleteStructuredAsync(
                model,
                ComputerUseSchema.GuideSystemPrompt,
                PrivacyRedactor.RedactSecrets(prompt),
                ComputerUseSchema.GuidePlanSchema,
                cpuOnly,
                maxTokens: 380,
                temperature: 0.12,
                engStatus =>
                {
                    if (!ct.IsCancellationRequested)
                        onStatus(new(HudState.Thinking, engStatus.Text, $"Model: {model.DisplayName}", snap.WindowTitle, "UIA3"));
                },
                ct,
                qwenReasoning: qwenReasoning),
            elapsedSec => onStatus(new(HudState.Thinking, $"Planning walkthrough ({model.DisplayName})…",
                $"Waiting for {model.DisplayName} ({elapsedSec}s)…", snap.WindowTitle, "UIA3")),
            cancellation).ConfigureAwait(false);

        return ParseAndNormalizeGuidePlan(raw, refs, maxSteps: 6);
    }

    public static AnnotationItem[] ParseAndNormalizeGuidePlan(string raw, ElementRefTable refs, int maxSteps = 6)
    {
        var items = new List<AnnotationItem>();
        try
        {
            string? json = ComputerUseSchema.ExtractFirstJsonObject(raw) ?? raw;
            using JsonDocument doc = JsonDocument.Parse(json);
            if (doc.RootElement.TryGetProperty("steps", out JsonElement steps) && steps.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (JsonElement step in steps.EnumerateArray())
                {
                    if (items.Count >= maxSteps) break;
                    string? refId = ComputerUseJson.GetString(step, "id") ?? ComputerUseJson.GetString(step, "ref");
                    if (string.IsNullOrWhiteSpace(refId)) continue;
                    SemanticElement? el = refs.Get(refId);
                    if (el is null || el.Bounds.IsEmpty) continue;
                    string kindStr = ComputerUseJson.GetString(step, "kind") ?? "highlight_rect";
                    AnnotationKind kind = kindStr switch
                    {
                        "point_at" => AnnotationKind.PointAt,
                        "highlight_circle" => AnnotationKind.HighlightCircle,
                        "arrow" => AnnotationKind.Arrow,
                        "note" => AnnotationKind.Note,
                        "numbered_path" => AnnotationKind.NumberedPath,
                        _ => AnnotationKind.HighlightRect,
                    };
                    string? toId = ComputerUseJson.GetString(step, "to_id") ?? ComputerUseJson.GetString(step, "to_ref");
                    SemanticElement? toEl = !string.IsNullOrWhiteSpace(toId) ? refs.Get(toId) : null;
                    string actionable = EnsureActionableGuideText(ComputerUseJson.GetString(step, "text"), el);

                    items.Add(new AnnotationItem(
                        Id: $"guide_{idx++}",
                        Kind: kind,
                        Bounds: el.Bounds,
                        Text: actionable,
                        TargetRef: el.RefId,
                        FromRef: el.RefId,
                        FromX: el.Bounds.CenterX,
                        FromY: el.Bounds.CenterY,
                        ToX: toEl?.Bounds.CenterX,
                        ToY: toEl?.Bounds.CenterY,
                        AccentColor: ComputerUseJson.GetString(step, "color") ?? "#E8EAED",
                        AdvanceOnClick: true,
                        StepNumber: idx - 1,
                        AnchorHwnd: el.Hwnd));
                }
            }
        }
        catch (JsonException) { }
        return items.ToArray();
    }

    public static string EnsureActionableGuideText(string? raw, SemanticElement el)
    {
        string text = (raw ?? "").Trim();
        string low = text.ToLowerInvariant().TrimEnd('.', '!', '?');
        bool isBareOrVague = text.Length < 10 ||
            low is "button" or "input" or "tab" or "new tab" or "link" or "click" or "type here" or "type here…" or "enter text" or "search" or "select";
        if (!isBareOrVague && string.Equals(low, el.Name.Trim().ToLowerInvariant(), StringComparison.Ordinal))
            isBareOrVague = true;
        if (!isBareOrVague) return text;

        string name = string.IsNullOrWhiteSpace(el.Name) ? el.ShortRoleLabel() : $"\"{TrimCaption(el.Name.Trim(), 40)}\"";
        return el.Role switch
        {
            "edit" or "textbox" or "searchbox" => $"Click {name}, type your text, and press Enter.",
            "combobox" => $"Click the {name} dropdown and choose an option.",
            "checkbox" or "switch" => $"Click to toggle {name}.",
            "radiobutton" => $"Click to select {name}.",
            "tabitem" or "tab" => $"Click the {name} tab to switch to it.",
            "hyperlink" or "link" => $"Click the {name} link.",
            _ => $"Click the {name} {el.ShortRoleLabel().ToLowerInvariant()}.",
        };
    }

    public static async Task<T> RunWithStatusHeartbeatAsync<T>(
        Func<CancellationToken, Task<T>> work,
        Action<int> onHeartbeatSec,
        CancellationToken cancellation)
    {
        using var doneCts = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var sw = Stopwatch.StartNew();
        Task heartbeat = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(3000, doneCts.Token).ConfigureAwait(false);
                while (!doneCts.Token.IsCancellationRequested)
                {
                    onHeartbeatSec((int)Math.Round(sw.Elapsed.TotalSeconds));
                    await Task.Delay(1000, doneCts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) { }
        }, doneCts.Token);

        try
        {
            return await work(cancellation).ConfigureAwait(false);
        }
        finally
        {
            doneCts.Cancel();
            try { await heartbeat.ConfigureAwait(false); } catch { }
        }
    }

    private static string TrimCaption(string s, int max) => s.Length <= max ? s : s[..(max - 1)] + "…";
}
