using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;
using static Contractual.Outcome;

namespace Contractual;

/// <summary>Contract checks for <see cref="IChatClient"/> implementations.</summary>
public static class ChatClientContract
{
    /// <summary>Ids and names of all chat checks, in run order.</summary>
    public static IReadOnlyList<(string Id, string Name)> Checks { get; } = new[]
    {
        ("CC001", "Returns an assistant answer"),
        ("CC002", "Fills response metadata"),
        ("CC003", "Reports token usage"),
        ("CC004", "Leaves caller's messages and options untouched"),
        ("CC005", "Honors an already cancelled token"),
        ("CC006", "Streams one coherent message"),
        ("CC007", "Stops streaming when cancelled"),
        ("CC008", "Honors MaxOutputTokens"),
        ("CC009", "Sends the system message"),
        ("CC010", "Sends the conversation history"),
        ("CC011", "Returns well-formed tool calls"),
        ("CC012", "Accepts tool results"),
        ("CC013", "Streams tool calls whole and once"),
        ("CC014", "Supports JSON response format"),
        ("CC015", "Implements GetService correctly"),
        ("CC016", "Handles concurrent requests"),
        ("CC017", "Can be disposed twice"),
    };

    /// <summary>Runs every check against clients created by <paramref name="factory"/>.</summary>
    /// <example><code>
    /// var report = await ChatClientContract.VerifyAsync(() => new OllamaApiClient(uri, "llama3.2"));
    /// report.ThrowIfFailed();
    /// </code></example>
    public static async Task<ContractReport> VerifyAsync(Func<IChatClient> factory, ContractOptions? options = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        options ??= new ContractOptions();
        var client = factory();
        try
        {
            var state = new State(client, factory, options);
            var subject = TryGet<ChatClientMetadata>(client) is { } meta
                ? $"{client.GetType().Name} ({meta.ProviderName ?? "?"}, {meta.DefaultModelId ?? "default model"})"
                : client.GetType().Name;
            return await CheckRunner.RunAsync(subject, state.All(), options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            client.Dispose();
        }
    }

    private sealed class State(IChatClient client, Func<IChatClient> factory, ContractOptions options)
    {
        private ChatResponse? _basic;

        private static readonly AIFunction Weather = AIFunctionFactory.Create(
            (string city) => $"SUNNY-42 in {city}", "get_weather", "Returns the current weather for a city.");

        private const string WeatherPrompt = "What is the weather in Paris right now? You must call the get_weather tool to find out.";

        private ChatOptions NewOptions(Action<ChatOptions>? configure = null)
        {
            var o = new ChatOptions();
            options.ConfigureChatOptions?.Invoke(o);
            configure?.Invoke(o);
            return o;
        }

        private ChatOptions ToolOptions() => NewOptions(o => o.Tools = [Weather]);

        private void RequireTools()
        {
            if (!options.SupportsTools)
            {
                throw Skip("provider declared without tool support");
            }
        }

        private void RequireStreaming()
        {
            if (!options.SupportsStreaming)
            {
                throw Skip("provider declared without streaming");
            }
        }

        private async Task<ChatResponse> BasicAsync(CancellationToken ct) =>
            _basic ??= await client.GetResponseAsync(
                [new ChatMessage(ChatRole.User, "Reply with the single word OK.")], NewOptions(), ct).ConfigureAwait(false);

        public IEnumerable<Check> All()
        {
            yield return new("CC001", "Returns an assistant answer", async ct =>
            {
                var r = await BasicAsync(ct);
                Require(r.Messages.Count > 0, "the response has no messages");
                Require(r.Messages.Any(m => m.Role == ChatRole.Assistant), $"no message has the assistant role (roles: {string.Join(", ", r.Messages.Select(m => m.Role))})");
                Require(!string.IsNullOrWhiteSpace(r.Text), "the response text is empty");
                return $"answered \"{Short(r.Text)}\"";
            });

            yield return new("CC002", "Fills response metadata", async ct =>
            {
                var r = await BasicAsync(ct);
                var missing = new List<string>();
                if (r.FinishReason is null) missing.Add("FinishReason");
                if (string.IsNullOrEmpty(r.ModelId)) missing.Add("ModelId");
                if (string.IsNullOrEmpty(r.ResponseId)) missing.Add("ResponseId");
                if (r.RawRepresentation is null) missing.Add("RawRepresentation");
                Expect(missing.Count == 0, $"not set: {string.Join(", ", missing)}");
                return $"finish {r.FinishReason}, model {r.ModelId}";
            });

            yield return new("CC003", "Reports token usage", async ct =>
            {
                var r = await BasicAsync(ct);
                Expect(r.Usage is not null, "Usage is null, so callers cannot track cost");
                Expect(r.Usage!.InputTokenCount > 0 && r.Usage.OutputTokenCount > 0,
                    $"Usage is incomplete (input {r.Usage.InputTokenCount?.ToString() ?? "null"}, output {r.Usage.OutputTokenCount?.ToString() ?? "null"})");
                return $"input {r.Usage.InputTokenCount}, output {r.Usage.OutputTokenCount}";
            });

            yield return new("CC004", "Leaves caller's messages and options untouched", async ct =>
            {
                List<ChatMessage> messages =
                [
                    new(ChatRole.System, "You are terse."),
                    new(ChatRole.User, "Say hello."),
                ];
                var o = NewOptions(x =>
                {
                    if (options.SupportsTools)
                    {
                        x.Tools = [Weather];
                    }

                    x.StopSequences = ["###"];
                    x.AdditionalProperties = new AdditionalPropertiesDictionary { ["contractual"] = "1" };
                });

                var before = Snapshot.Of(messages, o);
                await client.GetResponseAsync(messages, o, ct);
                var afterResponse = Snapshot.Of(messages, o);
                Require(before == afterResponse, $"GetResponseAsync changed caller-owned input: {Snapshot.Diff(before, afterResponse)}");

                if (options.SupportsStreaming)
                {
                    await foreach (var _ in client.GetStreamingResponseAsync(messages, o, ct))
                    {
                    }

                    var afterStream = Snapshot.Of(messages, o);
                    Require(before == afterStream, $"GetStreamingResponseAsync changed caller-owned input: {Snapshot.Diff(before, afterStream)}");
                }

                return "messages, contents and options unchanged";
            });

            yield return new("CC005", "Honors an already cancelled token", async ct =>
            {
                using var cts = new CancellationTokenSource();
                cts.Cancel();
                await ExpectCanceled(() => client.GetResponseAsync("Say hello.", NewOptions(), cts.Token), "GetResponseAsync");
                if (options.SupportsStreaming)
                {
                    await ExpectCanceled(async () =>
                    {
                        await foreach (var _ in client.GetStreamingResponseAsync("Say hello.", NewOptions(), cts.Token))
                        {
                        }
                    }, "GetStreamingResponseAsync");
                }

                return "OperationCanceledException without calling the model";
            });

            yield return new("CC006", "Streams one coherent message", async ct =>
            {
                RequireStreaming();
                var updates = new List<ChatResponseUpdate>();
                await foreach (var u in client.GetStreamingResponseAsync("Count from 1 to 5, separated by spaces.", NewOptions(), ct))
                {
                    updates.Add(u);
                }

                Require(updates.Count > 0, "the stream produced no updates");
                var text = string.Concat(updates.Select(u => u.Text));
                Require(!string.IsNullOrWhiteSpace(text), "the stream produced no text");
                var wrongRole = updates.Where(u => u.Role is not null && u.Role != ChatRole.Assistant).Select(u => u.Role!.Value.Value).Distinct().ToList();
                Require(wrongRole.Count == 0, $"updates carry non-assistant roles: {string.Join(", ", wrongRole)}");

                var combined = updates.ToChatResponse();
                var notes = new List<string>();
                if (combined.Messages.Count != 1) notes.Add($"{updates.Count} updates combine into {combined.Messages.Count} messages; give every update of one message the same MessageId");
                if (combined.FinishReason is null) notes.Add("no update carries a FinishReason");
                Expect(notes.Count == 0, string.Join("; ", notes));
                return $"{updates.Count} updates, \"{Short(text)}\"";
            });

            yield return new("CC007", "Stops streaming when cancelled", async ct =>
            {
                RequireStreaming();
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var afterCancel = 0;
                var watch = new Stopwatch();
                try
                {
                    await foreach (var u in client.GetStreamingResponseAsync("Count from 1 to 300, one number per line.", NewOptions(), cts.Token))
                    {
                        if (watch.IsRunning)
                        {
                            afterCancel++;
                        }
                        else if (!string.IsNullOrEmpty(u.Text))
                        {
                            cts.Cancel();
                            watch.Start();
                        }
                    }
                }
                catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
                {
                    return $"stopped with OperationCanceledException after {afterCancel} more updates";
                }

                if (!watch.IsRunning)
                {
                    throw Warn("the stream produced no text, so cancellation could not be tested");
                }

                Expect(afterCancel <= 3, $"kept streaming {afterCancel} updates after the token was cancelled and ended without OperationCanceledException");
                return $"ended after {afterCancel} more updates";
            });

            yield return new("CC008", "Honors MaxOutputTokens", async ct =>
            {
                const int limit = 16;
                var r = await client.GetResponseAsync("Write a 400-word story about a lighthouse keeper.", NewOptions(o => o.MaxOutputTokens = limit), ct);
                var outTokens = r.Usage?.OutputTokenCount;
                if (outTokens is not null)
                {
                    Require(outTokens <= limit * 2, $"MaxOutputTokens = {limit} but the response used {outTokens} output tokens; the option is probably not sent");
                }
                else
                {
                    Require(r.Text.Length <= limit * 15, $"MaxOutputTokens = {limit} but the response is {r.Text.Length} characters long; the option is probably not sent");
                }

                Expect(r.FinishReason == ChatFinishReason.Length, $"FinishReason is {r.FinishReason?.ToString() ?? "null"}, expected Length for a cut-off answer");
                return $"{outTokens?.ToString() ?? "?"} output tokens, finish {r.FinishReason}";
            });

            yield return new("CC009", "Sends the system message", async ct =>
            {
                var r = await client.GetResponseAsync(
                    [
                        new ChatMessage(ChatRole.System, "You are a test fixture. Whatever the user writes, answer with exactly one word: PINEAPPLE."),
                        new ChatMessage(ChatRole.User, "What is the capital of France?"),
                    ], NewOptions(), ct);
                Expect(r.Text.Contains("PINEAPPLE", StringComparison.OrdinalIgnoreCase), $"the answer ignores the system message: \"{Short(r.Text)}\"");
                return $"\"{Short(r.Text)}\"";
            }, ModelDependent: true);

            yield return new("CC010", "Sends the conversation history", async ct =>
            {
                var r = await client.GetResponseAsync(
                    [
                        new ChatMessage(ChatRole.User, "Remember this code word: ZEBRA-7. Reply only with OK."),
                        new ChatMessage(ChatRole.Assistant, "OK"),
                        new ChatMessage(ChatRole.User, "What was the code word? Reply with the code word only."),
                    ], NewOptions(), ct);
                Expect(r.Text.Contains("ZEBRA", StringComparison.OrdinalIgnoreCase), $"the answer does not recall earlier turns: \"{Short(r.Text)}\"");
                return $"\"{Short(r.Text)}\"";
            }, ModelDependent: true);

            yield return new("CC011", "Returns well-formed tool calls", async ct =>
            {
                RequireTools();
                var r = await client.GetResponseAsync(WeatherPrompt, ToolOptions(), ct);
                var calls = r.Messages.SelectMany(m => m.Contents).OfType<FunctionCallContent>().ToList();
                if (calls.Count == 0)
                {
                    throw Warn($"the model answered without calling the tool (\"{Short(r.Text)}\"); tool call shape not verified");
                }

                CheckCalls(calls);
                return $"{calls.Count} call(s): {string.Join(", ", calls.Select(c => $"{c.Name}({string.Join(", ", c.Arguments!.Select(a => $"{a.Key}={a.Value}"))})"))}";
            });

            yield return new("CC012", "Accepts tool results", async ct =>
            {
                RequireTools();
                var callId = "call_contractual_1";
                List<ChatMessage> history =
                [
                    new(ChatRole.User, WeatherPrompt),
                    new(ChatRole.Assistant, [new FunctionCallContent(callId, "get_weather", new Dictionary<string, object?> { ["city"] = "Paris" })]),
                    new(ChatRole.Tool, [new FunctionResultContent(callId, "SUNNY-42 in Paris")]),
                ];

                ChatResponse r;
                try
                {
                    r = await client.GetResponseAsync(history, ToolOptions(), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw Fail($"rejected a conversation that contains a tool call and its result: {ex.GetType().Name}: {Short(ex.Message)}");
                }

                Expect(r.Text.Contains("42", StringComparison.Ordinal) || r.Text.Contains("sunny", StringComparison.OrdinalIgnoreCase),
                    $"the answer does not use the tool result: \"{Short(r.Text)}\"");
                return $"\"{Short(r.Text)}\"";
            });

            yield return new("CC013", "Streams tool calls whole and once", async ct =>
            {
                RequireTools();
                RequireStreaming();
                var calls = new List<FunctionCallContent>();
                await foreach (var u in client.GetStreamingResponseAsync(WeatherPrompt, ToolOptions(), ct))
                {
                    calls.AddRange(u.Contents.OfType<FunctionCallContent>());
                }

                if (calls.Count == 0)
                {
                    throw Warn("the model streamed an answer without calling the tool; streaming tool calls not verified");
                }

                CheckCalls(calls);
                return $"{calls.Count} complete call(s)";
            });

            yield return new("CC014", "Supports JSON response format", async ct =>
            {
                ChatResponse r;
                try
                {
                    r = await client.GetResponseAsync(
                        "Return a JSON object with a property \"answer\" whose value is the number 4. No prose.",
                        NewOptions(o => o.ResponseFormat = ChatResponseFormat.Json), ct);
                }
                catch (NotSupportedException ex)
                {
                    throw Skip($"JSON response format not supported: {ex.Message}");
                }

                var text = r.Text.Trim();
                Expect(!text.StartsWith("```", StringComparison.Ordinal), "JSON is wrapped in a Markdown code fence; the response format was probably not sent");
                try
                {
                    using var doc = JsonDocument.Parse(text);
                    Expect(doc.RootElement.ValueKind == JsonValueKind.Object, $"JSON is a {doc.RootElement.ValueKind}, not an object");
                }
                catch (JsonException)
                {
                    throw Warn($"ResponseFormat = Json but the text is not JSON: \"{Short(text)}\"");
                }

                return Short(text);
            }, ModelDependent: true);

            yield return new("CC015", "Implements GetService correctly", ct =>
            {
                var notes = new List<string>();
                object? unknown;
                try
                {
                    unknown = client.GetService(typeof(Uri));
                }
                catch (Exception ex)
                {
                    throw Fail($"GetService(typeof(Uri)) threw {ex.GetType().Name}; unknown services must return null");
                }

                Require(unknown is null, $"GetService(typeof(Uri)) returned {unknown}; unknown services must return null");

                try
                {
                    client.GetService(null!);
                    notes.Add("GetService(null) did not throw ArgumentNullException");
                }
                catch (ArgumentNullException)
                {
                }
                catch (Exception ex)
                {
                    notes.Add($"GetService(null) threw {ex.GetType().Name} instead of ArgumentNullException");
                }

                if (client.GetService(typeof(ChatClientMetadata)) is null) notes.Add("no ChatClientMetadata (provider and model name)");
                if (!ReferenceEquals(client.GetService(typeof(IChatClient)), client)) notes.Add("GetService(typeof(IChatClient)) does not return the client itself");
                if (client.GetService(typeof(IChatClient), "contractual-unknown-key") is not null) notes.Add("a keyed request returned a service; non-null keys should return null unless you support keys");

                Expect(notes.Count == 0, string.Join("; ", notes));
                return Task.FromResult("null for unknown services, metadata available");
            });

            yield return new("CC016", "Handles concurrent requests", async ct =>
            {
                var tasks = Enumerable.Range(1, options.Concurrency)
                    .Select(i => client.GetResponseAsync($"Reply with the number {i} and nothing else.", NewOptions(), ct))
                    .ToList();
                try
                {
                    await Task.WhenAll(tasks);
                }
                catch (Exception) when (!ct.IsCancellationRequested)
                {
                    var errors = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!).ToList();
                    throw Fail($"{errors.Count} of {tasks.Count} parallel requests failed: {errors[0].GetType().Name}: {Short(errors[0].Message)}");
                }

                var empty = tasks.Count(t => string.IsNullOrWhiteSpace(t.Result.Text));
                Require(empty == 0, $"{empty} of {tasks.Count} parallel requests returned empty text");
                return $"{tasks.Count} parallel requests succeeded";
            });

            yield return new("CC017", "Can be disposed twice", ct =>
            {
                var fresh = factory();
                try
                {
                    fresh.Dispose();
                    fresh.Dispose();
                }
                catch (Exception ex)
                {
                    throw Fail($"second Dispose threw {ex.GetType().Name}: {ex.Message}");
                }

                return Task.FromResult("no exception");
            });
        }

        private static void CheckCalls(List<FunctionCallContent> calls)
        {
            foreach (var c in calls)
            {
                Require(!string.IsNullOrEmpty(c.CallId), $"a call to '{c.Name}' has no CallId, so its result cannot be matched");
                Require(c.Name == "get_weather", $"called '{c.Name}', which is not a declared tool");
                Require(c.Arguments is not null, $"call {c.CallId} has null Arguments; arguments must be parsed into a dictionary");
                Require(c.Exception is null, $"call {c.CallId} carries a parse error: {c.Exception?.Message}");
                Require(c.Arguments!.ContainsKey("city"), $"call {c.CallId} lacks the 'city' argument (got: {string.Join(", ", c.Arguments.Keys)})");
            }

            var duplicates = calls.GroupBy(c => c.CallId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
            Require(duplicates.Count == 0, $"call id(s) {string.Join(", ", duplicates)} appear more than once; streamed fragments must be merged into one FunctionCallContent");
        }

        private static async Task ExpectCanceled(Func<Task> action, string api)
        {
            try
            {
                await action();
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                throw Fail($"{api} threw {ex.GetType().Name} for a cancelled token; expected OperationCanceledException");
            }

            throw Fail($"{api} completed although the token was already cancelled");
        }
    }

    internal static string Short(string? text)
    {
        var t = (text ?? string.Empty).Replace('\n', ' ').Replace('\r', ' ').Trim();
        return t.Length <= 80 ? t : t[..77] + "...";
    }

    private static T? TryGet<T>(object source) where T : class
    {
        try
        {
            return source switch
            {
                IChatClient c => c.GetService(typeof(T)) as T,
                IEmbeddingGenerator g => g.GetService(typeof(T)) as T,
                _ => null,
            };
        }
        catch (Exception)
        {
            return null; // a broken GetService is reported by its own check
        }
    }
}
