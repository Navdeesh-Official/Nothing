using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nothing.ComputerUse;

internal static partial class VocaelaAdapter
{
    public const string SystemPrompt = """
        You are an assistant trained to navigate the computer screen.
        Given a task instruction and a screen crop, output the next action.
        Coordinates [x,y] are relative to the crop image in range [0, 1] ([0,0] top-left, [1,1] bottom-right).
        Format strictly as: <Action>[{"action":"CLICK","coordinate":[x,y]}]</Action>
        Allowed actions: CLICK, RIGHT_CLICK, DOUBLE_CLICK, MIDDLE_CLICK, MOUSE_MOVE, DRAG, TYPE, PRESS_KEY, HOTKEY, SCROLL, WAIT, TERMINATE, REFUSE.
        """;

    public static bool IsVocaelaModel(ModelSlot? model) =>
        model is not null &&
        (model.Name.Contains("vocaela", StringComparison.OrdinalIgnoreCase) ||
         model.DisplayName.Contains("vocaela", StringComparison.OrdinalIgnoreCase));

    public static bool IsDirectLowLevelCommand(string goal)
    {
        if (string.IsNullOrWhiteSpace(goal)) return false;
        string g = goal.Trim().ToLowerInvariant();
        if (g.Length > 100) return false;
        string[] multiStepOrQa =
        [
            " and ", " then ", " after ", "check ", "read ", "find out", "what ", "describe", "explain",
            "summarize", "open ", "launch ", "image", "photo", "picture", "tell me", "see if", "look at"
        ];
        if (multiStepOrQa.Any(m => g.Contains(m, StringComparison.Ordinal))) return false;
        string[] directPrefixes =
        [
            "click ", "left click", "tap ", "press ", "right click", "right-click",
            "double click", "double-click", "middle click", "scroll ", "type ", "drag ", "hover ", "move mouse"
        ];
        return directPrefixes.Any(p => g.StartsWith(p, StringComparison.Ordinal));
    }

    public static ComputerUseAction[] ParseActions(string raw, nint targetHwnd)
    {
        ScreenRect cropRect = targetHwnd != 0 && ElementRefTable.IsWindowAlive(targetHwnd)
            ? ScreenCaptureEngine.GetClientScreenBounds(targetHwnd)
            : ScreenRect.Empty;
        if (cropRect.IsEmpty && targetHwnd != 0)
            cropRect = UiaGroundingEngine.GetWindowBounds(targetHwnd);
        return ParseActions(raw, cropRect);
    }

    /// <summary>
    /// Maps Vocaela-500M normalized [0,1) coordinates predicted on a tight crop back to exact physical screen pixels.
    /// </summary>
    public static ComputerUseAction[] ParseActions(string raw, ScreenRect cropScreenBounds)
    {
        if (string.IsNullOrWhiteSpace(raw)) return [];
        string payload = raw;
        Match tag = ActionTagRegex().Match(raw);
        if (tag.Success)
            payload = tag.Groups[1].Value.Trim();
        else
        {
            int arrStart = raw.IndexOf('[');
            int arrEnd = raw.LastIndexOf(']');
            if (arrStart >= 0 && arrEnd > arrStart)
                payload = raw[arrStart..(arrEnd + 1)];
        }

        payload = payload.Replace("</Action>", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (payload.StartsWith('{')) payload = "[" + payload + "]";

        try
        {
            using JsonDocument doc = JsonDocument.Parse(payload);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return [];
            var result = new List<ComputerUseAction>();
            foreach (JsonElement item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string actName = (ComputerUseJson.GetString(item, "action") ?? "").Trim().ToLowerInvariant();
                (int? px, int? py) = ReadCoordinate(item, "coordinate", cropScreenBounds);
                (int? px2, int? py2) = ReadCoordinate(item, "coordinate2", cropScreenBounds);

                switch (actName)
                {
                    case "click":
                        if (px.HasValue && py.HasValue) result.Add(new("click", X: px, Y: py, Button: "left"));
                        break;
                    case "right_click":
                        if (px.HasValue && py.HasValue) result.Add(new("right_click", X: px, Y: py, Button: "right"));
                        break;
                    case "double_click":
                        if (px.HasValue && py.HasValue) result.Add(new("double_click", X: px, Y: py, Button: "left", DoubleClick: true));
                        break;
                    case "middle_click":
                        if (px.HasValue && py.HasValue) result.Add(new("click", X: px, Y: py, Button: "middle"));
                        break;
                    case "mouse_move":
                        if (px.HasValue && py.HasValue) result.Add(new("click", X: px, Y: py, Button: "left", Summary: "move"));
                        break;
                    case "drag":
                        if (px.HasValue && py.HasValue && px2.HasValue && py2.HasValue)
                            result.Add(new("drag", X: px, Y: py, EndX: px2, EndY: py2));
                        break;
                    case "type":
                        string? text = ComputerUseJson.GetString(item, "text");
                        if (!string.IsNullOrEmpty(text)) result.Add(new("keys", Text: text));
                        break;
                    case "press_key":
                        string? key = ComputerUseJson.GetString(item, "key");
                        if (!string.IsNullOrWhiteSpace(key))
                            result.Add(new("keys", Keys: key.Trim().ToLowerInvariant()));
                        break;
                    case "hotkey":
                        if (item.TryGetProperty("hotkeys", out JsonElement hk) && hk.ValueKind == JsonValueKind.Array)
                        {
                            string combo = string.Join("+", hk.EnumerateArray()
                                .Where(x => x.ValueKind == JsonValueKind.String)
                                .Select(x => x.GetString()!.Trim().ToLowerInvariant()));
                            if (!string.IsNullOrWhiteSpace(combo)) result.Add(new("keys", Keys: combo));
                        }
                        break;
                    case "scroll":
                        string dir = (ComputerUseJson.GetString(item, "scroll_direction") ?? "down").Trim().ToLowerInvariant();
                        result.Add(new("scroll", Direction: dir is "up" or "down" or "left" or "right" ? dir : "down", Amount: 5));
                        break;
                    case "terminate":
                        string status = (ComputerUseJson.GetString(item, "status") ?? "success").Trim().ToLowerInvariant();
                        result.Add(new("done", Summary: status == "success" ? "Completed action." : "Task reported incomplete."));
                        break;
                    case "refuse":
                        result.Add(new("ask", Reason: "Vocaela-500M could not perform this action safely."));
                        break;
                }
            }
            return result.ToArray();
        }
        catch (JsonException) { return []; }
    }

    internal static (int? X, int? Y) ReadCoordinate(JsonElement obj, string propName, ScreenRect cropScreenBounds)
    {
        if (!obj.TryGetProperty(propName, out JsonElement coord) || coord.ValueKind != JsonValueKind.Array || coord.GetArrayLength() < 2)
            return (null, null);
        if (!coord[0].TryGetDouble(out double rx) || !coord[1].TryGetDouble(out double ry))
            return (null, null);
        if (double.IsNaN(rx) || double.IsNaN(ry) || double.IsInfinity(rx) || double.IsInfinity(ry))
            return (null, null);

        if (cropScreenBounds.IsEmpty) return (null, null);
        double normX = Math.Clamp(rx, 0.0, 1.0);
        double normY = Math.Clamp(ry, 0.0, 1.0);
        int px = cropScreenBounds.X + (int)Math.Round(normX * cropScreenBounds.Width);
        int py = cropScreenBounds.Y + (int)Math.Round(normY * cropScreenBounds.Height);
        return (px, py);
    }

    [GeneratedRegex(@"<Action>\s*(.*?)(?:</Action>|$)", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex ActionTagRegex();
}
