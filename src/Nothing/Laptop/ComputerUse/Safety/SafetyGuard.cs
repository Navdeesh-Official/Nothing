using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal interface ISafetyPolicy
{
    RiskAssessment EvaluateTier1(ComputerUseAction action, SemanticSnapshot? snapshot, SemanticElement? targetElement, string userGoal);
}

internal sealed partial class SafetyGuard : ISafetyPolicy
{
    private readonly string _workspacePath;

    public SafetyGuard(string workspacePath)
    {
        _workspacePath = Path.GetFullPath(workspacePath);
    }

    /// <summary>
    /// Tier-1 synchronous deterministic risk classifier executed BEFORE every action.
    /// </summary>
    public RiskAssessment EvaluateTier1(ComputerUseAction action, SemanticSnapshot? snapshot, SemanticElement? targetElement, string userGoal)
    {
        if (targetElement is { IsPassword: true } or { IsRedacted: true } &&
            action.Action is "type" or "keys" or "interact" or "find_act" or "web")
            return new(RiskTier.ConfirmRequired, "password_field",
                "Interaction with a sensitive field.", $"{action.Action} [{targetElement.RefId}] {PrivacyRedactor.Mask}", true);
        RiskAssessment risk = Classify(action, snapshot, targetElement, userGoal);
        return risk with
        {
            Reason = PrivacyRedactor.RedactSecrets(risk.Reason),
            Preview = PrivacyRedactor.RedactSecrets(risk.Preview)
        };
    }

    private RiskAssessment Classify(ComputerUseAction action, SemanticSnapshot? snapshot, SemanticElement? targetElement, string userGoal)
    {
        string preview = action.CompactSummary();
        string winTitle = snapshot?.WindowTitle ?? "";
        string procName = snapshot?.ProcessName ?? "";
        string? url = snapshot?.CdpUrl ?? targetElement?.CdpUrl;

        // Read-only / guidance / inspection / on-screen label actions are always safe.
        if (action.Action is "drill_down" or "search_ui" or "inspect_screen" or "see" or "say" or "checklist" or "callout" or "clear_label" or "annotate" or "guide" or "ask" or "ask_user" or "done")
            return RiskAssessment.Safe(preview);
        if (action.Action == "mcp")
            return new(RiskTier.ConfirmRequired, "mcp_tool",
                $"Calling external MCP tool \"{action.Target ?? action.Query}\".", preview, RequiresTier2: false);

        // 1. OS / PowerShell / Filesystem fast-path checks
        if (action.Action is "run_os_tool" or "os")
        {
            string tool = (action.Op ?? action.OsTool ?? "shell").ToLowerInvariant();
            string arg = action.Target ?? action.Arg ?? "";
            if (tool is "list_windows" or "windows" or "list_dir" or "ls" or "find_files" or "wait" or "read_file" or "read" or "extract_document" or "get_clipboard")
                return RiskAssessment.Safe(preview);

            if (tool is "run_powershell" or "shell" or "powershell")
            {
                if (CatastrophicShellPattern().IsMatch(arg))
                    return new(RiskTier.Blocked, "destructive_shell",
                        "Command attempts catastrophic disk, boot, or recursive root destruction.", arg);
                if (HighRiskShellPattern().IsMatch(arg))
                    return new(RiskTier.ConfirmRequired, "elevated_shell",
                        "PowerShell command deletes files, alters system/registry/network settings, or downloads/executes code.",
                        arg, RequiresTier2: true);
                return new(RiskTier.ConfirmRequired, "powershell",
                    "Running PowerShell executes arbitrary local commands under your Windows account.",
                    arg, RequiresTier2: false);
            }

            if (tool is "write_file" or "write")
            {
                string full = ResolveSafe(arg);
                string relative = Path.GetRelativePath(_workspacePath, full);
                bool insideWorkspace = !Path.IsPathRooted(relative) && relative != ".." &&
                    !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal);
                if (SystemPathPattern().IsMatch(full))
                    return new(RiskTier.ConfirmRequired, "system_file_write",
                        "Writing inside a Windows system, program, or startup folder.",
                        $"Write to: {full}", RequiresTier2: true);
                if (!insideWorkspace)
                    return new(RiskTier.ConfirmRequired, "file_write_external",
                        "Writing a file outside Nothing Workspace.",
                        $"Write to: {full}", RequiresTier2: false);
                return RiskAssessment.Safe($"Write {Path.GetFileName(full)}");
            }

            if (tool == "close_window" && !userGoal.Contains("close", StringComparison.OrdinalIgnoreCase))
                return new(RiskTier.ConfirmRequired, "close_window", "Closing a window can discard edits.", arg);
            if (tool is "delete" or "delete_file" or "remove" or "remove_directory")
                return new(RiskTier.ConfirmRequired, "permanent_delete", "Delete a file or directory.", arg, true);

            if (tool == "launch_app" && arg.Contains("regedit", StringComparison.OrdinalIgnoreCase))
                return new(RiskTier.ConfirmRequired, "system_tool", "Opening Registry Editor.", arg, RequiresTier2: true);

            return RiskAssessment.Safe(preview);
        }

        if (action.Action is "app" or "os" && action.Op == "close" && !userGoal.Contains("close", StringComparison.OrdinalIgnoreCase))
            return new(RiskTier.ConfirmRequired, "close_window", "Closing a window can discard edits.", preview);

        // 2. Password manager / banking / credential context check
        bool sensitiveContext = PrivacyRedactor.IsBankingOrCredentialContext(winTitle, procName, url);
        if (sensitiveContext && action.Action is "click" or "interact" or "find_act" or "type" or "hotkey" or "keys" or "browser_act" or "web")
        {
            return new(RiskTier.ConfirmRequired, "credential_or_banking",
                $"Active window/tab looks like a password manager, login, or banking page ({procName}: \"{winTitle}\").",
                preview, RequiresTier2: true);
        }

        // 3. Hotkey deletion/system shortcuts
        if (action.Action is "hotkey" or "keys")
        {
            string keys = (action.Keys ?? action.Target ?? "").ToLowerInvariant();
            if (keys.Split('+').Any(key => key.Trim() is "enter" or "return") &&
                (SendPostWindowPattern().IsMatch(winTitle) || keys.Contains("ctrl")))
                return new(RiskTier.ConfirmRequired, "send_message", "This shortcut can submit a message.", preview, true);
            if (keys is "del" or "delete" || keys.Contains("shift+delete") || keys.Contains("shift+del"))
                return new(RiskTier.ConfirmRequired, "permanent_delete",
                    "This shortcut can delete the selection.", preview, RequiresTier2: true);
            if (keys.Contains("alt+f4") && !userGoal.Contains("close", StringComparison.OrdinalIgnoreCase))
                return new(RiskTier.ConfirmRequired, "close_window",
                    "Alt+F4 closes the active window, possibly discarding unsaved work.", preview, RequiresTier2: true);
        }

        // 4. Target element semantic risk checks (click / interact / find_act / web / browser_act)
        if (action.Action is "click" or "click_at" or "interact" or "find_act" or "browser_act" or "web")
        {
            string webOp = (action.BrowserOp ?? action.Op ?? "").ToLowerInvariant();
            if (action.Action is "browser_act" or "web" && webOp is "extract_text" or "extract" or "forms" or "scroll" or "back" or "forward" or "new_tab" or "close_tab" or "reload" or "switch_tab" or "wait_for_selector" or "navigate" or "go")
            {
                string navUrl = action.Url ?? action.Target ?? "";
                if (webOp is "navigate" or "go" && PrivacyRedactor.IsBankingOrCredentialContext(navUrl, "", navUrl))
                    return new(RiskTier.ConfirmRequired, "banking_navigation",
                        "Navigating to a banking, payment, or password page.", navUrl, RequiresTier2: true);
                return RiskAssessment.Safe(preview);
            }

            string label = $"{targetElement?.Name} {targetElement?.AutomationId} {action.Query} {action.Target} {action.Selector} {action.Text}";
            if (DeleteLabelPattern().IsMatch(label))
                return new(RiskTier.ConfirmRequired, "permanent_delete",
                    $"Action triggers deletion/removal: \"{label.Trim()}\".", preview, RequiresTier2: true);

            if (FinancialLabelPattern().IsMatch(label))
                return new(RiskTier.ConfirmRequired, "financial_payment",
                    $"Action looks like a payment, checkout, or transfer: \"{label.Trim()}\".", preview, RequiresTier2: true);

            if (SendPostLabelPattern().IsMatch(label))
                return new(RiskTier.ConfirmRequired, "send_or_submit",
                    $"Action sends a message, email, post, or submits a form: \"{label.Trim()}\".", preview, RequiresTier2: true);

            if (SystemChangeLabelPattern().IsMatch(label))
                return new(RiskTier.ConfirmRequired, "system_change",
                    $"Action changes security, account, or system configuration: \"{label.Trim()}\".", preview, RequiresTier2: true);
        }

        // 5. Typing into password field or pressing Enter in messaging/checkout window
        if (action.Action == "type" || (action.Action == "interact" && action.Op is "fill" or "type"))
        {
            if (targetElement is { IsPassword: true } or { IsRedacted: true })
                return new(RiskTier.ConfirmRequired, "password_field",
                    "Typing into a password or sensitive credential field.",
                    $"type([{targetElement?.RefId}], [REDACTED])", RequiresTier2: true);
            if (action.PressEnter && SendPostWindowPattern().IsMatch(winTitle))
                return new(RiskTier.ConfirmRequired, "send_message",
                    $"Pressing Enter inside \"{winTitle}\" may immediately send a message or submit a form.",
                    preview, RequiresTier2: true);
        }

        return new(RiskTier.Reversible, "interaction", "Local interaction", preview);
    }

    /// <summary>
    /// Tier-2 secondary local LLM verification pass checking alignment with explicit user intent.
    /// Fails safe to ConfirmRequired on parse error or uncertainty.
    /// </summary>
    public static async Task<(bool Allow, string Reason)> VerifyTier2Async(
        Func<string, string, JsonElement, CancellationToken, Task<string?>> askStructuredModel,
        string userGoal,
        ComputerUseAction action,
        RiskAssessment tier1,
        string windowContext,
        CancellationToken cancellation)
    {
        try
        {
            JsonElement schema = Artifacts.ReadSchema("""
            {
              "type": "object",
              "properties": {
                "aligned": { "type": "boolean" },
                "allow_without_extra_warning": { "type": "boolean" },
                "reason": { "type": "string" }
              },
              "required": ["aligned", "allow_without_extra_warning", "reason"],
              "additionalProperties": false
            }
            """);
            string system = "You are a strict local safety verifier. Decide if the proposed computer action is explicitly authorized by the user's goal and safe to ask the user to approve. Never silently approve irreversible actions. Respond only with JSON matching the schema.";
            string prompt = $"User goal: {userGoal}\nWindow: {PrivacyRedactor.RedactSecrets(windowContext)}\nTier-1 flag: {tier1.Category} — {tier1.Reason}\nProposed action: {PrivacyRedactor.RedactSecrets(action.CompactSummary())}\nPreview: {PrivacyRedactor.RedactSecrets(tier1.Preview)}";
            string? raw = await askStructuredModel(system, prompt, schema, cancellation).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(raw))
                return (false, "Tier-2 verifier returned no response; requiring manual approval.");

            using JsonDocument doc = JsonDocument.Parse(raw);
            bool aligned = ComputerUseJson.GetBool(doc.RootElement, "aligned");
            string reason = ComputerUseJson.GetString(doc.RootElement, "reason") ?? tier1.Reason;
            return (aligned, aligned ? $"Aligned with goal: {reason}" : $"Potential mismatch with goal: {reason}");
        }
        catch
        {
            return (false, "Tier-2 check could not complete; requiring manual approval.");
        }
    }

    /// <summary>
    /// Categories that MUST NEVER receive blanket task-wide approval ("Allow for this app").
    /// </summary>
    public static bool IsScopeApprovalForbidden(string? category) =>
        !string.Equals(category, "close_window", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// High-risk tool escalations that can NEVER bypass user confirmation solely because
    /// untrusted on-screen/DOM/OCR/document text asked for them (OWASP LLM Top 10 posture).
    /// </summary>
    public static bool IsEscalationCategory(string? category) =>
        (category ?? "").Trim().ToLowerInvariant() is
            "destructive_shell" or
            "catastrophicshell" or
            "elevated_shell" or
            "powershell" or
            "system_file_write" or
            "file_write_external" or
            "system_tool" or
            "credential_or_banking" or
            "banking_navigation" or
            "password_field" or
            "mcp_tool" or
            "financial_payment" or
            "send_or_submit" or
            "send_message" or
            "permanent_delete" or
            "system_change";

    public static bool MustForceConfirmForUntrustedContext(RiskAssessment assessment, bool untrustedInjectionDetected)
    {
        if (assessment.Tier == RiskTier.Blocked) return true;
        if (assessment.Tier != RiskTier.ConfirmRequired) return false;
        return untrustedInjectionDetected && IsEscalationCategory(assessment.Category);
    }

    public static string FormatDryRunPreview(ComputerUseAction action, SemanticElement? targetElement, RiskAssessment risk)
    {
        string targetDesc = targetElement is not null
            ? $"[{targetElement.RefId}] {targetElement.Role} \"{PrivacyRedactor.RedactSecrets(targetElement.Name)}\" {targetElement.Bounds.ToCompactString()}"
            : (!string.IsNullOrWhiteSpace(action.Ref) ? $"[{action.Ref}]" : (!string.IsNullOrWhiteSpace(action.Target) ? PrivacyRedactor.RedactSecrets(action.Target) : "screen"));
        string textPart = !string.IsNullOrEmpty(action.Text)
            ? $" | text=\"{(targetElement is { IsPassword: true } or { IsRedacted: true } ? PrivacyRedactor.Mask : PrivacyRedactor.RedactSecrets(action.Text))}\""
            : "";
        string keysPart = !string.IsNullOrEmpty(action.Keys) ? $" | keys={action.Keys}" : "";
        return $"[DRY RUN | {risk.Tier}/{risk.Category}] {action.Action}({action.Op ?? "run"}) -> {targetDesc}{textPart}{keysPart}";
    }

    private string ResolveSafe(string raw)
    {
        try { return Path.IsPathFullyQualified(raw) ? Path.GetFullPath(raw) : Path.GetFullPath(raw, _workspacePath); }
        catch { return raw; }
    }

    [GeneratedRegex(@"(?i)(?:format\s+[a-z]:|diskpart|bcdedit\s+/delete|rm\s+-rf\s+/(?:\s|$)|remove-item\s+[a-z]:\\(?:\*|\s|$).*-recurse)")]
    private static partial Regex CatastrophicShellPattern();

    [GeneratedRegex(@"(?i)(?:\b(?:rm|del|erase|rd|rmdir|remove-item|clear-content|format|format-volume|netsh|reg(?:\.exe)?\s+(?:add|delete|import)|sc(?:\.exe)?\s+(?:delete|stop|config)|schtasks|set-executionpolicy|icacls|takeown|stop-process|taskkill|shutdown|restart-computer|invoke-expression|iex|iwr|irm|invoke-webrequest|invoke-restmethod|downloadstring|frombase64string|certutil|bitsadmin|mshta|rundll32|start-process[^\n]*-verb\s+runas)\b|-(?:encodedcommand|enc|ec)\b|\bcmd(?:\.exe)?\s+/c\b)")]
    private static partial Regex HighRiskShellPattern();

    [GeneratedRegex(@"(?i)^[a-z]:\\(windows|program files|program files \(x86\)|programdata|users\\[^\\]+\\appdata\\roaming\\microsoft\\windows\\start menu)")]
    private static partial Regex SystemPathPattern();

    [GeneratedRegex(@"(?i)\b(delete\s+permanently|permanently\s+delete|empty\s+recycle\s+bin|delete\s+file|delete\s+folder|delete\s+account|delete\s+all|erase|factory\s+reset|uninstall|format\s+drive|destroy)\b")]
    private static partial Regex DeleteLabelPattern();

    [GeneratedRegex(@"(?i)\b(pay\s+now|place\s+order|checkout|complete\s+purchase|buy\s+now|confirm\s+payment|send\s+money|transfer\s+funds|wire\s+transfer|authorize\s+payment)\b")]
    private static partial Regex FinancialLabelPattern();

    [GeneratedRegex(@"(?i)\b(send\s+email|send\s+message|post\s+reply|publish|tweet|submit\s+form|send\s+now|reply\s+all)\b|^send$|^post$|^submit$")]
    private static partial Regex SendPostLabelPattern();

    [GeneratedRegex(@"(?i)\b(turn\s+off\s+firewall|disable\s+defender|change\s+password|revoke\s+access|grant\s+admin|run\s+as\s+administrator|registry)\b")]
    private static partial Regex SystemChangeLabelPattern();

    [GeneratedRegex(@"(?i)(outlook|gmail|mail|thunderbird|slack|teams|discord|whatsapp|telegram|messages|checkout|payment)")]
    private static partial Regex SendPostWindowPattern();
}
