using System.Collections;
using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace Contractual;

/// <summary>Captures caller-owned inputs so a check can tell whether the implementation changed them.</summary>
internal static class Snapshot
{
    public static string Of(IList<ChatMessage> messages, ChatOptions? options)
    {
        var parts = new List<string> { $"messages.Count={messages.Count}" };
        for (var i = 0; i < messages.Count; i++)
        {
            var m = messages[i];
            parts.Add($"messages[{i}]#{RuntimeHelpers(m)} role={m.Role} contents={m.Contents.Count} text={JsonSerializer.Serialize(m.Text)}");
            for (var j = 0; j < m.Contents.Count; j++)
            {
                parts.Add($"messages[{i}].Contents[{j}]#{RuntimeHelpers(m.Contents[j])} {m.Contents[j].GetType().Name}");
            }
        }

        if (options is not null)
        {
            foreach (var p in typeof(ChatOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanRead && p.GetIndexParameters().Length == 0))
            {
                parts.Add($"options.{p.Name}={Describe(p.GetValue(options))}");
            }
        }

        return string.Join("\n", parts);
    }

    public static string Diff(string before, string after)
    {
        var a = before.Split('\n');
        var b = after.Split('\n');
        var changed = a.Except(b).Select(l => l.Split('=')[0].Split('#')[0]).Concat(b.Except(a).Select(l => l.Split('=')[0].Split('#')[0])).Distinct().Take(5);
        return string.Join(", ", changed);
    }

    private static string Describe(object? value) => value switch
    {
        null => "null",
        string s => JsonSerializer.Serialize(s),
        IDictionary d => $"dict({d.Count}:{string.Join(",", d.Keys.Cast<object>().Select(k => k.ToString()).OrderBy(k => k, StringComparer.Ordinal))})",
        IEnumerable<KeyValuePair<string, object?>> kv => $"dict({string.Join(",", kv.Select(p => p.Key + ":" + Describe(p.Value)).OrderBy(k => k, StringComparer.Ordinal))})",
        IEnumerable e => $"list({string.Join(",", e.Cast<object?>().Select(Item))})",
        _ when value.GetType().IsValueType => value.ToString() ?? "",
        _ => value.GetType().Name + "#" + RuntimeHelpers(value),
    };

    // Value-type items are boxed anew on every enumeration, so compare them by value, not identity.
    private static string Item(object? x) =>
        x is null ? "null" : x.GetType().IsValueType || x is string ? x.ToString() ?? "" : x.GetType().Name + "#" + RuntimeHelpers(x);

    private static int RuntimeHelpers(object o) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(o);
}
