using Nachos.Abstractions;
using Nachos.Abstractions.Domain;
using Nachos.Core.Validation;

namespace Nachos.Core;

public sealed partial class NachosService
{
    public async Task ScheduleDreamAsync(string workspaceId, DreamType dreamType, string observer, string? observed = null,
        bool rebuild = false, string? sessionId = null, CancellationToken ct = default)
    {
        Validate(ct, (workspaceId, "workspace_id"), (observer, "observer"));
        if (observed is not null)
        {
            IdValidator.Validate(observed, nameof(observed));
        }
        if (sessionId is not null)
        {
            IdValidator.Validate(sessionId, "session_id");
        }
        if (!Enum.IsDefined(dreamType))
        {
            throw new NachosValidationException("dream_type must be 'omni' or 'card_refresh'.");
        }
        if (rebuild && dreamType != DreamType.CardRefresh)
        {
            throw new NachosValidationException("Only a card_refresh dream can rebuild the card.");
        }

        var workspace = await store.Workspaces.GetAsync(workspaceId, ct).ConfigureAwait(false)
            ?? throw new NotFoundException("Workspace not found.");
        var configuration = configurationResolver.Resolve(workspace.Configuration);
        if (!(configuration.Dream.Enabled.Value ?? true) || !(configuration.Reasoning.Enabled.Value ?? true))
        {
            throw new NachosValidationException("Dreaming is disabled for this workspace.");
        }

        // The store reports an unknown peer or session as not found and a deleting workspace or session as a conflict;
        // a dream that is already pending, running or covered by a pending one is a no-op, which is still success.
        var request = new DreamRequest(workspaceId, dreamType, observer, observed ?? observer, rebuild, sessionId, DreamTrigger.Manual);
        await store.Dreams.ScheduleAsync(request, TimeProvider.System.GetUtcNow(), ct).ConfigureAwait(false);
    }
}
