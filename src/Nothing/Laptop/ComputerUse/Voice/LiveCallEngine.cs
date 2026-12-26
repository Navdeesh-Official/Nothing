using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Nothing.ComputerUse;

internal enum LiveCallPhase { Idle, Connecting, Listening, Thinking, Acting, Speaking, Ended, Failed }

internal sealed record LiveCallStateUpdate(
    LiveCallPhase Phase,
    string Headline,
    string? Caption = null,
    bool IsMuted = false,
    double Level = 0,
    TimeSpan Elapsed = default);

/// <summary>
/// Converts streamed LLM tokens into crisp natural spoken sentences with zero markdown noise.
/// </summary>
internal static partial class SpeechTextFormatter
{
    public static string CleanForSpeech(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string s = raw;
        s = CodeBlockRegex().Replace(s, " I put the code on screen. ");
        s = MarkdownLinkRegex().Replace(s, "$1");
        s = RawUrlRegex().Replace(s, " the link ");
        s = InlineCodeRegex().Replace(s, "$1");
        s = s.Replace("**", "", StringComparison.Ordinal)
             .Replace("__", "", StringComparison.Ordinal)
             .Replace("~~", "", StringComparison.Ordinal)
             .Replace("###", "", StringComparison.Ordinal)
             .Replace("##", "", StringComparison.Ordinal)
             .Replace("# ", "", StringComparison.Ordinal);
        s = BulletPrefixRegex().Replace(s, "");
        s = WhitespaceRegex().Replace(s, " ").Trim();
        return s;
    }

    private static readonly HashSet<string> CommonRomanizedHindiWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "kya", "kaise", "kaisa", "nahi", "nahin", "haan", "acha", "achha", "accha",
        "bhai", "yaar", "karo", "karna", "krna", "raha", "rahe", "rahi", "chahiye",
        "chalo", "theek", "thik", "suno", "sunno", "mera", "meri", "mere", "tum",
        "aap", "bahut", "abhi", "bolo", "bol", "kuch", "arre", "arey",
        "wala", "wali", "hai", "hain", "tha", "thi", "hoon", "hun", "mein", "mujhe",
        "tujhe", "uska", "uski", "kyun", "kyu", "kidhar", "kahan", "kab", "samajh",
        "batao", "bata", "dekho", "dekh", "jao", "aao", "lekin",
        "namaste", "shukriya", "dhanyawad", "baat", "kaam", "paisa", "ghanta",
    };

    /// <summary>
    /// Strict English-only gate: returns true for non-Latin scripts (Hindi/Devanagari, Urdu/Arabic, CJK, Cyrillic, etc.),
    /// Whisper silence hallucinations, bracketed audio tags, Romanized Hindi chatter, and keyboard-mash gibberish.
    /// When true, Nothing must stay completely silent (zero reply, zero label, zero LLM call).
    /// </summary>
    public static bool ShouldIgnoreNonEnglishOrGibberish(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return true;
        string trimmed = text.Trim();

        // 1. Reject Whisper bracketed/symbol non-speech artifacts ("[music]", "(applause)", "♪")
        if (trimmed.Contains('♪') || trimmed.Contains('♫') ||
            Regex.IsMatch(trimmed, @"^[\[\(](?:music|applause|laughter|silence|blank_audio|blank|inaudible|noise|sighs?|cough|foreign|speaking\s+\w+)[\]\)]$", RegexOptions.IgnoreCase))
            return true;

        // 2. Reject common Whisper silence hallucinations verbatim
        string low = NormalizeCommand(trimmed);
        if (low.Length == 0) return true;
        if (low is "thank you for watching" or "thanks for watching" or "please subscribe" or
            "subtitles by" or "amara.org" or "www.amara.org" or "subscribe" or
            "like and subscribe" or "see you in the next video" or "transcript by" or
            "you you" or "uh uh" or "um um" or "hmm hmm" or "ah ah")
            return true;

        // 3. Reject ANY non-Latin script letter (Devanagari/Hindi, Indic scripts, Arabic/Urdu, Cyrillic, CJK, Hangul, Thai, Hebrew, Greek)
        bool hasAsciiLetterOrDigit = false;
        int nonAsciiLetters = 0;
        foreach (char ch in trimmed)
        {
            if (char.IsAsciiLetterOrDigit(ch))
            {
                hasAsciiLetterOrDigit = true;
            }
            else if (char.IsLetter(ch))
            {
                // Devanagari, Indic, Arabic, Cyrillic, CJK, Korean, Thai, Hebrew, Greek -> definitely not English!
                if ((ch >= '\u0370' && ch <= '\u05FF') ||
                    (ch >= '\u0600' && ch <= '\u077F') ||
                    (ch >= '\u0900' && ch <= '\u0DFF') ||
                    (ch >= '\u0E00' && ch <= '\u0E7F') ||
                    (ch >= '\u3040' && ch <= '\u9FFF') ||
                    (ch >= '\uAC00' && ch <= '\uD7AF'))
                    return true;
                nonAsciiLetters++;
            }
        }
        if (!hasAsciiLetterOrDigit) return true;
        if (nonAsciiLetters >= 2 && nonAsciiLetters * 2 >= trimmed.Count(char.IsLetter)) return true;

        // Keep URLs, file paths, math expressions, and short hotkeys safely allowed!
        if (trimmed.Contains("://", StringComparison.Ordinal) ||
            trimmed.Contains('\\') ||
            trimmed.Contains('+') ||
            Regex.IsMatch(trimmed, @"^[\d\s+\-*/().%=]+$"))
            return false;

        string[] words = Regex.Split(low, @"[^a-z0-9']+").Where(w => w.Length > 0).ToArray();
        if (words.Length == 0) return true;

        // 4. Reject Romanized Hindi utterances (single unmistakable Hindi word OR >=2 / >=40% Hindi tokens)
        int hindiHits = words.Count(w => CommonRomanizedHindiWords.Contains(w));
        if (hindiHits > 0 && (words.Length == 1 || hindiHits >= 2 || hindiHits * 1.0 / words.Length >= 0.40))
            return true;

        // 5. Reject repeated single-token noise ("ha ha ha ha", "uh uh uh")
        if (words.Length >= 3 && words.Distinct(StringComparer.Ordinal).Count() == 1)
            return true;

        // 6. Reject obvious keyboard-mash / consonant-spam gibberish (skip short acronyms/keys like "ctrl", "pdf", "f5", "ms", "it")
        int gibberishWords = 0;
        foreach (string w in words)
        {
            if (w.Length >= 4 && Regex.IsMatch(w, @"(.)\1{3,}")) return true; // "aaaaa", "zzzzz"
            if (w.Length >= 7 && !w.Any(c => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y') && w.All(char.IsAsciiLetter))
                gibberishWords++;
            else if (w.Length >= 9 && w.All(char.IsAsciiLetter))
            {
                int vowels = w.Count(c => c is 'a' or 'e' or 'i' or 'o' or 'u' or 'y');
                if (vowels <= 1) gibberishWords++;
            }
        }
        if (gibberishWords > 0 && gibberishWords * 2 >= words.Length)
            return true;

        return false;
    }

    public static bool IsEndCallCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string raw = NormalizeCommand(text);
        if (NegatedStopRegex().IsMatch(raw)) return false;
        string g = StripConversationalLeadIn(raw);
        if (g.StartsWith("i want you to ", StringComparison.Ordinal)) g = g[14..].Trim();
        else if (g.StartsWith("i need you to ", StringComparison.Ordinal)) g = g[14..].Trim();
        else if (g.StartsWith("please ", StringComparison.Ordinal)) g = g[7..].Trim();
        else if (g.StartsWith("just ", StringComparison.Ordinal)) g = g[5..].Trim();
        g = g.TrimEnd(' ').Replace(" please", "", StringComparison.Ordinal).Replace(" right now", "", StringComparison.Ordinal).Replace(" now", "", StringComparison.Ordinal).Trim();

        return g is "end call" or "end the call" or "end this call" or "hang up" or "hang up call" or
            "hang up the call" or "hang the call" or "cut the call" or "cut call" or "drop the call" or
            "kill the call" or "disconnect" or "disconnect call" or "disconnect the call" or
            "leave call" or "leave the call" or "stop call" or "stop the call" or "stop this call" or
            "close call" or "close the call" or "exit call" or "exit the call" or "quit call" or
            "quit the call" or "shut down the call" or "finish the call" or
            "stop yourself" or "shut yourself down" or "stop completely" or "shut down" or
            "turn off" or "goodbye" or "bye" or "bye nothing" or "bye bye" or "that's all bye" or
            "stop listening" or "turn off voice" or "go to sleep";
    }

    public static bool IsStopCommand(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string raw = NormalizeCommand(text);
        if (NegatedStopRegex().IsMatch(raw)) return false;
        string g = StripConversationalLeadIn(raw);
        if (g.StartsWith("i want you to ", StringComparison.Ordinal)) g = g[14..].Trim();
        else if (g.StartsWith("i need you to ", StringComparison.Ordinal)) g = g[14..].Trim();
        else if (g.StartsWith("please ", StringComparison.Ordinal)) g = g[7..].Trim();
        else if (g.StartsWith("just ", StringComparison.Ordinal)) g = g[5..].Trim();
        return g is "stop" or "stop now" or "stop right now" or "stop please" or
            "stop talking" or "stop working" or "stop clicking" or "stop typing" or "stop moving" or
            "stop the task" or "stop this task" or "stop my task" or "cancel the task" or "cancel this task" or
            "stop everything" or "stop yourself" or "stop completely" or
            "be quiet" or "quiet" or "shut up" or
            "cancel" or "cancel that" or "never mind" or "nevermind" or "hold on" or "wait" or "pause";
    }

    /// <summary>
    /// Classifies real-time preemption spoken mid-task:
    /// - Stop-only: "stop this game", "stop playing", "cancel that", "never mind"
    /// - Preempt + switch: "stop this game and open excalidraw", "never mind, open notepad", "cancel that and go to gmail"
    /// Strictly rejects negations like "don't stop" or "never stop".
    /// </summary>
    public static bool TryParsePreemptAndSwitch(string text, out bool isStopOnly, out string? nextTask)
    {
        isStopOnly = false;
        nextTask = null;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string raw = text.Trim();
        string low = NormalizeCommand(raw);
        if (low.Length == 0) return false;
        if (NegatedStopRegex().IsMatch(low)) return false;

        if (IsStopCommand(low) || StopOnlyPhraseRegex().IsMatch(low))
        {
            isStopOnly = true;
            return true;
        }

        Match m = PreemptAndSwitchRegex().Match(raw.TrimEnd('.', '!', '?'));
        if (m.Success)
        {
            string rest = m.Groups["next"].Value.Trim(' ', ',', '.', ';', '!', '?');
            if (rest.Length >= 3)
            {
                nextTask = rest;
                return true;
            }
            isStopOnly = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Detects a clear mid-sentence stop command during interim STT so the active task cancels immediately
    /// while the user is still speaking the rest of their instruction (e.g. "stop this game and open...").
    /// </summary>
    public static bool IsEarlyStopPartial(string partial, out bool hasSwitchContinuation)
    {
        hasSwitchContinuation = false;
        if (string.IsNullOrWhiteSpace(partial)) return false;
        string low = NormalizeCommand(partial);
        if (low.Length < 4 || NegatedStopRegex().IsMatch(low)) return false;
        if (TryParsePreemptAndSwitch(low, out bool stopOnly, out string? next))
        {
            hasSwitchContinuation = !stopOnly && !string.IsNullOrWhiteSpace(next);
            return stopOnly || hasSwitchContinuation;
        }
        return false;
    }

    /// <summary>
    /// Distinguishes a brand-new task switch (e.g. "open excalidraw", "go to gmail", "launch notepad")
    /// from an in-task micro-adjustment (e.g. "open the first link", "click the second button", "scroll down").
    /// </summary>
    public static bool IsFreshTaskSwitch(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string stripped = StripConversationalLeadIn(text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?'));
        if (stripped.Length < 5 || IsMidTaskSteering(stripped)) return false;
        if (TryParseWindowTilePair(stripped, out _, out _) || TryParseWindowCommand(stripped, out _, out _, out _))
            return true;
        if (SpeculativeStepPlanner.TryExtractSafeFirstStep(stripped) is not null)
            return true;
        return FreshSwitchRegex().IsMatch(stripped) && !InTaskObjectRegex().IsMatch(stripped);
    }

    /// <summary>
    /// Detects brief ambient commentary/reactions while Nothing is acting (Skydive-style)
    /// so saying "oh wow", "nice", "okay cool" NEVER aborts the running task!
    /// </summary>
    public static bool IsAmbientReaction(string text)
    {
        string g = NormalizeCommand(text);
        if (g.Length == 0 || g.Length > 34) return false;
        return g is "oh" or "oh wow" or "wow" or "nice" or "cool" or "awesome" or "great" or
            "good" or "okay" or "ok" or "yeah" or "yes" or "yep" or "yup" or "uh huh" or
            "mm" or "mmm" or "hmm" or "mm hmm" or "huh" or "aha" or "oh nice" or "oh cool" or
            "that's cool" or "thats cool" or "that's nice" or "that's crazy" or "so cool" or
            "very nice" or "very good" or "sweet" or "sick" or "whoa" or "woah" or "haha" or
            "lol" or "right" or "got it" or "alright" or "all right" or "sounds good" or "super";
    }

    public static bool TryParseSpeedChange(string text, out MouseSpeed speed, out string spokenLabel)
    {
        speed = MouseSpeed.Fast;
        spokenLabel = "fast";
        string g = NormalizeCommand(text);
        if (g.Contains("as fast as you can") || g.Contains("super fast") || g.Contains("maximum speed") ||
            g.Contains("max speed") || g.Contains("instant speed") || g.Contains("even faster") ||
            g is "go instant" or "fastest")
        {
            speed = MouseSpeed.Instant;
            spokenLabel = "instant speed";
            return true;
        }
        if (g.Contains("go faster") || g.Contains("move faster") || g.Contains("speed up") || g is "faster")
        {
            speed = MouseSpeed.Fast;
            spokenLabel = "fast speed";
            return true;
        }
        if (g.Contains("slow down") || g.Contains("go slower") || g.Contains("move slower") || g is "slower" or "slow mode")
        {
            speed = MouseSpeed.Slow;
            spokenLabel = "slow speed";
            return true;
        }
        if (g.Contains("smooth speed") || g.Contains("normal speed") || g.Contains("balanced speed"))
        {
            speed = MouseSpeed.Smooth;
            spokenLabel = "smooth speed";
            return true;
        }
        return false;
    }

    public static bool IsUndoCommand(string text)
    {
        string g = NormalizeCommand(text);
        return g is "undo" or "undo that" or "undo last" or "undo last run" or "go back and undo" or "revert that";
    }

    public static bool IsMidTaskSteering(string text)
    {
        string g = NormalizeCommand(text).Replace(",", "", StringComparison.Ordinal);
        return g is "left" or "right" or "up" or "down" or "top" or "bottom" or "skip" or "next" or "retry" or "restart" or "faster" or "slower" ||
               g.StartsWith("no ", StringComparison.Ordinal) ||
               g.StartsWith("not that", StringComparison.Ordinal) ||
               g.StartsWith("actually ", StringComparison.Ordinal) ||
               g.StartsWith("instead ", StringComparison.Ordinal) ||
               g.StartsWith("the first", StringComparison.Ordinal) ||
               g.StartsWith("the second", StringComparison.Ordinal) ||
               g.StartsWith("the third", StringComparison.Ordinal) ||
               g.StartsWith("use ", StringComparison.Ordinal) ||
               g.StartsWith("make it ", StringComparison.Ordinal) ||
               g.StartsWith("change it ", StringComparison.Ordinal) ||
               g.StartsWith("move it ", StringComparison.Ordinal) ||
               g.StartsWith("try ", StringComparison.Ordinal) ||
               g.StartsWith("click ", StringComparison.Ordinal) ||
               g.StartsWith("press ", StringComparison.Ordinal) ||
               g.StartsWith("type ", StringComparison.Ordinal) ||
               g.StartsWith("focus ", StringComparison.Ordinal) ||
               g.StartsWith("select ", StringComparison.Ordinal) ||
               g.StartsWith("check ", StringComparison.Ordinal) ||
               g.StartsWith("also ", StringComparison.Ordinal) ||
               g.StartsWith("scroll ", StringComparison.Ordinal) ||
               g.StartsWith("keep ", StringComparison.Ordinal) ||
               g.StartsWith("go ", StringComparison.Ordinal) ||
               g.Contains("other one", StringComparison.Ordinal) ||
               g.Contains("left one", StringComparison.Ordinal) ||
               g.Contains("right one", StringComparison.Ordinal);
    }

    public static bool IsSafeEarlyLabelMutation(string partial)
    {
        if (string.IsNullOrWhiteSpace(partial)) return false;
        string low = NormalizeCommand(partial);
        if (low.Length < 5) return false;
        // Guard against firing early on a brand-new label creation sentence ("put a label saying hi in the top right")!
        if (low.Contains("saying", StringComparison.Ordinal) ||
            low.Contains("that says", StringComparison.Ordinal) ||
            low.Contains("which says", StringComparison.Ordinal) ||
            low.Contains("add a label", StringComparison.Ordinal) ||
            low.Contains("put a label", StringComparison.Ordinal) ||
            low.Contains("create a label", StringComparison.Ordinal) ||
            low.Contains("place a label", StringComparison.Ordinal) ||
            low.Contains("show a label", StringComparison.Ordinal) ||
            low.Contains("called ", StringComparison.Ordinal) ||
            low.Contains("named ", StringComparison.Ordinal))
            return false;
        return low is "bigger" or "larger" or "smaller" or "pin it" or "pin that" or "unpin" or "unpin it" or
               "clear labels" or "clear all labels" or "hide labels" or "keep it" or "keep that" ||
               low.Contains("make it ", StringComparison.Ordinal) ||
               low.Contains("change color", StringComparison.Ordinal) ||
               low.Contains("increase the size", StringComparison.Ordinal) ||
               low.Contains("decrease the size", StringComparison.Ordinal) ||
               low.Contains("twice as big", StringComparison.Ordinal) ||
               low.Contains("top right", StringComparison.Ordinal) ||
               low.Contains("top left", StringComparison.Ordinal) ||
               low.Contains("bottom right", StringComparison.Ordinal) ||
               low.Contains("bottom left", StringComparison.Ordinal) ||
               low.Contains("keep score", StringComparison.Ordinal) ||
               low.Contains("font size", StringComparison.Ordinal);
    }

    /// <summary>
    /// Detects sentences that are semantically unfinished when the user pauses to breathe
    /// (e.g. "add a label under the video" without saying what it should say, or ending on "and"/"that says"/"with"),
    /// so VAD waits gracefully (~1.5s) instead of chopping the prompt in half!
    /// </summary>
    public static bool LooksIncompleteUtterance(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string low = NormalizeCommand(text);
        if (low.Length < 3) return false;
        // Never delay explicit instant commands
        if (IsStopCommand(low) || IsEndCallCommand(low) || IsUndoCommand(low) || TryParseSpeedChange(low, out _, out _))
            return false;

        string[] words = low.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string last = words[^1];
        if (last is "and" or "then" or "or" or "but" or "that" or "which" or "who" or "where" or "when" or
            "saying" or "says" or "say" or "reads" or "reading" or "called" or "named" or "titled" or
            "with" or "to" or "for" or "about" or "of" or "on" or "in" or "at" or "under" or "below" or
            "above" or "over" or "near" or "beside" or "into" or "from" or "like" or "because" or "if" or
            "the" or "a" or "an" or "my" or "your" or "this" or "these" or "those" or "is" or "are" or
            "open" or "launch" or "click" or "search" or "find" or "write" or "type" or "add" or "create" or "put")
            return true;

        // "add a label under the video" (has "label" creation intent, but NO content clause yet!)
        bool creatingLabel = (low.Contains("add a label", StringComparison.Ordinal) ||
                              low.Contains("create a label", StringComparison.Ordinal) ||
                              low.Contains("put a label", StringComparison.Ordinal) ||
                              low.Contains("place a label", StringComparison.Ordinal) ||
                              low.Contains("show a label", StringComparison.Ordinal)) &&
                             !low.Contains("saying", StringComparison.Ordinal) &&
                             !low.Contains("that says", StringComparison.Ordinal) &&
                             !low.Contains("which says", StringComparison.Ordinal) &&
                             !low.Contains("with text", StringComparison.Ordinal) &&
                             !low.Contains("reading", StringComparison.Ordinal) &&
                             !low.Contains("\"", StringComparison.Ordinal);
        return creatingLabel;
    }

    public static bool IsContinuationFragment(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string low = NormalizeCommand(text);
        return low.StartsWith("that says ", StringComparison.Ordinal) ||
               low.StartsWith("which says ", StringComparison.Ordinal) ||
               low.StartsWith("it says ", StringComparison.Ordinal) ||
               low.StartsWith("saying ", StringComparison.Ordinal) ||
               low.StartsWith("reading ", StringComparison.Ordinal) ||
               low.StartsWith("titled ", StringComparison.Ordinal) ||
               low.StartsWith("called ", StringComparison.Ordinal) ||
               low.StartsWith("named ", StringComparison.Ordinal) ||
               low.StartsWith("and ", StringComparison.Ordinal) ||
               low.StartsWith("then ", StringComparison.Ordinal) ||
               low.StartsWith("related to ", StringComparison.Ordinal) ||
               low.StartsWith("within ", StringComparison.Ordinal) ||
               low.StartsWith("about ", StringComparison.Ordinal) ||
               low.StartsWith("for my ", StringComparison.Ordinal) ||
               low.StartsWith("in my ", StringComparison.Ordinal);
    }

    public static bool IsVoiceActionRequest(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        string g = text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?');
        if (g.Length < 4) return false;

        // Instant pure-math stays fast inside ComputerUseAgent reflexes
        if (SmartHarness.TryEvaluateMath(text, out _)) return true;

        // Strip natural conversational fillers ("so", "bro", "okay, never mind", "you need to", etc.)
        // so natural phone-call phrasing ALWAYS routes straight to execution instead of chat explanations!
        string stripped = StripConversationalLeadIn(g);
        if (stripped.Length >= 4)
        {
            if (TryParseWindowTilePair(stripped, out _, out _)) return true;
            if (TryParseWindowCommand(stripped, out _, out _, out _)) return true;
            // Let pronoun-only references like "open it for me" go through the LLM [[ACTION: ...]] handoff
            // so dialog history resolves "it" (e.g., "Excalidraw") before launching Computer Use!
            if (PronounOnlyOpenRegex().IsMatch(stripped)) return false;
            if (ActionPrefixRegex().IsMatch(stripped)) return true;
        }
        if (TryParseWindowTilePair(text, out _, out _)) return true;
        if (TryParseWindowCommand(text, out _, out _, out _)) return true;
        if (ActionPrefixRegex().IsMatch(g)) return true;
        if (ActionKeywordRegex().IsMatch(g)) return true;
        return false;
    }

    public static string StripConversationalLeadIn(string lowerText)
    {
        string s = lowerText.Trim();
        for (int pass = 0; pass < 4; pass++)
        {
            Match m = LeadInFillerRegex().Match(s);
            if (!m.Success || m.Length == 0) break;
            s = s[m.Length..].TrimStart(',', '.', ';', '!', '?', ' ');
        }
        return s;
    }

    public static bool CouldStartActionHandoff(string buffer)
    {
        string t = buffer.TrimStart();
        if (t.Length == 0) return true;
        const string marker = "[[ACTION:";
        if (t.Length < marker.Length)
            return marker.StartsWith(t, StringComparison.OrdinalIgnoreCase);
        return t.StartsWith(marker, StringComparison.OrdinalIgnoreCase);
    }

    public static bool TryExtractActionHandoff(string raw, out string resolvedTask)
    {
        resolvedTask = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;
        Match m = ActionHandoffRegex().Match(raw);
        if (!m.Success) return false;
        string inner = m.Groups["task"].Value.Trim().Trim('"', '\'', ' ');
        if (inner.Length < 3) return false;
        resolvedTask = inner;
        return true;
    }

    /// <summary>
    /// Converts any user request into a crisp 2-4 word Skydive pill title (e.g. "Search YouTube",
    /// "Arrange windows", "Open train search") instead of robotic "Acting…".
    /// </summary>
    public static string CompactTaskLabel(string prompt, string? fallback = null)
    {
        if (string.IsNullOrWhiteSpace(prompt)) return fallback ?? "Working";
        string clean = prompt.Trim().TrimEnd('.', '!', '?');
        string low = clean.ToLowerInvariant();
        foreach (string lead in new[] { "please ", "can you ", "could you ", "would you ", "go ahead and ", "hey nothing ", "nothing ", "okay ", "ok ", "now ", "first " })
            if (low.StartsWith(lead, StringComparison.Ordinal))
            {
                clean = clean[lead.Length..].TrimStart();
                low = clean.ToLowerInvariant();
            }

        if (TryParseWindowTilePair(clean, out _, out _)) return "Arrange windows";
        if (TryParseWindowCommand(clean, out string pos, out string? app, out _))
        {
            string appNice = string.IsNullOrWhiteSpace(app) ? "window" : ToTitleApp(app);
            return pos is "minimize" ? $"Minimize {appNice}" : pos is "maximize" ? $"Maximize {appNice}" : $"Snap {appNice} {pos.Replace('_', ' ')}";
        }
        if (low.Contains("screenshot") || low.Contains("screen grab")) return "Take screenshot";
        if (low.Contains("checklist")) return "Checklist";
        if (low.Contains("rock paper scissors") || low.Contains("rock, paper, scissors")) return "Host round";
        if (low.Contains("score") || low.Contains("keep track")) return "Keep score";

        // Trim multi-clause tails ("... and then ...") so the pill stays super clean & calm.
        int cut = clean.IndexOf(" and then ", StringComparison.OrdinalIgnoreCase);
        if (cut < 0) cut = clean.IndexOf(", then ", StringComparison.OrdinalIgnoreCase);
        if (cut > 8) clean = clean[..cut].Trim();

        string[] words = clean.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        string shortLabel = string.Join(' ', words.Take(4));
        if (shortLabel.Length > 26)
            shortLabel = shortLabel[..25].TrimEnd() + "…";
        return char.ToUpperInvariant(shortLabel[0]) + shortLabel[1..];
    }

    public static bool TryParseWindowTilePair(string text, out string leftApp, out string rightApp)
    {
        leftApp = "";
        rightApp = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        string g = NormalizeCommand(text);
        Match m = TilePairRegex().Match(g);
        if (m.Success)
        {
            leftApp = CleanAppToken(m.Groups["a"].Value);
            rightApp = CleanAppToken(m.Groups["b"].Value);
            return leftApp.Length >= 2 && rightApp.Length >= 2;
        }
        return false;
    }

    public static bool TryParseWindowCommand(string text, out string position, out string? appQuery, out string spokenAck)
    {
        position = "";
        appQuery = null;
        spokenAck = "";
        if (string.IsNullOrWhiteSpace(text)) return false;
        string g = NormalizeCommand(text);
        if (TryParseWindowTilePair(g, out _, out _)) return false;
        if (g.Contains(" and ", StringComparison.Ordinal) || g.Contains(" then ", StringComparison.Ordinal)) return false;

        Match mSnap = SnapAppPosRegex().Match(g);
        if (mSnap.Success)
        {
            appQuery = CleanAppToken(mSnap.Groups["app"].Value);
            if (appQuery is "this" or "it" or "window" or "this window" or "the window" or "")
                appQuery = null;
            position = NormalizeSnapPos(mSnap.Groups["pos"].Value);
            spokenAck = appQuery is null
                ? $"Moved it to {position.Replace('_', ' ')}."
                : $"Put {ToTitleApp(appQuery)} on the {position.Replace('_', ' ')}.";
            return true;
        }

        Match mMinMax = MinMaxRegex().Match(g);
        if (mMinMax.Success)
        {
            position = mMinMax.Groups["verb"].Value.StartsWith("min", StringComparison.OrdinalIgnoreCase) ? "minimize" : "maximize";
            string rawApp = CleanAppToken(mMinMax.Groups["app"].Value);
            appQuery = rawApp is "this" or "it" or "window" or "this window" or "the window" or "" ? null : rawApp;
            spokenAck = appQuery is null
                ? $"{(position == "minimize" ? "Minimized" : "Maximized")} the window."
                : $"{(position == "minimize" ? "Minimized" : "Maximized")} {ToTitleApp(appQuery)}.";
            return true;
        }
        return false;
    }

    private static string NormalizeSnapPos(string raw) => raw.Trim().ToLowerInvariant() switch
    {
        "left" or "left half" or "left side" => "left",
        "right" or "right half" or "right side" => "right",
        "top left" or "top-left" or "upper left" => "top_left",
        "top right" or "top-right" or "upper right" => "top_right",
        "bottom left" or "bottom-left" or "lower left" => "bottom_left",
        "bottom right" or "bottom-right" or "lower right" => "bottom_right",
        "top" or "top half" => "top",
        "bottom" or "bottom half" => "bottom",
        "center" or "middle" => "center",
        "full" or "fullscreen" or "maximize" => "maximize",
        _ => "left",
    };

    private static string CleanAppToken(string s)
    {
        string t = s.Trim().Trim('.', ',', '!', '?');
        foreach (string pfx in new[] { "the ", "my ", "app ", "window " })
            if (t.StartsWith(pfx, StringComparison.OrdinalIgnoreCase)) t = t[pfx.Length..].TrimStart();
        if (t.EndsWith(" window", StringComparison.OrdinalIgnoreCase)) t = t[..^7].TrimEnd();
        if (t.EndsWith(" app", StringComparison.OrdinalIgnoreCase)) t = t[..^4].TrimEnd();
        return t;
    }

    private static string ToTitleApp(string s) => s.ToLowerInvariant() switch
    {
        "vscode" or "vs code" => "VS Code",
        "msedge" or "edge" => "Edge",
        "chrome" => "Chrome",
        "notepad" => "Notepad",
        "explorer" => "Explorer",
        _ => s.Length > 0 ? char.ToUpperInvariant(s[0]) + s[1..] : s,
    };

    public static bool NeedsScreenContext(string text)
    {
        string g = text.ToLowerInvariant();
        return g.Contains("screen") || g.Contains("window") || g.Contains("page") ||
               g.Contains("this tab") || g.Contains("this app") || g.Contains("what am i") ||
               g.Contains("what's open") || g.Contains("whats open") || g.Contains("read this") ||
               g.Contains("summarize this") || g.Contains("looking at") || g.Contains("on here") ||
               g.Contains("right now") || g.Contains("in front of me") || g.Contains("this document");
    }

    private static string NormalizeCommand(string text) =>
        WhitespaceRegex().Replace(text.Trim().ToLowerInvariant().TrimEnd('.', '!', '?', ','), " ");

    [GeneratedRegex(@"```[\s\S]*?```")]
    private static partial Regex CodeBlockRegex();

    [GeneratedRegex(@"\[([^\]]+)\]\((?:https?://|file://)[^)]+\)")]
    private static partial Regex MarkdownLinkRegex();

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex RawUrlRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"(?m)^\s*[-*•]\s+")]
    private static partial Regex BulletPrefixRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();

    [GeneratedRegex(@"^(?:(?:so|well|um|uh|hey|hi|hello|okay|ok|alright|right|yeah|yes|bro|man|dude|yo|anyway|anyways|actually|instead|never\s*mind|nevermind|forget\s+that|scratch\s+that|wait|now|first|next|then|just|also|please|can\s+you|could\s+you|would\s+you|will\s+you|you\s+need\s+to|i\s+need\s+you\s+to|i\s+want\s+you\s+to|do\s+it\s+for\s+me|do\s+it\s+yourself|go\s+ahead\s+and|hey\s+nothing|nothing|you\s+are\s+a\s+computer\s+use\s+agent|use\s+computer\s+use)\b[,.\s;!?-]*)+", RegexOptions.IgnoreCase)]
    private static partial Regex LeadInFillerRegex();

    [GeneratedRegex(@"^(?:open|launch|start|restart|reset|run|execute)\s+(?:it|that|this)(?:\s+(?:for\s+me|yourself|now|please|again))?$", RegexOptions.IgnoreCase)]
    private static partial Regex PronounOnlyOpenRegex();

    [GeneratedRegex(@"\[\[\s*ACTION\s*:\s*(?<task>.+?)\s*(?:\]\]|$)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ActionHandoffRegex();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+|would you\s+|go ahead and\s+|now\s+|just\s+)?(?:open|launch|start|restart|reset|retry|start over|new game|play again|play|referee|judge|watch\s+my|watch\s+the|resume|begin|try again|solve|beat|win|close|quit|exit|kill|minimize|maximize|snap|tile|arrange|organize|split|put|place|always\s+put|remember\s+to|from\s+now\s+on|switch to|focus|bring up|click|double click|right click|tap|press|hit|type|write|enter|paste|copy|cut|undo|redo|select|scroll|drag|fill|submit|send|email|mail|message|text|search|google|look up|find|navigate|go to|visit|browse|create|make|save|rename|delete|remove|move|run|execute|install|download|upload|take a screenshot|screenshot|capture|screen grab|overlay|draw|keep score|keep count|count my|score|track|count|highlight|point at|circle|annotate|label|put a label|show me where|guide me|walk me through|add to checklist|create a checklist|checklist|check off|check that off|clear marks|clear labels|mute volume|unmute|turn up volume|turn down volume|set volume|lock screen|pause music|skip track|next song|previous song|read qr|scan qr|zoom in|zoom out|refresh|reload|new tab|close tab)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ActionPrefixRegex();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+|now\s+)?(?:tile|split|arrange|put)\s+(?<a>[a-z0-9\s\.]+?)\s+(?:and|with)\s+(?<b>[a-z0-9\s\.]+?)\s+(?:side by side|side-by-side|next to each other|left and right)$", RegexOptions.IgnoreCase)]
    private static partial Regex TilePairRegex();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+|now\s+)?(?:snap|put|move|place|tile)\s+(?<app>[a-z0-9\s\.]+?)\s+(?:to\s+(?:the\s+)?|on\s+(?:the\s+)?)(?<pos>left half|right half|left side|right side|top left|top-left|top right|top-right|bottom left|bottom-left|bottom right|bottom-right|upper left|upper right|lower left|lower right|top half|bottom half|left|right|top|bottom|center|middle|fullscreen|full)$", RegexOptions.IgnoreCase)]
    private static partial Regex SnapAppPosRegex();

    [GeneratedRegex(@"^(?:please\s+|can you\s+|could you\s+|now\s+)?(?<verb>minimize|maximise|maximize|minimise)\s+(?<app>[a-z0-9\s\.]+)$", RegexOptions.IgnoreCase)]
    private static partial Regex MinMaxRegex();

    [GeneratedRegex(@"\b(?:on my desktop|in chrome|in edge|in notepad|in whatsapp|in telegram|in discord|in spotify|in youtube|in gmail|in vscode|in vs code|in explorer|this form|google form|google docs|google slides|google sheets|my clipboard|to clipboard|open the app|close the window|on the left half|on the right half|side by side|on screen)\b", RegexOptions.IgnoreCase)]
    private static partial Regex ActionKeywordRegex();

    [GeneratedRegex(@"\b(?:don'?t|do\s+not|never|please\s+don'?t|can'?t|bus|pit|non|full)\s+stop\b|\bdon'?t\s+(?:cancel|quit|pause|abort|exit)\b", RegexOptions.IgnoreCase)]
    private static partial Regex NegatedStopRegex();

    [GeneratedRegex(@"^(?:(?:so|okay|ok|hey|alright|bro|man|dude|please|just|i\s+want\s+you\s+to|i\s+need\s+you\s+to|can\s+you|could\s+you|would\s+you)[,.\s]+)*(?:stop|quit|exit|cancel|abort|pause|end|forget|scratch|never\s*mind|nevermind)(?:\s+(?:this|the|that|it|my|yourself|completely|playing|doing|working|clicking|typing|moving|running|game|app|task|everything|action|bot|agent|right|here|now|please|for\s+now|talking)){0,6}$", RegexOptions.IgnoreCase)]
    private static partial Regex StopOnlyPhraseRegex();

    [GeneratedRegex(@"^(?:(?:so|okay|ok|hey|alright|bro|man|dude|please|just|actually|wait|hold\s+on)[,.\s]+)*(?:stop|quit|exit|cancel|abort|pause|end|forget|scratch|never\s*mind|nevermind)(?:\s+(?:this|the|that|it|playing|doing|running|game|app|task|everything|action|now|please)){0,5}(?:[,.;!\s]*(?:\band\s+then\b|\band\b|\bthen\b|\binstead\b|,)\s*|\s+(?=(?:open|launch|go\s+to|visit|navigate|start|switch\s+to|play|search|create|find)\b))(?<next>.{3,})$", RegexOptions.IgnoreCase)]
    private static partial Regex PreemptAndSwitchRegex();

    [GeneratedRegex(@"^(?:open|launch|go\s+to|visit|navigate\s+to|start\s+(?:up|a\s+new)|switch\s+to)\s+", RegexOptions.IgnoreCase)]
    private static partial Regex FreshSwitchRegex();

    [GeneratedRegex(@"^(?:open|launch|go\s+to|switch\s+to)\s+(?:the\s+)?(?:first|second|third|fourth|next|previous|other|left|right|top|bottom|menu|settings|dropdown|dialog|modal|popup|tab|link|button|result|option|item|page|that|this|it)\b", RegexOptions.IgnoreCase)]
    private static partial Regex InTaskObjectRegex();
}

/// <summary>
/// Incremental token-to-sentence splitter so TTS starts speaking sentence 1
/// while the LLM is still streaming sentence 2.
/// </summary>
internal sealed class SentenceChunker
{
    private readonly StringBuilder _buf = new();
    private bool _emittedAny;

    public List<string> Push(string token)
    {
        var ready = new List<string>();
        if (string.IsNullOrEmpty(token)) return ready;
        _buf.Append(token);

        while (TryExtract(out string sentence))
        {
            string cleaned = SpeechTextFormatter.CleanForSpeech(sentence);
            if (cleaned.Length >= 2)
            {
                ready.Add(cleaned);
                _emittedAny = true;
            }
        }
        return ready;
    }

    public string? Flush()
    {
        if (_buf.Length == 0) return null;
        string rem = _buf.ToString();
        _buf.Clear();
        string cleaned = SpeechTextFormatter.CleanForSpeech(rem);
        return cleaned.Length >= 2 ? cleaned : null;
    }

    private bool TryExtract(out string sentence)
    {
        sentence = "";
        int minLen = _emittedAny ? 24 : 14;
        string cur = _buf.ToString();
        for (int i = 0; i < cur.Length; i++)
        {
            char ch = cur[i];
            if (ch == '\n' && i >= 6)
            {
                sentence = cur[..(i + 1)];
                _buf.Remove(0, i + 1);
                return true;
            }
            if ((ch is '.' or '!' or '?') && i + 1 < cur.Length && char.IsWhiteSpace(cur[i + 1]))
            {
                if (ch == '.' && IsAbbreviationOrNumber(cur, i)) continue;
                if (i + 1 >= minLen)
                {
                    sentence = cur[..(i + 1)];
                    _buf.Remove(0, i + 1);
                    return true;
                }
            }
            if (cur.Length >= 135 && ch is ',' or ';' or ':' && i >= 65 && i + 1 < cur.Length && char.IsWhiteSpace(cur[i + 1]))
            {
                sentence = cur[..(i + 1)];
                _buf.Remove(0, i + 1);
                return true;
            }
        }
        return false;
    }

    private static bool IsAbbreviationOrNumber(string s, int dotIdx)
    {
        if (dotIdx > 0 && dotIdx + 1 < s.Length && char.IsDigit(s[dotIdx - 1]) && char.IsDigit(s[dotIdx + 1]))
            return true;
        int start = dotIdx;
        while (start > 0 && char.IsLetter(s[start - 1])) start--;
        string word = s[start..dotIdx].ToLowerInvariant();
        return word is "mr" or "mrs" or "ms" or "dr" or "prof" or "vs" or "etc" or "eg" or "ie" or "e.g" or "i.e" or "st";
    }
}

/// <summary>
/// Streaming 24 kHz 16-bit mono PCM output via Win32 waveOut.
/// Zero-gap chained chunks, instant &lt;10 ms stop on barge-in, and real-time output RMS metering.
/// </summary>
internal sealed class WaveOutPlayer : IDisposable
{
    public const int OutputSampleRate = 24000;
    private readonly object _lock = new();
    private nint _hWaveOut;
    private WaveOutProc? _callback;
    private readonly Queue<ActiveBuffer> _inFlight = new();
    private int _activeCount;
    private long _lastBurstStartTick;
    private volatile bool _disposed;
    private float _currentRms;

    public bool IsPlaying => Volatile.Read(ref _activeCount) > 0;
    public double CurrentOutputRms => _currentRms;
    public long LastBurstStartTick => Interlocked.Read(ref _lastBurstStartTick);
    public event Action<double>? OutputLevelChanged;

    private sealed class ActiveBuffer
    {
        public required byte[] Data;
        public GCHandle DataHandle;
        public GCHandle HdrHandle;
        public double Rms;
    }

    public WaveOutPlayer()
    {
        EnsureOpen();
    }

    private bool EnsureOpen()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_hWaveOut != 0) return true;
            _callback = OnWaveOut;
            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = OutputSampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = OutputSampleRate * 2,
                cbSize = 0,
            };
            int res = waveOutOpen(out _hWaveOut, uint.MaxValue /* WAVE_MAPPER */, ref fmt, _callback, 0, 0x00030000 /* CALLBACK_FUNCTION */);
            if (res != 0)
            {
                _hWaveOut = 0;
                return false;
            }
            return true;
        }
    }

    public void EnqueuePcm24k(byte[] pcm)
    {
        if (pcm.Length < 2 || _disposed) return;
        int evenLen = pcm.Length & ~1;
        double rms = ComputeRms(pcm, evenLen);

        lock (_lock)
        {
            if (_disposed || !EnsureOpen()) return;
            bool wasIdle = _activeCount == 0;
            byte[] copy = new byte[evenLen];
            Buffer.BlockCopy(pcm, 0, copy, 0, evenLen);

            var dataHandle = GCHandle.Alloc(copy, GCHandleType.Pinned);
            var hdr = new WAVEHDR
            {
                lpData = dataHandle.AddrOfPinnedObject(),
                dwBufferLength = (uint)evenLen,
            };
            var hdrHandle = GCHandle.Alloc(hdr, GCHandleType.Pinned);
            int prep = waveOutPrepareHeader(_hWaveOut, hdrHandle.AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
            if (prep != 0)
            {
                hdrHandle.Free();
                dataHandle.Free();
                return;
            }
            _inFlight.Enqueue(new ActiveBuffer { Data = copy, DataHandle = dataHandle, HdrHandle = hdrHandle, Rms = rms });
            Interlocked.Increment(ref _activeCount);
            if (wasIdle)
                Interlocked.Exchange(ref _lastBurstStartTick, Environment.TickCount64);
            _currentRms = (float)Math.Max(_currentRms * 0.4, rms);
            OutputLevelChanged?.Invoke(Math.Clamp(rms * 5.0, 0.08, 1.0));
            waveOutWrite(_hWaveOut, hdrHandle.AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
        }
    }

    public void EnqueueWav(byte[] wav)
    {
        if (wav.Length < 44 || _disposed) return;
        // Parse minimal RIFF fmt + data chunks cleanly
        int sampleRate = OutputSampleRate;
        int channels = 1;
        int bits = 16;
        int dataOffset = -1;
        int dataLen = 0;

        int pos = 12;
        while (pos + 8 <= wav.Length)
        {
            string id = Encoding.ASCII.GetString(wav, pos, 4);
            int chunkSize = BitConverter.ToInt32(wav, pos + 4);
            if (chunkSize < 0) break;
            int bodyPos = pos + 8;
            if (id == "fmt " && bodyPos + 16 <= wav.Length)
            {
                channels = BitConverter.ToInt16(wav, bodyPos + 2);
                sampleRate = BitConverter.ToInt32(wav, bodyPos + 4);
                bits = BitConverter.ToInt16(wav, bodyPos + 14);
            }
            else if (id == "data" && bodyPos <= wav.Length)
            {
                dataOffset = bodyPos;
                dataLen = Math.Min(chunkSize, wav.Length - bodyPos);
                break;
            }
            pos = bodyPos + chunkSize + (chunkSize & 1);
        }
        if (dataOffset < 0 || dataLen < 2 || bits != 16 || channels < 1 || sampleRate <= 0) return;

        int srcSamples = dataLen / (2 * channels);
        if (srcSamples == 0) return;

        byte[] mono;
        if (channels == 1 && sampleRate == OutputSampleRate)
        {
            mono = new byte[srcSamples * 2];
            Buffer.BlockCopy(wav, dataOffset, mono, 0, mono.Length);
        }
        else
        {
            int dstSamples = (int)Math.Round(srcSamples * (OutputSampleRate / (double)sampleRate));
            mono = new byte[dstSamples * 2];
            double step = (double)srcSamples / Math.Max(1, dstSamples);
            for (int i = 0; i < dstSamples; i++)
            {
                double srcIdx = i * step;
                int i0 = Math.Clamp((int)srcIdx, 0, srcSamples - 1);
                int i1 = Math.Clamp(i0 + 1, 0, srcSamples - 1);
                double frac = srcIdx - i0;
                short s0 = BitConverter.ToInt16(wav, dataOffset + i0 * 2 * channels);
                short s1 = BitConverter.ToInt16(wav, dataOffset + i1 * 2 * channels);
                short interp = (short)Math.Clamp(s0 + (s1 - s0) * frac, short.MinValue, short.MaxValue);
                BitConverter.GetBytes(interp).CopyTo(mono, i * 2);
            }
        }
        EnqueuePcm24k(mono);
    }

    public void PlayChime(bool connect)
    {
        // Soft, minimal 2-note chime (~125 ms total, zero disk files!)
        double f1 = connect ? 523.25 : 783.99; // C5 -> G5 or G5 -> C5
        double f2 = connect ? 783.99 : 523.25;
        int nNote = (int)(OutputSampleRate * 0.060);
        int gap = (int)(OutputSampleRate * 0.015);
        int total = nNote * 2 + gap;
        byte[] pcm = new byte[total * 2];
        WriteTone(pcm, 0, nNote, f1, 0.14);
        WriteTone(pcm, nNote + gap, nNote, f2, 0.12);
        EnqueuePcm24k(pcm);
    }

    private static void WriteTone(byte[] pcm, int startSample, int count, double freqHz, double amp)
    {
        for (int i = 0; i < count; i++)
        {
            double t = i / (double)OutputSampleRate;
            double env = Math.Sin(Math.PI * i / Math.Max(1, count - 1));
            double v = Math.Sin(2.0 * Math.PI * freqHz * t) * amp * env * short.MaxValue;
            short s = (short)Math.Clamp(v, short.MinValue, short.MaxValue);
            BitConverter.GetBytes(s).CopyTo(pcm, (startSample + i) * 2);
        }
    }

    public void StopImmediate()
    {
        lock (_lock)
        {
            if (_hWaveOut != 0)
            {
                try { waveOutReset(_hWaveOut); } catch { }
            }
            DrainCompletedLocked(forceAll: true);
            Volatile.Write(ref _activeCount, 0);
            _currentRms = 0;
        }
        OutputLevelChanged?.Invoke(0);
    }

    public async Task WaitUntilDrainedAsync(CancellationToken cancellation)
    {
        while (IsPlaying && !cancellation.IsCancellationRequested && !_disposed)
        {
            DrainCompleted();
            await Task.Delay(25, cancellation).ConfigureAwait(false);
        }
        DrainCompleted();
    }

    private void OnWaveOut(nint hwo, uint msg, nuint dwInstance, nint dwParam1, nint dwParam2)
    {
        if (msg != 0x03BD /* WOM_DONE */) return;
        Interlocked.Decrement(ref _activeCount);
        ThreadPool.QueueUserWorkItem(_ => DrainCompleted());
    }

    private void DrainCompleted()
    {
        double nextRms;
        lock (_lock)
        {
            DrainCompletedLocked(forceAll: false);
            nextRms = _inFlight.Count > 0 ? _inFlight.Peek().Rms : 0;
            _currentRms = (float)nextRms;
        }
        OutputLevelChanged?.Invoke(nextRms > 0 ? Math.Clamp(nextRms * 5.0, 0.08, 1.0) : 0);
    }

    private void DrainCompletedLocked(bool forceAll)
    {
        while (_inFlight.Count > 0)
        {
            ActiveBuffer ab = _inFlight.Peek();
            WAVEHDR hdr = Marshal.PtrToStructure<WAVEHDR>(ab.HdrHandle.AddrOfPinnedObject());
            bool done = (hdr.dwFlags & 1u /* WHDR_DONE */) != 0;
            if (!forceAll && !done) break;
            _inFlight.Dequeue();
            try
            {
                if (_hWaveOut != 0)
                    waveOutUnprepareHeader(_hWaveOut, ab.HdrHandle.AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
            }
            catch { }
            if (ab.HdrHandle.IsAllocated) ab.HdrHandle.Free();
            if (ab.DataHandle.IsAllocated) ab.DataHandle.Free();
        }
    }

    private static double ComputeRms(byte[] buf, int len)
    {
        int n = len / 2;
        if (n == 0) return 0;
        double sum = 0;
        int stride = Math.Max(1, n / 400);
        int count = 0;
        for (int i = 0; i < n; i += stride)
        {
            double s = BitConverter.ToInt16(buf, i * 2) / 32768.0;
            sum += s * s;
            count++;
        }
        return count > 0 ? Math.Sqrt(sum / count) : 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        lock (_lock)
        {
            if (_hWaveOut != 0)
            {
                try { waveOutReset(_hWaveOut); } catch { }
                DrainCompletedLocked(forceAll: true);
                try { waveOutClose(_hWaveOut); } catch { }
                _hWaveOut = 0;
            }
        }
    }

    private delegate void WaveOutProc(nint hwo, uint msg, nuint dwInstance, nint dwParam1, nint dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public nuint dwUser;
        public uint dwFlags, dwLoops;
        public nint lpNext, reserved;
    }

    [DllImport("winmm.dll")] private static extern int waveOutOpen(out nint phwo, uint uDeviceID, ref WAVEFORMATEX pwfx, WaveOutProc dwCallback, nuint dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveOutPrepareHeader(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutUnprepareHeader(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutWrite(nint hwo, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveOutReset(nint hwo);
    [DllImport("winmm.dll")] private static extern int waveOutClose(nint hwo);
}

/// <summary>
/// Persistent streaming neural TTS worker (edge_tts + PyAV MP3-&gt;24kHz PCM in RAM, zero disk writes).
/// Automatically falls back to local Windows OneCore SpeechSynthesizer when offline or voice=="offline".
/// </summary>
internal sealed class StreamingNeuralTts : IDisposable
{
    private readonly WaveOutPlayer _player;
    private readonly SemaphoreSlim _workerGate = new(1);
    private Process? _worker;
    private SafeFileHandle? _job;
    private static string? _pythonExe;
    private static bool _pythonProbed;
    private bool _workerUnavailable;
    private int _activeStreamSeq;
    private bool _disposed;

    private static readonly (string Id, string Label)[] NeuralVoices =
    [
        ("en-US-AriaNeural", "Aria — Natural US (Neural)"),
        ("en-US-GuyNeural", "Guy — Warm US (Neural)"),
        ("en-US-JennyNeural", "Jenny — Friendly US (Neural)"),
        ("en-GB-LibbyNeural", "Libby — Crisp UK (Neural)"),
        ("en-IN-NeerjaNeural", "Neerja — Natural IN (Neural)"),
    ];

    /// <summary>Lists the voices this PC can play. Neural voices need Python with edge-tts and av.</summary>
    public static (string Id, string Label)[] AvailableVoices() =>
    [
        .. FindPython() is null ? [] : NeuralVoices,
        ("offline", "Windows default voice (offline)"),
        .. Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.Select(voice =>
            ("offline:" + voice.DisplayName, $"{voice.DisplayName.Replace("Microsoft ", "")} · {voice.Language} (offline)")),
    ];

    public StreamingNeuralTts(WaveOutPlayer player)
    {
        _player = player;
    }

    public void Prewarm()
    {
        _ = Task.Run(() =>
        {
            if (_disposed) return;
            try
            {
                if (FindPython() is { } py)
                {
                    if (_workerGate.Wait(0))
                    {
                        try { EnsureWorker(py); }
                        finally { _workerGate.Release(); }
                    }
                }
            }
            catch { }
        });
    }

    public void CancelCurrent()
    {
        Interlocked.Increment(ref _activeStreamSeq);
        _player.StopImmediate();
    }

    public async Task SpeakSentenceAsync(string text, string voice, CancellationToken cancellation)
    {
        if (string.IsNullOrWhiteSpace(text) || _disposed || cancellation.IsCancellationRequested) return;
        int mySeq = Volatile.Read(ref _activeStreamSeq);
        string chosen = string.IsNullOrWhiteSpace(voice) ? "en-US-AriaNeural" : voice.Trim();

        if (!chosen.StartsWith("offline", StringComparison.OrdinalIgnoreCase) && !_workerUnavailable && FindPython() is { } py)
        {
            bool ok = await TryStreamEdgeTtsAsync(py, text.Trim(), chosen, mySeq, cancellation).ConfigureAwait(false);
            if (ok || cancellation.IsCancellationRequested || Volatile.Read(ref _activeStreamSeq) != mySeq)
                return;
        }

        await SpeakOfflineWinRtAsync(text.Trim(), chosen, mySeq, cancellation).ConfigureAwait(false);
    }

    private async Task<bool> TryStreamEdgeTtsAsync(string pythonExe, string text, string voice, int mySeq, CancellationToken ct)
    {
        await _workerGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_disposed || ct.IsCancellationRequested || Volatile.Read(ref _activeStreamSeq) != mySeq) return true;
            if (!EnsureWorker(pythonExe) || _worker is not { HasExited: false } proc) return false;

            string reqJson = JsonSerializer.Serialize(new { text, voice }) + "\n";
            byte[] reqBytes = Encoding.UTF8.GetBytes(reqJson);
            await proc.StandardInput.BaseStream.WriteAsync(reqBytes, ct).ConfigureAwait(false);
            await proc.StandardInput.BaseStream.FlushAsync(ct).ConfigureAwait(false);

            Stream stdout = proc.StandardOutput.BaseStream;
            byte[] hdr = new byte[8];
            bool receivedAny = false;
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(stdout, hdr, 8, ct).ConfigureAwait(false))
                {
                    StopWorker();
                    return receivedAny;
                }
                int tag = BitConverter.ToInt32(hdr, 0);
                int len = BitConverter.ToInt32(hdr, 4);
                if (len < 0 || len > 4 * 1024 * 1024)
                {
                    StopWorker();
                    return receivedAny;
                }
                byte[] payload = len > 0 ? new byte[len] : [];
                if (len > 0 && !await ReadExactAsync(stdout, payload, len, ct).ConfigureAwait(false))
                {
                    StopWorker();
                    return receivedAny;
                }

                if (tag == 1) // PCM 24kHz s16le mono
                {
                    receivedAny = true;
                    // Drain stale frames without playing if barge-in canceled this turn.
                    if (!ct.IsCancellationRequested && Volatile.Read(ref _activeStreamSeq) == mySeq)
                        _player.EnqueuePcm24k(payload);
                }
                else if (tag == 2) // DONE
                {
                    return receivedAny;
                }
                else if (tag == 3) // ERROR
                {
                    return receivedAny;
                }
            }
            return receivedAny;
        }
        catch (OperationCanceledException) { return true; }
        catch
        {
            StopWorker();
            return false;
        }
        finally
        {
            _workerGate.Release();
        }
    }

    private async Task SpeakOfflineWinRtAsync(string text, string chosen, int mySeq, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || Volatile.Read(ref _activeStreamSeq) != mySeq || _disposed) return;
        try
        {
            using var synth = new Windows.Media.SpeechSynthesis.SpeechSynthesizer();
            if (Windows.Media.SpeechSynthesis.SpeechSynthesizer.AllVoices.FirstOrDefault(voice => chosen == "offline:" + voice.DisplayName) is { } picked)
                synth.Voice = picked;
            using var stream = await synth.SynthesizeTextToStreamAsync(text).AsTask(ct).ConfigureAwait(false);
            uint len = (uint)Math.Min(stream.Size, 8 * 1024 * 1024);
            if (len < 44) return;
            byte[] wav = new byte[len];
            using (var reader = new Windows.Storage.Streams.DataReader(stream.GetInputStreamAt(0)))
            {
                await reader.LoadAsync(len).AsTask(ct).ConfigureAwait(false);
                reader.ReadBytes(wav);
            }
            if (!ct.IsCancellationRequested && Volatile.Read(ref _activeStreamSeq) == mySeq && !_disposed)
                _player.EnqueueWav(wav);
        }
        catch { }
    }

    private static async Task<bool> ReadExactAsync(Stream s, byte[] buf, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await s.ReadAsync(buf.AsMemory(read, count - read), ct).ConfigureAwait(false);
            if (n == 0) return false;
            read += n;
        }
        return true;
    }

    private bool EnsureWorker(string pythonExe)
    {
        if (_worker is { HasExited: false }) return true;
        StopWorker();

        // Persistent streaming edge_tts + PyAV MP3->24kHz s16le mono PCM worker.
        const string script = """
            import sys, os, json, struct, asyncio
            import edge_tts, av

            os.environ["CUDA_VISIBLE_DEVICES"] = "-1"
            out = sys.stdout.buffer

            def emit(tag, payload=b""):
                out.write(struct.pack("<ii", tag, len(payload)))
                if payload:
                    out.write(payload)
                out.flush()

            async def speak_one(text, voice):
                codec = av.CodecContext.create("mp3", "r")
                resampler = av.AudioResampler(format="s16", layout="mono", rate=24000)
                comm = edge_tts.Communicate(text, voice)
                pcm_buf = bytearray()
                async for ch in comm.stream():
                    if ch["type"] != "audio":
                        continue
                    for pkt in codec.parse(ch["data"]):
                        for fr in codec.decode(pkt):
                            for rfr in resampler.resample(fr):
                                pcm_buf.extend(rfr.to_ndarray().tobytes())
                    if len(pcm_buf) >= 9600:
                        emit(1, bytes(pcm_buf))
                        pcm_buf.clear()
                for pkt in codec.parse(None):
                    for fr in codec.decode(pkt):
                        for rfr in resampler.resample(fr):
                            pcm_buf.extend(rfr.to_ndarray().tobytes())
                if pcm_buf:
                    emit(1, bytes(pcm_buf))

            async def main():
                emit(2) # ready
                loop = asyncio.get_running_loop()
                while True:
                    line = await loop.run_in_executor(None, sys.stdin.readline)
                    if not line:
                        break
                    try:
                        req = json.loads(line)
                        await speak_one(req.get("text", ""), req.get("voice", "en-US-AriaNeural"))
                        emit(2)
                    except Exception as e:
                        emit(3, str(e)[:120].encode("utf-8", "ignore"))

            asyncio.run(main())
            """;

        try
        {
            var psi = new ProcessStartInfo(pythonExe)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            psi.ArgumentList.Add("-u");
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(script);
            psi.Environment["CUDA_VISIBLE_DEVICES"] = "-1";

            var proc = new Process { StartInfo = psi };
            proc.Start();
            _job = EngineProcess.SetLifetime(proc);
            proc.BeginErrorReadLine();

            byte[] hdr = new byte[8];
            Task<bool> readyTask = ReadExactAsync(proc.StandardOutput.BaseStream, hdr, 8, CancellationToken.None);
            Task done = Task.WhenAny(readyTask, Task.Delay(8000)).GetAwaiter().GetResult();
            if (!ReferenceEquals(done, readyTask) || !readyTask.GetAwaiter().GetResult() || BitConverter.ToInt32(hdr, 0) != 2)
            {
                try { if (!proc.HasExited) proc.Kill(true); } catch { }
                proc.Dispose();
                _workerUnavailable = true;
                return false;
            }
            _worker = proc;
            _workerUnavailable = false;
            return true;
        }
        catch
        {
            _workerUnavailable = true;
            return false;
        }
    }

    private static string? FindPython()
    {
        if (_pythonProbed) return _pythonExe;
        _pythonProbed = true;
        string[] candidates =
        [
            "python",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python314", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python313", "python.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Python", "Python312", "python.exe"),
        ];
        const string probeArgs = "-c \"import importlib.util, sys; sys.exit(0 if importlib.util.find_spec('edge_tts') and importlib.util.find_spec('av') else 1)\"";
        foreach (string exe in candidates)
        {
            if (exe != "python" && !File.Exists(exe)) continue;
            try
            {
                using var p = Process.Start(new ProcessStartInfo(exe, probeArgs)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true,
                    RedirectStandardOutput = true,
                });
                if (p is not null && p.WaitForExit(4000) && p.ExitCode == 0)
                {
                    _pythonExe = exe;
                    return exe;
                }
            }
            catch { }
        }
        return null;
    }

    private void StopWorker()
    {
        _job?.Dispose();
        _job = null;
        if (_worker is { } p)
        {
            try { if (!p.HasExited) p.Kill(true); } catch { }
            p.Dispose();
            _worker = null;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        CancelCurrent();
        StopWorker();
        _workerGate.Dispose();
    }
}

/// <summary>
/// Full-duplex continuous 16 kHz mono PCM microphone stream with 600 ms pre-roll ring,
/// adaptive noise-floor VAD, fast turn-end detection, and echo-safe barge-in.
/// Never stops/reopens waveIn between turns — zero clipped first syllables!
/// </summary>
internal sealed class LiveCallAudioCapture : IDisposable
{
    private const int SampleRate = 16000;
    private const int ChunkBytes = 1920; // 60 ms chunks for crisp low-latency VAD
    private const int BufferCount = 6;
    private const int PreRollMaxBytes = SampleRate * 2 * 600 / 1000; // 600 ms pre-roll ring

    private readonly object _lock = new();
    private readonly Queue<byte[]> _preRoll = new(12);
    private int _preRollBytes;
    private readonly List<byte> _utterance = new(SampleRate * 2 * 10);
    private nint _waveIn;
    private GCHandle[] _dataHandles = [];
    private GCHandle[] _hdrHandles = [];
    private byte[][] _buffers = [];
    private WAVEHDR[] _headers = [];
    private WaveInProc? _callback;

    private volatile bool _running;
    private volatile bool _disposed;
    private volatile bool _inSpeech;
    private double _noiseFloor = 0.008;
    private double _humRunAvg;
    private int _humRunCount;
    private int _calibrationFrames;
    private double _peakRms;
    private long _speechStartTick;
    private long _lastVoiceTick;
    private long _lastInterimTick;
    private long _lastAgentSpeakingTick;
    private int _bargeInHits;
    private int _onsetHits;
    private const long EchoDecayHangoverMs = 320;

    public bool IsMuted { get; set; }
    public bool BargeInEnabled { get; set; } = true;
    public Func<bool>? IsAgentSpeaking { get; set; }
    public Func<double>? GetAgentOutputRms { get; set; }
    public Func<long>? GetLastBurstStartTick { get; set; }
    public Func<int>? GetDynamicEndSilenceMs { get; set; }
    public string? PreferredDeviceName { get; set; }

    public event Action<double>? AudioLevelChanged;
    public event Action? SpeechStarted;
    public event Action? BargeInDetected;
    public event Action<byte[]>? InterimAudioReady;
    public event Action<byte[], double>? UtteranceCompleted;

    public bool Start(out string? error)
    {
        error = null;
        lock (_lock)
        {
            if (_running) return true;
            _preRoll.Clear();
            _preRollBytes = 0;
            _utterance.Clear();
            _inSpeech = false;
            _noiseFloor = 0.008;
            _humRunAvg = 0;
            _humRunCount = 0;
            _calibrationFrames = 0;
            _lastAgentSpeakingTick = 0;
            _bargeInHits = 0;
            _onsetHits = 0;

            _callback = OnWaveIn;
            var format = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = 1,
                nSamplesPerSec = SampleRate,
                wBitsPerSample = 16,
                nBlockAlign = 2,
                nAvgBytesPerSec = SampleRate * 2,
                cbSize = 0,
            };

            uint devId = ResolveDeviceId(PreferredDeviceName);
            int mm = waveInOpen(out _waveIn, devId, ref format, _callback, 0, 0x00030000);
            if (mm != 0 && devId != uint.MaxValue)
                mm = waveInOpen(out _waveIn, uint.MaxValue, ref format, _callback, 0, 0x00030000);
            if (mm != 0 || _waveIn == 0)
            {
                _waveIn = 0;
                error = LocalVoiceEngine.MicrophoneError(mm);
                return false;
            }

            _buffers = new byte[BufferCount][];
            _headers = new WAVEHDR[BufferCount];
            _dataHandles = new GCHandle[BufferCount];
            _hdrHandles = new GCHandle[BufferCount];
            for (int i = 0; i < BufferCount; i++)
            {
                _buffers[i] = new byte[ChunkBytes];
                _dataHandles[i] = GCHandle.Alloc(_buffers[i], GCHandleType.Pinned);
                _headers[i] = new WAVEHDR
                {
                    lpData = _dataHandles[i].AddrOfPinnedObject(),
                    dwBufferLength = (uint)ChunkBytes,
                    dwUser = (nuint)i,
                };
                _hdrHandles[i] = GCHandle.Alloc(_headers[i], GCHandleType.Pinned);
                waveInPrepareHeader(_waveIn, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                waveInAddBuffer(_waveIn, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
            }

            _running = true;
            waveInStart(_waveIn);
            return true;
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (!_running) return;
            _running = false;
            _inSpeech = false;
            try
            {
                if (_waveIn != 0)
                {
                    waveInStop(_waveIn);
                    waveInReset(_waveIn);
                    for (int i = 0; i < _hdrHandles.Length; i++)
                    {
                        if (_hdrHandles[i].IsAllocated)
                        {
                            waveInUnprepareHeader(_waveIn, _hdrHandles[i].AddrOfPinnedObject(), (uint)Marshal.SizeOf<WAVEHDR>());
                            _hdrHandles[i].Free();
                        }
                        if (_dataHandles[i].IsAllocated) _dataHandles[i].Free();
                    }
                    waveInClose(_waveIn);
                    _waveIn = 0;
                }
            }
            catch { _waveIn = 0; }
            _preRoll.Clear();
            _preRollBytes = 0;
            _utterance.Clear();
        }
    }

    private void OnWaveIn(nint hwi, uint msg, nuint dwInstance, nint dwParam1, nint dwParam2)
    {
        if (msg != 0x03C0 /* WIM_DATA */ || !_running || dwParam1 == 0) return;
        WAVEHDR hdr = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
        int recorded = (int)hdr.dwBytesRecorded;
        int idx = (int)hdr.dwUser;

        if (recorded > 0 && idx >= 0 && idx < _buffers.Length && !IsMuted)
        {
            byte[] frame = new byte[recorded];
            Buffer.BlockCopy(_buffers[idx], 0, frame, 0, recorded);
            ProcessFrame(frame);
        }
        else if (IsMuted)
        {
            AudioLevelChanged?.Invoke(0);
        }

        if (_running && _waveIn != 0)
        {
            hdr.dwBytesRecorded = 0;
            hdr.dwFlags &= ~1u;
            Marshal.StructureToPtr(hdr, dwParam1, false);
            waveInAddBuffer(_waveIn, dwParam1, (uint)Marshal.SizeOf<WAVEHDR>());
        }
    }

    private void ProcessFrame(byte[] frame) => ProcessFrameCore(frame, Environment.TickCount64, asyncDispatch: true);

    internal void ProcessFrameForTest(byte[] frame, long nowMs) => ProcessFrameCore(frame, nowMs, asyncDispatch: false);

    private void ProcessFrameCore(byte[] frame, long now, bool asyncDispatch)
    {
        double rms = ComputeRms(frame);
        bool agentSpeaking = IsAgentSpeaking?.Invoke() == true;
        if (agentSpeaking)
            _lastAgentSpeakingTick = now;
        bool inEchoHangover = !agentSpeaking && _lastAgentSpeakingTick > 0 && (now - _lastAgentSpeakingTick) < EchoDecayHangoverMs;

        // Calibrate quiet background noise floor during first 5 frames (~300 ms) — low clamp supports whispers!
        if (!agentSpeaking && !inEchoHangover && !_inSpeech)
        {
            if (_calibrationFrames < 5)
            {
                _noiseFloor = _calibrationFrames == 0 ? Math.Clamp(rms, 0.0005, 0.025) : (_noiseFloor * 0.6 + Math.Min(rms, 0.030) * 0.4);
                _calibrationFrames++;
            }
            else if (rms < _noiseFloor * 1.6)
            {
                _noiseFloor = Math.Clamp(_noiseFloor * 0.96 + rms * 0.04, 0.0005, 0.025);
            }
        }

        if (!agentSpeaking)
            AudioLevelChanged?.Invoke(Math.Clamp(rms * 14.0, 0, 1));

        // Always maintain 600 ms pre-roll ring so word 1 is never clipped
        _preRoll.Enqueue(frame);
        _preRollBytes += frame.Length;
        while (_preRollBytes > PreRollMaxBytes && _preRoll.Count > 1)
            _preRollBytes -= _preRoll.Dequeue().Length;

        if (!_inSpeech)
        {
            if (agentSpeaking)
            {
                if (!BargeInEnabled) { _bargeInHits = 0; return; }
                long sinceBurst = now - (GetLastBurstStartTick?.Invoke() ?? 0);
                if (sinceBurst < 260) { _bargeInHits = 0; return; }
                double ttsRms = GetAgentOutputRms?.Invoke() ?? 0;
                double bargeThreshold = Math.Max(0.068, Math.Max(_noiseFloor * 5.2, ttsRms * 0.62));
                if (rms > bargeThreshold)
                {
                    _bargeInHits++;
                    if (_bargeInHits >= 4) // ~240 ms sustained human voice over laptop speaker echo
                    {
                        _bargeInHits = 0;
                        BeginUtterance(now, rms, fireBargeIn: true, asyncDispatch);
                    }
                }
                else
                {
                    _bargeInHits = 0;
                }
                return;
            }
            if (inEchoHangover)
            {
                // Ignore tail reverberation from laptop speakers immediately after TTS ends.
                double postEchoFloor = Math.Max(0.032, _noiseFloor * 4.0);
                if (rms <= postEchoFloor) { _onsetHits = 0; return; }
            }

            // Sensitive soft-voice onset (catches quiet/slow speech while ignoring steady fan hum)
            double onsetThreshold = Math.Max(0.0060, _noiseFloor * 2.25);
            if (rms > onsetThreshold)
            {
                _onsetHits++;
                if (_onsetHits >= 2) // ~120 ms voice confirms real speech (rejects single keyboard tap!)
                {
                    _onsetHits = 0;
                    BeginUtterance(now, rms, fireBargeIn: false, asyncDispatch);
                }
            }
            else
            {
                _onsetHits = 0;
            }
            return;
        }

        // Currently capturing active utterance
        if (_utterance.Count < SampleRate * 2 * 24)
            _utterance.AddRange(frame);
        if (rms > _peakRms) _peakRms = rms;

        // Detect steady non-speech ambient hum (e.g. laptop fan ramping up mid-sentence, AC, mic preamp hiss)
        // so _noiseFloor adapts even while _inSpeech == true instead of locking the mic open for 28s!
        if (_peakRms >= 0.015 && rms < _peakRms * 0.25)
        {
            if (_humRunCount == 0 || rms < _humRunAvg * 0.72 || rms > _humRunAvg * 1.38)
            {
                _humRunAvg = rms;
                _humRunCount = 1;
            }
            else
            {
                _humRunAvg = _humRunAvg * 0.8 + rms * 0.2;
                _humRunCount++;
                if (_humRunCount >= 10) // ~600 ms steady flat hum
                    _noiseFloor = Math.Clamp(Math.Max(_noiseFloor, _humRunAvg * 0.95), 0.0005, 0.030);
            }
        }
        else
        {
            _humRunCount = 0;
        }

        // Peak-relative dynamic hold floor: preserves soft trailing consonants & slow speech while letting
        // ambient hum/fan noise cleanly register as silence so the turn ends promptly when the user stops!
        double noiseRef = Math.Max(0.0025, _noiseFloor);
        double dynamicPeakFloor = _peakRms >= 0.020 ? _peakRms * 0.14 : 0.0;
        double holdThreshold = Math.Clamp(Math.Max(noiseRef * 1.9, Math.Max(0.0055, dynamicPeakFloor)), 0.0055, 0.065);
        if (rms > holdThreshold)
            _lastVoiceTick = now;

        long spokenMs = _lastVoiceTick - _speechStartTick;
        long silenceMs = now - _lastVoiceTick;
        int defaultEnd = spokenMs < 900 ? 820 : 1100; // Generous pause tolerance for slow, deliberate speech!
        int endSilenceTarget = Math.Max(defaultEnd, GetDynamicEndSilenceMs?.Invoke() ?? 0);

        // Emit bounded real-time interim audio snapshots (<= 8s tail window, 500-750 ms cadence)
        // so Live Call never hogs Parakeet's CPU lock when the user finishes speaking!
        int interimCadenceMs = _utterance.Count >= SampleRate * 2 * 5 ? 750 : 500;
        if (InterimAudioReady is not null &&
            now - _speechStartTick >= 450 &&
            now - _lastInterimTick >= interimCadenceMs &&
            silenceMs < 220 &&
            _utterance.Count >= SampleRate * 3 / 4)
        {
            _lastInterimTick = now;
            const int maxInterimBytes = SampleRate * 2 * 8; // cap at last 8 seconds for fast CPU decode
            int take = Math.Min(_utterance.Count, maxInterimBytes);
            take &= ~1;
            int skip = _utterance.Count - take;
            byte[] slice = new byte[take];
            _utterance.CopyTo(skip, slice, 0, take);
            byte[] snap = NormalizePcmForQuietSpeech(slice);
            if (asyncDispatch)
                ThreadPool.QueueUserWorkItem(_ => InterimAudioReady?.Invoke(snap));
            else
                InterimAudioReady?.Invoke(snap);
        }

        if (silenceMs >= endSilenceTarget || now - _speechStartTick >= 22_000)
        {
            byte[] completed = NormalizePcmForQuietSpeech(_utterance.ToArray());
            double peak = _peakRms;
            _utterance.Clear();
            _inSpeech = false;
            _peakRms = 0;
            _humRunCount = 0;
            _humRunAvg = 0;
            if (completed.Length >= SampleRate / 3) // >= 0.17s catches whispered short commands cleanly
            {
                if (asyncDispatch)
                    ThreadPool.QueueUserWorkItem(_ => UtteranceCompleted?.Invoke(completed, peak));
                else
                    UtteranceCompleted?.Invoke(completed, peak);
            }
        }
    }

    /// <summary>
    /// Soft peak-normalizing AGC so whispered or distant laptop-mic speech arrives at Whisper/Parakeet loud and clear
    /// (up to 18x gain toward ~67% full-scale, skipping dead silence and already-loud speech).
    /// </summary>
    internal static byte[] NormalizePcmForQuietSpeech(byte[] pcm)
    {
        if (pcm.Length < 4) return pcm;
        int samples = pcm.Length / 2;
        int peak = 0;
        for (int i = 0; i < samples; i++)
        {
            short s = BitConverter.ToInt16(pcm, i * 2);
            int mag = s == short.MinValue ? 32767 : Math.Abs(s);
            if (mag > peak) peak = mag;
        }
        // Skip true dead silence (peak < 120) and already-loud speech (peak >= 19000)
        if (peak < 120 || peak >= 19000) return pcm;
        double gain = Math.Min(18.0, 22000.0 / peak);
        var boosted = new byte[pcm.Length];
        for (int i = 0; i < samples; i++)
        {
            short s = BitConverter.ToInt16(pcm, i * 2);
            int v = (int)Math.Round(s * gain);
            short outSample = (short)Math.Clamp(v, -32767, 32767);
            boosted[i * 2] = (byte)(outSample & 0xFF);
            boosted[i * 2 + 1] = (byte)((outSample >> 8) & 0xFF);
        }
        return boosted;
    }

    private void BeginUtterance(long now, double rms, bool fireBargeIn, bool asyncDispatch = true)
    {
        _utterance.Clear();
        foreach (byte[] pre in _preRoll) _utterance.AddRange(pre);
        _inSpeech = true;
        _peakRms = rms;
        _humRunCount = 0;
        _humRunAvg = 0;
        _speechStartTick = now;
        _lastVoiceTick = now;
        _lastInterimTick = now;
        if (fireBargeIn)
        {
            if (asyncDispatch) ThreadPool.QueueUserWorkItem(_ => BargeInDetected?.Invoke());
            else BargeInDetected?.Invoke();
        }
        else
        {
            if (asyncDispatch) ThreadPool.QueueUserWorkItem(_ => SpeechStarted?.Invoke());
            else SpeechStarted?.Invoke();
        }
    }

    private static uint ResolveDeviceId(string? preferred)
    {
        if (string.IsNullOrWhiteSpace(preferred)) return uint.MaxValue;
        string[] devs = LocalVoiceEngine.ListAudioInputDevices();
        for (uint i = 0; i < devs.Length; i++)
        {
            if (devs[i].Equals(preferred, StringComparison.OrdinalIgnoreCase) ||
                devs[i].Contains(preferred, StringComparison.OrdinalIgnoreCase))
                return i;
        }
        return uint.MaxValue;
    }

    private static double ComputeRms(byte[] buf)
    {
        int n = buf.Length / 2;
        if (n == 0) return 0;
        double sum = 0;
        for (int i = 0; i + 1 < buf.Length; i += 2)
        {
            double s = BitConverter.ToInt16(buf, i) / 32768.0;
            sum += s * s;
        }
        return Math.Sqrt(sum / n);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }

    private delegate void WaveInProc(nint hwi, uint msg, nuint dwInstance, nint dwParam1, nint dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag, nChannels;
        public uint nSamplesPerSec, nAvgBytesPerSec;
        public ushort nBlockAlign, wBitsPerSample, cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEHDR
    {
        public nint lpData;
        public uint dwBufferLength, dwBytesRecorded;
        public nuint dwUser;
        public uint dwFlags, dwLoops;
        public nint lpNext, reserved;
    }

    [DllImport("winmm.dll")] private static extern int waveInOpen(out nint phwi, uint uDeviceID, ref WAVEFORMATEX pwfx, WaveInProc dwCallback, nuint dwInstance, uint fdwOpen);
    [DllImport("winmm.dll")] private static extern int waveInPrepareHeader(nint hwi, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveInUnprepareHeader(nint hwi, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveInAddBuffer(nint hwi, nint pwh, uint cbwh);
    [DllImport("winmm.dll")] private static extern int waveInStart(nint hwi);
    [DllImport("winmm.dll")] private static extern int waveInStop(nint hwi);
    [DllImport("winmm.dll")] private static extern int waveInReset(nint hwi);
    [DllImport("winmm.dll")] private static extern int waveInClose(nint hwi);
}

/// <summary>
/// Full-duplex Skydive-style Live Voice Call coordinator:
/// Continuous mic + warm faster-whisper STT + streaming LLM sentence-chunking +
/// zero-gap neural/offline TTS + echo-safe barge-in + seamless Computer Use execution.
/// </summary>
internal sealed class LiveCallSession : IDisposable
{
    private const string VoiceSystemPrompt =
        "You are Nothing, a real-time live voice Computer Use agent running on the user's Windows laptop. " +
        "ALWAYS respond in English (matching the user's language; never switch to Vietnamese or other languages). " +
        "You have FULL desktop control (apps, Chrome/browser tabs, mouse, keyboard, games, webcam, files, screen). " +
        "CRITICAL: NEVER say you cannot control Chrome, cannot interact with the screen, or do not have computer use tools. " +
        "For what app or window is currently open RIGHT NOW, trust ONLY the LIVE ACTIVE WINDOW line below (never earlier conversation turns or background apps!). " +
        "Use the LIVE CALL MEMORY block (UI navigation discovered & recent actions) to accurately recall what opened when you or the user clicked something, and what buttons/features appeared. " +
        "Whenever the user wants ANY desktop/browser/game/camera/app action executed — even casually, with pronouns like 'it'/'this'/'that', or asking to play rock-paper-scissors, referee a camera game, restart, beat a score, open a site/app, click, type, search, label, or draw — " +
        "reply ONLY with this exact single token (no extra words): [[ACTION: concise imperative task resolving any pronouns from conversation history]]. " +
        "Example: if the user asked about Excalidraw and then says 'open it for me', reply ONLY: [[ACTION: Open Excalidraw in Chrome]]. " +
        "If the user is genuinely just chatting or asking a factual or recall question needing no screen action, answer crisply in 1 to 2 short plain-text sentences (shown as a compact Skydive on-screen label) with zero Markdown, asterisks, bullets, code, emojis, or URLs.";

    private readonly LocalVoiceEngine _voice;
    private readonly InferenceEngine _engine;
    private readonly UiaGroundingEngine _uia;
    private readonly AppMemoryStore? _memory;
    private readonly Func<string, (ModelSlot? Primary, ModelSlot? Vocaela)> _resolveModels;
    private readonly Func<bool> _getCpuOnly;
    private readonly Func<ComputerUseSettings> _getSettings;
    private readonly Func<nint> _resolveTargetHwnd;
    private readonly WaveOutPlayer _player = new();
    private readonly StreamingNeuralTts _tts;
    private readonly LiveCallAudioCapture _capture = new();
    private readonly SpeculativeStepRunner _speculative;
    private readonly List<(string Role, string Content)> _dialog = [];
    private readonly object _taskLock = new();
    private readonly object _speechLock = new();
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _activeTaskCts;
    private Task _activeTaskRun = Task.CompletedTask;
    private long _activeTaskSeq;
    private string? _activeTaskLabel;
    private string? _activeTaskDetail;
    private CancellationTokenSource? _speechCts;
    private long _speechSeq;
    private long _lastMeterEmitTick;
    private string? _earlyStopKey;
    private int _earlyStopHits;
    private string? _lastEarlyMutKey;
    private string? _lastEarlySpeedKey;
    private volatile string? _lastPartialTranscript;
    private string? _pendingIncompleteText;
    private long _pendingIncompleteTick;
    private volatile bool _isUserSpeaking;
    private int _pendingUtterances;
    internal bool AwaitingVoiceInput => _active && _getSettings().LiveCallBargeIn &&
        (_isUserSpeaking || Volatile.Read(ref _pendingUtterances) > 0);
    private volatile bool _isTtsSpeaking;
    private Timer? _clockTimer;
    private DateTimeOffset _startedUtc;
    private volatile bool _active;
    private volatile bool _disposed;
    private int _interimBusy;
    private int _utteranceSeq;
    private volatile LiveCallPhase _phase = LiveCallPhase.Idle;
    private string? _lastCaption;
    private string? _earlyStepBadge;
    private readonly Func<string, SpeculativeExecutionResult?, CancellationToken, Task<string>> _executeActionTurn;
    private readonly Action<LiveCallStateUpdate> _onState;
    private readonly Action<string, string>? _logToHistory;
    public Func<string, bool>? TrySteerActiveTask { get; set; }
    public Action? OnCancelActiveTask { get; set; }
    public Action? OnCallStarted { get; set; }
    public Action? OnCallStopped { get; set; }
    public Func<string, bool>? TryHandleVoiceApproval { get; set; }
    public Func<string, bool>? TryHandleRealtimeCommand { get; set; }
    public Func<string, bool>? TryMutateLabel { get; set; }
    public Func<string, string?, bool, string?>? UpsertLiveLabel { get; set; }
    public Func<string>? GetLiveMemoryContext { get; set; }
    public Func<IReadOnlyList<string>>? GetScreenVocabulary { get; set; }
    public Action<string, string>? RecordLiveUtterance { get; set; }
    public Func<string, CancellationToken, Task<(bool Handled, string? Summary)>>? TryRunInstantCommand { get; set; }
    public Action<MouseSpeed>? OnSpeedChangeRequested { get; set; }
    public Func<(bool Ok, string Summary)>? OnUndoRequested { get; set; }

    public bool IsActive => _active;
    public bool IsMuted => _capture.IsMuted;
    public bool IsTaskActive
    {
        get
        {
            lock (_taskLock)
                return _activeTaskCts is { IsCancellationRequested: false };
        }
    }

    public LiveCallSession(
        LocalVoiceEngine voice,
        InferenceEngine engine,
        UiaGroundingEngine uia,
        OsFastPath os,
        AppMemoryStore? memory,
        Func<string, (ModelSlot? Primary, ModelSlot? Vocaela)> resolveModels,
        Func<bool> getCpuOnly,
        Func<ComputerUseSettings> getSettings,
        Func<nint> resolveTargetHwnd,
        Func<string, SpeculativeExecutionResult?, CancellationToken, Task<string>> executeActionTurn,
        Action<LiveCallStateUpdate> onState,
        Action<string, string>? logToHistory = null)
    {
        _voice = voice;
        _engine = engine;
        _uia = uia;
        _memory = memory;
        _resolveModels = resolveModels;
        _getCpuOnly = getCpuOnly;
        _getSettings = getSettings;
        _resolveTargetHwnd = resolveTargetHwnd;
        _executeActionTurn = executeActionTurn;
        _onState = onState;
        _logToHistory = logToHistory;

        _speculative = new SpeculativeStepRunner(os, uia);
        _speculative.StepStarted += intent =>
        {
            if (!_active) return;
            _earlyStepBadge = $"Starting early: {intent.Label}…";
            EmitCurrentState(_earlyStepBadge, 0.35);
        };
        _speculative.StepCompleted += res =>
        {
            if (!_active || !res.Succeeded) return;
            _earlyStepBadge = $"Ready early: {res.Intent.DisplayTarget}";
            EmitCurrentState(_earlyStepBadge, 0.25);
        };

        _tts = new StreamingNeuralTts(_player);
        _capture.IsAgentSpeaking = () => _isTtsSpeaking;
        _capture.GetAgentOutputRms = () => _isTtsSpeaking ? _player.CurrentOutputRms : 0;
        _capture.GetLastBurstStartTick = () => _isTtsSpeaking ? _player.LastBurstStartTick : 0;
        _capture.GetDynamicEndSilenceMs = () => SpeechTextFormatter.LooksIncompleteUtterance(_lastPartialTranscript) ? 1450 : 0;
        _capture.AudioLevelChanged += level =>
        {
            if (!_active) return;
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastMeterEmitTick) < 50) return;
            Interlocked.Exchange(ref _lastMeterEmitTick, now);
            EmitCurrentState(_lastCaption, level);
        };
        _player.OutputLevelChanged += level =>
        {
            // Ignore non-speech audio such as connect/disconnect chimes so the call never flips to "Speaking".
            if (!_active || !_isTtsSpeaking) return;
            long now = Environment.TickCount64;
            if (now - Interlocked.Read(ref _lastMeterEmitTick) < 50) return;
            Interlocked.Exchange(ref _lastMeterEmitTick, now);
            if (!IsTaskActive && _getSettings().EnableVoiceReply)
                Emit(LiveCallPhase.Speaking, "Speaking", _lastCaption, level);
            else
                EmitCurrentState(_lastCaption, level);
        };
        _capture.SpeechStarted += () =>
        {
            _isUserSpeaking = true;
            Interlocked.Increment(ref _utteranceSeq);
            _earlyStepBadge = null;
            _earlyStopKey = null;
            _earlyStopHits = 0;
            _lastEarlyMutKey = null;
            _lastEarlySpeedKey = null;
            _lastPartialTranscript = null;
            _speculative.ResetUtterance();
            if (_active)
                EmitCurrentState(_lastCaption, 0.35);
        };
        _capture.BargeInDetected += () =>
        {
            if (!_active) return;
            _isUserSpeaking = true;
            Interlocked.Increment(ref _utteranceSeq);
            _earlyStepBadge = null;
            _earlyStopKey = null;
            _earlyStopHits = 0;
            _speculative.ResetUtterance();
            // Barge-in cuts ONLY TTS voice immediately — never aborts a running desktop task until STT classifies!
            CancelSpeechOnly();
            EmitCurrentState(_lastCaption, 0.5);
        };
        _capture.InterimAudioReady += pcm => _ = HandleInterimAudioAsync(pcm);
        _capture.UtteranceCompleted += async (pcm, peakRms) =>
        {
            Interlocked.Increment(ref _pendingUtterances);
            try { await HandleUtteranceAsync(pcm, peakRms).ConfigureAwait(false); }
            catch (OperationCanceledException) { }
            catch (Exception) { EmitCurrentState("Could not process voice input.", 0); }
            finally { Interlocked.Decrement(ref _pendingUtterances); }
        };
    }

    public void ReportTaskProgress(string title, string? detail)
    {
        if (!_active || !IsTaskActive) return;
        _activeTaskLabel = title;
        _activeTaskDetail = detail;
        Emit(LiveCallPhase.Acting, _capture.IsMuted ? "Muted" : title,
            _isUserSpeaking && !string.IsNullOrWhiteSpace(_lastCaption) ? _lastCaption : detail, 0.25);
    }

    private void EmitCurrentState(string? caption, double level)
    {
        if (!_active) return;
        if (_capture.IsMuted)
        {
            Emit(IsTaskActive ? LiveCallPhase.Acting : LiveCallPhase.Listening, "Muted", caption ?? _activeTaskDetail, 0);
            return;
        }
        if (IsTaskActive)
        {
            string label = _activeTaskLabel ?? "Live";
            string? cap = caption ?? _activeTaskDetail;
            Emit(LiveCallPhase.Acting, label, cap, level);
            return;
        }
        if (_isTtsSpeaking && _getSettings().EnableVoiceReply)
        {
            Emit(LiveCallPhase.Speaking, "Speaking", caption, level);
            return;
        }
        Emit(LiveCallPhase.Listening, "Live", caption, level);
    }

    private async Task HandleInterimAudioAsync(byte[] pcm)
    {
        if (!_active || _disposed || _capture.IsMuted) return;
        if (Interlocked.CompareExchange(ref _interimBusy, 1, 0) != 0) return;
        int myUtt = Volatile.Read(ref _utteranceSeq);
        try
        {
            ComputerUseSettings s = _getSettings();
            string? partial = await _voice.TryTranscribeInterimFastAsync(pcm, s.WhisperModel, CancellationToken.None).ConfigureAwait(false);
            if (!_active || _disposed || Volatile.Read(ref _utteranceSeq) != myUtt || string.IsNullOrWhiteSpace(partial))
                return;

            IReadOnlyList<string>? vocab = GetScreenVocabulary?.Invoke();
            if (vocab is { Count: > 0 })
                partial = ScreenVocabularyCorrector.CorrectTranscript(partial, vocab);
            _lastPartialTranscript = partial;

            // Instant mid-sentence label mutation ("make it red", "bigger", "top right", "pin it") — works while labeling OR acting!
            if (SpeechTextFormatter.IsSafeEarlyLabelMutation(partial))
            {
                string mutKey = partial.Trim().ToLowerInvariant();
                if (!string.Equals(_lastEarlyMutKey, mutKey, StringComparison.Ordinal) && TryMutateLabel?.Invoke(partial) == true)
                {
                    _lastEarlyMutKey = mutKey;
                    _lastCaption = $"Updated: {partial}";
                    EmitCurrentState(_lastCaption, 0.35);
                }
            }

            // Instant mid-sentence speed steering ("go faster", "slow down", "fastest")!
            if (SpeechTextFormatter.TryParseSpeedChange(partial, out MouseSpeed earlySp, out string earlySpLbl))
            {
                if (!string.Equals(_lastEarlySpeedKey, earlySpLbl, StringComparison.Ordinal))
                {
                    _lastEarlySpeedKey = earlySpLbl;
                    OnSpeedChangeRequested?.Invoke(earlySp);
                    _lastCaption = $"Speed: {earlySpLbl}";
                    EmitCurrentState(_lastCaption, 0.35);
                }
            }

            // Real-time mid-task preemption while the user is still speaking ("stop this game and open excalidraw")!
            if (IsTaskActive && SpeechTextFormatter.IsEarlyStopPartial(partial, out bool hasSwitch))
            {
                string stopSig = hasSwitch ? "switch" : "stop";
                if (string.Equals(_earlyStopKey, stopSig, StringComparison.Ordinal))
                    _earlyStopHits++;
                else
                {
                    _earlyStopKey = stopSig;
                    _earlyStopHits = 1;
                }
                if (hasSwitch || _earlyStopHits >= 2)
                {
                    CancelActiveTaskOnly();
                    CancelSpeechOnly();
                    _lastCaption = hasSwitch ? $"Switching… “{partial}”" : "Stopping…";
                    EmitCurrentState(_lastCaption, 0.4);
                }
            }

            // Update live Hex-style caption & check safe speculative first step while user is still speaking!
            if (!s.GuidedOnly && !ReflexRouter.IsGuideOnlyNoClickGoal(partial))
                _speculative.ObserveInterim(partial);
            if (s.ShowLiveText)
            {
                _lastCaption = _earlyStepBadge is not null
                    ? $"{_earlyStepBadge}  ·  “{partial}”"
                    : $"You: {partial}";
                EmitCurrentState(_lastCaption, 0.35);
            }
            else if (_earlyStepBadge is not null)
            {
                _lastCaption = _earlyStepBadge;
                EmitCurrentState(_lastCaption, 0.35);
            }
        }
        catch { }
        finally
        {
            Interlocked.Exchange(ref _interimBusy, 0);
        }
    }

    public void Start()
    {
        if (_active || _disposed) return;
        ComputerUseSettings s = _getSettings();
        _capture.PreferredDeviceName = s.AudioDeviceName;
        _capture.BargeInEnabled = s.LiveCallBargeIn;
        _capture.IsMuted = false;
        _dialog.Clear();
        _lastCaption = null;
        _activeTaskLabel = null;
        _activeTaskDetail = null;
        _isUserSpeaking = false;
        _startedUtc = DateTimeOffset.UtcNow;
        _sessionCts?.Dispose();
        _sessionCts = new CancellationTokenSource();

        if (!_capture.Start(out string? err))
        {
            Emit(LiveCallPhase.Failed, "Mic unavailable", err, 0);
            return;
        }

        _active = true;
        SystemCursorManager.Pin("live-call");
        try { OnCallStarted?.Invoke(); } catch { }
        // Microphone is already live and buffering — stay in a single calm "Live" mode (never flip to Speaking on connect chime).
        Emit(LiveCallPhase.Listening, "Live", "Speak anytime — say \"end call\" to finish.", 0.12);
        _player.PlayChime(connect: true);

        _clockTimer?.Dispose();
        _clockTimer = new Timer(_ =>
        {
            if (_active)
                EmitCurrentState(_lastCaption, 0);
        }, null, 1000, 1000);

        // Pre-warm STT silently (and TTS ONLY when voice replies are explicitly enabled!)
        if (s.EnableVoiceReply)
            _tts.Prewarm();
        _ = Task.Run(async () =>
        {
            try
            {
                await _voice.PrewarmSttAsync(s.WhisperModel, CancellationToken.None).ConfigureAwait(false);
            }
            catch { }
        });
    }

    public void ToggleMute()
    {
        if (!_active) return;
        _capture.IsMuted = !_capture.IsMuted;
        EmitCurrentState(_lastCaption, _capture.IsMuted ? 0 : 0.15);
    }

    public void CancelSpeechOnly()
    {
        CancellationTokenSource? prev;
        lock (_speechLock)
        {
            Interlocked.Increment(ref _speechSeq);
            prev = _speechCts;
            _speechCts = null;
        }
        try { prev?.Cancel(); } catch { }
        try { prev?.Dispose(); } catch { }
        _tts.CancelCurrent();
    }

    public void CancelActiveTaskOnly()
    {
        CancellationTokenSource? prev;
        lock (_taskLock)
        {
            Interlocked.Increment(ref _activeTaskSeq);
            prev = _activeTaskCts;
            _activeTaskCts = null;
            _activeTaskLabel = null;
            _activeTaskDetail = null;
        }
        try { prev?.Cancel(); } catch { }
        try { OnCancelActiveTask?.Invoke(); } catch { }
    }

    public void InterruptCurrentTurn()
    {
        CancelActiveTaskOnly();
        CancelSpeechOnly();
    }

    public void Stop(bool playChime = true)
    {
        if (!_active) return;
        _active = false;
        _isUserSpeaking = false;
        SystemCursorManager.Unpin("live-call");
        try { OnCallStopped?.Invoke(); } catch { }
        _clockTimer?.Dispose();
        _clockTimer = null;
        try { _sessionCts?.Cancel(); } catch { }
        InterruptCurrentTurn();
        _speculative.ResetUtterance();
        _capture.Stop();
        try { _sessionCts?.Dispose(); } catch { }
        _sessionCts = null;
        if (playChime && !_disposed)
        {
            try { _player.PlayChime(connect: false); } catch { }
        }
        _phase = LiveCallPhase.Ended;
        Emit(LiveCallPhase.Ended, "Call ended", null, 0);
    }

    private async Task HandleUtteranceAsync(byte[] pcm, double peakRms)
    {
        if (!_active || _disposed) return;
        _isUserSpeaking = false;
        Interlocked.Increment(ref _utteranceSeq); // stops any in-flight interim caption from overwriting final!
        _earlyStopKey = null;
        _earlyStopHits = 0;

        CancellationToken callCt = _sessionCts?.Token ?? CancellationToken.None;
        ComputerUseSettings s = _getSettings();
        _capture.BargeInEnabled = s.LiveCallBargeIn;
        bool taskWasActive = IsTaskActive;

        // Capture any interim transcript BEFORE a subsequent SpeechStarted resets _lastPartialTranscript,
        // and show immediate visual feedback so the user knows Nothing detected the end of their prompt.
        string? fallbackPartial = _lastPartialTranscript;
        _lastPartialTranscript = null;

        // Transcribe EXACTLY ONCE (never clear pcm before routing — fixing the silent drop / stuck Listening bug!)
        string transcript = "";
        try
        {
            if (!taskWasActive && s.ShowLiveText)
            {
                string pendingCap = !string.IsNullOrWhiteSpace(fallbackPartial) ? $"Sending: {fallbackPartial}" : (_lastCaption ?? "Sending…");
                EmitCurrentState(pendingCap, 0.18);
            }
            transcript = await _voice.TranscribePcmFastAsync(pcm, s.WhisperModel, callCt).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch
        {
            // Fall through to fallbackPartial below instead of dropping the user's prompt silently!
        }
        finally
        {
            Array.Clear(pcm, 0, pcm.Length);
        }

        if (!_active || callCt.IsCancellationRequested) return;
        if (string.IsNullOrWhiteSpace(transcript) && !string.IsNullOrWhiteSpace(fallbackPartial) && fallbackPartial.Trim().Length >= 3)
            transcript = fallbackPartial.Trim();
        if (!string.IsNullOrWhiteSpace(transcript))
        {
            IReadOnlyList<string>? vocab = GetScreenVocabulary?.Invoke();
            if (vocab is { Count: > 0 })
                transcript = ScreenVocabularyCorrector.CorrectTranscript(transcript, vocab);
        }

        if (string.IsNullOrWhiteSpace(transcript) ||
            LocalVoiceEngine.IsLikelyHallucination(transcript, peakRms) ||
            SpeechTextFormatter.ShouldIgnoreNonEnglishOrGibberish(transcript))
        {
            if (!IsTaskActive)
                EmitCurrentState(_lastCaption, 0);
            return;
        }

        // Smart utterance coalescing: if user paused briefly after an unfinished clause
        // (e.g. "add a label under the video" ... "that says this is a video related to communication"),
        // combine BOTH halves seamlessly and cancel the half-baked prior response immediately!
        long uttNow = Environment.TickCount64;
        if (!string.IsNullOrWhiteSpace(_pendingIncompleteText) &&
            uttNow - _pendingIncompleteTick <= 3600 &&
            (SpeechTextFormatter.IsContinuationFragment(transcript) || SpeechTextFormatter.LooksIncompleteUtterance(_pendingIncompleteText)))
        {
            transcript = $"{_pendingIncompleteText.TrimEnd('.', ',', ' ')} {transcript.Trim()}";
            CancelActiveTaskOnly();
            CancelSpeechOnly();
        }
        if (SpeechTextFormatter.LooksIncompleteUtterance(transcript))
        {
            _pendingIncompleteText = transcript;
            _pendingIncompleteTick = uttNow;
        }
        else
        {
            _pendingIncompleteText = null;
            _pendingIncompleteTick = 0;
        }

        // 1. Voice approval while paused on a risky action ("yes, send it" / "no, cancel")
        if (TryHandleVoiceApproval?.Invoke(transcript) == true)
        {
            _lastCaption = transcript;
            EmitCurrentState(transcript, 0);
            return;
        }

        // 1b. Active real-time camera/game commands ("rock", "paper", "scissors", "next round", "reset score", "stop game")
        if (TryHandleRealtimeCommand?.Invoke(transcript) == true)
        {
            _lastCaption = transcript;
            RecordLiveUtterance?.Invoke("user", transcript);
            EmitCurrentState(transcript, 0.25);
            return;
        }

        // 2. End call immediately from ANY state (even mid-task!)
        if (SpeechTextFormatter.IsEndCallCommand(transcript))
        {
            CancelActiveTaskOnly();
            _speculative.ResetUtterance();
            await SpeakQuickOnSpeechLaneAsync("Okay, talk soon.", s.LiveCallVoice ?? "en-US-AriaNeural", callCt).ConfigureAwait(false);
            Stop(playChime: true);
            return;
        }

        // 3. Speed change runs instantly without canceling the active task!
        if (SpeechTextFormatter.TryParseSpeedChange(transcript, out MouseSpeed sp, out string spLbl))
        {
            OnSpeedChangeRequested?.Invoke(sp);
            string ack = $"Switched to {spLbl}.";
            _lastCaption = ack;
            if (IsTaskActive)
                EmitCurrentState(ack, 0.3);
            else
                await SpeakQuickOnSpeechLaneAsync(ack, s.LiveCallVoice ?? "en-US-AriaNeural", callCt).ConfigureAwait(false);
            return;
        }

        // 4. Hard stop OR Preempt-and-Switch ("stop this game and open excalidraw"!)
        if (SpeechTextFormatter.TryParsePreemptAndSwitch(transcript, out bool isStopOnly, out string? nextTask))
        {
            CancelActiveTaskOnly();
            CancelSpeechOnly();
            if (isStopOnly || string.IsNullOrWhiteSpace(nextTask))
            {
                _speculative.ResetUtterance();
                if (!taskWasActive)
                {
                    await SpeakQuickOnSpeechLaneAsync("Okay, stopping.", s.LiveCallVoice ?? "en-US-AriaNeural", callCt).ConfigureAwait(false);
                    Stop(playChime: true);
                    return;
                }
                _lastCaption = "Stopped task.";
                _phase = LiveCallPhase.Listening;
                Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", "Stopped task.", 0);
                return;
            }
            _memory?.TryLearnFromMessage(nextTask, source: "computer-use");
            SpeculativeExecutionResult? swSpec = await _speculative.ConsumeForFinalAsync(transcript, callCt).ConfigureAwait(false);
            _earlyStepBadge = null;
            _lastCaption = $"Switching: {nextTask}";
            StartActionTask(nextTask, swSpec, s, callCt);
            return;
        }

        // 5. While a task is actively running, keep it alive for ambient remarks, live steering, label edits,
        //    and concurrent on-screen answer labels; preempt immediately for fresh top-level task switches!
        if (IsTaskActive)
        {
            if (SpeechTextFormatter.IsAmbientReaction(transcript))
                return;
            if (SpeechTextFormatter.IsUndoCommand(transcript) && OnUndoRequested is { } activeUndo)
            {
                CancelActiveTaskOnly();
                var (ok, undoSum) = activeUndo();
                string ack = ok ? "Undid the last step." : SpeechTextFormatter.CleanForSpeech(undoSum);
                await SpeakQuickOnSpeechLaneAsync(ack, s.LiveCallVoice ?? "en-US-AriaNeural", callCt).ConfigureAwait(false);
                return;
            }
            if (!string.Equals(_lastEarlyMutKey, transcript.Trim().ToLowerInvariant(), StringComparison.Ordinal) &&
                TryMutateLabel?.Invoke(transcript) == true)
            {
                _lastCaption = $"Updated label: {transcript}";
                EmitCurrentState(_lastCaption, 0.25);
                return;
            }
            if (string.Equals(_lastEarlyMutKey, transcript.Trim().ToLowerInvariant(), StringComparison.Ordinal))
                return;
            // Instant 0-LLM local commands run right alongside live tasks (<25 ms): tabs, zoom, scroll, keys, type, cursor glide!
            if (TryRunInstantCommand is { } activeInstant)
            {
                var (iHandled, iSummary) = await activeInstant(transcript, callCt).ConfigureAwait(false);
                if (iHandled)
                {
                    if (!string.IsNullOrWhiteSpace(iSummary))
                    {
                        _lastCaption = iSummary;
                        UpsertLiveLabel?.Invoke(iSummary, null, false);
                    }
                    EmitCurrentState(_lastCaption, 0.25);
                    return;
                }
            }
            if (SpeechTextFormatter.IsMidTaskSteering(transcript) && TrySteerActiveTask?.Invoke(transcript) == true)
            {
                _lastCaption = $"Redirected: {transcript}";
                Emit(LiveCallPhase.Acting, "Redirecting", _lastCaption, 0.35);
                return;
            }
            if (SpeechTextFormatter.IsFreshTaskSwitch(transcript))
            {
                CancelActiveTaskOnly();
                CancelSpeechOnly();
                _memory?.TryLearnFromMessage(transcript, source: "computer-use");
                SpeculativeExecutionResult? fsSpec = await _speculative.ConsumeForFinalAsync(transcript, callCt).ConfigureAwait(false);
                _earlyStepBadge = null;
                _lastCaption = $"Switching: {transcript}";
                StartActionTask(transcript, fsSpec, s, callCt);
                return;
            }
            // Any other utterance/question spoken mid-task answers concurrently as a Skydive on-screen label
            // (and if the LLM emits [[ACTION: ...]], it preempts immediately and executes)!
            _lastCaption = $"You: {transcript}";
            StartConversationTurn(transcript, s, callCt);
            return;
        }

        _lastCaption = $"You: {transcript}";
        Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", _lastCaption, 0.25);

        // 6. Idle utility shortcuts
        if (SpeechTextFormatter.IsUndoCommand(transcript) && OnUndoRequested is { } undoFn)
        {
            var (ok, undoSummary) = undoFn();
            string ack = ok ? "Undid the last step." : SpeechTextFormatter.CleanForSpeech(undoSummary);
            await SpeakQuickOnSpeechLaneAsync(ack, s.LiveCallVoice ?? "en-US-AriaNeural", callCt).ConfigureAwait(false);
            return;
        }

        if (string.Equals(_lastEarlyMutKey, transcript.Trim().ToLowerInvariant(), StringComparison.Ordinal))
        {
            _phase = LiveCallPhase.Listening;
            Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", _lastCaption, 0);
            return;
        }
        if (TryMutateLabel?.Invoke(transcript) == true)
        {
            _lastCaption = $"Updated label: {transcript}";
            _phase = LiveCallPhase.Listening;
            Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", _lastCaption, 0);
            return;
        }

        // Tier 0 instant local commands (0 LLM tokens, <15–80 ms): tabs, zoom, scroll, keys, paragraphs, cursor move/click!
        if (TryRunInstantCommand is { } idleInstant)
        {
            var (iHandled, iSummary) = await idleInstant(transcript, callCt).ConfigureAwait(false);
            if (iHandled)
            {
                _lastCaption = iSummary ?? transcript;
                if (!string.IsNullOrWhiteSpace(iSummary))
                    UpsertLiveLabel?.Invoke(iSummary, null, false);
                _phase = LiveCallPhase.Listening;
                Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", _lastCaption, 0.12);
                return;
            }
        }

        if (transcript.Length <= 6 && SpeechTextFormatter.IsAmbientReaction(transcript))
        {
            _phase = LiveCallPhase.Listening;
            Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", null, 0);
            return;
        }

        _memory?.TryLearnFromMessage(transcript, source: "computer-use");
        RecordLiveUtterance?.Invoke("user", transcript);

        // Harvest any speculative first step that already started while the user was speaking!
        SpeculativeExecutionResult? specResult = await _speculative.ConsumeForFinalAsync(transcript, callCt).ConfigureAwait(false);
        _earlyStepBadge = null;

        if (SpeechTextFormatter.IsVoiceActionRequest(transcript) || specResult is { Succeeded: true })
            StartActionTask(transcript, specResult, s, callCt);
        else
            StartConversationTurn(transcript, s, callCt);
    }

    private void StartActionTask(string taskPrompt, SpeculativeExecutionResult? specResult, ComputerUseSettings s, CancellationToken callCt)
    {
        CancellationTokenSource myCts;
        long myTaskId;
        Task prevRun;
        string headline = SpeechTextFormatter.CompactTaskLabel(taskPrompt, specResult is { Succeeded: true } ? "Continuing" : "Working");
        lock (_taskLock)
        {
            _activeTaskCts?.Cancel();
            prevRun = _activeTaskRun;
            myTaskId = Interlocked.Increment(ref _activeTaskSeq);
            myCts = CancellationTokenSource.CreateLinkedTokenSource(callCt);
            _activeTaskCts = myCts;
            _activeTaskLabel = headline;
            _activeTaskDetail = taskPrompt;
            _phase = LiveCallPhase.Acting;
            Emit(LiveCallPhase.Acting, _capture.IsMuted ? "Muted" : headline, taskPrompt, 0.3);
            _activeTaskRun = Task.Run(() => RunActionTaskLaneAsync(myTaskId, headline, taskPrompt, specResult, s, prevRun, myCts, callCt));
        }
    }

    private async Task RunActionTaskLaneAsync(
        long myTaskId,
        string headline,
        string taskPrompt,
        SpeculativeExecutionResult? specResult,
        ComputerUseSettings s,
        Task prevRun,
        CancellationTokenSource myCts,
        CancellationToken callCt)
    {
        CancellationToken ct = myCts.Token;
        try
        {
            // Give a canceled previous task a brief window (<= 220 ms) to release ComputerUseAgent state cleanly
            // without ever stalling the user's new command or blocking the microphone/UI!
            if (!prevRun.IsCompleted)
            {
                try { await prevRun.WaitAsync(TimeSpan.FromMilliseconds(220), ct).ConfigureAwait(false); }
                catch { }
            }
            if (ct.IsCancellationRequested || Volatile.Read(ref _activeTaskSeq) != myTaskId || !_active)
                return;

            string summary = await _executeActionTurn(taskPrompt, specResult, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || Volatile.Read(ref _activeTaskSeq) != myTaskId || !_active)
                return;

            lock (_taskLock)
            {
                if (Volatile.Read(ref _activeTaskSeq) == myTaskId)
                {
                    _activeTaskCts = null;
                    _activeTaskLabel = null;
                    _activeTaskDetail = null;
                }
            }

            string spoken = SpeechTextFormatter.CleanForSpeech(summary);
            if (spoken.Length > 260) spoken = spoken[..255].TrimEnd() + ".";
            RecordDialogTurn(taskPrompt, summary);

            if (spoken.Length > 0 && !_isUserSpeaking && _active)
                await SpeakQuickOnSpeechLaneAsync(spoken, s.LiveCallVoice ?? "en-US-AriaNeural", callCt).ConfigureAwait(false);
            else if (_active && Volatile.Read(ref _activeTaskSeq) == myTaskId && !IsTaskActive)
            {
                _lastCaption = spoken.Length > 0 ? spoken : _lastCaption;
                _phase = LiveCallPhase.Listening;
                Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", _lastCaption, 0);
            }
        }
        catch (OperationCanceledException)
        {
            // Expected whenever preempted by a newer spoken command or explicit stop!
        }
        catch (Exception ex)
        {
            if (_active && Volatile.Read(ref _activeTaskSeq) == myTaskId)
            {
                _lastCaption = ex.Message;
                _phase = LiveCallPhase.Listening;
                Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", ex.Message, 0);
            }
        }
        finally
        {
            lock (_taskLock)
            {
                if (Volatile.Read(ref _activeTaskSeq) == myTaskId)
                {
                    _activeTaskCts = null;
                    _activeTaskLabel = null;
                    _activeTaskDetail = null;
                }
            }
            myCts.Dispose();
        }
    }

    private void StartConversationTurn(string transcript, ComputerUseSettings s, CancellationToken callCt)
    {
        CancellationTokenSource mySpeechCts;
        long mySpeechId;
        lock (_speechLock)
        {
            _speechCts?.Cancel();
            mySpeechId = Interlocked.Increment(ref _speechSeq);
            mySpeechCts = CancellationTokenSource.CreateLinkedTokenSource(callCt);
            _speechCts = mySpeechCts;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                await RunStreamingConversationTurnAsync(transcript, s, mySpeechId, mySpeechCts.Token, callCt).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (_active && Volatile.Read(ref _speechSeq) == mySpeechId)
                {
                    _lastCaption = ex.Message;
                    if (!IsTaskActive) _phase = LiveCallPhase.Listening;
                    EmitCurrentState(_lastCaption, 0);
                }
            }
            finally
            {
                lock (_speechLock)
                {
                    if (Volatile.Read(ref _speechSeq) == mySpeechId)
                        _speechCts = null;
                }
                mySpeechCts.Dispose();
            }
        }, CancellationToken.None);
    }

    private async Task SpeakQuickOnSpeechLaneAsync(string text, string voiceId, CancellationToken callCt)
    {
        if (!_active || _disposed || string.IsNullOrWhiteSpace(text)) return;
        CancellationTokenSource mySpeechCts;
        long mySpeechId;
        lock (_speechLock)
        {
            _speechCts?.Cancel();
            mySpeechId = Interlocked.Increment(ref _speechSeq);
            mySpeechCts = CancellationTokenSource.CreateLinkedTokenSource(callCt);
            _speechCts = mySpeechCts;
        }
        try
        {
            ComputerUseSettings s = _getSettings();
            string clean = SpeechTextFormatter.CleanForSpeech(text);
            if (clean.Length == 0) return;
            _lastCaption = clean;
            // Skydive default: silent auto-fading on-screen label (speak aloud ONLY if EnableVoiceReply is explicitly ON!)
            UpsertLiveLabel?.Invoke(clean, null, false);
            if (!s.EnableVoiceReply)
            {
                if (_active && Volatile.Read(ref _speechSeq) == mySpeechId && !IsTaskActive)
                {
                    _phase = LiveCallPhase.Listening;
                    Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", clean, 0);
                }
                return;
            }
            _isTtsSpeaking = true;
            try
            {
                if (!IsTaskActive)
                    Emit(LiveCallPhase.Speaking, "Speaking", clean, 0.35);
                await _tts.SpeakSentenceAsync(clean, voiceId, mySpeechCts.Token).ConfigureAwait(false);
                await _player.WaitUntilDrainedAsync(mySpeechCts.Token).ConfigureAwait(false);
            }
            finally
            {
                _isTtsSpeaking = false;
            }
            if (_active && Volatile.Read(ref _speechSeq) == mySpeechId && !IsTaskActive)
            {
                _phase = LiveCallPhase.Listening;
                Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", clean, 0);
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            lock (_speechLock)
            {
                if (Volatile.Read(ref _speechSeq) == mySpeechId)
                    _speechCts = null;
            }
            mySpeechCts.Dispose();
        }
    }

    public async Task SpeakBriefAsync(string text, CancellationToken ct)
    {
        if (!_active || _disposed || string.IsNullOrWhiteSpace(text)) return;
        ComputerUseSettings s = _getSettings();
        string clean = SpeechTextFormatter.CleanForSpeech(text);
        if (clean.Length == 0) return;
        _lastCaption = clean;
        UpsertLiveLabel?.Invoke(clean, null, false);
        if (!s.EnableVoiceReply) return;
        _isTtsSpeaking = true;
        try
        {
            Emit(LiveCallPhase.Speaking, "Speaking", clean, 0.35);
            await _tts.SpeakSentenceAsync(clean, s.LiveCallVoice ?? "en-US-AriaNeural", ct).ConfigureAwait(false);
            await _player.WaitUntilDrainedAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _isTtsSpeaking = false;
        }
        if (_active && !IsTaskActive)
            Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", clean, 0);
    }

    private async Task RunStreamingConversationTurnAsync(string transcript, ComputerUseSettings s, long mySpeechId, CancellationToken ct, CancellationToken callCt)
    {
        bool speakAloud = s.EnableVoiceReply;
        (ModelSlot? model, _) = _resolveModels(transcript);
        if (model is null)
        {
            const string noModel = "No model is ready yet. Check your models in settings.";
            UpsertLiveLabel?.Invoke(noModel, null, false);
            if (speakAloud)
            {
                _isTtsSpeaking = true;
                try
                {
                    if (!IsTaskActive) Emit(LiveCallPhase.Speaking, "Speaking", noModel, 0.3);
                    await _tts.SpeakSentenceAsync(noModel, s.LiveCallVoice ?? "en-US-AriaNeural", ct).ConfigureAwait(false);
                    await _player.WaitUntilDrainedAsync(ct).ConfigureAwait(false);
                }
                finally
                {
                    _isTtsSpeaking = false;
                }
            }
            if (_active && !IsTaskActive) Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", noModel, 0);
            return;
        }

        // Build compact live system context (current time + app memory + active window awareness)
        var sys = new StringBuilder(VoiceSystemPrompt);
        sys.Append($"\n\nCURRENT TIME: {DateTime.Now:dddd, MMMM d, yyyy, h:mm tt}");
        string memBlock = _memory?.FormatForComputerUsePrompt(700) ?? "";
        if (!string.IsNullOrEmpty(memBlock))
            sys.Append("\n\n").Append(memBlock);
        string liveMemBlock = GetLiveMemoryContext?.Invoke() ?? "";
        if (!string.IsNullOrEmpty(liveMemBlock))
            sys.Append("\n\nLIVE CALL MEMORY (what happened & what opened earlier in this call):\n").Append(liveMemBlock);

        nint targetHwnd = _resolveTargetHwnd();
        if (targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd))
        {
            string title = UiaGroundingEngine.GetWindowTitle(targetHwnd);
            string proc = UiaGroundingEngine.GetProcessName(targetHwnd);
            if (!string.IsNullOrWhiteSpace(title))
                sys.Append($"\n\nLIVE ACTIVE WINDOW RIGHT NOW (focus ONLY on this unless the user names another app): {proc} — \"{title}\"");
        }
        string openWinBlock = OsFastPath.FormatOpenWindowsContext(targetHwnd);
        if (!string.IsNullOrEmpty(openWinBlock))
            sys.Append('\n').Append(openWinBlock);
        if (targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd) && SpeechTextFormatter.NeedsScreenContext(transcript))
        {
            try
            {
                SemanticSnapshot snap = _uia.CaptureSnapshot(targetHwnd, resetRefs: false, maxNodes: 48);
                string compact = snap.FormattedSkeleton;
                if (compact.Length > 1400) compact = compact[..1400];
                sys.Append("\nSCREEN SNAPSHOT:\n").Append(compact);
            }
            catch { }
        }

        List<(string Role, string Content)> history;
        lock (_dialog)
        {
            history = new List<(string, string)>(_dialog) { ("user", transcript) };
        }

        string voiceId = s.LiveCallVoice ?? "en-US-AriaNeural";
        var chunker = new SentenceChunker();
        var ttsQueue = new ConcurrentQueue<string>();
        var ttsSignal = new SemaphoreSlim(0);
        int llmDone = 0;

        // Background TTS consumer runs ONLY when Speak replies aloud is explicitly turned ON.
        Task speakerTask = speakAloud ? Task.Run(async () =>
        {
            while (!ct.IsCancellationRequested)
            {
                if (ttsQueue.TryDequeue(out string? sentence))
                {
                    _lastCaption = sentence;
                    _isTtsSpeaking = true;
                    try
                    {
                        if (!IsTaskActive)
                            Emit(LiveCallPhase.Speaking, "Speaking", sentence, 0.4);
                        await _tts.SpeakSentenceAsync(sentence, voiceId, ct).ConfigureAwait(false);
                    }
                    finally
                    {
                        _isTtsSpeaking = false;
                    }
                    continue;
                }
                if (Volatile.Read(ref llmDone) == 1) break;
                try { await ttsSignal.WaitAsync(150, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }, ct) : Task.CompletedTask;

        void EnqueueSentence(string snt)
        {
            if (!speakAloud) return;
            ttsQueue.Enqueue(snt);
            ttsSignal.Release();
        }

        // Stream directly into a sleek Skydive on-screen FloatingLabelWindow (auto-fades cleanly after reading time!)
        string? liveLabelId = null;
        var labelBuf = new StringBuilder();
        long lastLabelFlushTick = 0;
        void FlushLabel(bool isStreaming, bool force = false)
        {
            if (ct.IsCancellationRequested || UpsertLiveLabel is null) return;
            long now = Environment.TickCount64;
            if (!force && now - lastLabelFlushTick < 45) return;
            string cleaned = SpeechTextFormatter.CleanForSpeech(labelBuf.ToString());
            if (cleaned.Length == 0 && isStreaming) return;
            lastLabelFlushTick = now;
            liveLabelId = UpsertLiveLabel(cleaned, liveLabelId, isStreaming);
        }

        string fullReply;
        var prefixBuf = new StringBuilder();
        bool decidingPrefix = true;
        bool isActionHandoff = false;
        try
        {
            fullReply = await _engine.StreamQuickTextAsync(
                model, sys.ToString(), history, _getCpuOnly(),
                maxTokens: 160, temperature: 0.25,
                onToken: token =>
                {
                    if (ct.IsCancellationRequested || isActionHandoff) return;
                    if (decidingPrefix)
                    {
                        prefixBuf.Append(token);
                        string candidate = prefixBuf.ToString();
                        if (candidate.TrimStart().StartsWith("[[ACTION:", StringComparison.OrdinalIgnoreCase))
                        {
                            isActionHandoff = true;
                            return;
                        }
                        if (!SpeechTextFormatter.CouldStartActionHandoff(candidate))
                        {
                            decidingPrefix = false;
                            labelBuf.Append(candidate);
                            FlushLabel(isStreaming: true, force: true);
                            foreach (string snt in chunker.Push(candidate))
                                EnqueueSentence(snt);
                            prefixBuf.Clear();
                        }
                        return;
                    }
                    labelBuf.Append(token);
                    FlushLabel(isStreaming: true);
                    foreach (string snt in chunker.Push(token))
                        EnqueueSentence(snt);
                },
                cancellation: ct).ConfigureAwait(false);

            if (!ct.IsCancellationRequested && (isActionHandoff || SpeechTextFormatter.TryExtractActionHandoff(fullReply, out _)))
            {
                isActionHandoff = true;
            }
            else
            {
                if (decidingPrefix && prefixBuf.Length > 0 && !ct.IsCancellationRequested)
                {
                    string rest = prefixBuf.ToString();
                    labelBuf.Append(rest);
                    foreach (string snt in chunker.Push(rest))
                        EnqueueSentence(snt);
                    prefixBuf.Clear();
                }
                if (chunker.Flush() is { } tail && !ct.IsCancellationRequested)
                    EnqueueSentence(tail);
                if (!ct.IsCancellationRequested)
                    FlushLabel(isStreaming: false, force: true);
            }
        }
        finally
        {
            Volatile.Write(ref llmDone, 1);
            try { ttsSignal.Release(); } catch { }
            try { await speakerTask.ConfigureAwait(false); } catch { }
            ttsSignal.Dispose();
        }

        if (isActionHandoff && !ct.IsCancellationRequested &&
            SpeechTextFormatter.TryExtractActionHandoff(fullReply, out string resolvedTask))
        {
            // Handoff always preempts any prior active task cleanly on the Action lane!
            CancelActiveTaskOnly();
            StartActionTask(resolvedTask, specResult: null, s, callCt);
            return;
        }

        if (speakAloud)
        {
            _isTtsSpeaking = true;
            try { await _player.WaitUntilDrainedAsync(ct).ConfigureAwait(false); }
            finally { _isTtsSpeaking = false; }
        }

        if (!ct.IsCancellationRequested)
        {
            string cleanReply = SpeechTextFormatter.CleanForSpeech(fullReply);
            if (cleanReply.Length > 0 && liveLabelId is null)
                UpsertLiveLabel?.Invoke(cleanReply, null, false);
            RecordDialogTurn(transcript, cleanReply);
            RecordLiveUtterance?.Invoke("assistant", cleanReply);
            _memory?.RecordTurn("computer-use", transcript, cleanReply, "live-call");
            _logToHistory?.Invoke($"[Live Call] {transcript}", fullReply.Trim());
            if (_active && Volatile.Read(ref _speechSeq) == mySpeechId && !IsTaskActive)
            {
                _phase = LiveCallPhase.Listening;
                Emit(LiveCallPhase.Listening, _capture.IsMuted ? "Muted" : "Live", cleanReply, 0);
            }
        }
    }

    private void RecordDialogTurn(string userText, string replyText)
    {
        lock (_dialog)
        {
            _dialog.Add(("user", userText));
            _dialog.Add(("assistant", replyText));
            if (_dialog.Count > 32)
                _dialog.RemoveRange(0, _dialog.Count - 32);
        }
    }

    private void Emit(LiveCallPhase phase, string headline, string? caption, double level)
    {
        _phase = phase;
        TimeSpan elapsed = _startedUtc == default ? TimeSpan.Zero : DateTimeOffset.UtcNow - _startedUtc;
        _onState(new LiveCallStateUpdate(phase, headline, caption, _capture.IsMuted, level, elapsed));
    }

    private string PhaseLabel(LiveCallPhase p) => _capture.IsMuted ? "Muted" : p switch
    {
        LiveCallPhase.Connecting => "Live",
        LiveCallPhase.Thinking => "Live",
        LiveCallPhase.Acting => "Live",
        LiveCallPhase.Speaking => "Speaking",
        LiveCallPhase.Ended => "Call ended",
        _ => "Live",
    };

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop(playChime: false);
        _capture.Dispose();
        _tts.Dispose();
        _player.Dispose();
    }
}
