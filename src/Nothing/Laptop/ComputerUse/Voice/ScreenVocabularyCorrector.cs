using System.Text;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

/// <summary>
/// Extracts non-sensitive visible terms from the active window (titles, buttons, links, tabs, headings)
/// and applies fast (&lt; 0.5 ms) phonetic + edit-distance alignment so local speech-to-text backends
/// (Parakeet TDT, faster-whisper, whisper.cpp, Windows Speech) preserve exact on-screen names and terms
/// (e.g. spoken "Navdish" / "nav dish" / "N A V D I S H" -> visible "Navdeesh").
/// </summary>
internal static partial class ScreenVocabularyCorrector
{
    private const int MaxVocabTerms = 160;

    private static readonly HashSet<string> CommonWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "the", "and", "for", "are", "but", "not", "you", "all", "can", "her", "was", "one", "our", "out",
        "day", "get", "has", "him", "his", "how", "man", "new", "now", "old", "see", "two", "way", "who",
        "boy", "did", "its", "let", "put", "say", "she", "too", "use", "with", "that", "this", "from",
        "they", "will", "have", "what", "when", "make", "like", "time", "just", "know", "take", "into",
        "your", "good", "some", "them", "then", "look", "only", "come", "over", "think", "also", "back",
        "after", "work", "first", "well", "even", "want", "give", "most", "here", "there", "where",
        "which", "their", "would", "could", "should", "about", "being", "these", "those", "very",
        "click", "open", "close", "save", "edit", "copy", "paste", "delete", "remove", "cancel", "done",
        "next", "prev", "previous", "back", "forward", "reload", "refresh", "search", "find", "type",
        "write", "send", "post", "reply", "share", "follow", "unfollow", "like", "comment", "connect",
        "accept", "ignore", "decline", "home", "profile", "about", "contact", "settings", "account",
        "help", "menu", "more", "view", "show", "hide", "start", "stop", "pause", "resume", "play",
        "game", "chess", "board", "move", "turn", "left", "right", "down", "above", "below", "near",
        "tab", "tabs", "window", "page", "site", "link", "button", "input", "field", "text", "name",
        "email", "phone", "address", "message", "messages", "chat", "chats", "inbox", "draft", "sent",
        "file", "files", "folder", "folders", "new", "exit", "quit", "help", "notifications", "jobs",
        "network", "feed", "my", "me", "go", "to", "on", "in", "at", "by", "of", "as", "is", "it",
        "or", "an", "be", "we", "he", "so", "no", "yes", "ok", "okay", "please", "thanks", "hello",
        "hey", "wait", "scroll", "drag", "double", "press", "enter", "escape", "space", "clear",
        "select", "check", "uncheck", "switch", "change", "update", "create", "add", "build", "run",
        "test", "try", "again", "now", "today", "yesterday", "tomorrow", "week", "month", "year",
        "sign", "login", "logout", "password", "security", "privacy", "smart", "fast", "turbo", "asking",
        "local", "cloud", "model", "models", "voice", "mic", "audio", "screen", "capture", "photo",
        "image", "video", "music", "sound", "volume", "mute", "unmute", "light", "dark", "mode",
        "list", "read", "summary", "explain", "tell", "ask", "note", "notes", "task", "tasks",
        "app", "apps", "browser", "chrome", "edge", "code", "terminal", "explorer", "notepad",
    };

    private sealed record VocabEntry(string Surface, string Lower, string Phonetic, bool IsProper);

    public static string[] ExtractVocabulary(SemanticSnapshot? snapshot, string? fallbackTitle = null, string? fallbackProcess = null)
    {
        string title = snapshot?.WindowTitle ?? fallbackTitle ?? "";
        string proc = snapshot?.ProcessName ?? fallbackProcess ?? "";
        if (PrivacyRedactor.IsSensitiveWindow(title, proc, snapshot?.CdpUrl))
            return [];

        var seen = new Dictionary<string, (string Surface, bool IsProper, int Score)>(StringComparer.OrdinalIgnoreCase);

        void AddText(string? raw, int baseScore)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string redacted = PrivacyRedactor.RedactSecrets(raw);
            foreach (Match m in WordRegex().Matches(redacted))
            {
                string tok = m.Value;
                if (tok.Length is < 3 or > 32) continue;
                if (tok.All(char.IsDigit)) continue;
                if (tok.Contains("REDACTED", StringComparison.OrdinalIgnoreCase)) continue;
                bool isProper = char.IsUpper(tok[0]);
                if (CommonWords.Contains(tok) && !isProper) continue;
                if (CommonWords.Contains(tok) && isProper && tok.Length <= 5) continue;

                int score = baseScore + (isProper ? 4 : 0) + (tok.Length >= 5 ? 2 : 0);
                if (!seen.TryGetValue(tok, out var cur) || score > cur.Score || (isProper && !cur.IsProper))
                    seen[tok] = (tok, isProper || cur.IsProper, Math.Max(score, cur.Score));
            }
        }

        AddText(title, baseScore: 10);
        if (snapshot is not null)
        {
            foreach (SemanticElement el in snapshot.Elements)
            {
                if (el.IsPassword || el.IsRedacted) continue;
                if (el.Role is "password" or "scrollbar" or "separator") continue;
                AddText(el.Name, baseScore: el.Role is "hyperlink" or "link" or "button" or "tabitem" or "heading" ? 5 : 2);
            }
        }

        return seen.Values
            .OrderByDescending(v => v.IsProper)
            .ThenByDescending(v => v.Score)
            .ThenByDescending(v => v.Surface.Length)
            .Take(MaxVocabTerms)
            .Select(v => v.Surface)
            .ToArray();
    }

    public static string BuildInitialPrompt(IReadOnlyList<string> vocabulary, int maxChars = 220)
    {
        if (vocabulary.Count == 0) return "";
        var sb = new StringBuilder();
        foreach (string term in vocabulary)
        {
            if (sb.Length == 0)
            {
                if (term.Length > maxChars) break;
                sb.Append(term);
            }
            else
            {
                if (sb.Length + 2 + term.Length > maxChars) break;
                sb.Append(", ").Append(term);
            }
        }
        return sb.ToString();
    }

    public static string CorrectTranscript(string? transcript, IReadOnlyList<string>? vocabulary)
    {
        if (string.IsNullOrWhiteSpace(transcript) || vocabulary is null || vocabulary.Count == 0)
            return transcript ?? "";

        var entries = new List<VocabEntry>(vocabulary.Count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string raw in vocabulary)
        {
            string trimmed = raw.Trim();
            if (trimmed.Length is < 3 or > 32 || !seen.Add(trimmed)) continue;
            string low = trimmed.ToLowerInvariant();
            string phon = PhoneticKey(low);
            if (phon.Length < 3) continue;
            entries.Add(new VocabEntry(trimmed, low, phon, char.IsUpper(trimmed[0])));
        }
        if (entries.Count == 0) return transcript;

        // First collapse spelled-out single-letter sequences like "N A V D I S H" -> "navdish"
        string normalized = CollapseSpelledLetters(transcript, entries);

        string[] parts = normalized.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0) return transcript;

        var output = new List<string>(parts.Length);
        int i = 0;
        bool changed = !string.Equals(normalized, transcript, StringComparison.Ordinal);

        while (i < parts.Length)
        {
            // 1. Try joining 2 or 3 adjacent tokens for split transcriptions (e.g. "nav dish" -> "Navdeesh").
            string? spanReplacement = null;
            int spanLen = 0;
            for (int take = Math.Min(3, parts.Length - i); take >= 2; take--)
            {
                SplitToken(parts[i], out string leadPunc, out string firstCore, out _);
                SplitToken(parts[i + take - 1], out _, out _, out string tailPunc);
                if (firstCore.Length == 0) continue;

                var cores = new string[take];
                bool valid = true;
                bool anyNonCommon = false;
                for (int k = 0; k < take; k++)
                {
                    SplitToken(parts[i + k], out _, out string core, out _);
                    if (core.Length == 0 || !core.All(char.IsLetter)) { valid = false; break; }
                    cores[k] = core;
                    if (!CommonWords.Contains(core)) anyNonCommon = true;
                }
                if (!valid) continue;

                string joined = string.Concat(cores).ToLowerInvariant();
                if (joined.Length < 5) continue;
                VocabEntry? hit = FindBestMatch(joined, entries, requireStrictForCommon: !anyNonCommon);
                if (hit is not null && (anyNonCommon || hit.Phonetic == PhoneticKey(joined) && hit.IsProper))
                {
                    spanReplacement = leadPunc + hit.Surface + tailPunc;
                    spanLen = take;
                    break;
                }
            }

            if (spanReplacement is not null)
            {
                output.Add(spanReplacement);
                i += spanLen;
                changed = true;
                continue;
            }

            // 2. Try single-token phonetic/fuzzy alignment (e.g. "Navdish" -> "Navdeesh").
            string token = parts[i];
            SplitToken(token, out string lead, out string coreTok, out string tail);
            if (coreTok.Length >= 4 && coreTok.All(char.IsLetter) && !CommonWords.Contains(coreTok))
            {
                VocabEntry? match = FindBestMatch(coreTok.ToLowerInvariant(), entries, requireStrictForCommon: false);
                if (match is not null && !string.Equals(match.Surface, coreTok, StringComparison.OrdinalIgnoreCase))
                {
                    output.Add(lead + match.Surface + tail);
                    changed = true;
                    i++;
                    continue;
                }
                // Even if same letters with wrong casing (e.g. "navdeesh" -> "Navdeesh"), preserve screen casing.
                if (match is not null && match.IsProper && !string.Equals(match.Surface, coreTok, StringComparison.Ordinal))
                {
                    output.Add(lead + match.Surface + tail);
                    changed = true;
                    i++;
                    continue;
                }
            }

            output.Add(token);
            i++;
        }

        return changed ? string.Join(' ', output) : transcript;
    }

    private static string CollapseSpelledLetters(string text, List<VocabEntry> entries)
    {
        return SpelledLettersRegex().Replace(text, match =>
        {
            string joined = match.Value.Replace(" ", "").Replace("-", "").Replace(".", "").ToLowerInvariant();
            if (joined.Length < 3) return match.Value;
            VocabEntry? hit = FindBestMatch(joined, entries, requireStrictForCommon: false);
            return hit is not null ? hit.Surface : match.Value;
        });
    }

    private static VocabEntry? FindBestMatch(string candidateLower, List<VocabEntry> entries, bool requireStrictForCommon)
    {
        string candPhon = PhoneticKey(candidateLower);
        if (candPhon.Length < 4) return null;

        VocabEntry? best = null;
        int bestScore = int.MaxValue;
        bool tied = false;

        foreach (VocabEntry entry in entries)
        {
            if (string.Equals(entry.Lower, candidateLower, StringComparison.Ordinal))
                return entry;

            int rawDist = Levenshtein(candidateLower, entry.Lower);
            int phonDist = Levenshtein(candPhon, entry.Phonetic);
            int maxLen = Math.Max(candidateLower.Length, entry.Lower.Length);
            double sim = 1.0 - (double)rawDist / maxLen;

            bool exactPhon = phonDist == 0 && candPhon.Length >= 4 && sim >= 0.60;
            bool closeEdit = !requireStrictForCommon &&
                             candPhon[0] == entry.Phonetic[0] &&
                             ((maxLen >= 5 && rawDist == 1 && phonDist <= 1) ||
                              (maxLen >= 7 && rawDist == 2 && phonDist <= 1 && sim >= 0.72));

            if (requireStrictForCommon && !exactPhon) continue;
            if (!exactPhon && !closeEdit) continue;

            // Favor exact phonetic match + smaller raw edit distance + proper nouns.
            int rank = phonDist * 10 + rawDist * 2 - (entry.IsProper ? 1 : 0);
            if (rank < bestScore)
            {
                bestScore = rank;
                best = entry;
                tied = false;
            }
            else if (rank == bestScore && best is not null && !string.Equals(best.Lower, entry.Lower, StringComparison.Ordinal))
            {
                tied = true;
            }
        }

        return tied ? null : best;
    }

    internal static string PhoneticKey(string lower)
    {
        if (string.IsNullOrEmpty(lower)) return "";
        string s = lower
            .Replace("ph", "f")
            .Replace("sh", "s")
            .Replace("ch", "c")
            .Replace("bh", "b")
            .Replace("dh", "d")
            .Replace("th", "t")
            .Replace("kh", "k")
            .Replace("gh", "g")
            .Replace("ck", "k")
            .Replace("qu", "k")
            .Replace("ee", "i")
            .Replace("ea", "i")
            .Replace("ie", "i")
            .Replace("ei", "i")
            .Replace("oo", "u")
            .Replace("ou", "u")
            .Replace("aa", "a")
            .Replace("ae", "a")
            .Replace("oa", "o");

        var sb = new StringBuilder(s.Length);
        char prev = '\0';
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (!char.IsLetter(c)) continue;
            c = c switch
            {
                'w' => 'v',
                'q' => 'k',
                'z' => 's',
                'y' => 'i',
                _ => c,
            };
            if (c == prev) continue;
            sb.Append(c);
            prev = c;
        }
        return sb.ToString();
    }

    private static void SplitToken(string token, out string lead, out string core, out string tail)
    {
        int start = 0;
        while (start < token.Length && !char.IsLetterOrDigit(token[start])) start++;
        int end = token.Length;
        while (end > start && !char.IsLetterOrDigit(token[end - 1])) end--;
        lead = token[..start];
        core = token[start..end];
        tail = token[end..];
    }

    private static int Levenshtein(string a, string b)
    {
        if (a == b) return 0;
        if (a.Length == 0) return b.Length;
        if (b.Length == 0) return a.Length;
        int[] prev = new int[b.Length + 1];
        int[] curr = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            curr[0] = i;
            for (int j = 1; j <= b.Length; j++)
            {
                int cost = a[i - 1] == b[j - 1] ? 0 : 1;
                curr[j] = Math.Min(Math.Min(curr[j - 1] + 1, prev[j] + 1), prev[j - 1] + cost);
            }
            (prev, curr) = (curr, prev);
        }
        return prev[b.Length];
    }

    [GeneratedRegex(@"[A-Za-z][A-Za-z0-9'-]*")]
    private static partial Regex WordRegex();

    [GeneratedRegex(@"\b(?:[A-Za-z]\s+){2,}[A-Za-z]\b")]
    private static partial Regex SpelledLettersRegex();
}
