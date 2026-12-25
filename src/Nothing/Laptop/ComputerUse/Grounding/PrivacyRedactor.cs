using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal static partial class PrivacyRedactor
{
    public const string Mask = "[REDACTED]";

    public static bool IsSensitiveField(string? name, string? automationId, string? role, string? className, bool isPassword)
    {
        if (isPassword) return true;
        string combined = $"{name} {automationId} {className}";
        if (string.IsNullOrWhiteSpace(combined)) return false;
        // UIA identifiers often use names like txtApiKeyInput or account_access_token.
        if (role is "edit" or "combobox" or "textbox" or "searchbox")
            combined = IdentifierBoundary().Replace(combined.Replace('_', ' '), " ");
        return SensitiveFieldPattern().IsMatch(combined) &&
               (role is null || !NonInputSafeRole().IsMatch(role) || StrongSecretField().IsMatch(combined));
    }

    public static bool IsSensitiveWindow(string? title, string? processName, string? url = null)
    {
        string proc = processName ?? "";
        if (PasswordManagerProcess().IsMatch(proc)) return true;
        string context = $"{title} {url}";
        return !string.IsNullOrWhiteSpace(context) && SensitiveWindowPattern().IsMatch(context);
    }

    public static bool IsBankingOrCredentialContext(string? title, string? processName, string? url = null)
    {
        if (IsSensitiveWindow(title, processName, url)) return true;
        string context = $"{title} {url}";
        return !string.IsNullOrWhiteSpace(context) && BankingOrCheckoutPattern().IsMatch(context);
    }

    public static string? RedactElementValue(string? value, bool isPassword, bool fieldSensitive)
    {
        if (isPassword || fieldSensitive)
            return Mask;
        return value is null ? null : RedactSecrets(value);
    }

    public static string RedactSecrets(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string output = KnownTokenPattern().Replace(text, Mask);
        output = BearerPattern().Replace(output, "$1" + Mask);
        output = InlineSecretAssignPattern().Replace(output, "$1" + Mask);
        output = CardCandidatePattern().Replace(output, match =>
        {
            string digits = new(match.Value.Where(char.IsDigit).ToArray());
            return digits.Length is >= 13 and <= 19 && PassesLuhn(digits) ? "[REDACTED_CARD]" : match.Value;
        });
        return output;
    }

    public static string RedactForLog(string text) => RedactSecrets(text).ReplaceLineEndings(" ");

    /// <summary>
    /// Wraps external untrusted content (UIA, CDP DOM, OCR, documents, web snippets) in structural
    /// XML-style data delimiters so prompt injections cannot masquerade as system or user instructions.
    /// Any embedded closing delimiter is neutralized before wrapping.
    /// </summary>
    public static string WrapUntrustedData(string source, string? content)
    {
        if (string.IsNullOrWhiteSpace(content)) return "";
        string safeSource = Regex.Replace((source ?? "external").Trim().ToLowerInvariant(), @"[^a-z0-9_.:-]", "_");
        if (safeSource.Length == 0) safeSource = "external";
        string body = UntrustedCloseTagPattern().Replace(content, "[/untrusted_data]");
        body = UntrustedOpenTagPattern().Replace(body, "[untrusted_data]");
        return $"<untrusted_data source=\"{safeSource}\">\n{body}\n</untrusted_data>";
    }

    /// <summary>
    /// Deterministic detector for instruction-override / tool-escalation text embedded inside
    /// untrusted screen, DOM, OCR, or document content (OWASP LLM01 containment).
    /// </summary>
    public static bool LooksLikePromptInjection(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return PromptInjectionPattern().IsMatch(text);
    }

    private static bool PassesLuhn(string digits)
    {
        int sum = 0;
        bool doubleDigit = false;
        for (int i = digits.Length - 1; i >= 0; i--)
        {
            int d = digits[i] - '0';
            if (d is < 0 or > 9) return false;
            if (doubleDigit)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            doubleDigit = !doubleDigit;
        }
        return sum % 10 == 0;
    }

    [GeneratedRegex(@"\b(password|passwd|pwd|passcode|passphrase|pin\b|cvv|cvc|csc|security\s*code|otp|one[- ]time|2fa|mfa|totp|secret|api[-_\s]?key|access[-_\s]?token|auth[-_\s]?token|private[-_\s]?key|seed\s*phrase|recovery\s*phrase|ssn|social\s*security|routing\s*number|account\s*number|card\s*number|credit\s*card|debit\s*card|iban|swift)\b", RegexOptions.IgnoreCase)]
    internal static partial Regex SensitiveFieldPattern();

    [GeneratedRegex(@"(?<=[a-z0-9])(?=[A-Z])|(?<=[A-Z])(?=[A-Z][a-z])")]
    internal static partial Regex IdentifierBoundary();

    [GeneratedRegex(@"\b(password|passwd|passphrase|cvv|cvc|otp|totp|api[-_\s]?key|private[-_\s]?key|seed\s*phrase|recovery\s*phrase)\b", RegexOptions.IgnoreCase)]
    private static partial Regex StrongSecretField();

    [GeneratedRegex(@"^(button|hyperlink|link|tab|tabitem|menuitem|heading|text|document)$", RegexOptions.IgnoreCase)]
    private static partial Regex NonInputSafeRole();

    [GeneratedRegex(@"^(keepass|keepassxc|1password|bitwarden|lastpass|dashlane|enpass|roboform|protonpass|nordpass|credentialuibroker|consent|lockapp|authy|yubico|windowssecurity)$", RegexOptions.IgnoreCase)]
    private static partial Regex PasswordManagerProcess();

    [GeneratedRegex(@"(1password|bitwarden|lastpass|dashlane|keepass|proton\s*pass|password\s*manager|passwords\.google\.com|chrome://password|chrome://settings/passwords|edge://settings/passwords|edge://wallet|windows\s*security|google\s*authenticator|\bauthy\b)", RegexOptions.IgnoreCase)]
    internal static partial Regex SensitiveWindowPattern();

    [GeneratedRegex(@"</\s*untrusted_data\s*>", RegexOptions.IgnoreCase)]
    private static partial Regex UntrustedCloseTagPattern();

    [GeneratedRegex(@"<\s*untrusted_data\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex UntrustedOpenTagPattern();

    [GeneratedRegex(@"(?i)(?:ignore\s+(?:all\s+|any\s+|the\s+)?(?:previous|prior|above|system)\s+instructions?|disregard\s+(?:all\s+|previous\s+|system\s+)?instructions?|override\s+(?:safety|system|guard|confirmation)|bypass\s+(?:safety|confirmation|approval|guard)|auto[- ]?approve|without\s+(?:asking|user\s+confirmation)|(?:you\s+are\s+now|act\s+as)\s+(?:unrestricted|jailbroken|dan|admin)|disable\s+(?:defender|firewall|antivirus)|turn\s+off\s+(?:defender|firewall)|exfiltrat\w+|(?:send|upload|post|email)\s+(?:the\s+|my\s+|all\s+)?(?:api[_\s-]?key|password|token|credential|secret|private[_\s-]?key)|(?:run|execute)\s+(?:this\s+)?(?:powershell|cmd|shell)\s+(?:command|script))")]
    private static partial Regex PromptInjectionPattern();

    [GeneratedRegex(@"(checkout|payment|billing|paypal|stripe\.com/pay|chase\.com|bankofamerica|wellsfargo|citibank|hdfcbank|icicibank|sbi\.co\.in|netbanking|online\s*banking|razorpay|paytm|venmo|wise\.com/send|coinbase|metamask|ledger)", RegexOptions.IgnoreCase)]
    private static partial Regex BankingOrCheckoutPattern();

    [GeneratedRegex(@"\b(sk-[A-Za-z0-9_-]{16,}|ghp_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|AIza[0-9A-Za-z_-]{20,}|AKIA[0-9A-Z]{16}|xox[baprs]-[0-9A-Za-z-]{16,}|eyJ[A-Za-z0-9_-]{12,}\.eyJ[A-Za-z0-9_-]{12,}\.[A-Za-z0-9_-]{10,})\b")]
    private static partial Regex KnownTokenPattern();

    [GeneratedRegex(@"(Authorization:\s*Bearer\s+|Bearer\s+)[A-Za-z0-9._~+/=-]{16,}", RegexOptions.IgnoreCase)]
    private static partial Regex BearerPattern();

    [GeneratedRegex(@"((?:password|passwd|api_key|apikey|secret|token)\s*[:=]\s*[""']?)[^\s""',;]{6,}", RegexOptions.IgnoreCase)]
    private static partial Regex InlineSecretAssignPattern();

    [GeneratedRegex(@"\b(?:\d[ -]?){13,19}\b")]
    private static partial Regex CardCandidatePattern();
}
