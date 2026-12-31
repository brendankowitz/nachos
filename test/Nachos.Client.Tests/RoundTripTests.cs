using System.Net;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Core.Keys;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.Testing;
using Shouldly;

namespace Nachos.Client.Tests;

/// <summary>
/// The headline check of the HTTP client (plan Task 12): every <see cref="INachosClient"/> operation, called through
/// <see cref="NachosHttpClient"/> (the <c>AddNachosClient</c> pipeline) against the real API host, gives the same
/// result or the same exception as the in-process client for the same call sequence. Each scenario runs once per
/// client on a fresh <see cref="RoundTripHarness"/>; every step is recorded as text and the two recordings must be
/// equal. Only server-generated message and conclusion ids are normalized (to <c>&lt;message#n&gt;</c> and
/// <c>&lt;conclusion#n&gt;</c> by first appearance); clocks
/// are frozen at one instant on both sides, so every <c>created_at</c> is compared as it is. One outcome differs by
/// design and is asserted on each side instead of compared: an invalid body <c>id</c> on a create (see
/// <c>Steps.DoInvalidBodyId</c>).
/// </summary>
/// <remarks>
/// Coverage is enforced: <see cref="EveryOperation_HasARoundTrip"/> fails when an <see cref="INachosClient"/> method is
/// neither declared by a scenario nor listed in <see cref="AdminOperations"/>, and each scenario fails unless it actually
/// calls every operation it declares. The two admin operations (<c>POST /v3/keys</c>, <c>POST /v3/admin/grants</c>) need
/// authentication state the equality scenarios do not set up, so their HTTP outcomes are asserted on their own, each
/// with a single request.
/// </remarks>
public sealed class RoundTripTests
{
    private static readonly JsonSerializerOptions Compare = new() { MaxDepth = 1024 };

    private static readonly PageRequest FirstPage = new();

    /// <summary>Admin operations asserted individually below instead of compared with the in-process client.</summary>
    private static readonly string[] AdminOperations = [nameof(INachosClient.CreateKeyAsync), nameof(INachosClient.AddGrantAsync)];

    /// <summary>
    /// Chat needs a chat model on both sides, so it is compared by <see cref="Chat_HttpMatchesInProcess"/> on a harness
    /// whose in-process client has the fake AI the server runs by default.
    /// </summary>
    private static readonly string[] ChatOperations = [nameof(INachosClient.ChatAsync), nameof(INachosClient.StreamChatAsync)];

    private static readonly Scenario[] Scenarios =
    [
        new(
            "workspace lifecycle",
            [nameof(INachosClient.GetOrCreateWorkspaceAsync), nameof(INachosClient.UpdateWorkspaceAsync)],
            async s =>
            {
                var configuration = new WorkspaceConfiguration(
                    new ReasoningConfiguration(true, "think"), new PeerCardConfiguration(Use: false), new SummaryConfiguration(true, 10, 40),
                    new DreamConfiguration(false), new DialecticConfiguration("short"), "be brief");
                await s.Do("create", c => c.GetOrCreateWorkspaceAsync("w", Obj("""{"tier":"gold","n":1.5,"tags":["a","b"],"nested":{"x":null}}"""), configuration));
                await s.Do("get-or-create is idempotent", c => c.GetOrCreateWorkspaceAsync("w", Obj("""{"tier":"other"}""")));
                await s.Do("create bare", c => c.GetOrCreateWorkspaceAsync("bare"));
                await s.Do("update metadata", c => c.UpdateWorkspaceAsync("w", Obj("""{"tier":"silver"}""")));
                await s.Do("update configuration only", c => c.UpdateWorkspaceAsync("w", configuration: new WorkspaceConfiguration(CustomInstructions: "longer")));
                await s.Do("update nothing", c => c.UpdateWorkspaceAsync("w"));
                await s.Do("update with empty metadata", c => c.UpdateWorkspaceAsync("w", new JsonObject()));
                await s.Do("update missing", c => c.UpdateWorkspaceAsync("missing", Obj("""{"a":1}""")));
                await s.DoInvalidBodyId("create invalid id", "bad id!", "string_pattern_mismatch", c => c.GetOrCreateWorkspaceAsync("bad id!"));
                await s.DoInvalidBodyId("create too-long id", new string('w', 513), "string_too_long", c => c.GetOrCreateWorkspaceAsync(new string('w', 513)));
                await s.DoInvalidBodyId("create empty id", "", "string_too_short", c => c.GetOrCreateWorkspaceAsync(""));
                await s.Do("update invalid id", c => c.UpdateWorkspaceAsync("bad id!", Obj("""{"a":1}""")));
                await s.Do("ids are case-sensitive", c => c.GetOrCreateWorkspaceAsync("W"));
                await s.Do("unicode metadata", c => c.UpdateWorkspaceAsync("W", Obj("""{"emoji":"😀","cjk":"漢字","rtl":"שלום","escaped":"\u0000\t\""}""")));
                await s.Do("only the valid ids exist", c => c.ListWorkspacesAsync(null, FirstPage));
            }),
        new(
            "workspace listing: paging envelope, reverse, filters",
            [nameof(INachosClient.GetOrCreateWorkspaceAsync), nameof(INachosClient.ListWorkspacesAsync)],
            async s =>
            {
                await s.Do("empty list", c => c.ListWorkspacesAsync(null, FirstPage));
                for (var i = 1; i <= 5; i++)
                {
                    var n = i;
                    await s.Do($"create w{n}", c => c.GetOrCreateWorkspaceAsync($"w{n}", Obj($$"""{"n":{{n}},"tag":"{{(n % 2 == 0 ? "even" : "odd")}}"}""")));
                }

                await s.Do("page 1 of 3", c => c.ListWorkspacesAsync(null, new PageRequest(1, 2)));
                await s.Do("page 3 partial", c => c.ListWorkspacesAsync(null, new PageRequest(3, 2)));
                await s.Do("page past the end", c => c.ListWorkspacesAsync(null, new PageRequest(10, 2)));
                await s.Do("reverse", c => c.ListWorkspacesAsync(null, new PageRequest(1, 3, Reverse: true)));
                await s.Do("max size", c => c.ListWorkspacesAsync(null, new PageRequest(1, PageRequest.MaxSize)));
                await s.Do("metadata filter", c => c.ListWorkspacesAsync(Obj("""{"metadata":{"tag":"even"}}"""), FirstPage));
                await s.Do("operator filter", c => c.ListWorkspacesAsync(Obj("""{"metadata":{"n":{"gte":3}}}"""), FirstPage));
                await s.Do("logical filter", c => c.ListWorkspacesAsync(Obj("""{"OR":[{"name":"w1"},{"name":{"in":["w4","w5"]}}]}"""), FirstPage));
                await s.Do("empty filter", c => c.ListWorkspacesAsync(new JsonObject(), FirstPage));
                await s.Do("unknown operator is 422", c => c.ListWorkspacesAsync(Obj("""{"name":{"regex":"w"}}"""), FirstPage));
                await s.Do("bad timestamp is 422", c => c.ListWorkspacesAsync(Obj("""{"created_at":{"gt":"not-a-date"}}"""), FirstPage));
            }),
        new(
            "peers: get-or-create, update, kinds, filters, paging",
            [nameof(INachosClient.GetOrCreatePeerAsync), nameof(INachosClient.UpdatePeerAsync), nameof(INachosClient.ListPeersAsync)],
            async s =>
            {
                await s.Do("peer in missing workspace", c => c.GetOrCreatePeerAsync("missing", "alice"));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("create alice", c => c.GetOrCreatePeerAsync("w", "alice", Obj("""{"role":"user"}"""), Obj("""{"observe_me":true}""")));
                await s.Do("get-or-create is idempotent", c => c.GetOrCreatePeerAsync("w", "alice", Obj("""{"role":"changed"}""")));
                await s.Do("create bob", c => c.GetOrCreatePeerAsync("w", "bob", Obj("""{"role":"agent"}""")));
                await s.Do("create Bob (case-sensitive)", c => c.GetOrCreatePeerAsync("w", "Bob"));
                await s.DoInvalidBodyId("invalid peer id", "bad id!", "string_pattern_mismatch", c => c.GetOrCreatePeerAsync("w", "bad id!"));
                await s.Do("update alice", c => c.UpdatePeerAsync("w", "alice", Obj("""{"role":"admin"}"""), Obj("""{"x":[1,2]}""")));
                await s.Do("update configuration only", c => c.UpdatePeerAsync("w", "bob", configuration: Obj("""{"y":true}""")));
                await s.Do("update missing peer", c => c.UpdatePeerAsync("w", "nobody", Obj("""{"a":1}""")));
                await s.Do("update in missing workspace", c => c.UpdatePeerAsync("missing", "alice", Obj("""{"a":1}""")));
                await s.Do("list regular (null kind)", c => c.ListPeersAsync("w", null, null, FirstPage));
                await s.Do("list regular", c => c.ListPeersAsync("w", PeerKind.Regular, null, FirstPage));
                await s.Do("list scope", c => c.ListPeersAsync("w", PeerKind.Scope, null, FirstPage));
                // M1 cannot create scope (internal) peers: the scope routes answer 501. So "scope" is empty and "all"
                // equals "regular" here; both still go over the wire with their kind and must match in-process.
                await s.Do("list all", c => c.ListPeersAsync("w", PeerKind.All, null, FirstPage));
                await s.Do("list filtered", c => c.ListPeersAsync("w", null, Obj("""{"metadata":{"role":"admin"}}"""), FirstPage));
                await s.Do("list paged reverse", c => c.ListPeersAsync("w", null, null, new PageRequest(2, 1, Reverse: true)));
                await s.Do("list bad filter", c => c.ListPeersAsync("w", null, Obj("""{"metadata":{"in":["a"]}}"""), FirstPage));
                await s.Do("list in missing workspace", c => c.ListPeersAsync("missing", null, null, FirstPage));
            }),
        new(
            "sessions: get-or-create with peers and configuration, update, list, peer sessions",
            [
                nameof(INachosClient.GetOrCreateSessionAsync), nameof(INachosClient.UpdateSessionAsync),
                nameof(INachosClient.ListSessionsAsync), nameof(INachosClient.ListPeerSessionsAsync),
            ],
            async s =>
            {
                await s.Do("session in missing workspace", c => c.GetOrCreateSessionAsync("missing", "s"));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                var configuration = new SessionConfiguration(Summary: new SummaryConfiguration(false), CustomInstructions: "session rules");
                await s.Do("create s1 with peers", c => c.GetOrCreateSessionAsync(
                    "w", "s1", Obj("""{"topic":"intro"}"""), configuration,
                    new Dictionary<string, SessionPeerConfig> { ["alice"] = new(ObserveMe: false), ["bob"] = new(ObserveOthers: true) }));
                await s.Do("get-or-create keeps the session but ensures carol", c => c.GetOrCreateSessionAsync(
                    "w", "s1", Obj("""{"topic":"ignored"}"""), peers: new Dictionary<string, SessionPeerConfig> { ["carol"] = new() }));
                await s.Do("create s2", c => c.GetOrCreateSessionAsync("w", "s2", Obj("""{"topic":"other"}""")));
                await s.Do("create s3 with alice", c => c.GetOrCreateSessionAsync("w", "s3", peers: new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }));
                await s.DoInvalidBodyId("invalid session id", "bad id!", "string_pattern_mismatch", c => c.GetOrCreateSessionAsync("w", "bad id!"));
                await s.Do("update s1", c => c.UpdateSessionAsync("w", "s1", Obj("""{"topic":"updated"}"""), new SessionConfiguration(Dream: new DreamConfiguration(true))));
                await s.Do("update missing", c => c.UpdateSessionAsync("w", "nope", Obj("""{"a":1}""")));
                await s.Do("list", c => c.ListSessionsAsync("w", null, FirstPage));
                await s.Do("list paged", c => c.ListSessionsAsync("w", null, new PageRequest(2, 2)));
                await s.Do("list reverse", c => c.ListSessionsAsync("w", null, new PageRequest(1, 2, Reverse: true)));
                await s.Do("list filtered", c => c.ListSessionsAsync("w", Obj("""{"metadata":{"topic":"other"}}"""), FirstPage));
                await s.Do("list active", c => c.ListSessionsAsync("w", Obj("""{"is_active":true}"""), FirstPage));
                await s.Do("list bad filter", c => c.ListSessionsAsync("w", Obj("""{"is_active":"true"}"""), FirstPage));
                await s.Do("alice's sessions", c => c.ListPeerSessionsAsync("w", "alice", null, FirstPage));
                await s.Do("alice's sessions reversed", c => c.ListPeerSessionsAsync("w", "alice", null, new PageRequest(1, 1, Reverse: true)));
                await s.Do("alice's sessions filtered (s1 only, not s3)", c => c.ListPeerSessionsAsync("w", "alice", Obj("""{"metadata":{"topic":"updated"}}"""), FirstPage));
                await s.Do("carol's sessions", c => c.ListPeerSessionsAsync("w", "carol", null, FirstPage));
                await s.Do("sessions of a missing peer", c => c.ListPeerSessionsAsync("w", "nobody", null, FirstPage));
            }),
        new(
            "session membership and peer configuration",
            [
                nameof(INachosClient.GetOrCreateSessionAsync), nameof(INachosClient.AddSessionPeersAsync),
                nameof(INachosClient.SetSessionPeersAsync), nameof(INachosClient.RemoveSessionPeersAsync),
                nameof(INachosClient.ListSessionPeersAsync), nameof(INachosClient.GetSessionPeerConfigAsync),
                nameof(INachosClient.SetSessionPeerConfigAsync), nameof(INachosClient.ListPeerSessionsAsync),
            ],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("add alice and bob", c => c.AddSessionPeersAsync("w", "s", new Dictionary<string, SessionPeerConfig>
                {
                    ["alice"] = new(ObserveMe: true, ObserveOthers: false),
                    ["bob"] = new(),
                }));
                await s.Do("members", c => c.ListSessionPeersAsync("w", "s", FirstPage));
                await s.Do("members paged (reverse ignored)", c => c.ListSessionPeersAsync("w", "s", new PageRequest(2, 1, Reverse: true)));
                await s.Do("alice's config", c => c.GetSessionPeerConfigAsync("w", "s", "alice"));
                await s.Do("bob's config", c => c.GetSessionPeerConfigAsync("w", "s", "bob"));
                await s.Do("set bob's config", c => c.SetSessionPeerConfigAsync("w", "s", "bob", new SessionPeerConfig(ObserveMe: false, ObserveOthers: true)));
                await s.Do("bob's config after set", c => c.GetSessionPeerConfigAsync("w", "s", "bob"));
                await s.Do("config of a non-member", c => c.GetSessionPeerConfigAsync("w", "s", "nobody"));
                await s.Do("set config of a non-member", c => c.SetSessionPeerConfigAsync("w", "s", "nobody", new SessionPeerConfig(true)));
                await s.Do("set exactly carol", c => c.SetSessionPeersAsync("w", "s", new Dictionary<string, SessionPeerConfig> { ["carol"] = new(ObserveMe: false) }));
                await s.Do("members after set", c => c.ListSessionPeersAsync("w", "s", FirstPage));
                await s.Do("alice's sessions after set", c => c.ListPeerSessionsAsync("w", "alice", null, FirstPage));
                await s.Do("removed alice's config", c => c.GetSessionPeerConfigAsync("w", "s", "alice"));
                await s.Do("re-add alice and bob", c => c.AddSessionPeersAsync("w", "s", new Dictionary<string, SessionPeerConfig>
                {
                    ["alice"] = new(),
                    ["bob"] = new(ObserveOthers: false),
                }));

                // Adding keeps carol (a PUT would have replaced the members); this listing tells the two apart.
                await s.Do("members after re-add", c => c.ListSessionPeersAsync("w", "s", FirstPage));
                await s.Do("remove carol, bob and a non-member", c => c.RemoveSessionPeersAsync("w", "s", ["carol", "bob", "nobody"]));
                await s.Do("members after remove", c => c.ListSessionPeersAsync("w", "s", FirstPage));
                await s.Do("remove nothing", c => c.RemoveSessionPeersAsync("w", "s", []));
                await s.Do("add to a missing session", c => c.AddSessionPeersAsync("w", "missing", new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }));
                await s.Do("set on a missing session", c => c.SetSessionPeersAsync("w", "missing", new Dictionary<string, SessionPeerConfig>()));
                await s.Do("remove from a missing session", c => c.RemoveSessionPeersAsync("w", "missing", ["alice"]));
                await s.Do("members of a missing session", c => c.ListSessionPeersAsync("w", "missing", FirstPage));
                await s.Do("config in a missing session", c => c.GetSessionPeerConfigAsync("w", "missing", "alice"));
                await s.Do("add an invalid peer id", c => c.AddSessionPeersAsync("w", "s", new Dictionary<string, SessionPeerConfig> { ["bad id!"] = new() }));
            }),
        new(
            "messages: batch create, list, get, update metadata",
            [
                nameof(INachosClient.CreateMessagesAsync), nameof(INachosClient.ListMessagesAsync),
                nameof(INachosClient.GetMessageAsync), nameof(INachosClient.UpdateMessageAsync),
            ],
            async s =>
            {
                await s.Do("create in a missing session", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("hi", "alice")]));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                var batch = await s.Do("create a batch", c => c.CreateMessagesAsync("w", "s",
                [
                    new MessageCreate("hello there", "alice", Obj("""{"lang":"en","n":1}""")),
                    new MessageCreate("héllo 😀 漢字", "bob", Obj("""{"lang":"mixed"}"""), new MessageConfiguration(new ReasoningConfiguration(false))),
                    new MessageCreate("backdated", "alice", CreatedAt: new DateTimeOffset(2020, 5, 6, 7, 8, 9, TimeSpan.Zero)),
                ]));
                await s.Do("create a second batch", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("again", "carol")]));
                await s.Do("senders became members", c => c.ListSessionPeersAsync("w", "s", FirstPage));
                await s.Do("list", c => c.ListMessagesAsync("w", "s", null, FirstPage));
                await s.Do("list paged", c => c.ListMessagesAsync("w", "s", null, new PageRequest(2, 2)));
                await s.Do("list reverse", c => c.ListMessagesAsync("w", "s", null, new PageRequest(1, 3, Reverse: true)));
                await s.Do("list by metadata", c => c.ListMessagesAsync("w", "s", Obj("""{"metadata":{"lang":"en"}}"""), FirstPage));
                await s.Do("list by peer", c => c.ListMessagesAsync("w", "s", Obj("""{"peer_id":"alice"}"""), FirstPage));
                await s.Do("list bad filter", c => c.ListMessagesAsync("w", "s", Obj("""{"peer_id":5}"""), FirstPage));
                await s.Do("list in a missing session", c => c.ListMessagesAsync("w", "missing", null, FirstPage));
                var first = batch?[0].Id ?? "unavailable";
                await s.Do("get", c => c.GetMessageAsync("w", "s", first));
                await s.Do("update metadata", c => c.UpdateMessageAsync("w", "s", first, Obj("""{"edited":true}""")));
                await s.Do("update with null metadata", c => c.UpdateMessageAsync("w", "s", first, null));
                await s.Do("get after update", c => c.GetMessageAsync("w", "s", first));
                await s.Do("get a missing message", c => c.GetMessageAsync("w", "s", "missingmessage"));
                await s.Do("update a missing message", c => c.UpdateMessageAsync("w", "s", "missingmessage", Obj("""{"a":1}""")));
                await s.Do("get in a missing session", c => c.GetMessageAsync("w", "missing", first));
                await s.Do("empty batch", c => c.CreateMessagesAsync("w", "s", []));
                await s.Do("101 messages", c => c.CreateMessagesAsync("w", "s", [.. Enumerable.Range(0, 101).Select(i => new MessageCreate($"m{i}", "alice"))]));
                await s.Do("invalid sender id at index 1 (string detail)", c => c.CreateMessagesAsync("w", "s",
                    [new MessageCreate("ok", "alice"), new MessageCreate("bad", "bad id!")]));
                await s.Do("located array detail: content over the limit at index 0", c => c.CreateMessagesAsync("w", "s",
                    [new MessageCreate(new string('x', 25_001), "alice")]));
                await s.Do("nothing was added by the failures", c => c.ListMessagesAsync("w", "s", null, FirstPage));
            }),
        new(
            "conclusions: create, list, query, get, delete",
            [
                nameof(INachosClient.CreateConclusionsAsync), nameof(INachosClient.ListConclusionsAsync),
                nameof(INachosClient.QueryConclusionsAsync), nameof(INachosClient.GetConclusionAsync),
                nameof(INachosClient.DeleteConclusionAsync),
            ],
            async s =>
            {
                await s.Do("create in a missing workspace", c => c.CreateConclusionsAsync("w", [new ConclusionCreate("x", "alice", "alice")]));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("alice", c => c.GetOrCreatePeerAsync("w", "alice"));
                await s.Do("bob", c => c.GetOrCreatePeerAsync("w", "bob"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                var created = await s.Do("create a batch", c => c.CreateConclusionsAsync("w",
                [
                    new ConclusionCreate("Bob enjoys green tea in the morning", "alice", "bob", "s"),
                    new ConclusionCreate("Bob owns a red bicycle", "alice", "bob"),
                    new ConclusionCreate("Alice is learning Japanese 😀", "alice", "alice"),
                ]));
                await s.Do("unknown observer stores nothing", c => c.CreateConclusionsAsync("w",
                    [new ConclusionCreate("a", "alice", "bob"), new ConclusionCreate("b", "nobody", "bob")]));
                await s.Do("unknown session", c => c.CreateConclusionsAsync("w", [new ConclusionCreate("a", "alice", "bob", "missing")]));
                await s.Do("empty batch", c => c.CreateConclusionsAsync("w", []));
                await s.Do("101 conclusions", c => c.CreateConclusionsAsync("w", [.. Enumerable.Range(0, 101).Select(i => new ConclusionCreate($"c{i}", "alice", "bob"))]));
                await s.Do("empty content at index 1", c => c.CreateConclusionsAsync("w", [new ConclusionCreate("ok", "alice", "bob"), new ConclusionCreate("", "alice", "bob")]));
                await s.Do("content over the limit", c => c.CreateConclusionsAsync("w", [new ConclusionCreate(new string('x', 65_536), "alice", "bob")]));
                await s.Do("invalid observer id", c => c.CreateConclusionsAsync("w", [new ConclusionCreate("a", "bad id!", "bob")]));
                await s.Do("list", c => c.ListConclusionsAsync("w", null, FirstPage));
                await s.Do("list about bob, reversed and paged", c => c.ListConclusionsAsync("w", Obj("""{"observed_id":"bob"}"""), new PageRequest(1, 1, Reverse: true)));
                await s.Do("list by session", c => c.ListConclusionsAsync("w", Obj("""{"session_id":"s"}"""), FirstPage));
                await s.Do("list bad filter", c => c.ListConclusionsAsync("w", Obj("""{"observer_id":{"regex":"a"}}"""), FirstPage));
                await s.Do("query top 1", c => c.QueryConclusionsAsync("w", new ConclusionQuery("Bob enjoys green tea in the morning", 1)));
                await s.Do("query with defaults", c => c.QueryConclusionsAsync("w", new ConclusionQuery("bicycle")));
                await s.Do("query filtered to alice", c => c.QueryConclusionsAsync("w", new ConclusionQuery("Japanese", Filters: Obj("""{"observed_id":"alice"}"""))));
                await s.Do("query top_k 0", c => c.QueryConclusionsAsync("w", new ConclusionQuery("q", 0)));
                await s.Do("query distance 2", c => c.QueryConclusionsAsync("w", new ConclusionQuery("q", Distance: 2)));
                var first = created?[0].Id ?? "unavailable";
                await s.Do("get", c => c.GetConclusionAsync("w", first));
                await s.Do("get a missing conclusion", c => c.GetConclusionAsync("w", "missingconclusion"));
                await s.Do("get an invalid id", c => c.GetConclusionAsync("w", "bad id!"));
                await s.Do("delete", c => c.DeleteConclusionAsync("w", first));
                await s.Do("get after delete", c => c.GetConclusionAsync("w", first));
                await s.Do("delete again", c => c.DeleteConclusionAsync("w", first));
                await s.Do("delete a missing conclusion", c => c.DeleteConclusionAsync("w", "missingconclusion"));
                await s.Do("list after delete", c => c.ListConclusionsAsync("w", null, FirstPage));
            }),
        new(
            "peer memory: card, representation, context",
            [
                nameof(INachosClient.GetPeerCardAsync), nameof(INachosClient.SetPeerCardAsync),
                nameof(INachosClient.GetRepresentationAsync), nameof(INachosClient.GetPeerContextAsync),
            ],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("alice", c => c.GetOrCreatePeerAsync("w", "alice"));
                await s.Do("bob", c => c.GetOrCreatePeerAsync("w", "bob"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("no card yet", c => c.GetPeerCardAsync("w", "alice"));
                await s.Do("set own card", c => c.SetPeerCardAsync("w", "alice", ["IDENTITY: Alice", "likes tea"]));
                await s.Do("set card about bob", c => c.SetPeerCardAsync("w", "alice", ["Bob is a friend"], "bob"));
                await s.Do("replace own card", c => c.SetPeerCardAsync("w", "alice", []));
                await s.Do("own card", c => c.GetPeerCardAsync("w", "alice"));
                await s.Do("card about bob", c => c.GetPeerCardAsync("w", "alice", "bob"));
                await s.Do("card about a missing target", c => c.SetPeerCardAsync("w", "alice", ["x"], "nobody"));
                await s.Do("card with an invalid target", c => c.GetPeerCardAsync("w", "alice", "bad id!"));
                await s.Do("conclusions", c => c.CreateConclusionsAsync("w",
                [
                    new ConclusionCreate("Bob enjoys green tea", "alice", "bob", "s"),
                    new ConclusionCreate("Bob owns a red bicycle", "alice", "bob"),
                    new ConclusionCreate("Alice is learning Japanese", "alice", "alice"),
                ]));
                await s.Do("own representation", c => c.GetRepresentationAsync("w", "alice", new PeerRepresentationGet()));
                await s.Do("representation of bob with search", c => c.GetRepresentationAsync("w", "alice",
                    new PeerRepresentationGet(Target: "bob", SearchQuery: "bicycle", SearchTopK: 1, IncludeMostFrequent: true, MaxConclusions: 5)));
                await s.Do("representation limited to session s", c => c.GetRepresentationAsync("w", "alice", new PeerRepresentationGet(SessionId: "s", Target: "bob")));
                await s.Do("representation with a filter", c => c.GetRepresentationAsync("w", "alice",
                    new PeerRepresentationGet(Target: "bob", Filters: Obj("""{"session_id":"s"}"""))));
                await s.Do("representation max_conclusions 0", c => c.GetRepresentationAsync("w", "alice", new PeerRepresentationGet(MaxConclusions: 0)));
                await s.Do("representation with a scope", c => c.GetRepresentationAsync("w", "alice", new PeerRepresentationGet(Scope: JsonValue.Create("named"))));
                await s.Do("context about bob", c => c.GetPeerContextAsync("w", "alice", new PeerContextQuery(Target: "bob", SearchQuery: "tea", SearchTopK: 2, SearchMaxDistance: 1, IncludeMostFrequent: false, MaxConclusions: 10)));
                await s.Do("own context", c => c.GetPeerContextAsync("w", "alice", new PeerContextQuery()));
                await s.Do("context search_top_k 101", c => c.GetPeerContextAsync("w", "alice", new PeerContextQuery(SearchTopK: 101)));
            }),
        new(
            "queue status",
            [nameof(INachosClient.GetQueueStatusAsync)],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("empty", c => c.GetQueueStatusAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("messages", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("I like tea", "alice"), new MessageCreate("I like coffee", "bob")]));
                await s.Do("after messages", c => c.GetQueueStatusAsync("w"));
                await s.Do("filtered", c => c.GetQueueStatusAsync("w", observerId: "alice", senderId: "bob", sessionId: "s"));
                await s.Do("invalid observer id", c => c.GetQueueStatusAsync("w", observerId: "bad id!"));
            }),
        new(
            "search: workspace, session, peer",
            [nameof(INachosClient.SearchWorkspaceAsync), nameof(INachosClient.SearchSessionAsync), nameof(INachosClient.SearchPeerAsync)],
            async s =>
            {
                await s.Do("search a missing workspace", c => c.SearchWorkspaceAsync("w", new WorkspaceMessageSearchOptions("tea")));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("other session", c => c.GetOrCreateSessionAsync("w", "other"));
                await s.Do("messages", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("I like green tea", "alice"), new MessageCreate("The train was late", "bob")]));
                // Results that tie on terms matched and recency are ordered by generated id, which differs between the two
                // stores, so no two matches of a query here tie.
                await s.Do("other messages", c => c.CreateMessagesAsync("w", "other", [new MessageCreate("tea elsewhere", "alice")]));
                await s.Do("workspace search", c => c.SearchWorkspaceAsync("w", new WorkspaceMessageSearchOptions("green tea")));
                await s.Do("workspace search, limit 1", c => c.SearchWorkspaceAsync("w", new WorkspaceMessageSearchOptions("green tea", 1)));
                await s.Do("workspace search filtered to bob", c => c.SearchWorkspaceAsync("w", new WorkspaceMessageSearchOptions("train", Filters: Obj("""{"peer_id":"bob"}"""))));
                await s.Do("workspace search with a scope", c => c.SearchWorkspaceAsync("w", new WorkspaceMessageSearchOptions("tea", Scope: "named")));
                await s.Do("blank query", c => c.SearchWorkspaceAsync("w", new WorkspaceMessageSearchOptions(" ")));
                await s.Do("session search", c => c.SearchSessionAsync("w", "s", new MessageSearchOptions("green tea")));
                await s.Do("missing session search", c => c.SearchSessionAsync("w", "missing", new MessageSearchOptions("green tea")));
                await s.Do("session search limit 0", c => c.SearchSessionAsync("w", "s", new MessageSearchOptions("tea", 0)));
                await s.Do("session search limit 101", c => c.SearchSessionAsync("w", "s", new MessageSearchOptions("tea", 101)));
                await s.Do("peer search as bob", c => c.SearchPeerAsync("w", "bob", new MessageSearchOptions("green tea")));
                await s.Do("peer search with a bad filter", c => c.SearchPeerAsync("w", "alice", new MessageSearchOptions("tea", Filters: Obj("""{"peer_id":{"regex":"a"}}"""))));
            }),
        new(
            "session context and summaries",
            [nameof(INachosClient.GetSessionContextAsync), nameof(INachosClient.GetSessionSummariesAsync)],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("other session", c => c.GetOrCreateSessionAsync("w", "other"));
                await s.Do("messages", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("first", "alice"), new MessageCreate("second", "bob"), new MessageCreate("third", "alice")]));
                await s.Do("conclusion", c => c.CreateConclusionsAsync("w", [new ConclusionCreate("Alice likes tea", "alice", "alice", "s")]));
                await s.Do("context", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery()));
                await s.Do("context, one token", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(Tokens: 1)));
                await s.Do("context about alice", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerTarget: "alice", SearchQuery: "tea", SearchTopK: 2)));
                await s.Do("context from bob's perspective", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerTarget: "alice", PeerPerspective: "bob")));
                await s.Do("context over two sessions", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerTarget: "alice", Sessions: ["s", "other"])));
                await s.Do("context limited to the session", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerTarget: "alice", LimitToSession: true, Summary: false)));
                await s.Do("context with sessions lacking this one", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerTarget: "alice", Sessions: ["other"])));
                await s.Do("context tokens 0", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(Tokens: 0)));
                await s.Do("context tokens over the maximum", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(Tokens: 100_001)));
                await s.Do("context perspective without a target", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerPerspective: "bob")));
                await s.Do("context with a scope", c => c.GetSessionContextAsync("w", "s", new SessionContextQuery(PeerTarget: "alice", Scope: "named")));
                await s.Do("context of a missing session", c => c.GetSessionContextAsync("w", "missing", new SessionContextQuery()));
                await s.Do("summaries", c => c.GetSessionSummariesAsync("w", "s"));
                await s.Do("summaries of a missing session", c => c.GetSessionSummariesAsync("w", "missing"));
            }),
        new(
            "upload",
            [nameof(INachosClient.UploadMessagesAsync)],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                var file = new MessageUpload("one heron"u8.ToArray(), "notes.txt", "text/plain", "alice", """{"a":1}""");
                await s.Do("upload", async c => (await c.UploadMessagesAsync("w", "s", file, "k"))
                    .Select(m => new { m.Content, m.PeerId, m.Metadata }).ToArray());
                await s.Do("the same key again", async c => (await c.UploadMessagesAsync("w", "s", file, "k")).Count);
                await s.Do("the key with another file", c => c.UploadMessagesAsync("w", "s", file with { PeerId = "bob" }, "k"));
                await s.Do("a type that is not text", c => c.UploadMessagesAsync("w", "s", file with { ContentType = "image/png" }));
                await s.Do("a type that does not parse", c => c.UploadMessagesAsync("w", "s", file with { ContentType = "nonsense" }));
                await s.Do("a missing session", c => c.UploadMessagesAsync("w", "missing", file));
                await s.Do("one message", async c => (await c.ListMessagesAsync("w", "s", null, FirstPage)).Total);
            }),
        new(
            "clone",
            [nameof(INachosClient.CloneSessionAsync)],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s", Obj("""{"a":1}""")));
                await s.Do("messages", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("hello", "alice")]));
                // The clone's name is generated, so each side records what does not depend on it.
                string? first = null;
                await s.Do("clone", async c =>
                {
                    var clone = await c.CloneSessionAsync("w", "s", idempotencyKey: "k");
                    first = clone.Id;
                    return new { clone.IsActive, clone.WorkspaceId, clone.Metadata, clone.Configuration, clone.CreatedAt };
                });
                await s.Do("the same key again", async c => (await c.CloneSessionAsync("w", "s", idempotencyKey: "k")).Id == first);
                await s.Do("the key with another request", c => c.CloneSessionAsync("w", "s", "nope", "k"));
                await s.Do("through a missing message", c => c.CloneSessionAsync("w", "s", "nope"));
                await s.Do("clone a missing session", c => c.CloneSessionAsync("w", "missing"));
                await s.Do("two sessions", async c => (await c.ListSessionsAsync("w", null, FirstPage)).Total);
            }),
        new(
            "deletion and jobs",
            [nameof(INachosClient.DeleteSessionAsync), nameof(INachosClient.DeleteWorkspaceAsync), nameof(INachosClient.ListJobsAsync)],
            async s =>
            {
                await s.Do("delete a missing workspace", c => c.DeleteWorkspaceAsync("w"));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("no jobs", c => c.ListJobsAsync("w", FirstPage));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("messages", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("hello", "alice")]));
                await s.Do("delete the workspace with an active session", c => c.DeleteWorkspaceAsync("w"));
                await s.Do("delete a missing session", c => c.DeleteSessionAsync("w", "missing"));
                await s.Do("delete the session", c => c.DeleteSessionAsync("w", "s"));
                await s.Do("delete the session again", c => c.DeleteSessionAsync("w", "s"));
                await s.Do("write under the deleted session", c => c.CreateMessagesAsync("w", "s", [new MessageCreate("late", "alice")]));
                await s.Do("one job", c => c.ListJobsAsync("w", FirstPage));
                await s.Do("delete the workspace", c => c.DeleteWorkspaceAsync("w"));
                await s.Do("delete the workspace again", c => c.DeleteWorkspaceAsync("w"));
                await s.Do("write under the deleted workspace", c => c.UpdateWorkspaceAsync("w", Obj("""{"a":1}""")));
                await s.Do("both jobs, newest first", c => c.ListJobsAsync("w", new PageRequest(1, 1, Reverse: true)));
            }),
        new(
            "scopes",
            [
                nameof(INachosClient.GetOrCreateScopeAsync), nameof(INachosClient.GetScopeAsync),
                nameof(INachosClient.ListScopesAsync), nameof(INachosClient.AddScopeSessionsAsync),
                nameof(INachosClient.RemoveScopeSessionsAsync), nameof(INachosClient.RemoveScopeSessionAsync),
                nameof(INachosClient.ListScopeSessionsAsync), nameof(INachosClient.GetScopeStatusAsync),
                nameof(INachosClient.ListSessionsByScopeAsync),
            ],
            async s =>
            {
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("in scopes", c => c.GetOrCreateSessionAsync("w", "t", scopes: ["team", "other"]));
                await s.Do("make", c => c.GetOrCreateScopeAsync("w", "new", new JsonObject { ["a"] = 1 }));
                await s.Do("find", c => c.GetOrCreateScopeAsync("w", "new"));
                await s.DoInvalidBodyId("bad name", "a.b", "string_pattern_mismatch", c => c.GetOrCreateScopeAsync("w", "a.b"));
                await s.Do("get", c => c.GetScopeAsync("w", "team"));
                await s.Do("get missing", c => c.GetScopeAsync("w", "absent"));
                await s.Do("list", c => c.ListScopesAsync("w", null, false, FirstPage));
                await s.Do("list counted", c => c.ListScopesAsync("w", null, true, FirstPage));
                await s.Do("add", c => c.AddScopeSessionsAsync("w", "team", ["s"]));
                await s.Do("add missing", c => c.AddScopeSessionsAsync("w", "team", ["s", "absent"]));
                await s.Do("add nothing", c => c.AddScopeSessionsAsync("w", "team", []));
                await s.Do("members", c => c.ListScopeSessionsAsync("w", "team", new PageRequest(Reverse: true)));
                await s.Do("status", c => c.GetScopeStatusAsync("w", "team"));
                await s.Do("of a scope", c => c.ListSessionsByScopeAsync("w", null, new SessionScopeOptions("team"), FirstPage));
                await s.Do("of none", c => c.ListSessionsByScopeAsync("w", null, new SessionScopeOptions(InNoScope: true), FirstPage));
                await s.Do("named", c => c.ListSessionsByScopeAsync("w", null, new SessionScopeOptions(IncludeScopes: true), FirstPage));
                await s.Do("both", c => c.ListSessionsByScopeAsync("w", null, new SessionScopeOptions("team", true), FirstPage));
                await s.Do("remove", c => c.RemoveScopeSessionsAsync("w", "team", ["s"]));
                await s.Do("remove one", c => c.RemoveScopeSessionAsync("w", "team", "t"));
                await s.Do("empty", c => c.ListScopeSessionsAsync("w", "team", FirstPage));
            }),
        new(
            "schedule dream",
            [nameof(INachosClient.ScheduleDreamAsync)],
            async s =>
            {
                await s.Do("dream in a missing workspace", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice"));
                await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
                await s.Do("peer", c => c.GetOrCreatePeerAsync("w", "alice"));
                await s.Do("other peer", c => c.GetOrCreatePeerAsync("w", "bob"));
                await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s"));
                await s.Do("omni dream", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice"));
                await s.Do("the same dream again", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice"));
                await s.Do("omni dream about another peer", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice", "bob"));
                await s.Do("card refresh with a rebuild", c => c.ScheduleDreamAsync("w", DreamType.CardRefresh, "alice", "bob", rebuild: true));
                await s.Do("session-scoped dream", c => c.ScheduleDreamAsync("w", DreamType.Omni, "bob", sessionId: "s"));
                await s.Do("rebuild on omni", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice", rebuild: true));
                await s.Do("dream for a missing peer", c => c.ScheduleDreamAsync("w", DreamType.Omni, "nobody"));
                await s.Do("dream about a missing peer", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice", "nobody"));
                await s.Do("dream in a missing session", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice", sessionId: "missing"));
                await s.Do("dream with an invalid observer", c => c.ScheduleDreamAsync("w", DreamType.Omni, "not valid"));
                // A deleting session is a conflict only while dreaming is enabled: a disabled configuration is rejected first.
                await s.Do("delete the session", c => c.DeleteSessionAsync("w", "s"));
                await s.Do("dream in the deleting session", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice", sessionId: "s"));
                await s.Do("disable dreaming", c => c.UpdateWorkspaceAsync("w", configuration: new WorkspaceConfiguration(Dream: new DreamConfiguration(Enabled: false))));
                await s.Do("dream while disabled", c => c.ScheduleDreamAsync("w", DreamType.Omni, "alice"));
            }),
    ];

    public static TheoryData<string> ScenarioNames => [.. Scenarios.Select(s => s.Name)];

    [Theory]
    [MemberData(nameof(ScenarioNames))]
    public async Task Http_MatchesInProcess(string name)
    {
        var scenario = Scenarios.Single(s => s.Name == name);
        using var harness = new RoundTripHarness();
        var http = new Steps(harness.Http, Side.Http, () => harness.Wire.Requests.Count);
        var inProcess = new Steps(harness.InProcess, Side.InProcess);

        await scenario.Run(http);
        await scenario.Run(inProcess);

        http.Entries.Count.ShouldBe(inProcess.Entries.Count);
        for (var i = 0; i < http.Entries.Count; i++)
        {
            http.Entries[i].ShouldBe(inProcess.Entries[i], $"step {i}: HTTP vs in-process");
        }

        http.Entries.ShouldContain(e => e.Contains(" => ", StringComparison.Ordinal), "a scenario must have successful steps");
        foreach (var steps in new[] { http, inProcess })
        {
            scenario.Covers.Where(op => !steps.Called.Contains(op)).ShouldBeEmpty("declared operations the scenario never called");
        }

        // Every step reached the server exactly once: none is rejected client-side (that would be 0) and none was
        // retried (more than 1). A step added later that the client rejects before sending must change this rule.
        http.Sent.Where(step => step.Requests != 1).Select(step => $"{step.Label}: {step.Requests}").ShouldBeEmpty("requests per step");
        http.Sent.Count.ShouldBe(http.Entries.Count);
    }

    /// <summary>
    /// A dream aimed at a session that is being deleted is a 409 and one against a workspace that has dreaming disabled is
    /// a 422, on both clients. The two outcomes are only distinguishable when the conflict is attempted while dreaming is
    /// still enabled (a disabled configuration is rejected first), so the scenario orders them that way.
    /// </summary>
    [Fact]
    public async Task ScheduleDream_DeletingSessionIsAConflict_DisabledDreamingIsValidation_OnBothClients()
    {
        var scenario = Scenarios.Single(s => s.Name == "schedule dream");
        using var harness = new RoundTripHarness();
        var http = new Steps(harness.Http, Side.Http, () => harness.Wire.Requests.Count);
        var inProcess = new Steps(harness.InProcess, Side.InProcess);

        await scenario.Run(http);
        await scenario.Run(inProcess);

        // Both clients are checked before any assertion fails, so a failure names each side's actual outcome.
        var mismatches = new List<string>();
        foreach (var (side, steps) in new[] { ("HTTP", http), ("in-process", inProcess) })
        {
            foreach (var (label, expected) in new[]
            {
                ("dream in the deleting session", "ConflictException"),
                ("dream while disabled", "NachosValidationException"),
            })
            {
                var entry = steps.Entries.Single(e => e.StartsWith(label + " ", StringComparison.Ordinal));
                if (!entry.StartsWith($"{label} !! {expected}: ", StringComparison.Ordinal))
                {
                    mismatches.Add($"{side}: expected {expected}, got {entry}");
                }
            }
        }

        mismatches.ShouldBeEmpty();
    }

    [Fact]
    public void EveryOperation_HasARoundTrip()
    {
        var operations = typeof(INachosClient).GetMethods().Select(m => m.Name)
            .Distinct().Order().ToArray();
        var covered = Scenarios.SelectMany(s => s.Covers).Concat(AdminOperations).Concat(ChatOperations).ToHashSet();

        operations.Where(o => !covered.Contains(o)).ShouldBeEmpty("INachosClient operations without a round trip");
        covered.Where(c => !operations.Contains(c)).ShouldBeEmpty("covered names that are not operations");
    }

    /// <summary>
    /// Both chat operations give the same answer, frames, evidence and not-found outcomes over HTTP as in process.
    /// Evidence is compared by content and counts: conclusion ids are generated per side and
    /// the trace id depends on each host's activity listeners.
    /// </summary>
    [Fact]
    public async Task Chat_HttpMatchesInProcess()
    {
        using var harness = new RoundTripHarness(inProcessFakeAI: true);
        var http = new Steps(harness.Http, Side.Http, () => harness.Wire.Requests.Count);
        var inProcess = new Steps(harness.InProcess, Side.InProcess);

        foreach (var s in new[] { http, inProcess })
        {
            await s.Do("workspace", c => c.GetOrCreateWorkspaceAsync("w"));
            await s.Do("alice", c => c.GetOrCreatePeerAsync("w", "alice"));
            await s.Do("session", c => c.GetOrCreateSessionAsync("w", "s", peers: new Dictionary<string, SessionPeerConfig> { ["alice"] = new() }));
            await s.Do("nothing known yet", async c => Project(await c.ChatAsync("w", "alice", new DialecticOptions("what does alice drink?", IncludeEvidence: true))));
            await s.Do("conclusions", async c => (await c.CreateConclusionsAsync("w", [
                new ConclusionCreate("alice likes green tea", "alice", "alice", "s"),
                new ConclusionCreate("alice dislikes coffee", "alice", "alice"),
            ])).Count);
            var question = new DialecticOptions("what does alice drink?", "minimal", IncludeEvidence: true);
            await s.Do("chat", async c => Project(await c.ChatAsync("w", "alice", question)));
            await s.Do("chat without evidence", async c => Project(await c.ChatAsync("w", "alice", question with { IncludeEvidence = false })));
            await s.Do("chat in the session", async c => Project(await c.ChatAsync("w", "alice", question with { SessionId = "s" })));
            await s.Do("structured", async c => Project(await c.ChatAsync("w", "alice", question with
            {
                ResponseFormat = Obj("""{"type":"object","properties":{"drink":{"type":"string"}},"required":["drink"],"additionalProperties":false}"""),
            })));
            await s.Do("stream", async c => await ProjectStream(c.StreamChatAsync("w", "alice", question)));
            await s.Do("stream without evidence", async c => await ProjectStream(c.StreamChatAsync("w", "alice", question with { IncludeEvidence = false })));
            await s.Do("missing peer", async c => Project(await c.ChatAsync("w", "nobody", question)));
            await s.Do("missing session", async c => Project(await c.ChatAsync("w", "alice", question with { SessionId = "nope" })));
            await s.Do("stream in a missing workspace", async c => await ProjectStream(c.StreamChatAsync("missing", "alice", question)));
        }

        http.Entries.Count.ShouldBe(inProcess.Entries.Count);
        for (var i = 0; i < http.Entries.Count; i++)
        {
            http.Entries[i].ShouldBe(inProcess.Entries[i], $"step {i}: HTTP vs in-process");
        }

        http.Entries.ShouldContain(e => e.StartsWith("chat => ", StringComparison.Ordinal) && e.Contains("green tea", StringComparison.Ordinal));
        foreach (var steps in new[] { http, inProcess })
        {
            ChatOperations.Where(op => !steps.Called.Contains(op)).ShouldBeEmpty();
        }

        http.Sent.Where(step => step.Requests != 1).Select(step => $"{step.Label}: {step.Requests}").ShouldBeEmpty("requests per step");
    }

    private static object Project(DialecticResponse response) => new { response.Content, Evidence = Project(response.Evidence) };

    [Fact]
    public async Task StreamChat_InvalidQuery_ThrowsLocatedValidationOnFirstMove()
    {
        using var harness = new RoundTripHarness();
        await harness.Http.GetOrCreateWorkspaceAsync("w");
        await harness.Http.GetOrCreatePeerAsync("w", "alice");
        var before = harness.Wire.Requests.Count;
        await using var frames = harness.Http.StreamChatAsync("w", "alice", new DialecticOptions(""))
            .GetAsyncEnumerator();

        var error = await Should.ThrowAsync<RequestValidationException>(() => frames.MoveNextAsync().AsTask());

        var validation = error.Errors.ShouldHaveSingleItem();
        JsonSerializer.Serialize(validation.Loc, Compare).ShouldBe("""["body","query"]""");
        validation.Type.ShouldBe("string_too_short");
        validation.Msg.ShouldNotBeNullOrWhiteSpace();
        harness.Wire.Requests.Skip(before).ShouldBe(["POST /v3/workspaces/w/peers/alice/chat"]);
    }

    [Fact]
    public async Task StreamChat_PeerScopedKeyForAnotherPeer_ThrowsAuthOnFirstMove()
    {
        using var factory = new NachosApiFactory();
        using var server = factory.WithAuth(new SigningKeyOptions
        {
            Keys = [new("test", "synthetic-client-round-trip-signing-key-only")],
        });
        using var scope = server.Services.CreateScope();
        var seed = scope.ServiceProvider.GetRequiredService<INachosClient>();
        await seed.GetOrCreateWorkspaceAsync("w");
        await seed.GetOrCreatePeerAsync("w", "alice");
        await seed.GetOrCreatePeerAsync("w", "bob");
        var key = server.Services.GetRequiredService<IKeyIssuer>().Issue(new(false, "w", "alice", null, null));
        using var http = server.CreateClient();
        var client = new NachosHttpClient(http, new NachosClientOptions { BaseAddress = http.BaseAddress!, ApiKey = key });
        var options = new DialecticOptions("q");
        await using (var allowed = client.StreamChatAsync("w", "alice", options).GetAsyncEnumerator())
        {
            (await allowed.MoveNextAsync()).ShouldBeTrue();
            allowed.Current.Done.ShouldBeTrue();
        }

        await using var denied = client.StreamChatAsync("w", "bob", options).GetAsyncEnumerator();
        var error = await Should.ThrowAsync<AuthException>(() => denied.MoveNextAsync().AsTask());

        error.Message.ShouldBe("Unauthorized");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Chat_WithoutModel_ReportsServiceUnavailableOnBothClients(bool stream)
    {
        using var harness = new RoundTripHarness(configureServer: builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<NachosChatClients>();
            services.RemoveAll<IWorkHandler>();
        }));
        foreach (var client in new[] { harness.Http, harness.InProcess })
        {
            await client.GetOrCreateWorkspaceAsync("w");
            await client.GetOrCreatePeerAsync("w", "alice");
        }

        var before = harness.Wire.Requests.Count;
        var local = await Should.ThrowAsync<ServiceUnavailableException>(() => Chat(harness.InProcess));
        local.Message.ShouldContain("no chat model");
        local.RetryAfter.ShouldBeNull();
        var http = await Should.ThrowAsync<HttpRequestException>(() => Chat(harness.Http));
        http.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        http.Message.ShouldContain(local.Message);
        NachosExceptionData.TryGetRetryAfter(http, out _).ShouldBeFalse();
        harness.Wire.Requests.Skip(before).ShouldBe(["POST /v3/workspaces/w/peers/alice/chat"]);

        async Task Chat(INachosClient client)
        {
            var options = new DialecticOptions("q");
            if (stream)
            {
                await using var frames = client.StreamChatAsync("w", "alice", options).GetAsyncEnumerator();
                await frames.MoveNextAsync();
            }
            else
            {
                await client.ChatAsync("w", "alice", options);
            }
        }
    }

    private static object? Project(Evidence? evidence) => evidence is null ? null : new
    {
        Conclusions = evidence.Conclusions.Select(c => new { c.Content, c.ObserverId, c.ObservedId, c.SessionId, c.Level, c.SourceIds.Count }).ToArray(),
        Messages = evidence.Messages.Count,
        ToolCalls = evidence.ToolCalls.Select(call => call.ToolName).ToArray(),
    };

    private static async Task<object> ProjectStream(IAsyncEnumerable<DialecticStreamFrame> stream)
    {
        var frames = new List<object>();
        await foreach (var frame in stream)
        {
            frames.Add(new { frame.Delta?.Content, frame.Done, Evidence = Project(frame.Evidence) });
        }

        return frames;
    }

    [Fact]
    public async Task AddGrant_IsNoContent_AndSentOnce()
    {
        using var harness = new RoundTripHarness();

        await harness.Http.AddGrantAsync("00000000-0000-0000-0000-000000000001", null, GrantRoles.Workspace);

        harness.Wire.Requests.ShouldBe(["POST /v3/admin/grants"]);
    }

    [Fact]
    public async Task CreateKey_WithoutConfiguredSigningKeys_Is422_AndNotRetried()
    {
        using var harness = new RoundTripHarness();

        var ex = await Should.ThrowAsync<NachosValidationException>(() => harness.Http.CreateKeyAsync("w"));

        ex.Message.ShouldNotBeNullOrWhiteSpace();
        ex.Message.ShouldNotContain("Not implemented in this Nachos version");
        harness.Wire.Requests.ShouldBe(["POST /v3/keys?workspace_id=w"]);
    }

    /// <summary>
    /// An invalid body id together with non-empty <c>scopes</c>: the located schema error comes first, and nothing is stored.
    /// The request goes through the named pipeline by hand and the response through the client's own mapping.
    /// </summary>
    [Fact]
    public async Task InvalidSessionId_WithNonEmptyScopes_IsTheLocatedSchemaError()
    {
        using var harness = new RoundTripHarness();
        await harness.Http.GetOrCreateWorkspaceAsync("w");
        using var http = harness.CreatePipelineClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "v3/workspaces/w/sessions")
        {
            Content = new StringContent("""{"id":"bad id!","scopes":["team"],"peers":{"not-stored":{}}}""", Encoding.UTF8, "application/json"),
        };
        request.Options.Set(RetryHandler.RouteTemplate, "/v3/workspaces/{workspace_id}/sessions");

        using var response = await http.SendAsync(request);
        var mapped = await MapAsync(response);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var error = mapped.ShouldBeOfType<RequestValidationException>().Errors.ShouldHaveSingleItem();
        JsonSerializer.Serialize(error.Loc, Compare).ShouldBe("""["body","id"]""");
        error.Type.ShouldBe("string_pattern_mismatch");
        harness.Wire.Requests.ShouldBe(["POST /v3/workspaces", "POST /v3/workspaces/w/sessions"]);
        (await harness.Http.ListSessionsAsync("w", null, FirstPage)).Total.ShouldBe(0);
        (await harness.Http.ListPeersAsync("w", null, null, FirstPage)).Total.ShouldBe(0);
    }

    /// <summary>
    /// A body that is not valid UTF-8 is rejected as a whole, as a located 422 at <c>["body"]</c>. The client always
    /// sends what it serialized (valid UTF-8), so the bytes go through the named pipeline by hand and the response
    /// through the client's own mapping.
    /// </summary>
    [Fact]
    public async Task InvalidUtf8Body_IsAJsonInvalidErrorLocatedAtTheBody()
    {
        using var harness = new RoundTripHarness();
        using var http = harness.CreatePipelineClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "v3/workspaces")
        {
            Content = new ByteArrayContent([(byte)'{', (byte)'"', (byte)'i', (byte)'d', (byte)'"', (byte)':', (byte)'"', 0xFF, 0xFE, (byte)'"', (byte)'}']),
        };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("application/json");
        request.Options.Set(RetryHandler.RouteTemplate, "/v3/workspaces");

        using var response = await http.SendAsync(request);
        var mapped = await MapAsync(response);

        response.StatusCode.ShouldBe(HttpStatusCode.UnprocessableEntity);
        var error = mapped.ShouldBeOfType<RequestValidationException>().Errors.ShouldHaveSingleItem();
        JsonSerializer.Serialize(error.Loc, Compare).ShouldBe("""["body"]""");
        error.Type.ShouldBe("json_invalid");
        harness.Wire.Requests.ShouldBe(["POST /v3/workspaces"]);
        (await harness.Http.ListWorkspacesAsync(null, FirstPage)).Total.ShouldBe(0);
    }

    /// <summary>The exception <see cref="NachosHttpClient"/> would raise for <paramref name="response"/>.</summary>
    private static async Task<Exception> MapAsync(HttpResponseMessage response) =>
        ErrorMapper.Map(response, await response.Content.ReadAsStringAsync(), "POST (by hand)", RedactionSecrets.None, TimeProvider.System);

    [Fact]
    public void Normalization_AliasesOnlyMessageIds()
    {
        var a = new Steps(null!);
        var b = new Steps(null!);
        a.Record("m", new[] { Sample, Sample with { Id = "id-C", Content = "two" } });
        b.Record("m", new[] { Sample with { Id = "id-B" }, Sample with { Id = "id-D", Content = "two" } });

        a.Entries.ShouldBe(b.Entries);
        a.Entries.Single().ShouldContain("<message#0>");
        a.Entries.Single().ShouldContain("<message#1>");
    }

    private static readonly Message Sample = new("id-A", "hi", "alice", "s", Obj("""{"k":1}"""), RoundTripHarness.Start, "w", 1);

    public static TheoryData<string, object, object> DeterministicChanges => new()
    {
        { "content", Sample, Sample with { Content = "other" } },
        { "peer", Sample, Sample with { PeerId = "bob" } },
        { "session", Sample, Sample with { SessionId = "s2" } },
        { "workspace", Sample, Sample with { WorkspaceId = "w2" } },
        { "metadata", Sample, Sample with { Metadata = Obj("""{"k":2}""") } },
        { "created_at", Sample, Sample with { CreatedAt = Sample.CreatedAt.AddTicks(1) } },
        { "token_count", Sample, Sample with { TokenCount = 2 } },
        { "one id for two messages", new[] { Sample, Sample with { Id = "id-B" } }, new[] { Sample, Sample } },
        { "id order", new[] { Sample, Sample with { Id = "id-B" } }, new[] { Sample with { Id = "id-B" }, Sample with { Content = "x" } } },
    };

    /// <summary>
    /// Aliasing is confined to the <c>id</c> property: two messages whose content repeats their own, different ids
    /// stay different (a whole-text replacement would have made them equal), while the ids themselves are aliased.
    /// </summary>
    [Fact]
    public void Normalization_LeavesAnIdLikeStringInContentAlone()
    {
        var a = new Steps(null!);
        var b = new Steps(null!);

        a.Record("m", Sample with { Content = "see " + Sample.Id });
        b.Record("m", Sample with { Id = "id-B", Content = "see id-B" });

        a.Entries.ShouldNotBe(b.Entries);
        a.Entries.Single().ShouldContain("\"id\":\"<message#0>\"");
        a.Entries.Single().ShouldContain("\"content\":\"see id-A\"");
        b.Entries.Single().ShouldContain("\"id\":\"<message#0>\"");
        b.Entries.Single().ShouldContain("\"content\":\"see id-B\"");
    }

    /// <summary>
    /// Aliasing stops at the record's own <c>id</c>: a metadata <c>id</c> that happens to equal the message's generated
    /// id is caller data, so two messages differing only there stay different (a replacement reaching nested values
    /// would alias both and make them equal), while their own ids are aliased; in a page and a list too.
    /// </summary>
    [Theory]
    [InlineData("entity")]
    [InlineData("list")]
    [InlineData("page")]
    public void Normalization_LeavesANestedIdEqualToTheGeneratedIdAlone(string shape)
    {
        var a = new Steps(null!);
        var b = new Steps(null!);
        var left = Sample with { Metadata = Obj("""{"id":"id-A"}""") };
        var right = Sample with { Id = "id-B", Metadata = Obj("""{"id":"id-B"}""") };

        a.Record("m", Shape(left));
        b.Record("m", Shape(right));

        a.Entries.ShouldNotBe(b.Entries);
        a.Entries.Single().ShouldContain("\"id\":\"<message#0>\"");
        a.Entries.Single().ShouldContain("\"metadata\":{\"id\":\"id-A\"}");
        b.Entries.Single().ShouldContain("\"id\":\"<message#0>\"");
        b.Entries.Single().ShouldContain("\"metadata\":{\"id\":\"id-B\"}");

        object Shape(Message message) => shape switch
        {
            "list" => new[] { message },
            "page" => new Page<Message>([message], 1, 1, 1, 1),
            _ => message,
        };
    }

    [Theory]
    [MemberData(nameof(DeterministicChanges))]
    public void Normalization_DoesNotHideADeterministicField(string _, object left, object right)
    {
        var a = new Steps(null!);
        var b = new Steps(null!);

        a.Record("m", left);
        b.Record("m", right);

        a.Entries.ShouldNotBe(b.Entries);
    }

    [Theory]
    [InlineData("created_at")]
    [InlineData("metadata")]
    [InlineData("configuration")]
    public void Normalization_DoesNotHideAWorkspaceField(string field)
    {
        var a = new Steps(null!);
        var b = new Steps(null!);
        var workspace = new Workspace("w", Obj("""{"k":1}"""), Obj("""{"c":1}"""), RoundTripHarness.Start, "u-w");

        a.Record("w", workspace);
        b.Record("w", field switch
        {
            "created_at" => workspace with { CreatedAt = workspace.CreatedAt.AddSeconds(1) },
            "metadata" => workspace with { Metadata = Obj("""{"k":2}""") },
            _ => workspace with { Configuration = new JsonObject() },
        });

        a.Entries.ShouldNotBe(b.Entries);
    }

    [Fact]
    public void Exceptions_AreRecordedWithTheirDistinguishingDetail()
    {
        var a = new Steps(null!);
        var b = new Steps(null!);

        a.RecordError("e", new RequestValidationException([new ValidationError(["body", "messages", 1, "peer_id"], "bad", "value_error")]));
        b.RecordError("e", new RequestValidationException([new ValidationError(["body", "messages", 2, "peer_id"], "bad", "value_error")]));

        a.Entries.ShouldNotBe(b.Entries);
    }

    private static JsonObject Obj(string json) => JsonNode.Parse(json)!.AsObject();

    /// <summary>A named call sequence and the operations it must call.</summary>
    private sealed record Scenario(string Name, string[] Covers, Func<Steps, Task> Run);

    private enum Side
    {
        Http,
        InProcess,
    }

    /// <summary>
    /// Runs steps against one client (through a proxy that records which operations were called) and keeps one line
    /// per step: <c>"label => result"</c> or <c>"label !! exception"</c>, with message ids aliased.
    /// </summary>
    private sealed class Steps
    {
        /// <summary>What the in-process client says about an invalid id (<c>IdValidator</c>, the domain rule).</summary>
        private const string InProcessIdDetail = "id must be 1–512 ASCII letters, digits, '_' or '-'.";

        private readonly INachosClient _client;
        private readonly Side _side;
        private readonly Dictionary<string, string> _messageIds = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _conclusionIds = new(StringComparer.Ordinal);
        private readonly HashSet<string> _called = [];
        private readonly Func<int>? _wireCount;

        /// <param name="client">The client under test; null only for normalization tests that record by hand.</param>
        /// <param name="side">Which client this is, for the steps whose outcome differs by design.</param>
        /// <param name="wireCount">The number of requests the server has seen so far, for <see cref="Sent"/>.</param>
        public Steps(INachosClient client, Side side = Side.Http, Func<int>? wireCount = null)
        {
            _client = client is null ? null! : CallRecorder.Wrap(client, _called);
            _side = side;
            _wireCount = wireCount;
        }

        /// <summary>
        /// A create whose body <c>id</c> is invalid: the one outcome agreed to differ by client. The API rejects it at
        /// admission as schema validation, a located 422 with exactly one error at <c>["body","id"]</c> of
        /// <paramref name="type"/> (<c>string_too_short</c>, <c>string_too_long</c> or <c>string_pattern_mismatch</c>),
        /// which the HTTP client maps to <see cref="RequestValidationException"/>; the in-process client keeps the
        /// domain rule's <see cref="NachosValidationException"/>. Each side is asserted on its own shape here, and the
        /// step is recorded identically on both, so the line-for-line comparison of the scenario is unchanged. Neither
        /// side stores anything, which the scenario's later steps compare as strictly as any other.
        /// </summary>
        public async Task DoInvalidBodyId<T>(string label, string id, string type, Func<INachosClient, Task<T>> call)
        {
            var before = _wireCount?.Invoke();
            Exception? thrown = null;
            try
            {
                await call(_client);
            }
            catch (Exception ex)
            {
                thrown = ex;
            }
            finally
            {
                CountSent(label, before);
            }

            thrown.ShouldNotBeNull($"{label}: the {_side} client accepted the invalid id");
            if (_side == Side.Http)
            {
                var error = thrown.ShouldBeOfType<RequestValidationException>($"{label}: HTTP").Errors.ShouldHaveSingleItem($"{label}: HTTP errors");
                JsonSerializer.Serialize(error.Loc, Compare).ShouldBe("""["body","id"]""", $"{label}: HTTP loc");
                error.Type.ShouldBe(type, $"{label}: HTTP type");
                error.Msg.ShouldNotBeNullOrWhiteSpace($"{label}: HTTP msg");
                (id.Length > 0 && error.Msg.Contains(id, StringComparison.Ordinal)).ShouldBeFalse($"{label}: HTTP msg echoes the id");
            }
            else
            {
                thrown.ShouldBeOfType<NachosValidationException>($"{label}: in-process").Detail.ShouldBe(InProcessIdDetail, $"{label}: in-process detail");
            }

            Entries.Add($"{label} !! invalid body id ({type}): RequestValidationException at [body, id] over HTTP, NachosValidationException in process");
        }

        public List<string> Entries { get; } = [];

        /// <summary>Requests that reached the server during each step (only with a wire count).</summary>
        public List<(string Label, int Requests)> Sent { get; } = [];

        public HashSet<string> Called => _called;

        public async Task<T?> Do<T>(string label, Func<INachosClient, Task<T>> call)
        {
            var before = _wireCount?.Invoke();
            try
            {
                var result = await call(_client);
                Record(label, result);
                return result;
            }
            catch (Exception ex)
            {
                RecordError(label, ex);
                return default;
            }
            finally
            {
                CountSent(label, before);
            }
        }

        public async Task Do(string label, Func<INachosClient, Task> call)
        {
            var before = _wireCount?.Invoke();
            try
            {
                await call(_client);
                Entries.Add($"{label} => (no content)");
            }
            catch (Exception ex)
            {
                RecordError(label, ex);
            }
            finally
            {
                CountSent(label, before);
            }
        }

        private void CountSent(string label, int? before)
        {
            if (before is { } start)
            {
                Sent.Add((label, _wireCount!() - start));
            }
        }

        public void Record(string label, object? result)
        {
            Alias(result);
            Entries.Add($"{label} => {Normalize(JsonSerializer.Serialize(result, Compare))}");
        }

        // Exceptions are recorded as they are: no exception text of either client names a generated message id.
        public void RecordError(string label, Exception ex)
        {
            var detail = ex switch
            {
                RequestValidationException validation => JsonSerializer.Serialize(validation.Errors, Compare),
                NachosValidationException validation => validation.Detail,
                HttpRequestException http => $"{(int?)http.StatusCode} {http.HttpRequestError} {http.Message}",
                _ => ex.Message,
            };
            Entries.Add($"{label} !! {ex.GetType().Name}: {detail}");
        }

        // Message and conclusion ids are server-generated: each new one gets the next alias of its kind, in order of first
        // appearance.
        private void Alias(object? result)
        {
            IEnumerable<string> messages = result switch
            {
                Message m => [m.Id],
                IEnumerable<Message> list => list.Select(m => m.Id),
                Page<Message> page => page.Items.Select(m => m.Id),
                SessionContext context => context.Messages.Select(m => m.Id),
                _ => [],
            };
            foreach (var id in messages)
            {
                _messageIds.TryAdd(id, $"<message#{_messageIds.Count}>");
            }

            IEnumerable<string> conclusions = result switch
            {
                Conclusion c => [c.Id],
                IEnumerable<Conclusion> list => list.Select(c => c.Id),
                Page<Conclusion> page => page.Items.Select(c => c.Id),
                _ => [],
            };
            foreach (var id in conclusions)
            {
                _conclusionIds.TryAdd(id, $"<conclusion#{_conclusionIds.Count}>");
            }
        }

        // Only each record's own top-level "id" is aliased: the record itself, each record of a list, each record of a
        // page's "items", or each message of a session context's "messages". The tree is walked no deeper, so a
        // generated id repeated anywhere else (content, a metadata "id", any nested value) is never touched and still
        // compares as the deterministic data it is.
        private string Normalize(string json)
        {
            var root = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = Compare.MaxDepth })!;
            switch (root)
            {
                case JsonObject page when page["items"] is JsonArray items:
                    foreach (var item in items)
                    {
                        AliasOwnId(item);
                    }

                    break;
                case JsonObject context when context["messages"] is JsonArray messages:
                    foreach (var message in messages)
                    {
                        AliasOwnId(message);
                    }

                    break;
                case JsonArray records:
                    foreach (var record in records)
                    {
                        AliasOwnId(record);
                    }

                    break;
                default:
                    AliasOwnId(root);
                    break;
            }

            // Relaxed escaping keeps the alias readable ("<message#0>", not "<message#0>"); both sides are
            // written the same way, so entries still compare.
            return root.ToJsonString(Readable);
        }

        private static readonly JsonSerializerOptions Readable = new(Compare) { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private void AliasOwnId(JsonNode? record)
        {
            if (record is JsonObject entity && entity["id"] is JsonValue value && value.TryGetValue<string>(out var id) &&
                (_messageIds.TryGetValue(id, out var alias) || _conclusionIds.TryGetValue(id, out alias)))
            {
                entity["id"] = alias;
            }
        }
    }

    /// <summary>Forwards every call to the wrapped client and records the operation's name.</summary>
    public class CallRecorder : DispatchProxy
    {
        private INachosClient _target = null!;
        private HashSet<string> _called = null!;

        internal static INachosClient Wrap(INachosClient target, HashSet<string> called)
        {
            var proxy = Create<INachosClient, CallRecorder>();
            var recorder = (CallRecorder)(object)proxy;
            recorder._target = target;
            recorder._called = called;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            _called.Add(targetMethod!.Name);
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
    }
}
