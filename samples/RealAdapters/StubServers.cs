using System.Text.Json.Nodes;

namespace RealAdapters;

/// <summary>OpenAI, Ollama and Anthropic wire-protocol stubs backed by <see cref="StubModel"/>.</summary>
internal static class StubServers
{
    public static async Task<(WebApplication App, string BaseUrl)> StartAsync()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        Map(app);
        await app.StartAsync();
        return (app, app.Urls.First());
    }

    private static void Map(WebApplication app)
    {
        // ---------------- OpenAI-compatible stub ----------------
        app.MapPost("/v1/chat/completions", async (HttpContext http) =>
        {
            var req = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            var turns = new List<StubModel.Turn>();
            foreach (var m in req["messages"]!.AsArray())
            {
                var role = (string)m!["role"]!;
                var content = m["content"] switch
                {
                    JsonValue v => (string?)v ?? "",
                    JsonArray parts => string.Concat(parts.Select(p => (string?)p?["text"] ?? "")),
                    _ => "",
                };
                turns.Add(new(role, content, role == "tool" ? content : null));
            }

            var hasTools = req["tools"] is JsonArray { Count: > 0 };
            var json = (string?)req["response_format"]?["type"] is "json_object" or "json_schema";
            var max = (int?)req["max_completion_tokens"] ?? (int?)req["max_tokens"];
            var reply = StubModel.Answer(turns, hasTools, json, max);
            var id = "chatcmpl-" + Guid.NewGuid().ToString("N")[..12];
            var model = (string?)req["model"] ?? "stub";
            var usage = new JsonObject { ["prompt_tokens"] = reply.PromptTokens, ["completion_tokens"] = reply.CompletionTokens, ["total_tokens"] = reply.PromptTokens + reply.CompletionTokens };
            var callId = "call_" + Guid.NewGuid().ToString("N")[..8];

            if ((bool?)req["stream"] != true)
            {
                var message = new JsonObject { ["role"] = "assistant", ["content"] = reply.Text };
                if (reply.ToolCall is { } tc)
                {
                    message["tool_calls"] = new JsonArray(new JsonObject { ["id"] = callId, ["type"] = "function", ["function"] = new JsonObject { ["name"] = tc.Name, ["arguments"] = tc.ArgumentsJson } });
                }

                return Results.Json(new JsonObject
                {
                    ["id"] = id, ["object"] = "chat.completion", ["created"] = 1766000000, ["model"] = model,
                    ["choices"] = new JsonArray(new JsonObject { ["index"] = 0, ["message"] = message, ["finish_reason"] = reply.FinishReason }),
                    ["usage"] = usage,
                });
            }

            http.Response.ContentType = "text/event-stream";
            async Task Send(JsonObject delta, string? finish = null, JsonObject? usageNode = null, bool noChoices = false)
            {
                var chunk = new JsonObject { ["id"] = id, ["object"] = "chat.completion.chunk", ["created"] = 1766000000, ["model"] = model };
                chunk["choices"] = noChoices ? new JsonArray() : new JsonArray(new JsonObject { ["index"] = 0, ["delta"] = delta, ["finish_reason"] = finish });
                if (usageNode is not null) chunk["usage"] = usageNode;
                await http.Response.WriteAsync("data: " + chunk.ToJsonString() + "\n\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                await Task.Delay(2, http.RequestAborted);
            }

            await Send(new JsonObject { ["role"] = "assistant", ["content"] = "" });
            if (reply.ToolCall is { } call)
            {
                await Send(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = 0, ["id"] = callId, ["type"] = "function", ["function"] = new JsonObject { ["name"] = call.Name, ["arguments"] = "" } }) });
                foreach (var piece in call.ArgumentsJson.Chunk(5).Select(c => new string(c)))
                {
                    await Send(new JsonObject { ["tool_calls"] = new JsonArray(new JsonObject { ["index"] = 0, ["function"] = new JsonObject { ["arguments"] = piece } }) });
                }
            }
            else
            {
                foreach (var piece in StubModel.Chunks(reply.Text!))
                {
                    await Send(new JsonObject { ["content"] = piece });
                }
            }

            await Send(new JsonObject(), reply.FinishReason);
            if ((bool?)req["stream_options"]?["include_usage"] == true)
            {
                await Send(new JsonObject(), usageNode: usage, noChoices: true);
            }

            await http.Response.WriteAsync("data: [DONE]\n\n", http.RequestAborted);
            return Results.Empty;
        });

        app.MapPost("/v1/embeddings", async (HttpContext http) =>
        {
            var req = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            var inputs = req["input"] is JsonArray arr ? arr.Select(x => (string)x!).ToList() : [(string)req["input"]!];
            var dims = (int?)req["dimensions"] ?? 64;
            var base64 = (string?)req["encoding_format"] == "base64";
            var data = new JsonArray();
            for (var i = 0; i < inputs.Count; i++)
            {
                var v = StubModel.Embed(inputs[i], dims);
                JsonNode embedding = base64
                    ? JsonValue.Create(Convert.ToBase64String(v.SelectMany(BitConverter.GetBytes).ToArray()))
                    : new JsonArray(v.Select(x => (JsonNode)JsonValue.Create(x)!).ToArray());
                data.Add(new JsonObject { ["object"] = "embedding", ["index"] = i, ["embedding"] = embedding });
            }

            var tokens = inputs.Sum(s => s.Split(' ').Length);
            return Results.Json(new JsonObject { ["object"] = "list", ["data"] = data, ["model"] = (string?)req["model"] ?? "stub", ["usage"] = new JsonObject { ["prompt_tokens"] = tokens, ["total_tokens"] = tokens } });
        });

        // ---------------- Ollama-compatible stub ----------------
        app.MapPost("/api/chat", async (HttpContext http) =>
        {
            var req = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            var turns = req["messages"]!.AsArray()
                .Select(m => new StubModel.Turn((string)m!["role"]!, (string?)m["content"] ?? "", (string)m["role"]! == "tool" ? (string?)m["content"] : null))
                .ToList();
            var hasTools = req["tools"] is JsonArray { Count: > 0 };
            var json = req["format"] is not null;
            var max = (int?)req["options"]?["num_predict"];
            var reply = StubModel.Answer(turns, hasTools, json, max);
            var model = (string?)req["model"] ?? "stub";
            var stream = (bool?)req["stream"] ?? true;

            JsonObject Line(JsonObject message, bool done) => new()
            {
                ["model"] = model, ["created_at"] = "2026-12-19T00:00:00Z", ["message"] = message, ["done"] = done,
            };

            JsonObject Final()
            {
                var f = Line(new JsonObject { ["role"] = "assistant", ["content"] = "" }, true);
                f["done_reason"] = reply.FinishReason == "length" ? "length" : "stop";
                f["prompt_eval_count"] = reply.PromptTokens;
                f["eval_count"] = reply.CompletionTokens;
                return f;
            }

            JsonObject ToolMessage(string content) => new()
            {
                ["role"] = "assistant", ["content"] = content,
                ["tool_calls"] = new JsonArray(new JsonObject { ["function"] = new JsonObject { ["name"] = reply.ToolCall!.Value.Name, ["arguments"] = JsonNode.Parse(reply.ToolCall.Value.ArgumentsJson) } }),
            };

            if (!stream)
            {
                var message = reply.ToolCall is not null ? ToolMessage("") : new JsonObject { ["role"] = "assistant", ["content"] = reply.Text };
                var whole = Final();
                whole["message"] = message;
                return Results.Json(whole);
            }

            http.Response.ContentType = "application/x-ndjson";
            async Task Write(JsonObject line)
            {
                await http.Response.WriteAsync(line.ToJsonString() + "\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                await Task.Delay(2, http.RequestAborted);
            }

            if (reply.ToolCall is not null)
            {
                await Write(Line(ToolMessage(""), false));
            }
            else
            {
                foreach (var piece in StubModel.Chunks(reply.Text!))
                {
                    await Write(Line(new JsonObject { ["role"] = "assistant", ["content"] = piece }, false));
                }
            }

            await Write(Final());
            return Results.Empty;
        });

        app.MapPost("/api/embed", async (HttpContext http) =>
        {
            var req = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            var inputs = req["input"] is JsonArray arr ? arr.Select(x => (string)x!).ToList() : [(string)req["input"]!];
            var dims = (int?)req["dimensions"] ?? 64;
            var embeddings = new JsonArray(inputs.Select(s => (JsonNode)new JsonArray(StubModel.Embed(s, dims).Select(x => (JsonNode)JsonValue.Create(x)!).ToArray())).ToArray());
            return Results.Json(new JsonObject { ["model"] = (string?)req["model"] ?? "stub", ["embeddings"] = embeddings, ["prompt_eval_count"] = inputs.Count * 5 });
        });

        // ---------------- Anthropic-compatible stub ----------------
        app.MapPost("/v1/messages", async (HttpContext http) =>
        {
            var req = (await JsonNode.ParseAsync(http.Request.Body))!.AsObject();
            static string BlockText(JsonNode? content) => content switch
            {
                JsonValue v => (string?)v ?? "",
                JsonArray blocks => string.Concat(blocks.Select(b => (string?)b?["type"] == "text" ? (string?)b["text"] ?? "" : "")),
                _ => "",
            };

            var turns = new List<StubModel.Turn>();
            if (req["system"] is { } sys)
            {
                turns.Add(new("system", BlockText(sys), null));
            }

            foreach (var m in req["messages"]!.AsArray())
            {
                var role = (string)m!["role"]!;
                if (m["content"] is JsonArray blocks && blocks.FirstOrDefault(b => (string?)b?["type"] == "tool_result") is { } result)
                {
                    var text = BlockText(result["content"]);
                    turns.Add(new("tool", text, text));
                    continue;
                }

                turns.Add(new(role, BlockText(m["content"]), null));
            }

            var hasTools = req["tools"] is JsonArray { Count: > 0 };
            var json = req["output_format"] is not null;
            var reply = StubModel.Answer(turns, hasTools, json, (int?)req["max_tokens"]);
            var stop = reply.FinishReason switch { "length" => "max_tokens", "tool_calls" => "tool_use", _ => "end_turn" };
            var id = "msg_" + Guid.NewGuid().ToString("N")[..12];
            var toolId = "toolu_" + Guid.NewGuid().ToString("N")[..10];
            var model = (string?)req["model"] ?? "claude-stub";

            if ((bool?)req["stream"] != true)
            {
                var content = new JsonArray();
                if (reply.ToolCall is { } tc)
                {
                    content.Add(new JsonObject { ["type"] = "tool_use", ["id"] = toolId, ["name"] = tc.Name, ["input"] = JsonNode.Parse(tc.ArgumentsJson) });
                }
                else
                {
                    content.Add(new JsonObject { ["type"] = "text", ["text"] = reply.Text });
                }

                return Results.Json(new JsonObject
                {
                    ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model, ["content"] = content,
                    ["stop_reason"] = stop, ["stop_sequence"] = null,
                    ["usage"] = new JsonObject { ["input_tokens"] = reply.PromptTokens, ["output_tokens"] = reply.CompletionTokens },
                });
            }

            http.Response.ContentType = "text/event-stream";
            async Task Event(string name, JsonObject data)
            {
                data["type"] = name;
                await http.Response.WriteAsync($"event: {name}\ndata: {data.ToJsonString()}\n\n", http.RequestAborted);
                await http.Response.Body.FlushAsync(http.RequestAborted);
                await Task.Delay(2, http.RequestAborted);
            }

            await Event("message_start", new JsonObject { ["message"] = new JsonObject { ["id"] = id, ["type"] = "message", ["role"] = "assistant", ["model"] = model, ["content"] = new JsonArray(), ["stop_reason"] = null, ["stop_sequence"] = null, ["usage"] = new JsonObject { ["input_tokens"] = reply.PromptTokens, ["output_tokens"] = 1 } } });
            if (reply.ToolCall is { } call)
            {
                await Event("content_block_start", new JsonObject { ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "tool_use", ["id"] = toolId, ["name"] = call.Name, ["input"] = new JsonObject() } });
                foreach (var piece in call.ArgumentsJson.Chunk(5).Select(c => new string(c)))
                {
                    await Event("content_block_delta", new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = piece } });
                }
            }
            else
            {
                await Event("content_block_start", new JsonObject { ["index"] = 0, ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" } });
                foreach (var piece in StubModel.Chunks(reply.Text!))
                {
                    await Event("content_block_delta", new JsonObject { ["index"] = 0, ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = piece } });
                }
            }

            await Event("content_block_stop", new JsonObject { ["index"] = 0 });
            await Event("message_delta", new JsonObject { ["delta"] = new JsonObject { ["stop_reason"] = stop, ["stop_sequence"] = null }, ["usage"] = new JsonObject { ["output_tokens"] = reply.CompletionTokens } });
            await Event("message_stop", new JsonObject());
            return Results.Empty;
        });
    }
}
