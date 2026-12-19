using System.Diagnostics;
using System.Text;

namespace Contractual;

/// <summary>Outcome of one check.</summary>
public enum CheckStatus
{
    /// <summary>The implementation meets the contract.</summary>
    Passed,
    /// <summary>The implementation breaks the contract.</summary>
    Failed,
    /// <summary>Allowed by the contract but likely to surprise callers, or a model-dependent check that did not hold.</summary>
    Warning,
    /// <summary>Not run: disabled, or the capability is not supported.</summary>
    Skipped,
}

/// <summary>Result of one check.</summary>
/// <param name="Id">Stable id, e.g. CC005.</param>
/// <param name="Name">Short name.</param>
/// <param name="Status">Outcome.</param>
/// <param name="Message">What was observed.</param>
/// <param name="Duration">How long the check took.</param>
public sealed record CheckResult(string Id, string Name, CheckStatus Status, string Message, TimeSpan Duration)
{
    /// <inheritdoc />
    public override string ToString() => $"{Id} {Status.ToString().ToUpperInvariant(),-7} {Name}: {Message}";
}

/// <summary>Thrown by <see cref="ContractReport.ThrowIfFailed"/>.</summary>
public sealed class ContractViolationException : Exception
{
    /// <summary>Creates the exception.</summary>
    public ContractViolationException(ContractReport report) : base(report.ToString()) => Report = report;

    /// <summary>The report.</summary>
    public ContractReport Report { get; }
}

/// <summary>All check results for one implementation.</summary>
public sealed class ContractReport
{
    internal ContractReport(string subject, IReadOnlyList<CheckResult> results)
    {
        Subject = subject;
        Results = results;
    }

    /// <summary>The implementation that was checked.</summary>
    public string Subject { get; }

    /// <summary>Results in check order.</summary>
    public IReadOnlyList<CheckResult> Results { get; }

    /// <summary>Failed checks.</summary>
    public IEnumerable<CheckResult> Failures => Results.Where(r => r.Status == CheckStatus.Failed);

    /// <summary>Warnings.</summary>
    public IEnumerable<CheckResult> Warnings => Results.Where(r => r.Status == CheckStatus.Warning);

    /// <summary>True when no check failed.</summary>
    public bool Passed => !Failures.Any();

    /// <summary>The result of one check by id.</summary>
    public CheckResult this[string id] => Results.Single(r => r.Id == id);

    /// <summary>Throws <see cref="ContractViolationException"/> when a check failed (and, optionally, on warnings).</summary>
    public void ThrowIfFailed(bool treatWarningsAsErrors = false)
    {
        if (!Passed || (treatWarningsAsErrors && Warnings.Any()))
        {
            throw new ContractViolationException(this);
        }
    }

    /// <summary>A Markdown table, e.g. for a GitHub job summary.</summary>
    public string ToMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"### Contract report: {Subject}").AppendLine();
        sb.AppendLine("| Check | Status | Details |").AppendLine("|---|---|---|");
        foreach (var r in Results)
        {
            var icon = r.Status switch { CheckStatus.Passed => "✅", CheckStatus.Failed => "❌", CheckStatus.Warning => "⚠️", _ => "⏭️" };
            sb.AppendLine($"| {r.Id} {r.Name} | {icon} {r.Status} | {r.Message.Replace("|", "\\|").Replace("\n", " ")} |");
        }

        return sb.ToString();
    }

    /// <inheritdoc />
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Contract report for {Subject}: {Results.Count(r => r.Status == CheckStatus.Passed)} passed, {Failures.Count()} failed, {Warnings.Count()} warnings, {Results.Count(r => r.Status == CheckStatus.Skipped)} skipped");
        foreach (var r in Results)
        {
            sb.AppendLine("  " + r);
        }

        return sb.ToString();
    }
}

/// <summary>Raised inside a check to end it with a status.</summary>
internal sealed class CheckOutcome(CheckStatus status, string message) : Exception(message)
{
    public CheckStatus Status { get; } = status;
}

internal static class Outcome
{
    public static CheckOutcome Fail(string message) => new(CheckStatus.Failed, message);
    public static CheckOutcome Warn(string message) => new(CheckStatus.Warning, message);
    public static CheckOutcome Skip(string message) => new(CheckStatus.Skipped, message);

    public static void Require(bool condition, string failure)
    {
        if (!condition)
        {
            throw Fail(failure);
        }
    }

    public static void Expect(bool condition, string warning)
    {
        if (!condition)
        {
            throw Warn(warning);
        }
    }
}

internal sealed record Check(string Id, string Name, Func<CancellationToken, Task<string>> Run, bool ModelDependent = false);

internal static class CheckRunner
{
    public static async Task<ContractReport> RunAsync(string subject, IEnumerable<Check> checks, ContractOptions options, CancellationToken cancellationToken)
    {
        var results = new List<CheckResult>();
        foreach (var check in checks)
        {
            if (options.Skip.Contains(check.Id) || (check.ModelDependent && !options.RunModelDependentChecks))
            {
                results.Add(new CheckResult(check.Id, check.Name, CheckStatus.Skipped, "disabled", TimeSpan.Zero));
                continue;
            }

            var watch = Stopwatch.StartNew();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(options.CheckTimeout);
            CheckResult result;
            try
            {
                var message = await check.Run(timeout.Token).WaitAsync(options.CheckTimeout + TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                result = new CheckResult(check.Id, check.Name, CheckStatus.Passed, message, watch.Elapsed);
            }
            catch (CheckOutcome outcome)
            {
                result = new CheckResult(check.Id, check.Name, outcome.Status, outcome.Message, watch.Elapsed);
            }
            catch (TimeoutException)
            {
                result = new CheckResult(check.Id, check.Name, CheckStatus.Failed, $"did not finish within {options.CheckTimeout.TotalSeconds:0}s", watch.Elapsed);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                result = new CheckResult(check.Id, check.Name, CheckStatus.Failed, $"did not finish within {options.CheckTimeout.TotalSeconds:0}s", watch.Elapsed);
            }
            catch (Exception ex) when (ex is MissingMethodException or MissingFieldException or TypeLoadException)
            {
                var meai = typeof(Microsoft.Extensions.AI.IChatClient).Assembly.GetName().Version;
                result = new CheckResult(check.Id, check.Name, CheckStatus.Failed,
                    $"binary incompatible with Microsoft.Extensions.AI.Abstractions {meai}: the implementation was compiled against a different version ({ex.GetType().Name}: {ex.Message})",
                    watch.Elapsed);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                result = new CheckResult(check.Id, check.Name, CheckStatus.Failed, $"threw {ex.GetType().Name}: {ex.Message}", watch.Elapsed);
            }

            results.Add(result);
            options.OnResult?.Invoke(result);
        }

        return new ContractReport(subject, results);
    }
}
