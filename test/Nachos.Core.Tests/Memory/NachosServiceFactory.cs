using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Stores;
using Nachos.Core.Configuration;
using Nachos.Core.Context;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Jobs;
using Nachos.Core.Keys;
using Nachos.Core.Memory;
using Nachos.Core.Search;
using Nachos.Core.Tokens;
using Nachos.Core.Validation;

namespace Nachos.Core.Tests.Memory;

/// <summary>Builds a <see cref="NachosService"/> by hand, with memory services over the same store and no embedding generator.</summary>
internal static class NachosServiceFactory
{
    /// <param name="dialectic">
    /// The chat service; by default one with no tools and no chat client, so a chat through it is a 503.
    /// </param>
    /// <param name="clock">The service clock; by default the system clock.</param>
    public static NachosService Create(
        IMemoryStore store, ITokenCounter counter, RequestValidator validator, IKeyIssuer issuer, DialecticService? dialectic = null,
        TimeProvider? clock = null)
    {
        var representations = new RepresentationBuilder(store);
        var peerContext = new PeerContextService(store, representations);
        var conclusions = new ConclusionService(store, NullLogger<ConclusionService>.Instance);
        var options = Options.Create(new NachosOptions());
        var resolver = new ConfigurationResolver(options, counter);
        var search = new HybridSearchService(store, options);
        dialectic ??= new DialecticService(store, counter, representations, peerContext, conclusions,
            new DialecticToolset([], counter), resolver, options, new SessionHistoryReader(store, search, options, counter),
            NullLogger<DialecticService>.Instance);
        return new(store, counter, validator, issuer,
            conclusions,
            peerContext,
            resolver,
            search,
            new SessionContextService(store, peerContext, representations, counter),
            new JobService(store),
            dialectic,
            clock ?? TimeProvider.System,
            options);
    }
}
