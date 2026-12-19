using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace Contractual.Tests;

/// <summary>Defects a fake client can be told to have.</summary>
[Flags]
public enum Defect
{
    None = 0,
    MutatesMessages = 1,
    IgnoresCancellation = 2,
    WrongCancellationException = 4,
    FragmentedStreamingToolCalls = 8,
    NoCallId = 16,
    IgnoresMaxTokens = 32,
    GetServiceThrows = 64,
    DisposeTwiceThrows = 128,
    NotThreadSafe = 256,
    NewMessageIdPerUpdate = 512,
    NoUsage = 1024,
    DropsHistory = 2048,
    IgnoresStreamCancellation = 4096,
}

/// <summary>An obedient in-memory "model" whose adapter can be broken on purpose.</summary>
public sealed class FakeChatClient(Defect defects = Defect.None) : IChatClient
{
    private int _inFlight;
    private bool _disposed;

    private bool Has(Defect d) => (defects & d) != 0;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        Enter(cancellationToken);
        try
        {
            await Task.Delay(5, CancellationToken.None);
            var list = messages as IList<ChatMessage> ?? messages.ToList();
            var (text, call, finish) = Answer(list, options);
            if (Has(Defect.MutatesMessages) && !list.IsReadOnly)
            {
                list.Add(new ChatMessage(ChatRole.Assistant, text ?? ""));
            }

            var message = call is null ? new ChatMessage(ChatRole.Assistant, text) : new ChatMessage(ChatRole.Assistant, [call]);
            return new ChatResponse(message)
            {
                FinishReason = finish,
                ModelId = "fake-1",
                ResponseId = "resp-1",
                RawRepresentation = new object(),
                Usage = Has(Defect.NoUsage) ? null : new UsageDetails { InputTokenCount = 10, OutputTokenCount = (text ?? "x").Split(' ').Length },
            };
        }
        finally
        {
            Interlocked.Decrement(ref _inFlight);
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Enter(cancellationToken);
        Interlocked.Decrement(ref _inFlight);
        var (text, call, finish) = Answer(messages.ToList(), options);
        var n = 0;
        string MessageId() => Has(Defect.NewMessageIdPerUpdate) ? $"m{n++}" : "m";

        if (call is not null)
        {
            if (Has(Defect.FragmentedStreamingToolCalls))
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant, [new FunctionCallContent(call.CallId, call.Name, new Dictionary<string, object?>())]) { MessageId = MessageId() };
            }

            yield return new ChatResponseUpdate(ChatRole.Assistant, [call]) { MessageId = MessageId(), FinishReason = ChatFinishReason.ToolCalls };
            yield break;
        }

        foreach (var word in text!.Split(' '))
        {
            if (!Has(Defect.IgnoresStreamCancellation))
            {
                cancellationToken.ThrowIfCancellationRequested();
            }

            await Task.Delay(1, CancellationToken.None);
            yield return new ChatResponseUpdate(ChatRole.Assistant, word + " ") { MessageId = MessageId() };
        }

        yield return new ChatResponseUpdate { Role = ChatRole.Assistant, MessageId = MessageId(), FinishReason = finish };
    }

    public object? GetService(Type serviceType, object? serviceKey = null)
    {
        if (Has(Defect.GetServiceThrows))
        {
            throw new InvalidOperationException("unknown service");
        }

        ArgumentNullException.ThrowIfNull(serviceType);
        return serviceKey is not null ? null
            : serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("fake", null, "fake-1")
            : serviceType.IsInstanceOfType(this) ? this
            : null;
    }

    public void Dispose()
    {
        if (_disposed && Has(Defect.DisposeTwiceThrows))
        {
            throw new ObjectDisposedException(nameof(FakeChatClient));
        }

        _disposed = true;
    }

    private void Enter(CancellationToken ct)
    {
        if (ct.IsCancellationRequested && !Has(Defect.IgnoresCancellation))
        {
            if (Has(Defect.WrongCancellationException))
            {
                throw new InvalidOperationException("request aborted");
            }

            ct.ThrowIfCancellationRequested();
        }

        if (Interlocked.Increment(ref _inFlight) > 1 && Has(Defect.NotThreadSafe))
        {
            Interlocked.Decrement(ref _inFlight);
            throw new InvalidOperationException("A request is already in progress.");
        }
    }

    private (string? Text, FunctionCallContent? Call, ChatFinishReason Finish) Answer(IList<ChatMessage> messages, ChatOptions? options)
    {
        var visible = Has(Defect.DropsHistory) ? messages.Skip(messages.Count - 1).ToList() : messages;
        var lastUser = visible.LastOrDefault(m => m.Role == ChatRole.User)?.Text ?? "";
        var system = string.Join(" ", visible.Where(m => m.Role == ChatRole.System).Select(m => m.Text));
        string text;

        if (visible.LastOrDefault()?.Role == ChatRole.Tool)
        {
            text = "It is " + visible.Last().Contents.OfType<FunctionResultContent>().First().Result;
        }
        else if (options?.Tools is { Count: > 0 } && lastUser.Contains("get_weather"))
        {
            var call = new FunctionCallContent(Has(Defect.NoCallId) ? "" : "call_1", "get_weather", new Dictionary<string, object?> { ["city"] = "Paris" });
            return (null, call, ChatFinishReason.ToolCalls);
        }
        else if (system.Contains("PINEAPPLE")) text = "PINEAPPLE";
        else if (lastUser.Contains("code word?")) text = visible.Any(m => m.Text.Contains("ZEBRA-7")) ? "ZEBRA-7" : "No idea.";
        else if (options?.ResponseFormat is ChatResponseFormatJson) text = "{\"answer\":4}";
        else if (lastUser.Contains("Count from 1 to 300")) text = string.Join(" ", Enumerable.Range(1, 300));
        else if (lastUser.Contains("story")) text = string.Join(" ", Enumerable.Repeat("The keeper lit the lamp.", 60));
        else text = "OK";

        if (options?.MaxOutputTokens is { } max && !Has(Defect.IgnoresMaxTokens) && text.Split(' ').Length > max)
        {
            return (string.Join(" ", text.Split(' ').Take(max)), null, ChatFinishReason.Length);
        }

        return (text, null, ChatFinishReason.Stop);
    }
}

public sealed class FakeEmbeddingGenerator(bool reverse = false, bool dropLast = false, bool ignoreDimensions = false) : IEmbeddingGenerator<string, Embedding<float>>
{
    public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var dims = ignoreDimensions ? 32 : options?.Dimensions ?? 32;
        var list = values.Select(v => new Embedding<float>(Embed(v, dims))).ToList();
        if (reverse) list.Reverse();
        if (dropLast && list.Count > 1) list.RemoveAt(list.Count - 1);
        return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(list) { Usage = new UsageDetails { InputTokenCount = 5 } });
    }

    public object? GetService(Type serviceType, object? serviceKey = null) =>
        serviceType == typeof(EmbeddingGeneratorMetadata) ? new EmbeddingGeneratorMetadata("fake", null, "fake-embed", 32) : serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose() { }

    private static float[] Embed(string text, int dims)
    {
        var v = new float[dims];
        for (var i = 0; i + 3 <= text.Length; i++)
        {
            v[(uint)HashCode.Combine(text[i], text[i + 1], text[i + 2]) % dims] += 1;
        }

        return v;
    }
}
