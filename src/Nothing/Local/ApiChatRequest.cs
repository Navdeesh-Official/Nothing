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
        if (String(message, "role") is not ("user" or "system" or "assistant" or "tool" or "developer") || message.ValueKind != JsonValueKind.Object)
            throw new LocalApiException("Each message must have a supported role.");
        var clean = new Dictionary<string, object?> { ["role"] = String(message, "role") };
        foreach (string field in new[] { "name", "tool_call_id", "tool_calls", "reasoning_content" })
        {
            if (!message.TryGetProperty(field, out JsonElement value)) continue;
            clean[field] = value;
            estimate += InferencePlan.Estimate(value.GetRawText());
        }

        if (!message.TryGetProperty("content", out JsonElement content) || content.ValueKind == JsonValueKind.Null)
        {
            if (!clean.ContainsKey("tool_calls") || String(message, "role") != "assistant")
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
        }
        else
        {
            if (effort is not null) thinking = effort is not ("off" or "none");
            body["chat_template_kwargs"] = new { enable_thinking = thinking };
            if (!thinking) body["reasoning_effort"] = "none";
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
        else throw new LocalApiException("Use a PNG or JPEG base64 data URL for each image.");
        var data = url.AsSpan(offset);
        if (!Base64.IsValid(data, out int length) || length == 0 || length > 10 * 1024 * 1024)
            throw new LocalApiException("Each image must contain valid base64 and be no larger than 10 MB.");
        return data;
    }
}
