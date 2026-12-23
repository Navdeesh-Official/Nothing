using System.Text;

namespace Nothing;

internal sealed record InferencePlan(int Context, ChatMessage[] Messages, ModelExchange[] Exchanges,
    string[] EarlierActions, bool ShortenedHistory)
{
    public const int ImageTokenLimit = 1024;

    public static InferencePlan Create(ModelSlot model, ChatMessage[] messages, IReadOnlyList<ModelExchange> exchanges,
        int extraTokens, int minimumContext, int reportedOverflow = 0)
    {
        int context = Math.Max(minimumContext, model.InitialContext);
        long latest = Estimate(messages[^1], model.Vision) + extraTokens;
        long lastExchange = exchanges.Count == 0 ? 0 : Estimate(exchanges[^1]);
        while (context < model.ContextLimit && latest + lastExchange + 1024 + reportedOverflow >= context)
            context = Math.Min(context * 2, model.ContextLimit);

        // This room is for generation and template overhead. It is not a token limit on the reply.
        long budget = context - Math.Min(context / 4, 1024) - reportedOverflow;
        if (latest >= budget && !model.UsesInferSsd)
            throw new InferenceException("This prompt exceeds the model's context. Use a shorter question or fewer attachments in one chat.");

        long promptTokens = latest;
        int firstExchange = exchanges.Count;
        while (firstExchange > 0)
        {
            long cost = Estimate(exchanges[firstExchange - 1]);
            if (promptTokens + cost >= budget) break;
            promptTokens += cost;
            firstExchange--;
        }

        // Older tool results can be large. Keep the latest observations verbatim and retain a compact activity record.
        var earlierActions = new List<string>();
        long activityBudget = Math.Min(512, budget - promptTokens - 1);
        for (int index = firstExchange - 1; index >= 0 && activityBudget > 0; index--)
        {
            foreach (ToolObservation result in exchanges[index].Results.Reverse())
            {
                long cost = Estimate(result.Summary);
                if (cost > activityBudget) continue;
                earlierActions.Add(result.Summary);
                activityBudget -= cost;
                promptTokens += cost;
            }
        }
        earlierActions.Reverse();

        int start = messages.Length - 1;
        while (start > 0)
        {
            int previous = start - 1;
            if (messages[previous].Role == "assistant" && previous > 0)
                previous--;
            long turnTokens = Estimate(messages[previous], model.Vision);
            if (previous + 1 < start) turnTokens += Estimate(messages[previous + 1], model.Vision);
            if (promptTokens + turnTokens >= budget) break;
            promptTokens += turnTokens;
            start = previous;
        }
        return new(context, messages[start..], exchanges.Skip(firstExchange).ToArray(), earlierActions.ToArray(), start > 0);
    }

    public InferencePlan? TrimOldest()
    {
        if (Messages.Length > 1)
        {
            int first = Messages[1].Role == "assistant" ? 2 : 1;
            return this with { Messages = Messages[first..], ShortenedHistory = true };
        }
        if (EarlierActions.Length > 0) return this with { EarlierActions = [] };
        if (Exchanges.Length > 1) return this with { Exchanges = Exchanges[1..] };
        return null;
    }

    public static long Estimate(string text) => 16L + (Encoding.UTF8.GetByteCount(text) + 2L) / 3;

    public static long Estimate(DocumentAttachment document, DocumentSection section, bool vision) =>
        16 + (Encoding.UTF8.GetByteCount(document.Label(section)) + Encoding.UTF8.GetByteCount(section.Text) + 3L) / 3 +
        (vision && section.Visual is { } visual ? Estimate(visual) : 0);

    private static long Estimate(Photo photo)
    {
        long patches = ((photo.Width + 27L) / 28) * ((photo.Height + 27L) / 28);
        return Math.Clamp(patches, 64, ImageTokenLimit) + 32;
    }

    private static long Estimate(ModelExchange exchange) => Estimate(exchange.Text) +
        exchange.Calls.Sum(call => Estimate(call.Name) + Estimate(call.Arguments)) + exchange.Results.Sum(result => Estimate(result.Text));

    private static long Estimate(ChatMessage message, bool vision)
    {
        long tokens = Estimate(message.Text);
        if (vision) tokens += message.Photos.Sum(Estimate);
        if (message.Documents is { Length: > 0 } documents)
            tokens += 64 + documents.Sum(document => document.Sections.Sum(section => Estimate(document, section, vision)));
        return tokens;
    }
}
