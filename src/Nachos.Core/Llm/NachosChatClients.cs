using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Nachos.Core.Llm;

/// <summary>
/// Resolves the chat pipeline for an agent or for a named profile: the invocation scope, OpenTelemetry, then span tagging,
/// then the fallback chain of the profile, then the provider client. Pipelines are built once per profile and live for the
/// lifetime of the host.
/// </summary>
public sealed class NachosChatClients : IDisposable
{
    public const string TelemetrySourceName = "Nachos.Llm";

    private readonly LlmOptions _options;
    private readonly Func<ModelProfile, IChatClient> _createProviderClient;
    private readonly ILogger _logger;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, IChatClient> _pipelines = new(StringComparer.OrdinalIgnoreCase);

    public NachosChatClients(LlmOptions options, Func<ModelProfile, IChatClient> createProviderClient, ILogger logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(createProviderClient);
        ArgumentNullException.ThrowIfNull(logger);
        _options = options;
        _createProviderClient = createProviderClient;
        _logger = logger;
    }

    /// <summary>Returns the client for <paramref name="agent"/>, using <c>Llm:Agents:{agent}</c> or the default profile.</summary>
    public IChatClient ForAgent(string agent)
    {
        ArgumentException.ThrowIfNullOrEmpty(agent);
        return ForProfile(_options.Agents.TryGetValue(agent, out var configured) ? configured : LlmOptions.DefaultProfileName);
    }

    /// <summary>
    /// Returns the client for the named profile and its fallback chain, the same instance <see cref="ForAgent"/> returns
    /// for an agent mapped to it.
    /// </summary>
    /// <exception cref="InvalidOperationException">The profile, or a profile in its fallback chain, is not configured.</exception>
    public IChatClient ForProfile(string profileName)
    {
        ArgumentException.ThrowIfNullOrEmpty(profileName);
        lock (_gate)
        {
            if (!_pipelines.TryGetValue(profileName, out var pipeline))
            {
                // Only successes are cached, so a transient failure while building the pipeline is retried on the next call.
                pipeline = BuildPipeline(profileName);
                _pipelines[profileName] = pipeline;
            }

            return pipeline;
        }
    }

    /// <summary>Checks that <paramref name="profileName"/> and its fallback chain are configured; builds no client.</summary>
    /// <exception cref="InvalidOperationException">A profile of the chain is not configured, or appears twice.</exception>
    internal void CheckProfile(string profileName) => ResolveChain(profileName);

    /// <summary>
    /// Checks the profile <c>Llm:Agents:{agent}</c> names, and its fallback chain, as <see cref="CheckProfile"/> does. An
    /// agent with no entry is not checked.
    /// </summary>
    /// <exception cref="InvalidOperationException">A profile of the chain is not configured, or appears twice.</exception>
    internal void CheckAgent(string agent)
    {
        if (_options.Agents.TryGetValue(agent, out var profile))
        {
            CheckProfile(profile);
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var pipeline in _pipelines.Values)
            {
                pipeline.Dispose();
            }

            _pipelines.Clear();
        }
    }

    private IChatClient BuildPipeline(string profileName)
    {
        var chain = ResolveChain(profileName);
        var created = new List<IChatClient>();
        try
        {
            foreach (var (_, profile) in chain)
            {
                created.Add(CreateProfileClient(profile));
            }

            IChatClient client = created.Count == 1
                ? created[0]
                : new NachosFallbackChatClient(created[0], created.Skip(1).ToList(), chain.Select(link => link.Name).ToList(), _logger);
            return new ChatClientBuilder(client)
                .Use(inner => new InvocationChatClient(inner))
                // Without a logger: it would log a failed call's exception, which the caller logs by type (FailureTypes).
                .UseOpenTelemetry(NullLoggerFactory.Instance, sourceName: TelemetrySourceName)
                .Use(inner => new AgentTagChatClient(inner, created.Count == 1 ? chain[0].Name : null))
                .Build();
        }
        catch
        {
            foreach (var client in created)
            {
                client.Dispose();
            }

            throw;
        }
    }

    private List<(string Name, ModelProfile Profile)> ResolveChain(string profileName)
    {
        var chain = new List<(string, ModelProfile)>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string? next = profileName;
        while (next is not null)
        {
            if (!visited.Add(next))
            {
                throw new InvalidOperationException(
                    $"Llm profile '{next}' appears twice in the fallback chain starting at '{profileName}'. Remove the cycle from Llm:Profiles.");
            }

            if (!_options.Profiles.TryGetValue(next, out var profile))
            {
                throw new InvalidOperationException(
                    $"Llm profile '{next}' is not configured. Add Llm:Profiles:{next} or point Llm:Agents at an existing profile.");
            }

            chain.Add((next, profile));
            next = profile.Fallback;
        }

        return chain;
    }

    private IChatClient CreateProfileClient(ModelProfile profile) =>
        new ChatClientBuilder(_createProviderClient(profile))
            .ConfigureOptions(options =>
            {
                options.MaxOutputTokens ??= profile.MaxOutputTokens;
                options.Temperature ??= profile.Temperature;
            })
            .Build();

    /// <summary>
    /// The outermost stage: begins an <see cref="AgentCallTags.Invocation"/> immediately outside the OpenTelemetry client, so
    /// the stages inside it tag only the span that client starts for this call. The client's source is resolved once, here:
    /// Microsoft.Extensions.AI's OpenTelemetry client answers <see cref="ActivitySource"/> with the instance it starts its
    /// spans from.
    /// </summary>
    private sealed class InvocationChatClient(IChatClient inner) : DelegatingChatClient(inner)
    {
        private readonly ActivitySource? _source = inner.GetService<ActivitySource>();

        public override async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            using var invocation = AgentCallTags.BeginInvocation(_source);
            try
            {
                return await base.GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            }
            catch (HiddenModelError hidden)
            {
                hidden.Rethrow();
                throw;
            }
        }

        public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            // Captured at the first MoveNext, as the OpenTelemetry client's own iterator starts its span then.
            var invocation = new AgentCallTags.Invocation(_source);
            await using var updates = base.GetStreamingResponseAsync(messages, options, cancellationToken)
                .GetAsyncEnumerator(cancellationToken);
            while (true)
            {
                bool hasNext;
                try
                {
                    using (invocation.Enter())
                    {
                        hasNext = await updates.MoveNextAsync().ConfigureAwait(false);
                    }
                }
                catch (HiddenModelError hidden)
                {
                    hidden.Rethrow();
                    throw;
                }

                if (!hasNext)
                {
                    yield break;
                }

                yield return updates.Current;
            }
        }
    }
}
