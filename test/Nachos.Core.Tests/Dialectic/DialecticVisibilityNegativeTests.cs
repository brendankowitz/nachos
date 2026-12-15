using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Filtering;
using Nachos.Abstractions.Stores;
using Nachos.Core.Dialectic.Tools;
using Shouldly;

namespace Nachos.Core.Tests.Dialectic;

/// <summary>Review Focus 1: every chat input goes through the request's visibility policy.</summary>
public sealed class DialecticVisibilityNegativeTests
{
    [Fact]
    public async Task Allowlist_NoHigherLevelPrefetch()
    {
        var levelsRead = new List<string>();
        using var f = await new DialecticFixture { DecorateStore = store => ConclusionLevelSpy.Wrap(store, levelsRead) }.SeedAsync();
        var stated = await f.Memory.AddAsync("likes tea", session: "S1");
        await f.Memory.InsertAsync("is a tea person", [stated.PublicId], session: "S1");
        f.Chat.EnqueueText("tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([stated.PublicId]);
        document["higher_level_conclusions"]!.AsArray().ShouldBeEmpty();
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([stated.PublicId]);
        // Not read at all, not read and then filtered out by the policy: the spy sees every ranked read's level filter.
        levelsRead.ShouldContain(ConclusionLevelNames.Explicit);
        levelsRead.ShouldBeSubsetOf([ConclusionLevelNames.Explicit]);
    }

    [Fact]
    public async Task Allowlist_NoCard()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea", session: "S1");
        await f.SetCardAsync("drinks tea");
        f.Chat.EnqueueText("tea");

        await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        var document = DialecticFixture.Document(f.Chat.Requests.ShouldHaveSingleItem());
        document.ContainsKey("peer_card").ShouldBeTrue();
        document["peer_card"].ShouldBeNull();
    }

    [Fact]
    public async Task Allowlist_NoReasoningChainTool()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea", session: "S1");
        f.Tools.AddRange([new StubTool(DialecticToolNames.GetReasoningChain), new StubTool(DialecticToolNames.SearchMessages)]);
        f.Chat.EnqueueText("tea");

        await f.AnswerAsync(DialecticFixture.Ask(filters: DialecticFixture.Allowlist("S1")));

        DialecticFixture.ToolNames(f.Chat.Requests.ShouldHaveSingleItem()).ShouldBe([DialecticToolNames.SearchMessages]);
    }

    [Fact]
    public async Task SessionId_IsAllowlist()
    {
        using var f = await new DialecticFixture().SeedAsync();
        var inS1 = await f.Memory.AddAsync("likes tea", session: "S1");
        await f.Memory.AddAsync("likes coffee", session: "S2");
        await f.Memory.InsertAsync("is a tea person", [inS1.PublicId], session: "S1");
        await f.SetCardAsync("drinks tea");
        f.Tools.AddRange([new StubTool(DialecticToolNames.GetReasoningChain), new StubTool(DialecticToolNames.SearchMessages)]);
        f.Chat.EnqueueText("tea");

        var answer = await f.AnswerAsync(DialecticFixture.Ask(sessionId: "S1"));

        var request = f.Chat.Requests.ShouldHaveSingleItem();
        var document = DialecticFixture.Document(request);
        DialecticFixture.Ids(document["explicit_conclusions"]).ShouldBe([inS1.PublicId]);
        document["higher_level_conclusions"]!.AsArray().ShouldBeEmpty();
        document["peer_card"].ShouldBeNull();
        document["session"]!.ToJsonString().ShouldBe("""{"id":"S1","messages":[]}""");
        DialecticFixture.ToolNames(request).ShouldBe([DialecticToolNames.SearchMessages]);
        answer.Evidence.Conclusions.Select(c => c.Id).ShouldBe([inS1.PublicId]);
    }

    [Fact]
    public async Task EmptyAllowlist_ContentNull_NoModelCall()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("likes tea", session: "S1");
        await f.SetCardAsync("drinks tea");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));

        var answer = await f.AnswerAsync(DialecticFixture.Ask(filters: new JsonObject { ["session_id"] = new JsonArray() }));
        var frames = await f.StreamAsync(DialecticFixture.Ask(filters: new JsonObject { ["session_id"] = new JsonArray() }));

        answer.Content.ShouldBeNull();
        answer.Evidence.Conclusions.ShouldBeEmpty();
        answer.Evidence.Messages.ShouldBeEmpty();
        answer.Evidence.ToolCalls.ShouldBeEmpty();
        frames.ShouldHaveSingleItem().Done.ShouldBeTrue();
        f.Chat.Requests.ShouldBeEmpty();
    }

    [Fact]
    public async Task NothingRead_ContentNull_NoSynthesis()
    {
        using var f = await new DialecticFixture().SeedAsync();
        await f.Memory.AddAsync("bob's own fact", observer: "bob", observed: "bob");
        f.Tools.Add(new StubTool(DialecticToolNames.SearchMessages));
        f.Chat.EnqueueText("alice drinks tea, probably");

        var answer = await f.AnswerAsync();

        answer.Content.ShouldBeNull();
        f.Chat.Requests.ShouldHaveSingleItem().Options!.Tools.ShouldNotBeNull();
    }

    /// <summary>Forwards every store call and records each level a conclusion list or search filters on.</summary>
    public class ConclusionLevelSpy : DispatchProxy
    {
        private object _target = null!;
        private IConclusionStore? _conclusions;
        private List<string> _levels = null!;

        internal static IMemoryStore Wrap(IMemoryStore store, List<string> levels)
        {
            var conclusions = Create<IConclusionStore, ConclusionLevelSpy>();
            ((ConclusionLevelSpy)(object)conclusions).Init(store.Conclusions, null, levels);
            var memory = Create<IMemoryStore, ConclusionLevelSpy>();
            ((ConclusionLevelSpy)(object)memory).Init(store, conclusions, levels);
            return memory;
        }

        private void Init(object target, IConclusionStore? conclusions, List<string> levels) =>
            (_target, _conclusions, _levels) = (target, conclusions, levels);

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.DeclaringType == typeof(IMemoryStore) && targetMethod.Name == $"get_{nameof(IMemoryStore.Conclusions)}")
            {
                return _conclusions;
            }

            if (targetMethod.DeclaringType == typeof(IConclusionStore)
                && targetMethod.Name is nameof(IConclusionStore.ListAsync) or nameof(IConclusionStore.QueryAsync))
            {
                _levels.AddRange(Levels(args!.OfType<FilterNode>().SingleOrDefault()));
            }

            try
            {
                return targetMethod.Invoke(_target, args);
            }
            catch (TargetInvocationException ex) when (ex.InnerException is not null)
            {
                ExceptionDispatchInfo.Capture(ex.InnerException).Throw();
                throw;
            }
        }

        private static IEnumerable<string> Levels(FilterNode? node) => node switch
        {
            FilterNode.And and => and.Children.SelectMany(Levels),
            FilterNode.Or or => or.Children.SelectMany(Levels),
            FilterNode.Not not => not.Children.SelectMany(Levels),
            FilterNode.Field { Column: FilterColumns.Level, Value: JsonArray levels } =>
                levels.Select(level => level!.GetValue<string>()),
            FilterNode.Field { Column: FilterColumns.Level, Value: { } level } => [level.GetValue<string>()],
            _ => [],
        };
    }
}
