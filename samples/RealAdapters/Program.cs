using System.ClientModel;
using Contractual;
using Microsoft.Extensions.AI;
using OllamaSharp;
using OpenAI;
using RealAdapters;

var (app, baseUrl) = await StubServers.StartAsync();
Console.Error.WriteLine($"stub servers on {baseUrl}");

var options = new ContractOptions { CheckTimeout = TimeSpan.FromSeconds(20) };
var reports = new List<ContractReport>
{
    await ChatClientContract.VerifyAsync(
        () => new OpenAIClient(new ApiKeyCredential("stub"), new OpenAIClientOptions { Endpoint = new Uri(baseUrl + "/v1") })
            .GetChatClient("gpt-stub").AsIChatClient(),
        options),
    await EmbeddingGeneratorContract.VerifyAsync(
        () => new OpenAIClient(new ApiKeyCredential("stub"), new OpenAIClientOptions { Endpoint = new Uri(baseUrl + "/v1") })
            .GetEmbeddingClient("embed-stub").AsIEmbeddingGenerator(),
        options),
    await ChatClientContract.VerifyAsync(() => new OllamaApiClient(new Uri(baseUrl), "llama-stub"), options),
    await EmbeddingGeneratorContract.VerifyAsync(() => new OllamaApiClient(new Uri(baseUrl), "embed-stub"), options),
    await ChatClientContract.VerifyAsync(
        () => new Anthropic.AnthropicClient(new Anthropic.Core.ClientOptions { BaseUrl = baseUrl, ApiKey = "stub" }).AsIChatClient("claude-stub", 1024),
        options),
};

foreach (var report in reports)
{
    Console.WriteLine(args.Contains("--markdown") ? report.ToMarkdown() : report.ToString());
}

await app.StopAsync();
return reports.All(r => r.Passed) ? 0 : 1;
