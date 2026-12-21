<p align="center"><img src="https://raw.githubusercontent.com/Anilduz/Contractual/main/assets/contractual.png" width="120" alt="Contractual logo"></p>

# Contractual

**Contract tests for `IChatClient` and `IEmbeddingGenerator` implementations.**

**Documentation:** [anilduz.com/docs/contractual](https://anilduz.com/docs/contractual/)

[Microsoft.Extensions.AI](https://learn.microsoft.com/dotnet/ai/microsoft-extensions-ai) gives .NET one interface for every model provider. There are now dozens of adapters: official ones, community SDKs, and in-house wrappers around company gateways. The interface is easy to implement and easy to get subtly wrong. A broken adapter can ignore a cancelled token, merge streamed tool-call fragments badly, drop `MaxOutputTokens`, mutate the caller's `ChatOptions`, or throw from `GetService`. Problems like these only show up in production, under the middleware that depends on them.

Contractual runs the contract against your implementation in one call and gives you a report you can assert on with any test framework.

```csharp
[Fact]
public async Task Our_gateway_client_honours_the_IChatClient_contract()
{
    var report = await ChatClientContract.VerifyAsync(() => new GatewayChatClient(httpClient, "gpt-4.1-mini"));
    report.ThrowIfFailed();     // or ThrowIfFailed(treatWarningsAsErrors: true)
}
```

Example output for a broken adapter:

```
Contract report for GatewayChatClient (gateway, gpt-4.1-mini): 16 passed, 1 failed, 0 warnings, 0 skipped
  CC005 FAILED  Honors an already cancelled token: GetResponseAsync threw HttpRequestException for a cancelled token; expected OperationCanceledException
  ...
```

## Install

```bash
dotnet add package Contractual
```

It depends only on `Microsoft.Extensions.AI.Abstractions` (10.3 or later), so it runs alongside adapters built for 10.x or 11.x.

## Chat checks

| Id | Check | Fails when |
|----|-------|------------|
| CC001 | Returns an assistant answer | no messages, no assistant role, or empty text |
| CC002 | Fills response metadata | *(warning)* `FinishReason`, `ModelId`, `ResponseId` or `RawRepresentation` missing |
| CC003 | Reports token usage | *(warning)* `Usage` missing or zero |
| CC004 | Leaves caller's messages and options untouched | the message list, its contents or any `ChatOptions` property changed, streaming or not |
| CC005 | Honors an already cancelled token | it calls the model anyway, or throws something other than `OperationCanceledException` |
| CC006 | Streams one coherent message | no updates, non-assistant roles; *(warning)* updates combine into several messages (inconsistent `MessageId`) or carry no `FinishReason` |
| CC007 | Stops streaming when cancelled | *(warning)* keeps yielding updates after the token is cancelled |
| CC008 | Honors MaxOutputTokens | the answer is far longer than the limit; *(warning)* `FinishReason` is not `Length` |
| CC009 | Sends the system message | *(model-dependent warning)* the system instruction is ignored |
| CC010 | Sends the conversation history | *(model-dependent warning)* earlier turns are forgotten |
| CC011 | Returns well-formed tool calls | empty `CallId`, undeclared tool name, unparsed or missing arguments, parse errors, duplicate ids |
| CC012 | Accepts tool results | a history with `FunctionCallContent` + `FunctionResultContent` is rejected |
| CC013 | Streams tool calls whole and once | streamed fragments are surfaced separately or with missing ids/arguments |
| CC014 | Supports JSON response format | *(model-dependent warning)* `ChatResponseFormat.Json` produces non-JSON or a fenced code block; skipped on `NotSupportedException` |
| CC015 | Implements GetService correctly | unknown service types throw or return a value; *(warning)* no metadata, `IChatClient` not returning itself, `GetService(null)` not throwing `ArgumentNullException` |
| CC016 | Handles concurrent requests | parallel requests fail or return nothing |
| CC017 | Can be disposed twice | the second `Dispose` throws |

## Embedding checks

```csharp
var report = await EmbeddingGeneratorContract.VerifyAsync(() => new MyEmbeddingGenerator(...));
```

| Id | Check | Fails when |
|----|-------|------------|
| EG001 | Returns one embedding per input | wrong count, empty vectors, NaN/infinity |
| EG002 | Uses one dimension count, matching the metadata | mixed lengths, or lengths that contradict `DefaultModelDimensions` |
| EG003 | Keeps batch order | batch item *i* is not the embedding of input *i* |
| EG004 | Honors an already cancelled token | it completes, or throws something else |
| EG005 | Handles an empty batch | it returns embeddings; *(warning)* it throws |
| EG006 | Honors the Dimensions option | it returns other lengths; *(warning)* it silently ignores the option |
| EG007 | Implements GetService correctly | unknown service types throw or return a value |
| EG008 | Handles concurrent requests | parallel requests fail |
| EG009 | Can be disposed twice | the second `Dispose` throws |

Every check also reports **binary incompatibility**: when an adapter was compiled against a different `Microsoft.Extensions.AI.Abstractions` and hits a `MissingMethodException`, the report says so instead of showing a confusing stack trace.

## Options

```csharp
var options = new ContractOptions
{
    SupportsTools = false,                     // skip CC011-CC013
    RunModelDependentChecks = false,           // skip CC009, CC010, CC014 (e.g. in CI with a tiny local model)
    ConfigureChatOptions = o => o.ModelId = "llama3.2",
    CheckTimeout = TimeSpan.FromSeconds(30),
    OnResult = r => output.WriteLine(r.ToString()),
};
options.Skip.Add("CC016");                     // skip any check by id

var report = await ChatClientContract.VerifyAsync(factory, options);
```

`report.ToMarkdown()` renders a table for a GitHub job summary.

## Proof: real adapters, local stub servers

[`samples/RealAdapters`](samples/RealAdapters) starts local HTTP servers that speak the OpenAI, Ollama and Anthropic wire protocols and play a perfectly obedient model. The real adapters run against them, so anything the report flags comes from the adapter, not the model. CI runs this sample on every push.

| Adapter | Result |
|---------|--------|
| `Microsoft.Extensions.AI.OpenAI` 11.1 chat | 17/17 passed |
| `Microsoft.Extensions.AI.OpenAI` 11.1 embeddings | passed; warnings: no `DefaultModelDimensions`, empty batch throws `ArgumentException` |
| `OllamaSharp` 5.5.6 chat | passed; warning: `GetService(null)` does not throw |
| `OllamaSharp` 5.5.6 embeddings | passed; warning: no `DefaultModelDimensions` |
| `Anthropic` (official) 13.23 chat | passed; warning: `ChatResponseFormat.Json` without a schema is not sent |
| `Anthropic.SDK` 5.10 on Microsoft.Extensions.AI **10.3** ([`samples/RealAdapters.Meai10`](samples/RealAdapters.Meai10)) | passed; warnings: JSON format, `GetService(null)` |
| `Anthropic.SDK` 5.10 on Microsoft.Extensions.AI **11.1** | **every request fails**: the package was compiled against 10.3 and calls `HostedMcpServerTool.AuthorizationToken`, which 11.x no longer has |

That last row is the kind of problem the kit exists for. Contractual itself caught a bug while being built this way: its first version reported `OpenAIChatClient` as mutating `ChatOptions.AdditionalProperties`, which turned out to be Contractual comparing boxed `KeyValuePair` values by identity. That is fixed and covered by the stub run.

## Build

```bash
dotnet test Contractual.slnx
dotnet run --project samples/RealAdapters
```

## Türkçe

Türkçe özet ve kurulum: [anilduz.com/docs/contractual/turkce.html](https://anilduz.com/docs/contractual/turkce.html)

**Contractual**, `IChatClient` ve `IEmbeddingGenerator` (Microsoft.Extensions.AI) uygulamaları için hazır bir sözleşme testi kitidir. Tek satırla 17 sohbet ve 9 embedding kontrolü çalıştırır. Kontroller şunları kapsar: iptal edilmiş token'a uyma, streaming'in tek mesaj olarak birleşmesi, tool çağrısı ID'leri, `MaxOutputTokens`, kullanıcının `ChatOptions` nesnesinin değiştirilmemesi, `GetService` sözleşmesi, eşzamanlı istekler ve batch sırası. Sonuçlar her test framework'ünde kullanılabilen bir rapor olarak döner.

Kendi gateway'ini ya da şirket içi bir sağlayıcıyı `IChatClient` olarak sarmalayan ekipler için yazıldı. OpenAI, Ollama ve Anthropic adaptörlerine karşı yerel stub sunucularla denendi. Bu denemede `Anthropic.SDK` 5.10'un Microsoft.Extensions.AI 11 ile kullanıldığında her istekte çöktüğü ortaya çıktı.

## License

MIT
