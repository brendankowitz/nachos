using System.Text.Json.Nodes;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.OpenApi;
using Nachos.Abstractions.Contracts;
using Nachos.Abstractions.Domain;
using Nachos.Api.Endpoints;
using Nachos.Core.Dialectic;
using Nachos.Core.Validation;

namespace Nachos.Api.Json;

internal static class NachosOpenApi
{
    public static Task DescribeSchemasAsync(OpenApiSchema schema, OpenApiSchemaTransformerContext context,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var type = context.JsonTypeInfo.Type;
        var property = context.JsonPropertyInfo;
        var declaringType = property?.DeclaringType;
        if (declaringType == typeof(SummaryConfiguration))
        {
            schema.Minimum = property!.Name switch
            {
                "messages_per_short_summary" => "10",
                "messages_per_long_summary" => "20",
                _ => schema.Minimum,
            };
        }
        else if (declaringType == typeof(MessageCreate) && property!.Name == "content")
        {
            schema.MinLength = 0;
            schema.MaxLength = 25_000;
        }
        else if (declaringType is { IsGenericType: true } && declaringType.GetGenericTypeDefinition() == typeof(Page<>))
        {
            schema.Minimum = property!.Name switch
            {
                "page" or "size" => "1",
                "total" or "pages" => "0",
                _ => schema.Minimum,
            };
        }
        else if (declaringType == typeof(ConclusionCreate) && property!.Name == "content")
        {
            schema.MinLength = 1;
            schema.MaxLength = 65_535;
        }
        else if (declaringType == typeof(Conclusion) && property!.Name == "level" ||
            declaringType == typeof(EvidenceObservation) && property!.Name == "level")
        {
            schema.Enum = [.. ConclusionLevels.Select(level => (JsonNode)level)];
        }
        else if (declaringType == typeof(DialecticOptions))
        {
            switch (property!.Name)
            {
                case "query":
                    schema.MinLength = 1;
                    schema.MaxLength = 10_000;
                    break;
                case "reasoning_level":
                    schema.Enum = [.. ReasoningLevelNames.Select(level => (JsonNode)level)];
                    break;
                case "scope":
                    DescribeMemoryBounds(schema, "scope");
                    schema.Description = "Until M6, omit this field or send null. A non-null value returns HTTP 422.";
                    break;
            }
        }
        else if (declaringType == typeof(ScheduleDreamRequest) && property!.Name == "dream_type")
        {
            schema.Enum = [.. DreamTypeNames.All.Select(name => (JsonNode)name)];
        }
        else if (declaringType == typeof(ConclusionQuery) || declaringType == typeof(PeerRepresentationGet))
        {
            DescribeMemoryBounds(schema, property!.Name);
        }
        else if ((declaringType == typeof(MessageSearchOptions) || declaringType == typeof(WorkspaceMessageSearchOptions)) &&
            property!.Name == "limit")
        {
            schema.Minimum = "1";
            schema.Maximum = "100";
        }
        else if ((declaringType == typeof(MessageSearchOptions) || declaringType == typeof(WorkspaceMessageSearchOptions)) &&
            property!.Name == "query")
        {
            schema.MaxLength = InputLimits.MaxQueryCharacters;
        }
        else if (declaringType == typeof(PeerCardSet) && property!.Name == "peer_card")
        {
            schema.MaxItems = InputLimits.MaxPeerCardEntries;
            if (schema.Items is OpenApiSchema entry)
            {
                entry.MaxLength = InputLimits.MaxPeerCardEntryCharacters;
            }

            schema.Description = $"At most {InputLimits.MaxPeerCardCharacters} characters in all.";
        }
        if (type == typeof(Workspace) || type == typeof(Peer) || type == typeof(Session) || type == typeof(Message))
        {
            schema.Required?.Remove("metadata");
            schema.Required?.Remove("configuration");
        }
        else if (WireRequired.TryGetValue(type, out var required))
        {
            schema.Required = new HashSet<string>(required, StringComparer.Ordinal);
        }
        return Task.CompletedTask;
    }

    private static readonly string[] ConclusionLevels =
        [ConclusionLevelNames.Explicit, ConclusionLevelNames.Deductive, ConclusionLevelNames.Inductive, ConclusionLevelNames.Contradiction];

    // The wire names DialecticRequestReader accepts, in order of effort.
    private static readonly string[] ReasoningLevelNames =
        [.. Enum.GetValues<ReasoningLevel>().Order().Select(ReasoningLevels.Name)];

    // Members the manifest marks optional although the records always carry them (responses) or default them (requests).
    private static readonly Dictionary<Type, string[]> WireRequired = new()
    {
        [typeof(Conclusion)] = ["id", "content", "observer_id", "observed_id", "created_at"],
        [typeof(PeerCardResponse)] = [],
        [typeof(PeerContext)] = ["peer_id", "target_id"],
        [typeof(SessionContext)] = ["id", "messages"],
        [typeof(SessionSummaries)] = ["id"],
        [typeof(MessageSearchOptions)] = ["query"],
        [typeof(WorkspaceMessageSearchOptions)] = ["query"],
        [typeof(QueueStatus)] = ["total_work_units", "completed_work_units", "in_progress_work_units", "pending_work_units"],
        [typeof(SessionQueueStatus)] = ["total_work_units", "completed_work_units", "in_progress_work_units", "pending_work_units"],
        // The manifest requires no Evidence member, and of its items only the identity fields; the client fills the rest in.
        [typeof(Evidence)] = [],
        [typeof(EvidenceObservation)] = ["id", "content", "observer_id", "observed_id", "level", "created_at"],
        [typeof(EvidenceMessageRef)] = ["id", "session_id", "peer_id", "created_at"],
        [typeof(EvidenceToolCall)] = ["tool_name"],
    };

    private static void DescribeMemoryBounds(OpenApiSchema schema, string property)
    {
        switch (property)
        {
            case "query" or "search_query":
                schema.MaxLength = InputLimits.MaxQueryCharacters;
                break;
            case "top_k" or "search_top_k" or "max_conclusions":
                schema.Minimum = "1";
                schema.Maximum = "100";
                break;
            case "distance" or "search_max_distance":
                schema.Minimum = "0";
                schema.Maximum = "1";
                break;
            case "scope":
                // A scope id or a list of 1-100 of them; any value is a 422 until scopes land (M6).
                schema.Type = JsonSchemaType.String | JsonSchemaType.Array | JsonSchemaType.Null;
                schema.Items = new OpenApiSchema { Type = JsonSchemaType.String };
                schema.MinItems = 1;
                schema.MaxItems = 100;
                break;
        }
    }

    public static async Task DescribeErrorsAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var relativePath = context.Description.RelativePath
            ?? throw new InvalidOperationException("An OpenAPI operation must have a route template.");
        var sharedParameters = context.Document?.Paths?.GetValueOrDefault("/" + relativePath.TrimStart('/'))?.Parameters;
        foreach (var parameter in RoutePatternFactory.Parse(relativePath).Parameters)
        {
            if ((operation.Parameters ?? []).Concat(sharedParameters ?? [])
                .Any(existing => existing.In == ParameterLocation.Path && existing.Name == parameter.Name))
            {
                continue;
            }
            operation.Parameters ??= [];
            operation.Parameters.Add(new OpenApiParameter
            {
                Name = parameter.Name,
                In = ParameterLocation.Path,
                Required = true,
                Schema = new OpenApiSchema { Type = JsonSchemaType.String },
            });
        }
        operation.Responses ??= new OpenApiResponses();
        if (operation.Responses.Count == 1 && operation.Responses.ContainsKey("501"))
        {
            return;
        }
        var validation = await context.GetOrCreateSchemaAsync(typeof(ValidationErrorResponse), null, cancellationToken);
        var domain = await context.GetOrCreateSchemaAsync(typeof(ErrorResponse), null, cancellationToken);
        if (context.Description.HttpMethod == "DELETE" && relativePath.EndsWith("/conclusions/{conclusion_id}", StringComparison.Ordinal))
        {
            // The workspace is being deleted (D37); the response is the same ErrorResponse every other 409 uses.
            operation.Responses["409"] = new OpenApiResponse
            {
                Description = "The workspace is being deleted.",
                Content = new Dictionary<string, OpenApiMediaType>
                {
                    ["application/json"] = new() { Schema = new OpenApiSchemaReference(nameof(ErrorResponse), context.Document) },
                },
            };
        }
        operation.Responses["422"] = new OpenApiResponse
        {
            Description = "Request schema or domain validation failed.",
            Content = new Dictionary<string, OpenApiMediaType>
            {
                ["application/json"] = new()
                {
                    Schema = new OpenApiSchema { OneOf = [validation, domain] },
                },
            },
        };
    }
}
