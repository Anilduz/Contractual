using Xunit;

namespace Contractual.Tests;

public class ChatContractTests
{
    private static readonly ContractOptions Fast = new() { CheckTimeout = TimeSpan.FromSeconds(10) };

    [Fact]
    public async Task Correct_client_passes_every_check()
    {
        var report = await ChatClientContract.VerifyAsync(() => new FakeChatClient(), Fast);
        Assert.True(report.Passed, report.ToString());
        Assert.Empty(report.Warnings);
        Assert.Equal(ChatClientContract.Checks.Count, report.Results.Count);
        report.ThrowIfFailed(treatWarningsAsErrors: true);
    }

    [Theory]
    [InlineData(Defect.MutatesMessages, "CC004")]
    [InlineData(Defect.IgnoresCancellation, "CC005")]
    [InlineData(Defect.WrongCancellationException, "CC005")]
    [InlineData(Defect.FragmentedStreamingToolCalls, "CC013")]
    [InlineData(Defect.NoCallId, "CC011")]
    [InlineData(Defect.IgnoresMaxTokens, "CC008")]
    [InlineData(Defect.GetServiceThrows, "CC015")]
    [InlineData(Defect.DisposeTwiceThrows, "CC017")]
    [InlineData(Defect.NotThreadSafe, "CC016")]
    public async Task Each_defect_fails_its_check(Defect defect, string check)
    {
        var report = await ChatClientContract.VerifyAsync(() => new FakeChatClient(defect), Fast);
        Assert.Equal(CheckStatus.Failed, report[check].Status);
        Assert.Throws<ContractViolationException>(() => report.ThrowIfFailed());
    }

    [Theory]
    [InlineData(Defect.NewMessageIdPerUpdate, "CC006")]
    [InlineData(Defect.NoUsage, "CC003")]
    [InlineData(Defect.DropsHistory, "CC010")]
    [InlineData(Defect.IgnoresStreamCancellation, "CC007")]
    public async Task Soft_defects_are_warnings(Defect defect, string check)
    {
        var report = await ChatClientContract.VerifyAsync(() => new FakeChatClient(defect), Fast);
        Assert.Equal(CheckStatus.Warning, report[check].Status);
        Assert.True(report.Passed, report.ToString());
    }

    [Fact]
    public async Task Skips_and_capabilities_are_respected()
    {
        var options = new ContractOptions { SupportsTools = false, RunModelDependentChecks = false };
        options.Skip.Add("CC016");
        var report = await ChatClientContract.VerifyAsync(() => new FakeChatClient(Defect.NoCallId | Defect.NotThreadSafe), options);

        Assert.True(report.Passed, report.ToString());
        Assert.All(new[] { "CC009", "CC010", "CC011", "CC012", "CC013", "CC014", "CC016" }, id => Assert.Equal(CheckStatus.Skipped, report[id].Status));
    }

    [Fact]
    public async Task Markdown_report_lists_every_check()
    {
        var report = await ChatClientContract.VerifyAsync(() => new FakeChatClient(Defect.NoCallId), Fast);
        var md = report.ToMarkdown();
        Assert.Contains("| CC011 Returns well-formed tool calls | ❌ Failed |", md);
        Assert.Equal(ChatClientContract.Checks.Count, md.Split('\n').Count(l => l.StartsWith("| CC", StringComparison.Ordinal)));
    }
}

public class EmbeddingContractTests
{
    [Fact]
    public async Task Correct_generator_passes()
    {
        var report = await EmbeddingGeneratorContract.VerifyAsync(() => new FakeEmbeddingGenerator());
        Assert.True(report.Passed, report.ToString());
        Assert.Empty(report.Warnings);
    }

    [Fact]
    public async Task Reordered_batch_fails() =>
        Assert.Equal(CheckStatus.Failed, (await EmbeddingGeneratorContract.VerifyAsync(() => new FakeEmbeddingGenerator(reverse: true)))["EG003"].Status);

    [Fact]
    public async Task Missing_embedding_fails() =>
        Assert.Equal(CheckStatus.Failed, (await EmbeddingGeneratorContract.VerifyAsync(() => new FakeEmbeddingGenerator(dropLast: true)))["EG001"].Status);

    [Fact]
    public async Task Ignored_dimensions_warns() =>
        Assert.Equal(CheckStatus.Warning, (await EmbeddingGeneratorContract.VerifyAsync(() => new FakeEmbeddingGenerator(ignoreDimensions: true)))["EG006"].Status);
}

public class BinaryCompatibilityTests
{
    private sealed class BrokenBuild : IChatClientStub
    {
        public override Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new MissingMethodException("Method not found: 'System.String Microsoft.Extensions.AI.HostedMcpServerTool.get_AuthorizationToken()'.");
    }

    [Fact]
    public async Task Missing_methods_are_reported_as_version_mismatch()
    {
        var report = await ChatClientContract.VerifyAsync(() => new BrokenBuild());
        Assert.Contains("binary incompatible with Microsoft.Extensions.AI.Abstractions", report["CC001"].Message);
    }
}

public abstract class IChatClientStub : Microsoft.Extensions.AI.IChatClient
{
    public abstract Task<Microsoft.Extensions.AI.ChatResponse> GetResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default);

    public virtual IAsyncEnumerable<Microsoft.Extensions.AI.ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<Microsoft.Extensions.AI.ChatMessage> messages, Microsoft.Extensions.AI.ChatOptions? options = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public object? GetService(Type serviceType, object? serviceKey = null) => null;

    public void Dispose() { }
}
