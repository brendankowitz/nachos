using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Dialectic.Tools;

namespace Nachos.Core.Dreaming.Tools;

/// <summary>
/// <c>update_peer_card</c>: proposes the whole card as it should be after one change (D19). A card that breaks
/// <see cref="PeerCardPolicy"/> is answered with <see cref="BoundDialecticTool.ErrorResult"/> naming the reason, so the
/// model can correct it, and nothing is staged; a valid one replaces what the run staged before.
/// </summary>
/// <remarks>
/// Bound to one run's <see cref="DreamStagedChanges"/>. Nothing is written here: the run's fenced commit writes the staged
/// card. Only argument and policy errors become results; every other exception propagates.
/// </remarks>
public sealed class UpdatePeerCardTool : AIFunction
{
    private static readonly JsonElement Schema = JsonElement.Parse(
        """
        {"type":"object","properties":{"entries":{"type":"array","maxItems":40,"items":{"type":"string","minLength":1},"description":"The whole card after the change, one entry per item, each starting with IDENTITY:, ATTRIBUTE:, RELATIONSHIP: or INSTRUCTION:."}},"required":["entries"],"additionalProperties":false}
        """);

    private readonly DreamStagedChanges _staged;

    public UpdatePeerCardTool(DreamStagedChanges staged)
    {
        ArgumentNullException.ThrowIfNull(staged);
        _staged = staged;
    }

    public override string Name => DreamToolNames.UpdatePeerCard;

    public override string Description =>
        "Replaces the peer card with the entries given: send the whole card as it should be after one change (one entry added, "
        + "edited or removed). At most 40 entries, each starting with IDENTITY:, ATTRIBUTE:, RELATIONSHIP: or INSTRUCTION:, "
        + "with no duplicates. The card is saved when you finish.";

    public override JsonElement JsonSchema => Schema;

    protected override ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();
        List<string> entries;
        try
        {
            entries = ReadEntries(arguments);
        }
        catch (ToolArgumentException ex)
        {
            return ValueTask.FromResult<object?>(BoundDialecticTool.ErrorResult(ex.Message));
        }

        if (PeerCardPolicy.Validate(entries) is { } reason)
        {
            return ValueTask.FromResult<object?>(BoundDialecticTool.ErrorResult(reason));
        }

        _staged.SetCard(entries);
        return ValueTask.FromResult<object?>(new JsonObject { ["staged"] = true, ["entries"] = entries.Count }.ToJsonString());
    }

    /// <exception cref="ToolArgumentException">The arguments are not exactly one array of strings named <c>entries</c>.</exception>
    private static List<string> ReadEntries(AIFunctionArguments arguments)
    {
        var input = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            input[name] = value is null
                ? null
                : JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions.GetTypeInfo(value.GetType()));
        }

        ToolArguments.RejectUnknown(input, "entries");
        const string problem = "entries must be an array of strings.";
        if (input["entries"] is not JsonArray array)
        {
            throw new ToolArgumentException(problem);
        }

        return
        [
            .. array.Select(entry => entry is JsonValue value && value.GetValueKind() == JsonValueKind.String
                ? value.GetValue<string>()
                : throw new ToolArgumentException(problem)),
        ];
    }
}
