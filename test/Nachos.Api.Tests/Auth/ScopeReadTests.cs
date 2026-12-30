using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Stores;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Api.Tests.Auth;

/// <summary>Reads that name a scope over HTTP: what each shows, which keys may ask, and how a scope's copies are deleted.</summary>
public sealed class ScopeReadTests
{
    private const string A = "/v3/workspaces/A";
    private const string P1 = A + "/peers/p1";

    public static TheoryData<string, string, string> ScopedReads => new()
    {
        { "POST", P1 + "/representation", """{"scope":"team"}""" },
        { "POST", P1 + "/representation", """{"scope":["team"]}""" },
        { "POST", P1 + "/chat", """{"query":"q","scope":"team"}""" },
        { "POST", P1 + "/chat", """{"query":"q","scope":["team"]}""" },
        { "GET", A + "/sessions/s1/context?peer_target=p1&scope=team", "" },
        { "POST", A + "/search", """{"query":"said","scope":"team"}""" },
    };

    [Theory]
    [MemberData(nameof(ScopedReads))]
    public async Task OnlyAWorkspaceOrAdminKeyMayNameAScope(string method, string path, string body)
    {
        using var host = await HostAsync();
        var json = body.Length == 0 ? null : body;

        foreach (var key in new[] { "peer", "session", "nonmember", "wrong-session", "other" })
        {
            await host.Send(method, path, json, AuthHost.Key(key), 401);
        }

        await host.Send(method, path, json, AuthHost.Key("workspace"), 200);
        await host.Send(method, path, json, AuthHost.Key("admin"), 200);
    }

    [Theory]
    [MemberData(nameof(ScopedReads))]
    public async Task NoOtherKeyLearnsWhetherAScopeExists(string method, string path, string body)
    {
        using var host = await HostAsync();
        var json = body.Length == 0 ? null : body.Replace("team", "absent", StringComparison.Ordinal);
        path = path.Replace("scope=team", "scope=absent", StringComparison.Ordinal);

        await host.Send(method, path, json, AuthHost.Key("peer"), 401);
        await host.Send(method, path, json, AuthHost.Key("session"), 401);
        await host.Send(method, path, json, AuthHost.Key("workspace"), 404);
    }

    [Fact]
    public async Task EachReaderShowsTheScopesSessions_AndNoOther()
    {
        using var host = await HostAsync();
        var key = AuthHost.Key("workspace");

        var representation = await host.Send("POST", P1 + "/representation", """{"scope":"team"}""", key, 200);
        var context = await host.Send("GET", A + "/sessions/s1/context?peer_target=p1&scope=team", null, key, 200);
        var found = await host.Send("POST", A + "/search", """{"query":"said","scope":"team"}""", key, 200);

        foreach (var text in new[] { representation, context }.Select(r => r.GetProperty(r.TryGetProperty("representation", out _)
            ? "representation" : "peer_representation").GetString()!))
        {
            text.ShouldContain("held inside");
            text.ShouldNotContain("held outside");
        }

        found.EnumerateArray().Select(m => m.GetProperty("content").GetString()).ShouldBe(["said inside"]);
    }

    [Fact]
    public async Task ScopeCopies_AreOutOfEveryUnscopedList_AndListedAndDeletedByNamingTheScopeObserver()
    {
        using var host = await HostAsync();
        var key = AuthHost.Key("workspace");
        const string Named = """{"filters":{"observer_id":"scope.team"}}""";

        var unscoped = await host.Send("POST", A + "/conclusions/list", "{}", key, 200);
        var copies = await host.Send("POST", A + "/conclusions/list", Named, key, 200);

        Contents(unscoped).ShouldBeEmpty();
        Contents(copies).ShouldBe(["from held inside", "held inside", "held outside"]);
        foreach (var denied in new[] { "peer", "session" })
        {
            await host.Send("POST", A + "/conclusions/list", Named, AuthHost.Key(denied), 401);
        }

        var source = copies.GetProperty("items").EnumerateArray()
            .Single(c => c.GetProperty("content").GetString() == "held inside").GetProperty("id").GetString();
        await host.Send("DELETE", $"{A}/conclusions/{source}", null, key, 204);
        Contents(await host.Send("POST", A + "/conclusions/list", Named, key, 200)).ShouldBe(["held outside"]);
    }

    // Session create is not one transaction with its scope joins: repeating it is the repair, and the client retries it.
    [Fact]
    public async Task RepeatingASessionCreateThatFailedBeforeItsJoin_FinishesIt()
    {
        var fail = new FailOnce();
        using var host = new AuthHost
        {
            ServicesOverride = services =>
            {
                var descriptor = services.Single(service => service.ServiceType == typeof(IMemoryStore));
                var create = descriptor.ImplementationFactory.ShouldNotBeNull();
                services.Remove(descriptor);
                services.AddSingleton(provider => Around<IMemoryStore>((IMemoryStore)create(provider), (method, result) =>
                    method == "get_Scopes" ? Around<IScopeStore>((IScopeStore)result!, (called, inner) =>
                        called == nameof(IScopeStore.AddSessionsAsync) && fail.Now() ? throw new InvalidOperationException() : inner) : result));
            },
        };
        await host.Seed();
        var key = AuthHost.Key("admin");
        const string Create = """{"id":"joined","scopes":["team"]}""";

        fail.Armed = true;
        await host.Send("POST", A + "/sessions", Create, key, 500);
        await host.Send("POST", A + "/sessions", Create, key, 200);

        var members = await host.Send("POST", A + "/scopes/team/sessions/list", "{}", key, 200);
        members.GetProperty("items").EnumerateArray().Select(s => s.GetProperty("id").GetString()).ShouldBe(["joined"]);
    }

    private static T Around<T>(T inner, Func<string, object?, object?> then)
        where T : class
    {
        var proxy = DispatchProxy.Create<T, Forwarding<T>>();
        ((Forwarding<T>)(object)proxy).Start(inner, then);
        return proxy;
    }

    private sealed class FailOnce
    {
        public bool Armed { get; set; }

        public bool Now()
        {
            var now = Armed;
            Armed = false;
            return now;
        }
    }

    /// <summary>Forwards an interface, letting a test see each call's result or fail it before it is made.</summary>
    public class Forwarding<T> : DispatchProxy
        where T : class
    {
        private T _inner = null!;
        private Func<string, object?, object?> _then = null!;
        private bool _before;

        internal void Start(T inner, Func<string, object?, object?> then) =>
            (_inner, _then, _before) = (inner, then, typeof(T) == typeof(IScopeStore));

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (_before)
            {
                _then(targetMethod.Name, null);
            }

            var result = targetMethod.Invoke(_inner, BindingFlags.DoNotWrapExceptions, null, args, null);
            return _before ? result : _then(targetMethod.Name, result);
        }
    }

    private static string[] Contents(JsonElement page) =>
        [.. page.GetProperty("items").EnumerateArray().Select(c => c.GetProperty("content").GetString()!).Order(StringComparer.Ordinal)];

    // p1 speaks in s1 and s2; the scope holds s1. Its observer holds a conclusion of each, and one derived from s1's.
    private static async Task<AuthHost> HostAsync()
    {
        var host = new AuthHost
        {
            ServicesOverride = services => ChatApiTest.UseChatClient(
                services, new ScriptedChatClient().EnqueueText("a").EnqueueText("a").EnqueueText("a").EnqueueText("a")),
        };
        await host.Seed();
        var key = AuthHost.Key("admin");
        await host.Send("POST", A + "/sessions", """{"id":"s2","peers":{"p1":{}}}""", key, 200);
        await host.Send("POST", A + "/sessions/s1/messages", """{"messages":[{"peer_id":"p1","content":"said inside"}]}""", key, 201);
        await host.Send("POST", A + "/sessions/s2/messages", """{"messages":[{"peer_id":"p1","content":"said outside"}]}""", key, 201);
        await host.Send("POST", A + "/scopes/team/sessions", """{"session_ids":["s1"]}""", key, 204);
        var inside = await host.Store.Conclusions.InsertAsync("A", [Held("s1", "held inside")], CancellationToken.None);
        await host.Store.Conclusions.InsertAsync("A", [Held("s2", "held outside")], CancellationToken.None);
        await host.Store.Conclusions.InsertAsync(
            "A",
            [new NewConclusion("scope.team", "p1", null, ConclusionLevel.Deductive, "from held inside", null, [inside[0].PublicId], null)],
            CancellationToken.None);
        return host;
    }

    private static NewConclusion Held(string session, string content) =>
        new("scope.team", "p1", session, ConclusionLevel.Explicit, content, null, [], null);
}
