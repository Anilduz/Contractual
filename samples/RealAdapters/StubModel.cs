namespace RealAdapters;

/// <summary>A perfectly obedient fake model shared by both stub servers.</summary>
internal static class StubModel
{
    public sealed record Turn(string Role, string Text, string? ToolResult);

    public sealed record Reply(string? Text, (string Name, string ArgumentsJson)? ToolCall, string FinishReason, int PromptTokens, int CompletionTokens);

    public static Reply Answer(IReadOnlyList<Turn> turns, bool hasTools, bool json, int? maxTokens)
    {
        var system = string.Join(" ", turns.Where(t => t.Role == "system").Select(t => t.Text));
        var lastUser = turns.LastOrDefault(t => t.Role == "user")?.Text ?? "";
        var promptTokens = turns.Sum(t => Words(t.Text) + Words(t.ToolResult ?? "")) + 3;
        string text;

        if (turns.LastOrDefault() is { Role: "tool" } tool)
        {
            text = $"The weather is {tool.ToolResult}.";
        }
        else if (hasTools && lastUser.Contains("get_weather", StringComparison.Ordinal))
        {
            return new Reply(null, ("get_weather", "{\"city\":\"Paris\"}"), "tool_calls", promptTokens, 9);
        }
        else if (system.Contains("PINEAPPLE", StringComparison.Ordinal))
        {
            text = "PINEAPPLE";
        }
        else if (lastUser.Contains("code word?", StringComparison.Ordinal))
        {
            text = turns.Any(t => t.Text.Contains("ZEBRA-7", StringComparison.Ordinal)) ? "ZEBRA-7" : "I do not know.";
        }
        else if (json)
        {
            text = "{\"answer\":4}";
        }
        else if (lastUser.Contains("Count from 1 to 300", StringComparison.Ordinal))
        {
            text = string.Join("\n", Enumerable.Range(1, 300));
        }
        else if (lastUser.Contains("Count from 1 to 5", StringComparison.Ordinal))
        {
            text = "1 2 3 4 5";
        }
        else if (lastUser.Contains("story", StringComparison.Ordinal))
        {
            text = string.Join(" ", Enumerable.Repeat("The keeper climbed the stairs and lit the lamp again.", 40));
        }
        else if (lastUser.StartsWith("Reply with the number", StringComparison.Ordinal))
        {
            text = new string(lastUser.Where(char.IsDigit).ToArray());
        }
        else
        {
            text = "OK";
        }

        var finish = "stop";
        if (maxTokens is { } max && Words(text) > max)
        {
            text = string.Join(" ", text.Split(' ', '\n').Take(max));
            finish = "length";
        }

        return new Reply(text, null, finish, promptTokens, Words(text));
    }

    public static float[] Embed(string text, int dims)
    {
        // Deterministic pseudo-embedding: bag of character trigrams hashed into `dims` buckets, normalised.
        var v = new float[dims];
        var t = $"  {text.ToLowerInvariant()} ";
        for (var i = 0; i + 3 <= t.Length; i++)
        {
            var h = (uint)HashCode.Combine(t[i], t[i + 1], t[i + 2]);
            v[h % dims] += 1;
        }

        var norm = MathF.Sqrt(v.Sum(x => x * x));
        return v.Select(x => x / norm).ToArray();
    }

    public static IEnumerable<string> Chunks(string text)
    {
        // Split into word-sized pieces, keeping separators, like a tokenizer would.
        var start = 0;
        for (var i = 1; i <= text.Length; i++)
        {
            if (i == text.Length || text[i] is ' ' or '\n')
            {
                yield return text[start..i];
                start = i;
            }
        }
    }

    private static int Words(string text) => text.Split([' ', '\n'], StringSplitOptions.RemoveEmptyEntries).Length;
}
