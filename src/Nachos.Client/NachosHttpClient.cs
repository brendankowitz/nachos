using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Azure.Core;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Abstractions.Json;

namespace Nachos.Client;

/// <summary>
/// <see cref="INachosClient"/> over HTTP: one call per v3 wire route, System.Text.Json only, server errors mapped to
/// the Abstractions exceptions (see <see cref="ErrorMapper"/>).
/// </summary>
/// <remarks>
/// <para>
/// A status response mapped by this client, or a body failure wrapped by <see cref="RetryHandler"/>, that carried a
/// parseable <c>Retry-After</c> holds the requested delay under <see cref="NachosExceptionData.RetryAfter"/> and ends
/// its message with <c>" Retry-After: {N}s."</c> (spec §16); so does an attempt timeout raised by the handler after a
/// status line arrived. Other failures do not: a body that fails inside <see cref="HttpClient"/> buffering on a route
/// the handler never retries, a malformed 2xx body, and a timeout outside the handler's attempt timeout.
/// </para>
/// <para>
/// Every request carries its wire route template in <see cref="RetryHandler.RouteTemplate"/>. Retries happen only
/// when the <see cref="HttpClient"/> pipeline contains a <see cref="RetryHandler"/>; this type never retries.
/// </para>
/// <para>
/// <see cref="CreateMessagesAsync"/> and <see cref="CloneSessionAsync"/> always send an <c>Idempotency-Key</c>: the caller's, or a new GUID per call.
/// A retry handler replays the same request, so the key is stable across retries of one call.
/// <see cref="CreateConclusionsAsync"/> sends none and is never retried: the server does not support a key there yet.
/// </para>
/// <para>
/// For an operation that returns a value, a success body that is not valid JSON (malformed, a duplicate property
/// name, or a missing required member) or has the wrong shape (an entity that is not an object, a collection or page
/// <c>items</c> that is not an array of objects, a null entry) throws <see cref="JsonException"/>; no null or
/// placeholder entity is ever returned. <see cref="SetSessionPeerConfigAsync"/>, <see cref="AddGrantAsync"/> and the
/// deletes return nothing, so their success body is not interpreted at all.
/// </para>
/// <para>
/// Strict JSON data: every <see cref="JsonObject"/> the caller passes as metadata, peer configuration or filters
/// (including <see cref="MessageCreate.Metadata"/>) is converted with <see cref="StrictJsonData.ToCanonical"/> before
/// the request is built, and only that canonical copy is serialized. A value the helper rejects throws its
/// <see cref="NachosValidationException"/> before anything is sent. Plain string members (ids, message content,
/// typed configuration text) are a separate contract: they are not JSON data and are not checked here, so an unpaired
/// surrogate in one is written by the serializer as U+FFFD, giving the same request bytes as a literal U+FFFD. No
/// claim is made that the server's request identity distinguishes the two.
/// </para>
/// <para>
/// The <see cref="HttpClient"/> is borrowed, not owned: the caller disposes it. The type is safe for concurrent use.
/// </para>
/// </remarks>
public sealed class NachosHttpClient : INachosClient
{
    private const string Workspaces = "/v3/workspaces";
    private const string WorkspacesList = Workspaces + "/list";
    private const string W = Workspaces + "/{workspace_id}";
    private const string Peers = W + "/peers";
    private const string PeersList = Peers + "/list";
    private const string P = Peers + "/{peer_id}";
    private const string PeerSessions = P + "/sessions";
    private const string Sessions = W + "/sessions";
    private const string SessionsList = Sessions + "/list";
    private const string Scopes = W + "/scopes";
    private const string ScopesList = Scopes + "/list";
    private const string Q = Scopes + "/{scope_id}";
    private const string ScopeSessionsRoute = Q + "/sessions";
    private const string ScopeSessionsList = ScopeSessionsRoute + "/list";
    private const string ScopeSessionsRemoveRoute = ScopeSessionsRoute + "/remove";
    private const string ScopeSession = ScopeSessionsRoute + "/{session_id}";
    private const string ScopeStatusRoute = Q + "/status";
    private const string S = Sessions + "/{session_id}";
    private const string SessionClone = S + "/clone";
    private const string SessionPeers = S + "/peers";
    private const string SessionPeerConfig = SessionPeers + "/{peer_id}/config";
    private const string Messages = S + "/messages";
    private const string MessagesList = Messages + "/list";
    private const string MessagesUpload = Messages + "/upload";
    private const string MessageById = Messages + "/{message_id}";
    private const string PeerCard = P + "/card";
    private const string PeerContextRoute = P + "/context";
    private const string PeerRepresentation = P + "/representation";
    private const string Conclusions = W + "/conclusions";
    private const string ConclusionsList = Conclusions + "/list";
    private const string ConclusionsQuery = Conclusions + "/query";
    private const string ConclusionById = Conclusions + "/{conclusion_id}";
    private const string QueueStatusRoute = W + "/queue/status";
    private const string WorkspaceSearch = W + "/search";
    private const string SessionSearch = S + "/search";
    private const string PeerSearch = P + "/search";
    private const string SessionContextRoute = S + "/context";
    private const string SessionSummariesRoute = S + "/summaries";
    private const string Jobs = W + "/jobs";
    private const string ScheduleDream = W + "/schedule_dream";
    private const string ChatRoute = P + "/chat";
    private const string Keys = "/v3/keys";
    private const string Grants = "/v3/admin/grants";

    private const string IdempotencyKeyHeader = "Idempotency-Key";

    private static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
        MaxDepth = WireJson.MaxDepth,
    };

    // Optional object members of the wire entities (absent in the manifest's "required"): an omitted or null value
    // reads as an empty object, because the Abstractions records model them as non-null.
    private static readonly string[] MetadataAndConfiguration = ["metadata", "configuration"];
    private static readonly string[] MetadataOnly = ["metadata"];

    // Optional nullable members of the M2 wire entities: an omitted value reads as null.
    private static readonly string[] ConclusionNulls = ["session_id"];
    private static readonly string[] PeerCardNulls = ["peer_card"];
    private static readonly string[] PeerContextNulls = ["representation", "peer_card"];
    private static readonly string[] QueueStatusNulls = ["sessions"];

    // Optional nullable members of the M3 wire entities: an omitted value reads as null.
    private static readonly string[] SessionContextNulls = ["summary", "peer_representation", "peer_card"];
    private static readonly string[] SessionSummariesNulls = ["short_summary", "long_summary"];
    private static readonly string[] JobNulls = ["error", "completed_at"];

    // Evidence (M4): the lists read as empty and the trace id as null when omitted.
    private static readonly string[] EvidenceLists = ["conclusions", "messages", "tool_calls"];
    private static readonly string[] EvidenceNulls = ["reasoning_trace_id"];

    private readonly HttpClient _http;
    private readonly Uri _baseAddress;
    private readonly string? _apiKey;
    private readonly TokenCredential? _credential;
    private readonly TokenRequestContext _tokenRequest;
    private readonly TimeProvider _timeProvider;

    /// <exception cref="ArgumentException">
    /// <paramref name="options"/> breaks a rule documented on <see cref="NachosClientOptions"/>: the base address is
    /// missing, relative or not http(s), the API key is not printable ASCII, or a credential has no scopes. The message
    /// never contains a configured value.
    /// </exception>
    public NachosHttpClient(HttpClient httpClient, NachosClientOptions options)
        : this(httpClient, options, TimeProvider.System)
    {
    }

    /// <param name="httpClient">The borrowed client.</param>
    /// <param name="options">Connection settings, read once here.</param>
    /// <param name="timeProvider">Clock for turning an HTTP-date <c>Retry-After</c> into a delay.</param>
    internal NachosHttpClient(HttpClient httpClient, NachosClientOptions options, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        var failures = options.Validate();
        if (failures.Count > 0)
        {
            throw new ArgumentException(string.Join(" ", failures), nameof(options));
        }

        var baseAddress = options.BaseAddress;
        _http = httpClient;
        _timeProvider = timeProvider;
        _baseAddress = baseAddress.AbsoluteUri.EndsWith('/') ? baseAddress : new Uri(baseAddress.AbsoluteUri + "/");
        _apiKey = options.ApiKey;
        _credential = options.Credential;
        _tokenRequest = new TokenRequestContext([.. options.Scopes]);
    }

    public async Task<Workspace> GetOrCreateWorkspaceAsync(
        string id, JsonObject? metadata = null, WorkspaceConfiguration? configuration = null, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, Workspaces, [], null, new WorkspaceCreate(id, Data(metadata), configuration), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Workspace>(json, MetadataAndConfiguration);
    }

    public async Task<Page<Workspace>> ListWorkspacesAsync(JsonObject? filters, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, WorkspacesList, [], ListQuery(page), new FilterBody(Data(filters)), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Workspace>(json, MetadataAndConfiguration);
    }

    public async Task<Workspace> UpdateWorkspaceAsync(
        string id, JsonObject? metadata = null, WorkspaceConfiguration? configuration = null, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Put, W, [id], null, new WorkspaceUpdate(Data(metadata), configuration), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Workspace>(json, MetadataAndConfiguration);
    }

    public async Task<Peer> GetOrCreatePeerAsync(
        string workspaceId, string id, JsonObject? metadata = null, JsonObject? configuration = null, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, Peers, [workspaceId], null, new PeerCreate(id, Data(metadata), Data(configuration)), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Peer>(json, MetadataAndConfiguration);
    }

    public async Task<Page<Peer>> ListPeersAsync(
        string workspaceId, PeerKind? kind, JsonObject? filters, PageRequest page, CancellationToken ct = default)
    {
        var wireKind = kind switch
        {
            null or PeerKind.Regular => null,
            PeerKind.Scope => "scope",
            PeerKind.All => "all",
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown peer kind."),
        };
        var json = await SendAsync(HttpMethod.Post, PeersList, [workspaceId], ListQuery(page), new PeerGet(Data(filters), wireKind), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Peer>(json, MetadataAndConfiguration);
    }

    public async Task<Peer> UpdatePeerAsync(
        string workspaceId, string id, JsonObject? metadata = null, JsonObject? configuration = null, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Put, P, [workspaceId, id], null, new PeerUpdate(Data(metadata), Data(configuration)), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Peer>(json, MetadataAndConfiguration);
    }

    public async Task<Page<Session>> ListPeerSessionsAsync(
        string workspaceId, string peerId, JsonObject? filters, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, PeerSessions, [workspaceId, peerId], ListQuery(page), new FilterBody(Data(filters)), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Session> GetOrCreateSessionAsync(
        string workspaceId,
        string id,
        JsonObject? metadata = null,
        SessionConfiguration? configuration = null,
        IReadOnlyDictionary<string, SessionPeerConfig>? peers = null,
        IReadOnlyList<string>? scopes = null,
        CancellationToken ct = default)
    {
        var body = new SessionCreate(id, Data(metadata), configuration, peers, scopes);
        var json = await SendAsync(HttpMethod.Post, Sessions, [workspaceId], null, body, null, ct).ConfigureAwait(false);
        return ReadEntity<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Page<Session>> ListSessionsAsync(
        string workspaceId, JsonObject? filters, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, SessionsList, [workspaceId], ListQuery(page), new FilterBody(Data(filters)), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Page<Session>> ListSessionsByScopeAsync(
        string workspaceId, JsonObject? filters, SessionScopeOptions options, PageRequest page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var query = ListQuery(page) + (options.IncludeScopes ? "&include_scopes=true" : string.Empty);
        var body = new SessionListBody(Data(filters), options.Scope, options.InNoScope ? true : null);
        var json = await SendAsync(HttpMethod.Post, SessionsList, [workspaceId], query, body, null, ct).ConfigureAwait(false);
        return ReadPage<Session>(json, MetadataAndConfiguration);
    }

    public async Task<ScopeCreation> GetOrCreateScopeAsync(
        string workspaceId, string id, JsonObject? metadata = null, CancellationToken ct = default)
    {
        var (json, status) = await SendForStatusAsync(
            HttpMethod.Post, Scopes, [workspaceId], null, new ScopeCreate(id, Data(metadata)), null, ct).ConfigureAwait(false);
        return new ScopeCreation(ReadEntity<Scope>(json, MetadataOnly), status == HttpStatusCode.Created);
    }

    public async Task<Scope> GetScopeAsync(string workspaceId, string id, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, Q, [workspaceId, id], null, null, null, ct).ConfigureAwait(false);
        return ReadEntity<Scope>(json, MetadataOnly);
    }

    public async Task<Page<Scope>> ListScopesAsync(
        string workspaceId, JsonObject? filters, bool includeSessionCount, PageRequest page, CancellationToken ct = default)
    {
        var query = ListQuery(page) + (includeSessionCount ? "&include_session_count=true" : string.Empty);
        var json = await SendAsync(HttpMethod.Post, ScopesList, [workspaceId], query, new FilterBody(Data(filters)), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Scope>(json, MetadataOnly);
    }

    public async Task AddScopeSessionsAsync(
        string workspaceId, string scopeId, IReadOnlyList<string> sessionIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        await SendAsync(HttpMethod.Post, ScopeSessionsRoute, [workspaceId, scopeId], null, new ScopeSessionsAdd(sessionIds), null, ct)
            .ConfigureAwait(false);
    }

    public async Task RemoveScopeSessionsAsync(
        string workspaceId, string scopeId, IReadOnlyList<string> sessionIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(sessionIds);
        await SendAsync(
            HttpMethod.Post, ScopeSessionsRemoveRoute, [workspaceId, scopeId], null, new ScopeSessionsRemove(sessionIds), null, ct)
            .ConfigureAwait(false);
    }

    public async Task RemoveScopeSessionAsync(
        string workspaceId, string scopeId, string sessionId, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, ScopeSession, [workspaceId, scopeId, sessionId], null, null, null, ct)
            .ConfigureAwait(false);

    public async Task<Page<Session>> ListScopeSessionsAsync(
        string workspaceId, string scopeId, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, ScopeSessionsList, [workspaceId, scopeId], ListQuery(page), null, null, ct)
            .ConfigureAwait(false);
        return ReadPage<Session>(json, MetadataAndConfiguration);
    }

    public async Task<ScopeStatus> GetScopeStatusAsync(string workspaceId, string scopeId, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, ScopeStatusRoute, [workspaceId, scopeId], null, null, null, ct)
            .ConfigureAwait(false);
        return ReadEntity<ScopeStatus>(json, []);
    }

    public async Task<Session> UpdateSessionAsync(
        string workspaceId, string id, JsonObject? metadata = null, SessionConfiguration? configuration = null, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Put, S, [workspaceId, id], null, new SessionUpdate(Data(metadata), configuration), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Session> AddSessionPeersAsync(
        string workspaceId, string sessionId, IReadOnlyDictionary<string, SessionPeerConfig> peers, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(peers);
        var json = await SendAsync(HttpMethod.Post, SessionPeers, [workspaceId, sessionId], null, peers, null, ct).ConfigureAwait(false);
        return ReadEntity<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Session> SetSessionPeersAsync(
        string workspaceId, string sessionId, IReadOnlyDictionary<string, SessionPeerConfig> peers, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(peers);
        var json = await SendAsync(HttpMethod.Put, SessionPeers, [workspaceId, sessionId], null, peers, null, ct).ConfigureAwait(false);
        return ReadEntity<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Session> RemoveSessionPeersAsync(
        string workspaceId, string sessionId, IReadOnlyList<string> peerIds, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(peerIds);
        var json = await SendAsync(HttpMethod.Delete, SessionPeers, [workspaceId, sessionId], null, peerIds, null, ct).ConfigureAwait(false);
        return ReadEntity<Session>(json, MetadataAndConfiguration);
    }

    public async Task<Page<Peer>> ListSessionPeersAsync(
        string workspaceId, string sessionId, PageRequest page, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(page);

        // The route takes only page and size (no reverse).
        var query = string.Create(CultureInfo.InvariantCulture, $"page={page.Page}&size={page.Size}");
        var json = await SendAsync(HttpMethod.Get, SessionPeers, [workspaceId, sessionId], query, null, null, ct).ConfigureAwait(false);
        return ReadPage<Peer>(json, MetadataAndConfiguration);
    }

    public async Task<SessionPeerConfig> GetSessionPeerConfigAsync(
        string workspaceId, string sessionId, string peerId, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SessionPeerConfig, [workspaceId, sessionId, peerId], null, null, null, ct)
            .ConfigureAwait(false);
        return ReadEntity<SessionPeerConfig>(json, []);
    }

    public async Task SetSessionPeerConfigAsync(
        string workspaceId, string sessionId, string peerId, SessionPeerConfig config, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(config);
        await SendAsync(HttpMethod.Put, SessionPeerConfig, [workspaceId, sessionId, peerId], null, config, null, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Message>> CreateMessagesAsync(
        string workspaceId,
        string sessionId,
        IReadOnlyList<MessageCreate> messages,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (idempotencyKey is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        }

        var key = idempotencyKey ?? Guid.NewGuid().ToString("D");
        var json = await SendAsync(HttpMethod.Post, Messages, [workspaceId, sessionId], null, new MessageBatchCreate(Data(messages)), key, ct)
            .ConfigureAwait(false);
        var items = RequireArrayOfObjects(WireJson.Parse(json), nameof(Message), MetadataOnly);
        return Read<Message[]>(items);
    }

    public async Task<IReadOnlyList<Message>> UploadMessagesAsync(
        string workspaceId,
        string sessionId,
        MessageUpload upload,
        string? idempotencyKey = null,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(upload);
        if (idempotencyKey is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        }

        var key = idempotencyKey ?? Guid.NewGuid().ToString("D");
        var file = new ByteArrayContent(upload.File.ToArray());
        // Unparsed, so the service refuses a bad type as it does for an in-process caller.
        file.Headers.TryAddWithoutValidation("Content-Type", upload.ContentType);
        // Disposed with the request that carries it.
        var form = new MultipartFormDataContent { { file, "file", string.IsNullOrWhiteSpace(upload.FileName) ? "file" : upload.FileName }, { new StringContent(upload.PeerId), "peer_id" } };
        foreach (var (name, value) in new[]
        {
            ("metadata", upload.Metadata), ("configuration", upload.Configuration), ("created_at", upload.CreatedAt),
        })
        {
            if (value is not null)
            {
                form.Add(new StringContent(value), name);
            }
        }

        var json = await SendAsync(HttpMethod.Post, MessagesUpload, [workspaceId, sessionId], null, form, key, ct)
            .ConfigureAwait(false);
        var items = RequireArrayOfObjects(WireJson.Parse(json), nameof(Message), MetadataOnly);
        return Read<Message[]>(items);
    }

    public async Task<Page<Message>> ListMessagesAsync(
        string workspaceId, string sessionId, JsonObject? filters, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, MessagesList, [workspaceId, sessionId], ListQuery(page), new FilterBody(Data(filters)), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Message>(json, MetadataOnly);
    }

    public async Task<Message> GetMessageAsync(
        string workspaceId, string sessionId, string messageId, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, MessageById, [workspaceId, sessionId, messageId], null, null, null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Message>(json, MetadataOnly);
    }

    public async Task<Message> UpdateMessageAsync(
        string workspaceId, string sessionId, string messageId, JsonObject? metadata, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Put, MessageById, [workspaceId, sessionId, messageId], null, new MessageUpdate(Data(metadata)), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<Message>(json, MetadataOnly);
    }

    public async Task<KeyResponse> CreateKeyAsync(
        string? workspaceId = null,
        string? peerId = null,
        string? sessionId = null,
        DateTimeOffset? expiresAt = null,
        CancellationToken ct = default)
    {
        // The manifest takes the scope as query parameters and no body; scope rules are the server's (422).
        var parameters = new List<string>(4);
        AddQuery(parameters, "workspace_id", workspaceId);
        AddQuery(parameters, "peer_id", peerId);
        AddQuery(parameters, "session_id", sessionId);
        AddQuery(parameters, "expires_at", expiresAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
        var json = await SendAsync(HttpMethod.Post, Keys, [], Joined(parameters), null, null, ct).ConfigureAwait(false);
        return ReadEntity<KeyResponse>(json, []);
    }

    public async Task AddGrantAsync(string objectId, string? workspaceId, string role, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(objectId);
        ArgumentNullException.ThrowIfNull(role);
        await SendAsync(HttpMethod.Post, Grants, [], null, new GrantCreate(objectId, workspaceId, role), null, ct).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<Conclusion>> CreateConclusionsAsync(
        string workspaceId, IReadOnlyList<ConclusionCreate> conclusions, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(conclusions);

        // No Idempotency-Key: the server does not support one on this route yet (spec §9.1), so it is never retried.
        var json = await SendAsync(HttpMethod.Post, Conclusions, [workspaceId], null, new ConclusionBatchCreate(conclusions), null, ct)
            .ConfigureAwait(false);
        return Read<Conclusion[]>(RequireArrayOfObjects(WireJson.Parse(json), nameof(Conclusion), [], ConclusionNulls));
    }

    public async Task<Page<Conclusion>> ListConclusionsAsync(
        string workspaceId, JsonObject? filters, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, ConclusionsList, [workspaceId], ListQuery(page), new FilterBody(Data(filters)), null, ct)
            .ConfigureAwait(false);
        return ReadPage<Conclusion>(json, [], ConclusionNulls);
    }

    public async Task<IReadOnlyList<Conclusion>> QueryConclusionsAsync(
        string workspaceId, ConclusionQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var body = query with { Filters = Data(query.Filters) };
        var json = await SendAsync(HttpMethod.Post, ConclusionsQuery, [workspaceId], null, body, null, ct).ConfigureAwait(false);
        return Read<Conclusion[]>(RequireArrayOfObjects(WireJson.Parse(json), nameof(Conclusion), [], ConclusionNulls));
    }

    public async Task<Conclusion> GetConclusionAsync(string workspaceId, string conclusionId, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, ConclusionById, [workspaceId, conclusionId], null, null, null, ct).ConfigureAwait(false);
        return ReadEntity<Conclusion>(json, [], ConclusionNulls);
    }

    public async Task DeleteConclusionAsync(string workspaceId, string conclusionId, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, ConclusionById, [workspaceId, conclusionId], null, null, null, ct).ConfigureAwait(false);

    public async Task<PeerCardResponse> GetPeerCardAsync(
        string workspaceId, string peerId, string? target = null, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, PeerCard, [workspaceId, peerId], TargetQuery(target), null, null, ct).ConfigureAwait(false);
        return ReadEntity<PeerCardResponse>(json, [], PeerCardNulls);
    }

    public async Task<PeerCardResponse> SetPeerCardAsync(string workspaceId, string peerId, IReadOnlyList<string> peerCard,
        string? target = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(peerCard);
        var json = await SendAsync(HttpMethod.Put, PeerCard, [workspaceId, peerId], TargetQuery(target), new PeerCardSet(peerCard), null, ct)
            .ConfigureAwait(false);
        return ReadEntity<PeerCardResponse>(json, [], PeerCardNulls);
    }

    public async Task<RepresentationResponse> GetRepresentationAsync(
        string workspaceId, string peerId, PeerRepresentationGet request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var body = request with { Filters = Data(request.Filters), Scope = StrictJsonData.ToCanonical(request.Scope) };
        var json = await SendAsync(HttpMethod.Post, PeerRepresentation, [workspaceId, peerId], null, body, null, ct).ConfigureAwait(false);
        return ReadEntity<RepresentationResponse>(json, []);
    }

    public async Task<PeerContext> GetPeerContextAsync(
        string workspaceId, string peerId, PeerContextQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<string>(6);
        AddQuery(parameters, "target", query.Target);
        AddQuery(parameters, "search_query", query.SearchQuery);
        AddQuery(parameters, "search_top_k", query.SearchTopK?.ToString(CultureInfo.InvariantCulture));
        AddQuery(parameters, "search_max_distance", query.SearchMaxDistance?.ToString("R", CultureInfo.InvariantCulture));
        AddQuery(parameters, "include_most_frequent", ToWireFlag(query.IncludeMostFrequent));
        AddQuery(parameters, "max_conclusions", query.MaxConclusions?.ToString(CultureInfo.InvariantCulture));
        var json = await SendAsync(HttpMethod.Get, PeerContextRoute, [workspaceId, peerId], Joined(parameters), null, null, ct)
            .ConfigureAwait(false);
        return ReadEntity<PeerContext>(json, [], PeerContextNulls);
    }

    public async Task<QueueStatus> GetQueueStatusAsync(string workspaceId, string? observerId = null, string? senderId = null,
        string? sessionId = null, CancellationToken ct = default)
    {
        var parameters = new List<string>(3);
        AddQuery(parameters, "observer_id", observerId);
        AddQuery(parameters, "sender_id", senderId);
        AddQuery(parameters, "session_id", sessionId);
        var json = await SendAsync(HttpMethod.Get, QueueStatusRoute, [workspaceId], Joined(parameters), null, null, ct).ConfigureAwait(false);
        return ReadEntity<QueueStatus>(json, [], QueueStatusNulls);
    }

    public async Task<IReadOnlyList<Message>> SearchWorkspaceAsync(
        string workspaceId, WorkspaceMessageSearchOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var json = await SendAsync(HttpMethod.Post, WorkspaceSearch, [workspaceId], null, options with { Filters = Data(options.Filters) },
            null, ct).ConfigureAwait(false);
        return ReadMessages(json);
    }

    public async Task<IReadOnlyList<Message>> SearchSessionAsync(
        string workspaceId, string sessionId, MessageSearchOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var json = await SendAsync(HttpMethod.Post, SessionSearch, [workspaceId, sessionId], null,
            options with { Filters = Data(options.Filters) }, null, ct).ConfigureAwait(false);
        return ReadMessages(json);
    }

    public async Task<IReadOnlyList<Message>> SearchPeerAsync(
        string workspaceId, string peerId, MessageSearchOptions options, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var json = await SendAsync(HttpMethod.Post, PeerSearch, [workspaceId, peerId], null,
            options with { Filters = Data(options.Filters) }, null, ct).ConfigureAwait(false);
        return ReadMessages(json);
    }

    public async Task<SessionContext> GetSessionContextAsync(
        string workspaceId, string sessionId, SessionContextQuery query, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var parameters = new List<string>(12);
        AddQuery(parameters, "tokens", query.Tokens?.ToString(CultureInfo.InvariantCulture));
        AddQuery(parameters, "summary", ToWireFlag(query.Summary));
        AddQuery(parameters, "search_query", query.SearchQuery);
        AddQuery(parameters, "peer_target", query.PeerTarget);
        AddQuery(parameters, "peer_perspective", query.PeerPerspective);
        AddQuery(parameters, "scope", query.Scope);
        foreach (var session in query.Sessions ?? [])
        {
            AddQuery(parameters, "sessions", session ?? throw new ArgumentException("A sessions entry is null.", nameof(query)));
        }

        AddQuery(parameters, "limit_to_session", ToWireFlag(query.LimitToSession));
        AddQuery(parameters, "search_top_k", query.SearchTopK?.ToString(CultureInfo.InvariantCulture));
        AddQuery(parameters, "search_max_distance", query.SearchMaxDistance?.ToString("R", CultureInfo.InvariantCulture));
        AddQuery(parameters, "include_most_frequent", ToWireFlag(query.IncludeMostFrequent));
        AddQuery(parameters, "max_conclusions", query.MaxConclusions?.ToString(CultureInfo.InvariantCulture));
        var json = await SendAsync(HttpMethod.Get, SessionContextRoute, [workspaceId, sessionId], Joined(parameters), null, null, ct)
            .ConfigureAwait(false);
        var context = RequireObject(WireJson.Parse(json), nameof(SessionContext), [], SessionContextNulls);
        RequireArrayOfObjects(context["messages"], nameof(Message), MetadataOnly);
        return Read<SessionContext>(context);
    }

    public async Task<SessionSummaries> GetSessionSummariesAsync(string workspaceId, string sessionId, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, SessionSummariesRoute, [workspaceId, sessionId], null, null, null, ct)
            .ConfigureAwait(false);
        return ReadEntity<SessionSummaries>(json, [], SessionSummariesNulls);
    }

    public async Task<Session> CloneSessionAsync(string workspaceId, string sessionId, string? messageId = null,
        string? idempotencyKey = null, CancellationToken ct = default)
    {
        if (idempotencyKey is not null)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(idempotencyKey);
        }

        var query = messageId is null ? null : "message_id=" + Uri.EscapeDataString(messageId);
        var json = await SendAsync(HttpMethod.Post, SessionClone, [workspaceId, sessionId], query, null,
            idempotencyKey ?? Guid.NewGuid().ToString("D"), ct).ConfigureAwait(false);
        return ReadEntity<Session>(json, MetadataAndConfiguration);
    }

    public async Task DeleteSessionAsync(string workspaceId, string sessionId, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, S, [workspaceId, sessionId], null, null, null, ct).ConfigureAwait(false);

    public async Task DeleteWorkspaceAsync(string workspaceId, CancellationToken ct = default) =>
        await SendAsync(HttpMethod.Delete, W, [workspaceId], null, null, null, ct).ConfigureAwait(false);

    public async Task ScheduleDreamAsync(string workspaceId, DreamType dreamType, string observer, string? observed = null,
        bool rebuild = false, string? sessionId = null, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var wireType = dreamType switch
        {
            DreamType.Omni => "omni",
            DreamType.CardRefresh => "card_refresh",
            _ => throw new ArgumentOutOfRangeException(nameof(dreamType), dreamType, "Unknown dream type."),
        };

        // Never retried (spec §16): a repeat after a lost response is harmless to the queue but is not this client's to assume.
        await SendAsync(HttpMethod.Post, ScheduleDream, [workspaceId], null,
            new ScheduleDreamRequest(wireType, observer, observed, rebuild, sessionId), null, ct).ConfigureAwait(false);
    }

    public async Task<Page<Job>> ListJobsAsync(string workspaceId, PageRequest page, CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Get, Jobs, [workspaceId], ListQuery(page), null, null, ct).ConfigureAwait(false);
        return ReadPage<Job>(json, [], JobNulls);
    }

    /// <remarks>
    /// Sent once and never retried, with no per-attempt timeout (a model can take long to answer): the caller's token and
    /// <see cref="HttpClient.Timeout"/> (100 s by default; it covers the headers and the answer body) bound it.
    /// </remarks>
    /// <exception cref="HttpRequestException">A body over 2 MiB returns HTTP 413. For HTTP 503 (no chat model, or a model that is
    /// unavailable), the exception carries status 503 and any valid <c>Retry-After</c> delay under
    /// <see cref="NachosExceptionData.RetryAfter"/>. A model reply that is no answer is status 502.</exception>
    public async Task<DialecticResponse> ChatAsync(string workspaceId, string peerId, DialecticOptions options,
        CancellationToken ct = default)
    {
        var json = await SendAsync(HttpMethod.Post, ChatRoute, [workspaceId, peerId], null, ChatBody(options, stream: false),
            null, ct).ConfigureAwait(false);
        return ReadChatObject<DialecticResponse>(json);
    }

    /// <remarks>
    /// The request is sent when enumeration starts; an error status throws its mapped exception before any frame. Frames
    /// are read as they arrive, and enumeration ends after the terminal frame without reading further. It is sent once
    /// and never retried, with no per-attempt timeout: <see cref="HttpClient.Timeout"/> (100 s by default) bounds only
    /// the time to the response headers, and the frames after them are bounded by the caller's token alone, so pass one
    /// that cancels a stream you no longer want.
    /// </remarks>
    /// <exception cref="HttpRequestException">A body over 2 MiB returns HTTP 413. Before any frame, HTTP 503 carries any valid
    /// <c>Retry-After</c> delay under <see cref="NachosExceptionData.RetryAfter"/>, and a model reply that is no answer is status 502.</exception>
    /// <exception cref="IOException">The stream ended before its terminal frame.</exception>
    public async IAsyncEnumerable<DialecticStreamFrame> StreamChatAsync(string workspaceId, string peerId,
        DialecticOptions options, [EnumeratorCancellation] CancellationToken ct = default)
    {
        const string truncated = "The chat stream ended before its terminal frame.";
        ct.ThrowIfCancellationRequested();
        var (request, bearer) = await CreateRequestAsync(HttpMethod.Post, ChatRoute, [workspaceId, peerId], null,
            ChatBody(options, stream: true), null, ct).ConfigureAwait(false);
        using var _ = request;
        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            throw Redacted(ex, bearer);
        }

        using (response)
        {
            string? failure = null;
            Stream? body = null;
            try
            {
                if (response.IsSuccessStatusCode)
                {
                    body = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                }
                else
                {
                    failure = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                throw Redacted(ex, bearer);
            }

            if (body is null)
            {
                throw ErrorMapper.Map(response, failure!, $"POST {ChatRoute}", RedactionSecrets.Of(bearer), _timeProvider);
            }

            using (var reader = new StreamReader(body, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)))
            {
                // Server-Sent Events: "data" lines accumulate until a blank line dispatches them as one frame.
                var data = new StringBuilder();
                var pending = false;
                while (true)
                {
                    string? line;
                    try
                    {
                        line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // A broken response body is truncation, just like EOF without a terminal frame.
                        // Do not surface the underlying transport exception or override caller cancellation.
                        ct.ThrowIfCancellationRequested();
                        throw new IOException(truncated);
                    }
                    catch (Exception ex)
                    {
                        throw Redacted(ex, bearer);
                    }

                    if (line is null)
                    {
                        ct.ThrowIfCancellationRequested();
                        throw new IOException(truncated);
                    }

                    if (line.Length == 0)
                    {
                        if (!pending)
                        {
                            continue;
                        }

                        var frame = ReadChatObject<DialecticStreamFrame>(data.ToString());
                        data.Clear();
                        pending = false;
                        yield return frame;
                        if (frame.Done)
                        {
                            yield break;
                        }

                        continue;
                    }

                    var colon = line.IndexOf(':', StringComparison.Ordinal);
                    if (colon == 0 || !line.AsSpan(0, colon < 0 ? line.Length : colon).SequenceEqual("data"))
                    {
                        // A comment, or a field chat does not use (event, id, retry, ...).
                        continue;
                    }

                    var value = colon < 0 ? ReadOnlySpan<char>.Empty : line.AsSpan(colon + 1);
                    if (value.StartsWith(' '))
                    {
                        value = value[1..];
                    }

                    if (pending)
                    {
                        data.Append('\n');
                    }

                    data.Append(value);
                    pending = true;
                }
            }
        }
    }

    /// <summary>The chat body: the method, not <see cref="DialecticOptions.Stream"/>, decides the wire flag.</summary>
    private static DialecticOptions ChatBody(DialecticOptions options, bool stream)
    {
        ArgumentNullException.ThrowIfNull(options);
        return options with
        {
            Stream = stream,
            ResponseFormat = Data(options.ResponseFormat),
            Filters = Data(options.Filters),
            Scope = StrictJsonData.ToCanonical(options.Scope),
        };
    }

    /// <summary>
    /// A chat answer or stream frame. Its <c>evidence</c>, when present, has its optional members filled in: the manifest
    /// requires none of <c>Evidence</c>'s and only some of its items', while the records model the lists and
    /// <c>tool_input</c> as non-null, so an omitted or null list reads as empty, an omitted or null <c>tool_input</c> as
    /// <c>{}</c>, and an omitted <c>reasoning_trace_id</c> or conclusion <c>session_id</c> as null.
    /// </summary>
    private static T ReadChatObject<T>(string json)
    {
        var answer = RequireObject(WireJson.Parse(json), typeof(T).Name, []);
        if (answer["evidence"] is { } node)
        {
            var evidence = RequireObject(node, nameof(Evidence), [], EvidenceNulls);
            foreach (var list in EvidenceLists)
            {
                evidence[list] ??= new JsonArray();
            }

            foreach (var conclusion in RequireArrayOfObjects(evidence["conclusions"], nameof(EvidenceObservation), [], ConclusionNulls))
            {
                conclusion!["source_ids"] ??= new JsonArray();
            }

            RequireArrayOfObjects(evidence["messages"], nameof(EvidenceMessageRef), []);
            RequireArrayOfObjects(evidence["tool_calls"], nameof(EvidenceToolCall), ["tool_input"]);
        }

        return Read<T>(answer);
    }

    /// <summary>Sends one request and returns the success body; any other status throws the mapped exception.</summary>
    private async Task<string> SendAsync(
        HttpMethod method,
        string template,
        string[] routeValues,
        string? query,
        object? body,
        string? idempotencyKey,
        CancellationToken ct) =>
        (await SendForStatusAsync(method, template, routeValues, query, body, idempotencyKey, ct).ConfigureAwait(false)).Text;

    private async Task<(string Text, HttpStatusCode Status)> SendForStatusAsync(
        HttpMethod method,
        string template,
        string[] routeValues,
        string? query,
        object? body,
        string? idempotencyKey,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (request, bearer) = await CreateRequestAsync(method, template, routeValues, query, body, idempotencyKey, ct)
            .ConfigureAwait(false);
        using var _ = request;

        // Transport failures can repeat what the server sent (a server reflecting the bearer value into a malformed
        // header, trailer or chunk line), so SecretRedaction replaces them with fixed text unless they are known-safe.
        // That covers failures raised outside the handler pipeline too, such as HttpClient buffering the body of a
        // never-retried request. The bearer value is the only secret this call sends (with a credential, the API key
        // never leaves the process). Its redaction forms are built only on the failure and error-mapping paths.
        HttpResponseMessage? response = null;
        string text;
        try
        {
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
            text = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            response?.Dispose();
            var safe = SecretRedaction.Sanitize(ex, RedactionSecrets.Of(bearer));
            if (ReferenceEquals(safe, ex))
            {
                throw;
            }

            throw safe;
        }

        // The mapped exception is built from redacted server text, outside the redaction above, so its library-owned
        // parts (the Retry-After suffix and data) are never rewritten.
        using (response)
        {
            return response.IsSuccessStatusCode
                ? (text, response.StatusCode)
                : throw ErrorMapper.Map(response, text, $"{method} {template}", RedactionSecrets.Of(bearer), _timeProvider);
        }
    }

    /// <summary>
    /// The request for one call, tagged with its route template, and the bearer value it carries. The bearer value
    /// doubles as the secret redacted from any server text mapped into an exception.
    /// </summary>
    private async Task<(HttpRequestMessage Request, string? Bearer)> CreateRequestAsync(
        HttpMethod method,
        string template,
        string[] routeValues,
        string? query,
        object? body,
        string? idempotencyKey,
        CancellationToken ct)
    {
        var request = new HttpRequestMessage(method, Resolve(template, routeValues, query));
        try
        {
            request.Options.Set(RetryHandler.RouteTemplate, template);
            var bearer = await BearerAsync(ct).ConfigureAwait(false);
            if (bearer is not null)
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
            }

            if (idempotencyKey is not null)
            {
                request.Headers.Add(IdempotencyKeyHeader, idempotencyKey);
            }

            if (body is HttpContent content)
            {
                request.Content = content;
            }
            else if (body is not null)
            {
                request.Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(body, body.GetType(), Json));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            }

            return (request, bearer);
        }
        catch
        {
            request.Dispose();
            throw;
        }
    }

    /// <summary>
    /// <paramref name="error"/> as <see cref="SecretRedaction"/> leaves it: rethrown with its own stack when it is
    /// known-safe, else the fixed-text replacement to throw instead.
    /// </summary>
    private static Exception Redacted(Exception error, string? bearer)
    {
        var safe = SecretRedaction.Sanitize(error, RedactionSecrets.Of(bearer));
        if (ReferenceEquals(safe, error))
        {
            ExceptionDispatchInfo.Throw(error);
        }

        return safe;
    }

    /// <summary>
    /// The credential's token for this call when a credential is set (its exceptions propagate unchanged), else the
    /// API key, else null.
    /// </summary>
    /// <exception cref="InvalidOperationException">The credential returned a token that cannot be sent as a header.</exception>
    private async ValueTask<string?> BearerAsync(CancellationToken ct)
    {
        if (_credential is null)
        {
            return _apiKey;
        }

        var token = (await _credential.GetTokenAsync(_tokenRequest, ct).ConfigureAwait(false)).Token;

        // The message never echoes the token. A token holding the redaction marker could not be redacted where a
        // server echoes it (matching never looks inside the marker), so it is rejected like a malformed one, as the
        // same API key is by the options.
        return token is not null && NachosClientOptions.IsBearerValue(token) && !token.Contains(ErrorMapper.Redacted, StringComparison.Ordinal)
            ? token
            : throw new InvalidOperationException(
                "The token credential returned an empty access token, one that is not printable ASCII without whitespace, or one containing the redaction marker.");
    }

    /// <summary>
    /// Fills each <c>{parameter}</c> segment of <paramref name="template"/> with the next escaped route value and
    /// resolves the result beneath the base address.
    /// </summary>
    private Uri Resolve(string template, string[] routeValues, string? query)
    {
        var path = new StringBuilder();
        var next = 0;
        foreach (var segment in template.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (path.Length > 0)
            {
                path.Append('/');
            }

            if (segment.StartsWith('{'))
            {
                var value = routeValues[next++];

                // "." and ".." would be collapsed as dot-segments and retarget the request at another route.
                if (string.IsNullOrEmpty(value) || value is "." or "..")
                {
                    throw new ArgumentException($"Route value {segment} must be a non-empty id other than '.' or '..'.", segment[1..^1]);
                }

                path.Append(Uri.EscapeDataString(value));
            }
            else
            {
                path.Append(segment);
            }
        }

        if (query is not null)
        {
            path.Append('?').Append(query);
        }

        return new Uri(_baseAddress, path.ToString());
    }

    private static string ListQuery(PageRequest page)
    {
        ArgumentNullException.ThrowIfNull(page);
        return string.Create(
            CultureInfo.InvariantCulture, $"page={page.Page}&size={page.Size}&reverse={(page.Reverse ? "true" : "false")}");
    }

    private static string? TargetQuery(string? target) => target is null ? null : "target=" + Uri.EscapeDataString(target);

    private static string? ToWireFlag(bool? value) => value switch { null => null, true => "true", false => "false" };

    private static Message[] ReadMessages(string json) =>
        Read<Message[]>(RequireArrayOfObjects(WireJson.Parse(json), nameof(Message), MetadataOnly));

    private static string? Joined(List<string> parameters) => parameters.Count == 0 ? null : string.Join('&', parameters);

    private static void AddQuery(List<string> parameters, string name, string? value)
    {
        if (value is not null)
        {
            parameters.Add(name + "=" + Uri.EscapeDataString(value));
        }
    }

    // Success bodies are checked for shape here, at the protocol boundary, before deserialization: an entity is a JSON
    // object, a collection is an array of objects, and a page is an object whose "items" is such an array. Anything else
    // (a null entry included) throws JsonException, so no null or fabricated entity is ever returned.

    private static T ReadEntity<T>(string json, string[] objectMembers, string[]? nullMembers = null) =>
        Read<T>(RequireObject(WireJson.Parse(json), typeof(T).Name, objectMembers, nullMembers));

    private static Page<T> ReadPage<T>(string json, string[] objectMembers, string[]? nullMembers = null)
    {
        var page = RequireObject(WireJson.Parse(json), $"a page of {typeof(T).Name}", []);
        RequireArrayOfObjects(page["items"], typeof(T).Name, objectMembers, nullMembers);
        return Read<Page<T>>(page);
    }

    private static JsonArray RequireArrayOfObjects(JsonNode? node, string itemName, string[] objectMembers, string[]? nullMembers = null)
    {
        if (node is not JsonArray items)
        {
            throw new JsonException($"Expected an array of {itemName} but the response had {Kind(node)}.");
        }

        for (var i = 0; i < items.Count; i++)
        {
            RequireObject(items[i], $"{itemName} at index {i}", objectMembers, nullMembers);
        }

        return items;
    }

    /// <summary>
    /// The node as an object, with each of <paramref name="objectMembers"/> that is absent or null set to <c>{}</c>
    /// (optional wire members the Abstractions records model as non-null), and each of <paramref name="nullMembers"/>
    /// that is absent set to null (optional wire members the records model as nullable).
    /// </summary>
    private static JsonObject RequireObject(JsonNode? node, string what, string[] objectMembers, string[]? nullMembers = null)
    {
        if (node is not JsonObject obj)
        {
            throw new JsonException($"Expected {what} to be a JSON object but the response had {Kind(node)}.");
        }

        foreach (var member in objectMembers)
        {
            if (obj[member] is null)
            {
                obj[member] = new JsonObject();
            }
        }

        foreach (var member in nullMembers ?? [])
        {
            obj.TryAdd(member, null);
        }

        return obj;
    }

    private static string Kind(JsonNode? node) => node is null ? "null" : node.GetValueKind().ToString();

    // Callers pass a validated object or array, so a null result cannot occur; the check keeps that explicit.
    private static T Read<T>(JsonNode node) =>
        node.Deserialize<T>(Json) ?? throw new JsonException($"Expected a {typeof(T).Name} but the response body was null.");

    // Strict JSON data (StrictJsonData): each caller JsonNode in a request body is replaced by its canonical copy, and
    // only that copy is serialized, so the caller's tree (getters, converters, later mutation) never reaches the wire.
    // A rejected value throws the helper's NachosValidationException before anything is sent.
    private static JsonObject? Data(JsonObject? value) => (JsonObject?)StrictJsonData.ToCanonical(value);

    private static MessageCreate[] Data(IReadOnlyList<MessageCreate> messages)
    {
        var canonical = new MessageCreate[messages.Count];
        for (var i = 0; i < canonical.Length; i++)
        {
            var message = messages[i] ?? throw new ArgumentException($"messages[{i}] is null.", nameof(messages));
            canonical[i] = message with { Metadata = Data(message.Metadata) };
        }

        return canonical;
    }
}
