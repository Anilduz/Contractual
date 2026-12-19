using Contractual;
using RealAdapters;

var (app, baseUrl) = await StubServers.StartAsync();

// Anthropic.SDK needs the model id on every request.
var options = new ContractOptions
{
    CheckTimeout = TimeSpan.FromSeconds(20),
    ConfigureChatOptions = o => { o.ModelId = "claude-stub"; o.MaxOutputTokens = 1024; },
};

var report = await ChatClientContract.VerifyAsync(
    () => new Anthropic.SDK.AnthropicClient(new Anthropic.SDK.APIAuthentication("stub")) { ApiUrlFormat = baseUrl + "/{0}/{1}" }.Messages,
    options);

Console.WriteLine(args.Contains("--markdown") ? report.ToMarkdown() : report.ToString());
await app.StopAsync();
return report.Passed ? 0 : 1;
