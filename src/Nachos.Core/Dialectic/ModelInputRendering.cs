using System.Text.Json;
using Microsoft.Extensions.AI;
using Nachos.Core.Tokens;

namespace Nachos.Core.Dialectic;

/// <summary>
/// The one measure of what a dialectic request sends to the model (D22): the sum of <see cref="ITokenCounter.Count"/>
/// over the parts rendered here. Because a request's count is the sum of its parts, charging part by part and counting
/// the whole request agree exactly.
/// </summary>
/// <remarks>
/// It is Nachos's measure, not the provider's: the provider's own tokenization and the framing it adds per message are
/// not counted. Any content or tool kind not rendered here throws, so nothing reaches a model unmeasured.
/// </remarks>
public static class ModelInputRendering
{
    /// <summary>
    /// The tokens in <paramref name="tools"/>' declarations (name, description and parameter schema) and in
    /// <paramref name="messages"/> (each role, then each content's text, call ids, names, arguments and results as JSON).
    /// </summary>
    /// <exception cref="NotSupportedException">A content or tool kind cannot be measured.</exception>
    public static int Count(
        ITokenCounter counter, IEnumerable<ChatMessage> messages, IEnumerable<AITool>? tools, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(counter);
        ArgumentNullException.ThrowIfNull(messages);
        var total = 0;
        foreach (var tool in tools ?? [])
        {
            total += Sum(counter, DeclarationOf(tool), cancellationToken);
        }

        foreach (var message in messages)
        {
            total += Sum(counter, Parts(message), cancellationToken);
        }

        return total;
    }

    /// <summary>The parts a tool declaration renders as, the same for an <see cref="Tools.IDialecticTool"/> and its bound function.</summary>
    public static IReadOnlyList<string> Declaration(string name, string description, JsonElement schema) =>
        [name, description, schema.GetRawText()];

    /// <summary>
    /// A tool result in Nachos's canonical measure: a string as it is, anything else as JSON serialized with
    /// <see cref="AIJsonUtilities.DefaultOptions"/>. It is the text every budget charge and check counts, not a count of
    /// the bytes a chat client adapter puts on the wire; the pinned OpenAI adapter sends this same text as the tool
    /// message's content (<c>ModelInputRenderingTests.AdapterRequest_CarriesExactlyTheMeasuredText</c>).
    /// </summary>
    public static string ResultJson(object? result) =>
        result as string ?? JsonSerializer.Serialize(result, AIJsonUtilities.DefaultOptions);

    private static int Sum(ITokenCounter counter, IEnumerable<string> parts, CancellationToken cancellationToken) =>
        parts.Sum(part => counter.Count(part, cancellationToken));

    private static IReadOnlyList<string> DeclarationOf(AITool tool) => tool is AIFunctionDeclaration declaration
        ? Declaration(declaration.Name, declaration.Description, declaration.JsonSchema)
        : throw new NotSupportedException($"A {tool.GetType().Name} tool cannot be measured; only function declarations can.");

    private static IEnumerable<string> Parts(ChatMessage message)
    {
        yield return message.Role.Value;
        foreach (var content in message.Contents)
        {
            switch (content)
            {
                case TextContent text:
                    yield return text.Text;
                    break;
                case FunctionCallContent call:
                    yield return call.CallId;
                    yield return call.Name;
                    // As the adapter serializes them (indented), so the measured text is the sent text. Null when the
                    // adapter could not parse the model's arguments; the model still sent them.
                    yield return JsonSerializer.Serialize(call.Arguments, AIJsonUtilities.DefaultOptions);
                    break;
                case FunctionResultContent result:
                    yield return result.CallId;
                    yield return ResultJson(result.Result);
                    break;
                default:
                    throw new NotSupportedException($"{content.GetType().Name} content cannot be measured.");
            }
        }
    }
}
