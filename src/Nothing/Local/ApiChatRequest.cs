using System.Buffers.Text;
using System.Text.Json;

namespace Nothing;

internal sealed class LocalApiException(string message, string code = "invalid_request", int status = 400) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

internal sealed record ApiChatRequest(Dictionary<string, object> Body, int EstimatedPromptTokens, int? MaxTokens)
{
    private static readonly string[] Options =
    [
        "stream", "stream_options", "temperature", "top_p", "top_k", "min_p", "presence_penalty", "frequency_penalty",
        "repetition_penalty", "repeat_penalty", "seed", "stop", "tools", "tool_choice", "parallel_tool_calls", "response_format",
        "logprobs", "top_logprobs",
    ];

    private static readonly string[] NumericOptions =
    [
        "temperature", "top_p", "top_k", "min_p", "presence_penalty", "frequency_penalty",
        "repetition_penalty", "repeat_penalty", "seed", "top_logprobs",
    ];

    public bool Stream => Body.TryGetValue("stream", out object? stream) && stream is JsonElement el && el.ValueKind == JsonValueKind.True;

    public bool IncludeUsage => Body.TryGetValue("stream_options", out object? opts) && opts is JsonElement el &&
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty("include_usage", out JsonElement inc) &&
        inc.ValueKind == JsonValueKind.True;

    public double? Temperature => Body.TryGetValue("temperature", out object? t) && t is JsonElement el && el.ValueKind == JsonValueKind.Number
        ? el.GetDouble() : null;

    public string? ReasoningEffort => Body.TryGetValue("reasoning_effort", out object? r) ? r as string : null;

    public static ApiChatRequest Read(JsonElement request, ModelSlot model, bool thinking, InferSsdReasoning qwenReasoning)
    {
        if (!request.TryGetProperty("messages", out JsonElement messages) || messages.ValueKind != JsonValueKind.Array ||
            messages.GetArrayLength() == 0)
            throw new LocalApiException("Provide a nonempty messages array.");

        var body = new Dictionary<string, object>();
        foreach (string option in Options)
            if (request.TryGetProperty(option, out JsonElement value) && value.ValueKind != JsonValueKind.Null)
                body[option] = value;
        if (body.TryGetValue("stream", out object? stream) && ((JsonElement)stream).ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new LocalApiException("stream must be a boolean.");
        if (body.TryGetValue("stream_options", out object? streamOpts) && ((JsonElement)streamOpts).ValueKind != JsonValueKind.Object)
            throw new LocalApiException("stream_options must be a JSON object.");
        if (body.TryGetValue("tools", out object? toolsEl) && ((JsonElement)toolsEl).ValueKind != JsonValueKind.Array)
            throw new LocalApiException("tools must be an array.");
        if (body.TryGetValue("parallel_tool_calls", out object? ptc) && ((JsonElement)ptc).ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new LocalApiException("parallel_tool_calls must be a boolean.");
        foreach (string numeric in NumericOptions)
        {
            if (body.TryGetValue(numeric, out object? val) && ((JsonElement)val).ValueKind != JsonValueKind.Number)
                throw new LocalApiException($"{numeric} must be a number.");
        }
        if (body.TryGetValue("temperature", out object? tempVal) && tempVal is JsonElement tempEl &&
            (!tempEl.TryGetDouble(out double temp) || !double.IsFinite(temp) || temp < 0 || temp > 2))
            throw new LocalApiException("temperature must be between 0 and 2.");
        if (request.TryGetProperty("n", out JsonElement count) && count.ValueKind != JsonValueKind.Null &&
            (count.ValueKind != JsonValueKind.Number || !count.TryGetInt32(out int choices) || choices != 1))
            throw new LocalApiException("Nothing supports one chat completion per request.");

        int? maxTokens = PositiveInt(request, "max_completion_tokens") ?? PositiveInt(request, "max_tokens");
        if (maxTokens is int limit) body["max_tokens"] = limit;
        body["model"] = model.Alias;
        body["cache_prompt"] = true;

        long estimate = 0;
        var normalized = new List<object>();
        foreach (JsonElement message in messages.EnumerateArray())
            normalized.Add(ReadMessage(message, model, ref estimate));
        body["messages"] = normalized;
        if (body.TryGetValue("tools", out object? tools)) estimate += InferencePlan.Estimate(((JsonElement)tools).GetRawText());

        ApplyThinking(body, request, model, thinking, qwenReasoning);
        return new(body, (int)Math.Min(estimate, int.MaxValue), maxTokens);
    }

    private static object ReadMessage(JsonElement message, ModelSlot model, ref long estimate)
    {
        if (message.ValueKind != JsonValueKind.Object)
            throw new LocalApiException("Each message must be a JSON object.");
        string? rawRole = String(message, "role");
        if (rawRole is not ("user" or "system" or "assistant" or "tool" or "developer"))
            throw new LocalApiException("Each message must have a supported role.");
        // Normalize OpenAI's "developer" role to "system" so llama.cpp / Ollama / Anthropic / Gemini templates accept it.
        string role = rawRole == "developer" ? "system" : rawRole;
        var clean = new Dictionary<string, object?> { ["role"] = role };
        foreach (string field in new[] { "name", "tool_call_id", "tool_calls", "reasoning_content" })
        {
            if (!message.TryGetProperty(field, out JsonElement value) || value.ValueKind == JsonValueKind.Null) continue;
            if (field == "tool_calls")
            {
                if (role != "assistant")
                    throw new LocalApiException("Only assistant messages may include tool_calls.");
                if (value.ValueKind != JsonValueKind.Array)
                    throw new LocalApiException("tool_calls must be an array.");
            }
            if (field == "tool_call_id" && value.ValueKind != JsonValueKind.String)
                throw new LocalApiException("tool_call_id must be a string.");
            clean[field] = value;
            estimate += InferencePlan.Estimate(value.GetRawText());
        }

        if (!message.TryGetProperty("content", out JsonElement content) || content.ValueKind == JsonValueKind.Null)
        {
            if (!clean.ContainsKey("tool_calls") || role != "assistant")
                throw new LocalApiException("Each message must have content or assistant tool calls.");
            clean["content"] = null;
        }
        else if (content.ValueKind == JsonValueKind.String)
        {
            clean["content"] = content;
            estimate += InferencePlan.Estimate(content.GetString()!);
        }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            var parts = new List<object>();
            foreach (JsonElement part in content.EnumerateArray())
            {
                string? type = String(part, "type");
                if (type == "text" && String(part, "text") is { } text)
                {
                    parts.Add(new { type, text });
                    estimate += InferencePlan.Estimate(text);
                }
                else if (type == "image_url" && part.TryGetProperty("image_url", out JsonElement source) && String(source, "url") is { } url)
                {
                    if (!model.Vision) throw new LocalApiException($"{model.DisplayName} accepts text only. Choose a vision model.");
                    _ = ReadImageDataUrl(url, out _);
                    parts.Add(new { type, image_url = new { url } });
                    estimate += InferencePlan.ImageTokenLimit + 32;
                }
                else throw new LocalApiException("Message parts must contain text or a PNG or JPEG image data URL.");
            }
            clean["content"] = parts;
        }
        else throw new LocalApiException("Message content must be a string or an array of content parts.");
        return clean;
    }

    private static void ApplyThinking(Dictionary<string, object> body, JsonElement request, ModelSlot model,
        bool thinking, InferSsdReasoning qwenReasoning)
    {
        string? effort = String(request, "reasoning_effort");
        if (request.TryGetProperty("reasoning_effort", out JsonElement value) && value.ValueKind != JsonValueKind.Null &&
            effort is not ("off" or "none" or "minimal" or "low" or "medium" or "high" or "xhigh"))
            throw new LocalApiException("Use reasoning_effort off, none, minimal, low, medium, high, or xhigh.");
        if (model.UsesInferSsd)
        {
            qwenReasoning = effort switch
            {
                "off" or "none" => InferSsdReasoning.Off,
                "minimal" or "low" => InferSsdReasoning.Low,
                "medium" or "high" => InferSsdReasoning.High,
                "xhigh" => InferSsdReasoning.XHigh,
                _ => qwenReasoning,
            };
            body["chat_template_kwargs"] = InferenceEngine.InferSsdThinking(qwenReasoning);
            if (effort is not null) body["reasoning_effort"] = effort;
        }
        else if (model.IsRemote)
        {
            if (effort is not null) body["reasoning_effort"] = effort;
        }
        else
        {
            if (effort is not null) thinking = effort is not ("off" or "none");
            body["chat_template_kwargs"] = new { enable_thinking = thinking };
            if (!thinking) body["reasoning_effort"] = "none";
            else if (effort is not null) body["reasoning_effort"] = effort;
        }
    }

    private static int? PositiveInt(JsonElement request, string name)
    {
        if (!request.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int number) && number > 0) return number;
        throw new LocalApiException($"{name} must be a positive integer.");
    }

    public static string? String(JsonElement element, string field) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(field, out JsonElement value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public static ReadOnlySpan<char> ReadImageDataUrl(string url, out ImageEncoding encoding)
    {
        const string png = "data:image/png;base64,";
        const string jpeg = "data:image/jpeg;base64,";
        const string jpg = "data:image/jpg;base64,";
        int offset;
        if (url.StartsWith(png, StringComparison.OrdinalIgnoreCase))
        {
            offset = png.Length;
            encoding = ImageEncoding.Png;
        }
        else if (url.StartsWith(jpeg, StringComparison.OrdinalIgnoreCase))
        {
            offset = jpeg.Length;
            encoding = ImageEncoding.Jpeg;
        }
        else if (url.StartsWith(jpg, StringComparison.OrdinalIgnoreCase))
        {
            offset = jpg.Length;
            encoding = ImageEncoding.Jpeg;
        }
        else throw new LocalApiException("Use a PNG or JPEG base64 data URL for each image.");
        var data = url.AsSpan(offset);
        if (!Base64.IsValid(data, out int length) || length == 0 || length > 10 * 1024 * 1024)
            throw new LocalApiException("Each image must contain valid base64 and be no larger than 10 MB.");
        return data;
    }
}
