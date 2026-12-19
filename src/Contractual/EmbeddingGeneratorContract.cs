using Microsoft.Extensions.AI;
using static Contractual.Outcome;

namespace Contractual;

/// <summary>Contract checks for <see cref="IEmbeddingGenerator{TInput, TEmbedding}"/> implementations over text.</summary>
public static class EmbeddingGeneratorContract
{
    /// <summary>Ids and names of all embedding checks, in run order.</summary>
    public static IReadOnlyList<(string Id, string Name)> Checks { get; } = new[]
    {
        ("EG001", "Returns one embedding per input"),
        ("EG002", "Uses one dimension count, matching the metadata"),
        ("EG003", "Keeps batch order"),
        ("EG004", "Honors an already cancelled token"),
        ("EG005", "Handles an empty batch"),
        ("EG006", "Honors the Dimensions option"),
        ("EG007", "Implements GetService correctly"),
        ("EG008", "Handles concurrent requests"),
        ("EG009", "Can be disposed twice"),
    };

    private static readonly string[] Inputs =
    {
        "The cat sat on the mat.",
        "Quarterly revenue grew by twelve percent.",
        "Photosynthesis converts light into chemical energy.",
    };

    /// <summary>Runs every check against generators created by <paramref name="factory"/>.</summary>
    public static async Task<ContractReport> VerifyAsync(
        Func<IEmbeddingGenerator<string, Embedding<float>>> factory,
        ContractOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factory);
        options ??= new ContractOptions();
        var generator = factory();
        try
        {
            var subject = TryGet<EmbeddingGeneratorMetadata>(generator) is { } meta
                ? $"{generator.GetType().Name} ({meta.ProviderName ?? "?"}, {meta.DefaultModelId ?? "default model"})"
                : generator.GetType().Name;
            return await CheckRunner.RunAsync(subject, ChecksFor(generator, factory, options), options, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            generator.Dispose();
        }
    }

    private static IEnumerable<Check> ChecksFor(IEmbeddingGenerator<string, Embedding<float>> generator, Func<IEmbeddingGenerator<string, Embedding<float>>> factory, ContractOptions options)
    {
        GeneratedEmbeddings<Embedding<float>>? batch = null;
        async Task<GeneratedEmbeddings<Embedding<float>>> BatchAsync(CancellationToken ct) =>
            batch ??= await generator.GenerateAsync(Inputs, cancellationToken: ct).ConfigureAwait(false);

        yield return new("EG001", "Returns one embedding per input", async ct =>
        {
            var b = await BatchAsync(ct);
            Require(b.Count == Inputs.Length, $"{Inputs.Length} inputs produced {b.Count} embeddings");
            Require(b.All(e => e.Vector.Length > 0), "an embedding has an empty vector");
            Require(b.All(e => e.Vector.ToArray().All(float.IsFinite)), "an embedding contains NaN or infinity");
            Expect(b.Usage?.InputTokenCount > 0, "Usage is not reported");
            return $"{b.Count} embeddings";
        });

        yield return new("EG002", "Uses one dimension count, matching the metadata", async ct =>
        {
            var b = await BatchAsync(ct);
            var dims = b.Select(e => e.Vector.Length).Distinct().ToList();
            Require(dims.Count == 1, $"embeddings in one batch have different lengths: {string.Join(", ", dims)}");
            var declared = generator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelDimensions;
            if (declared is not null)
            {
                Require(declared == dims[0], $"metadata says {declared} dimensions, vectors have {dims[0]}");
            }
            else
            {
                throw Warn($"vectors have {dims[0]} dimensions but EmbeddingGeneratorMetadata.DefaultModelDimensions is not set");
            }

            return $"{dims[0]} dimensions";
        });

        yield return new("EG003", "Keeps batch order", async ct =>
        {
            var b = await BatchAsync(ct);
            Require(b.Count == Inputs.Length, "batch size mismatch (see EG001)");
            for (var i = 0; i < Inputs.Length; i++)
            {
                var single = await generator.GenerateVectorAsync(Inputs[i], cancellationToken: ct);
                var similarity = Cosine(single.Span, b[i].Vector.Span);
                if (similarity < 0.98)
                {
                    var best = Enumerable.Range(0, b.Count).OrderByDescending(j => Cosine(single.Span, b[j].Vector.Span)).First();
                    throw Fail($"input {i} embedded alone matches batch item {best}, not item {i} (cosine {similarity:0.000}); results must keep input order");
                }
            }

            return "each batch item matches its input embedded alone";
        });

        yield return new("EG004", "Honors an already cancelled token", async _ =>
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            try
            {
                await generator.GenerateAsync(Inputs, cancellationToken: cts.Token);
            }
            catch (OperationCanceledException)
            {
                return "OperationCanceledException";
            }
            catch (Exception ex)
            {
                throw Fail($"threw {ex.GetType().Name} for a cancelled token; expected OperationCanceledException");
            }

            throw Fail("completed although the token was already cancelled");
        });

        yield return new("EG005", "Handles an empty batch", async ct =>
        {
            GeneratedEmbeddings<Embedding<float>> r;
            try
            {
                r = await generator.GenerateAsync(Array.Empty<string>(), cancellationToken: ct);
            }
            catch (ArgumentException ex)
            {
                throw Warn($"an empty batch throws {ex.GetType().Name}; returning an empty result is friendlier");
            }

            Require(r.Count == 0, $"an empty batch returned {r.Count} embeddings");
            return "empty result";
        });

        yield return new("EG006", "Honors the Dimensions option", async ct =>
        {
            var full = (await BatchAsync(ct))[0].Vector.Length;
            var requested = Math.Max(8, full / 2);
            GeneratedEmbeddings<Embedding<float>> r;
            try
            {
                r = await generator.GenerateAsync([Inputs[0]], new EmbeddingGenerationOptions { Dimensions = requested }, ct);
            }
            catch (Exception ex) when (ex is NotSupportedException or ArgumentException)
            {
                throw Skip($"Dimensions not supported: {ex.GetType().Name}");
            }

            var got = r[0].Vector.Length;
            if (got == full && full != requested)
            {
                throw Warn($"asked for {requested} dimensions, got {got}; the option is ignored (throw NotSupportedException if the model cannot do it)");
            }

            Require(got == requested, $"asked for {requested} dimensions, got {got}");
            return $"{requested} dimensions on request";
        });

        yield return new("EG007", "Implements GetService correctly", _ =>
        {
            object? unknown;
            try
            {
                unknown = generator.GetService(typeof(Uri));
            }
            catch (Exception ex)
            {
                throw Fail($"GetService(typeof(Uri)) threw {ex.GetType().Name}; unknown services must return null");
            }

            Require(unknown is null, "GetService(typeof(Uri)) returned a value; unknown services must return null");
            Expect(generator.GetService(typeof(EmbeddingGeneratorMetadata)) is not null, "no EmbeddingGeneratorMetadata");
            return Task.FromResult("null for unknown services");
        });

        yield return new("EG008", "Handles concurrent requests", async ct =>
        {
            var tasks = Enumerable.Range(0, options.Concurrency)
                .Select(i => generator.GenerateAsync([Inputs[i % Inputs.Length]], cancellationToken: ct))
                .ToList();
            try
            {
                await Task.WhenAll(tasks);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                var errors = tasks.Where(t => t.IsFaulted).Select(t => t.Exception!.InnerException!).ToList();
                throw Fail($"{errors.Count} of {tasks.Count} parallel requests failed: {errors[0].GetType().Name}: {errors[0].Message}");
            }

            return $"{tasks.Count} parallel requests succeeded";
        });

        yield return new("EG009", "Can be disposed twice", _ =>
        {
            var fresh = factory();
            try
            {
                fresh.Dispose();
                fresh.Dispose();
            }
            catch (Exception ex)
            {
                throw Fail($"second Dispose threw {ex.GetType().Name}: {ex.Message}");
            }

            return Task.FromResult("no exception");
        });
    }

    private static double Cosine(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        if (a.Length != b.Length)
        {
            return 0;
        }

        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0 : dot / Math.Sqrt(na * nb);
    }

    private static T? TryGet<T>(object source) where T : class
    {
        try
        {
            return source switch
            {
                IChatClient c => c.GetService(typeof(T)) as T,
                IEmbeddingGenerator g => g.GetService(typeof(T)) as T,
                _ => null,
            };
        }
        catch (Exception)
        {
            return null; // a broken GetService is reported by its own check
        }
    }
}
