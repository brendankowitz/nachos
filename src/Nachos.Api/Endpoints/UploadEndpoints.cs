using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using Microsoft.OpenApi;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;
using Nachos.Api.Idempotency;
using Nachos.Core;

namespace Nachos.Api.Endpoints;

internal static class UploadEndpoints
{
    // The file and, around it, the other fields and the multipart framing.
    private const int MaxBodyBytes = MessageUpload.MaxFileBytes + (64 * 1024);

    private static readonly string[] Fields = ["file", "peer_id", "metadata", "configuration", "created_at"];

    public static void MapUploadEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapPost("/v3/workspaces/{workspace_id}/sessions/{session_id}/messages/upload",
            async (string workspace_id, string session_id, HttpContext http, NachosService service) =>
            {
                var upload = await ReadAsync(http.Request);
                var key = IdempotencyEndpointAdapter.Read(http.Request);
                var captured = await service.UploadMessagesResponseAsync(workspace_id, session_id, upload, key, http.RequestAborted);
                http.Response.StatusCode = captured.Status;
                http.Response.ContentType = "application/json; charset=utf-8";
                await http.Response.WriteAsync(captured.Body, Encoding.UTF8, http.RequestAborted);
            })
            .WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes))
            // Described by hand: binding metadata would answer another content type with 415 instead of 422.
            .AddOpenApiOperationTransformer(DescribeForm)
            .Produces<Message[]>(201)
            .WithIdempotencyKey()
            .WithDescription("Stores a text/* or application/json file of at most 5 MiB as messages of the session, split at " +
                "25,000 characters, in one append: at most 5,000,000 characters and 500 messages. PDF files are a 422 for now. " +
                "The metadata field, copied onto every message, is at most 8 KiB of UTF-8.");
    }

    private static Task DescribeForm(OpenApiOperation operation, OpenApiOperationTransformerContext context, CancellationToken ct)
    {
        var properties = Fields.ToDictionary(
            field => field,
            field => (IOpenApiSchema)new OpenApiSchema { Type = JsonSchemaType.String, Format = field == "file" ? "binary" : null },
            StringComparer.Ordinal);
        operation.RequestBody = new OpenApiRequestBody
        {
            Required = true,
            Content = new Dictionary<string, OpenApiMediaType>(StringComparer.Ordinal)
            {
                ["multipart/form-data"] = new()
                {
                    Schema = new OpenApiSchema
                    {
                        Type = JsonSchemaType.Object,
                        Properties = properties,
                        Required = new HashSet<string>(StringComparer.Ordinal) { "file", "peer_id" },
                    },
                },
            },
        };
        return Task.CompletedTask;
    }

    // Read into bounded memory: the framework's form binding would spool a large file to disk.
    private static async Task<MessageUpload> ReadAsync(HttpRequest request)
    {
        if (request.ContentLength > MaxBodyBytes)
        {
            throw BodyTooLarge();
        }

        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase)
            || HeaderUtilities.RemoveQuotes(type.Boundary).Value is not { Length: > 0 and <= 70 } boundary)
        {
            throw Invalid("body", "The body must be multipart/form-data with a boundary.");
        }

        using var body = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await request.Body.ReadAsync(chunk, request.HttpContext.RequestAborted)) != 0)
        {
            if (body.Length + read > MaxBodyBytes)
            {
                throw BodyTooLarge();
            }

            body.Write(chunk, 0, read);
        }

        body.Position = 0;
        var fields = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        string? fileName = null;
        string? contentType = null;
        try
        {
            var reader = new MultipartReader(boundary, body);
            while (await reader.ReadNextSectionAsync(request.HttpContext.RequestAborted) is { } section)
            {
                if (!ContentDispositionHeaderValue.TryParse(section.ContentDisposition, out var disposition)
                    || HeaderUtilities.RemoveQuotes(disposition.Name).Value is not { } name
                    || !Fields.Contains(name, StringComparer.Ordinal))
                {
                    throw Invalid("body", $"A part must be one of {string.Join(", ", Fields)}.");
                }

                using var value = new MemoryStream();
                await section.Body.CopyToAsync(value, request.HttpContext.RequestAborted);
                if (!fields.TryAdd(name, value.ToArray()))
                {
                    throw Invalid(name, "The field appears more than once.");
                }

                if (name == "file")
                {
                    fileName = disposition.FileNameStar.HasValue
                        ? disposition.FileNameStar.Value
                        : HeaderUtilities.RemoveQuotes(disposition.FileName).Value;
                    contentType = section.ContentType;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException)
        {
            throw Invalid("body", "Invalid multipart body.");
        }

        var file = fields.GetValueOrDefault("file") ?? throw Invalid("file", "Field required.", "missing");
        return new MessageUpload(
            file,
            string.IsNullOrEmpty(fileName) ? "file" : fileName,
            contentType ?? "",
            Text(fields, "peer_id") ?? throw Invalid("peer_id", "Field required.", "missing"),
            Text(fields, "metadata"),
            Text(fields, "configuration"),
            Text(fields, "created_at"));
    }

    private static string? Text(Dictionary<string, byte[]> fields, string name)
    {
        if (!fields.TryGetValue(name, out var bytes))
        {
            return null;
        }

        if (bytes.Length > 64 * 1024 || !System.Text.Unicode.Utf8.IsValid(bytes))
        {
            throw Invalid(name, "Input should be UTF-8 text of at most 64 KiB.");
        }

        return Encoding.UTF8.GetString(bytes);
    }

    private static RequestValidationException Invalid(string field, string message, string type = "value_error") =>
        new([new ValidationError(field == "body" ? ["body"] : ["body", field], message, type)]);

    private static BadHttpRequestException BodyTooLarge() =>
        new($"The upload body must not exceed {MaxBodyBytes} bytes.", StatusCodes.Status413PayloadTooLarge);
}
