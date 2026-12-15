using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Abstractions.Domain;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>A read the dialectic model may call. <see cref="BoundDialecticTool"/> renders, charges and records its rows.</summary>
public interface IDialecticTool
{
    /// <summary>One of <see cref="DialecticToolNames.All"/>.</summary>
    string Name { get; }

    string Description { get; }

    /// <summary>The JSON schema of the arguments object.</summary>
    JsonElement ParametersSchema { get; }

    /// <summary>Reads the rows the arguments ask for, in rank order.</summary>
    /// <remarks>
    /// Each returned conclusion's <see cref="ConclusionRecord.SourceIds"/> must already hold only the premises the
    /// request may read (as <see cref="ToolProjection.ProjectAsync"/> filters them), whether or not this tool's rows
    /// display them: <see cref="BoundDialecticTool"/> records them in the evidence as they are.
    /// </remarks>
    /// <exception cref="ToolArgumentException">
    /// An argument is missing, unknown or out of range, or names a row the request cannot read.
    /// </exception>
    Task<ToolResult> InvokeAsync(DialecticToolContext context, JsonObject arguments, CancellationToken ct);
}
