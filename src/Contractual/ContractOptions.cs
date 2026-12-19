using Microsoft.Extensions.AI;

namespace Contractual;

/// <summary>Options for a contract run.</summary>
public sealed class ContractOptions
{
    /// <summary>Check ids to skip, e.g. "CC010" when the provider has no tool calling.</summary>
    public ISet<string> Skip { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Run checks whose outcome depends on the model following instructions (system prompt, multi-turn memory, JSON mode).
    /// Their misses are reported as warnings, never failures. Default true.
    /// </summary>
    public bool RunModelDependentChecks { get; set; } = true;

    /// <summary>Time limit for one check. Default 60 seconds.</summary>
    public TimeSpan CheckTimeout { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Applied to every request, e.g. to set <see cref="ChatOptions.ModelId"/> or a low temperature.</summary>
    public Action<ChatOptions>? ConfigureChatOptions { get; set; }

    /// <summary>The provider supports tool calling. Default true; set false to skip tool checks.</summary>
    public bool SupportsTools { get; set; } = true;

    /// <summary>The provider supports streaming. Default true.</summary>
    public bool SupportsStreaming { get; set; } = true;

    /// <summary>Number of parallel requests in the concurrency check. Default 4.</summary>
    public int Concurrency { get; set; } = 4;

    /// <summary>Called after each check, e.g. to print progress.</summary>
    public Action<CheckResult>? OnResult { get; set; }
}
