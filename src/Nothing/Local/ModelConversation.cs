using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Nothing;

internal sealed record ModelTool(string Name, string Description, JsonElement Parameters)
{
    public object Definition => new { type = "function", function = new { name = Name, description = Description, parameters = Parameters } };
}

internal sealed record ModelToolCall(string Id, string Name, string Arguments)
{
    public object Definition => new { id = Id, type = "function", function = new { name = Name, arguments = ReplayArguments() } };

    private string ReplayArguments()
    {
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(Arguments);
            return parsed.RootElement.ValueKind == JsonValueKind.Object ? Arguments : "{}";
        }
        catch (JsonException) { return "{}"; }
    }
}

internal sealed record ToolObservation(string Text, string Summary,
    bool WorkspaceMayHaveChanged = false, bool RefreshAfterWorkspaceChange = false);
internal sealed record ModelExchange(string Text, ModelToolCall[] Calls, ToolObservation[] Results);
internal sealed record ModelPass(string Text, string Thought, ModelToolCall[] Calls, string? Finish, int Context, bool ShortenedHistory);
internal sealed record ModelTools(string Instructions, ModelTool[] Available, Func<ModelToolCall, CancellationToken, Task<ToolObservation>> Invoke,
    string? ExpectedOfficeExtension = null, ModelTool? OfficeRecoveryTool = null);

internal sealed class ModelConversation(InferenceEngine engine, ModelSlot model, ChatMessage[] history,
    bool cpuOnly, bool thinking, Action<EngineStatus> status, Action<string> answer, Action<string> thought,
    ModelTools? tools, string? presentationInstructions = null, bool grounded = false,
    InferSsdReasoning qwenReasoning = InferSsdReasoning.XHigh,
    ThinkingLevel? providerThinking = null)
{
    private readonly List<ModelExchange> _exchanges = [];
    private readonly Dictionary<(string Name, string Arguments), (ToolObservation Result, int WorkspaceVersion)> _observed = [];

    public async Task<bool> RunAsync(CancellationToken cancellation)
    {
        string? continuation = null;
        string? guidance = null;
        string? previousTail = null;
        bool continuingAnswer = false;
        bool shortened = false;
        bool wroteAnswer = false;
        bool wroteThought = false;
        bool concluding = false;
        bool alreadyRepeated = false;
        bool officeSaved = false;
        bool requireOffice = false;
        int officeCorrections = 0;
        string? officeProblem = null;
        string? officeRepair = null;
        string? officeExtension = tools?.ExpectedOfficeExtension;
        int workspaceVersion = 0;
        int context = model.InitialContext;
        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            ModelTool[] definitions = concluding ? [] : tools?.Available ?? [];
            if (requireOffice && tools?.OfficeRecoveryTool is { } recovery) definitions = [recovery];
            string? instruction = Join(Join(tools?.Instructions, presentationInstructions), guidance);
            bool firstAnswer = true, firstThought = true;
            ModelPass pass = await engine.GenerateAsync(model, history, _exchanges, instruction, continuation, definitions,
                context, cpuOnly, thinking && !concluding, status, (isThought, token) =>
                {
                    if (isThought)
                    {
                        if (firstThought && wroteThought && !continuingAnswer) thought("\n\n");
                        firstThought = false;
                        wroteThought = true;
                        thought(token);
                    }
                    else
                    {
                        if (officeExtension is not null && !officeSaved) return;
                        if (firstAnswer && wroteAnswer && !continuingAnswer) answer("\n\n");
                        firstAnswer = false;
                        wroteAnswer = true;
                        answer(token);
                    }
                }, cancellation, requireTool: requireOffice, grounded: grounded, qwenReasoning: qwenReasoning,
                providerThinking: providerThinking).ConfigureAwait(false);
            shortened |= pass.ShortenedHistory;
            if (pass.Finish == "length")
            {
                if (officeExtension is not null && !officeSaved && pass.Calls.Length == 0 && !requireOffice)
                {
                    RetryOffice(pass.Text);
                    continue;
                }
                if (pass.Calls.Length > 0)
                {
                    if (pass.Context < model.ContextLimit)
                    {
                        context = Math.Min(model.ContextLimit, pass.Context * 2);
                        continue;
                    }
                    if (guidance is not null)
                        throw new InferenceException("The tool arguments could not fit in the model’s context. Try requesting smaller files or steps.");
                    guidance = "The last tool request exceeded the model’s context. Continue the task using smaller, complete tool calls.";
                    continue;
                }

                string tail = Tail(string.IsNullOrWhiteSpace(pass.Text) ? pass.Thought : pass.Text);
                if (string.IsNullOrWhiteSpace(tail) || tail == previousTail)
                    throw new InferenceException("The model ran out of context without making further progress.");
                previousTail = tail;
                continuingAnswer = !string.IsNullOrWhiteSpace(pass.Text);
                continuation = continuingAnswer
                    ? "Continue your unfinished answer at the next character. Preserve open Markdown blocks and continue the same task. " +
                        "If the answer is now complete, end it. Do not repeat this excerpt of the answer:\n\n" + tail
                    : "Continue the original task. The following is an excerpt of your previous thinking. " +
                        "Use it to advance to the next step or give the answer without repeating it:\n\n" + tail;
                status(new(continuingAnswer ? "Continuing reply…" : "Continuing task…"));
                continue;
            }

            continuation = null;
            previousTail = null;
            continuingAnswer = false;
            guidance = null;
            if (pass.Calls.Length == 0)
            {
                if (officeExtension is not null && !officeSaved)
                {
                    RetryOffice(pass.Text);
                    continue;
                }
                if (!string.IsNullOrWhiteSpace(pass.Text) || wroteAnswer && _exchanges.Count == 0) return shortened;
                if (!concluding && _exchanges.Count > 0)
                {
                    concluding = true;
                    guidance = "Give the user a final answer using the observed tool results. Report any missing work honestly.";
                    continue;
                }
                if (wroteAnswer) return shortened;
                throw new InferenceException("The model returned an empty reply. Try rephrasing the prompt.");
            }

            if (tools is null || concluding)
                throw new InferenceException("The model requested a tool that is unavailable for this reply.");

            bool allRepeated = true;
            bool attemptedOffice = false;
            var results = new ToolObservation[pass.Calls.Length];
            for (int index = 0; index < pass.Calls.Length; index++)
            {
                cancellation.ThrowIfCancellationRequested();
                ModelToolCall call = pass.Calls[index];
                bool officeCall = officeExtension is not null && call.Name == "create_office_file";
                attemptedOffice |= officeCall;
                var key = (call.Name, ArgumentFingerprint(call.Arguments));
                if (_observed.TryGetValue(key, out var earlier) &&
                    (!earlier.Result.RefreshAfterWorkspaceChange || earlier.WorkspaceVersion == workspaceVersion))
                {
                    results[index] = earlier.Result with
                    {
                        Text = "This exact call already ran. Reuse this result or use different arguments to make progress.\n" + earlier.Result.Text,
                    };
                    continue;
                }
                allRepeated = false;
                results[index] = await tools.Invoke(call, cancellation).ConfigureAwait(false);
                if (results[index].WorkspaceMayHaveChanged) workspaceVersion++;
                if (officeCall)
                {
                    officeSaved |= results[index].WorkspaceMayHaveChanged;
                    if (!results[index].WorkspaceMayHaveChanged)
                    {
                        officeProblem = results[index].Summary;
                        officeRepair = results[index].Text;
                    }
                }
                _observed[key] = (results[index], workspaceVersion);
            }
            _exchanges.Add(new(pass.Text, pass.Calls, results));
            if (attemptedOffice && !officeSaved)
            {
                RetryOffice(null);
                continue;
            }
            requireOffice = false;
            if (allRepeated && alreadyRepeated)
            {
                concluding = true;
                guidance = "Your recent tool requests repeated actions already completed. Give a final answer using the results and report any missing work.";
            }
            alreadyRepeated = allRepeated;
        }

        void RetryOffice(string? draft)
        {
            if (officeCorrections++ >= 2)
                throw new InferenceException(officeProblem is null
                    ? $"The model did not finish a {officeExtension} file. Try a shorter request or retry with another local model."
                    : $"The file wasn’t saved. {officeProblem}");
            requireOffice = true;
            guidance = $"Call create_office_file now with the complete {officeExtension} content. Put actual paragraphs or slides in items, " +
                "and use native visual presets for diagrams and data.";
            if (officeRepair is not null) guidance += "\nFix this validation result: " + officeRepair;
            if (!string.IsNullOrWhiteSpace(draft)) continuation = "Use this draft as reference while completing the file:\n\n" + Tail(draft);
            status(new("Preparing editable file content…"));
        }
    }

    private static string? Join(string? one, string? two) => one is null || two is null ? one ?? two : one + "\n\n" + two;

    private static string Tail(string text)
    {
        int start = Math.Max(0, text.Length - 2400);
        if (start < text.Length && char.IsLowSurrogate(text[start])) start++;
        return text[start..];
    }

    private static string ArgumentFingerprint(string arguments)
    {
        string canonical = arguments;
        try
        {
            using JsonDocument parsed = JsonDocument.Parse(arguments);
            if (parsed.RootElement.ValueKind == JsonValueKind.Object)
                canonical = JsonSerializer.Serialize(parsed.RootElement.EnumerateObject().OrderBy(property => property.Name, StringComparer.Ordinal)
                    .Select(property => new { property.Name, property.Value }));
        }
        catch (JsonException) { }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
