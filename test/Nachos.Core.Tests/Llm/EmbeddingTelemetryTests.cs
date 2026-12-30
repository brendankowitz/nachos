using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.AI;
using Nachos.Core.Llm;
using Shouldly;

namespace Nachos.Core.Tests.Llm;

[Collection("Nachos.Llm activity source")]
public sealed class EmbeddingTelemetryTests
{
    [Fact]
    public async Task AProviderFailure_ReachesTheCallerAsItWas_AndItsMessageNoSpan()
    {
        var spans = new List<Activity>();
        using var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NachosChatClients.TelemetrySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                lock (spans)
                {
                    spans.Add(activity);
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        using var parent = new Activity("test-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        var failure = new HttpRequestException("canary-provider-exception");
        using var generator = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new Failing(failure)).UseTracing().Build();

        var error = await Should.ThrowAsync<HttpRequestException>(() => generator.GenerateAsync(["text"]));

        error.ShouldBeSameAs(failure);
        lock (spans)
        {
            var span = spans.Where(s => s.TraceId == parent.TraceId).ShouldHaveSingleItem();
            span.StatusDescription.ShouldNotBeNull().ShouldNotContain("canary");
            span.TagObjects.ShouldAllBe(tag => !$"{tag.Value}".Contains("canary", StringComparison.Ordinal));
            span.GetTagItem("nachos.llm.error_type").ShouldBe(typeof(HttpRequestException).FullName);
        }
    }

    [Fact]
    public async Task ACancellationsMessage_ReachesNoSpan()
    {
        var spans = new ConcurrentQueue<Activity>();
        using var listener = Listen(spans.Enqueue, ActivitySamplingResult.AllDataAndRecorded);
        using var parent = new Activity("test-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        var failure = new TaskCanceledException("canary-cancellation");
        using var generator = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new Failing(failure)).UseTracing().Build();

        // Not Should.ThrowAsync: for a cancelled task it hands back an exception of its own.
        var error = await Record.ExceptionAsync(() => generator.GenerateAsync(["text"]));

        error.ShouldBeSameAs(failure);
        var span = spans.Where(s => s.TraceId == parent.TraceId).ShouldHaveSingleItem();
        $"{span.StatusDescription}".ShouldNotContain("canary");
        span.TagObjects.ShouldAllBe(tag => !$"{tag.Value}".Contains("canary", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AFailureWithItsSpanSampledOut_TagsNoEnclosingSpan()
    {
        using var listener = Listen(_ => { }, ActivitySamplingResult.None);
        using var parent = new Activity("test-request").SetIdFormat(ActivityIdFormat.W3C).Start();
        using var generator = new EmbeddingGeneratorBuilder<string, Embedding<float>>(new Failing(new HttpRequestException("down")))
            .UseTracing().Build();

        await Should.ThrowAsync<HttpRequestException>(() => generator.GenerateAsync(["text"]));

        parent.GetTagItem("nachos.llm.error_type").ShouldBeNull();
    }

    private static ActivityListener Listen(Action<Activity> stopped, ActivitySamplingResult sample)
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == NachosChatClients.TelemetrySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => sample,
            ActivityStopped = stopped,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private sealed class Failing(Exception failure) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromException<GeneratedEmbeddings<Embedding<float>>>(failure);

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
