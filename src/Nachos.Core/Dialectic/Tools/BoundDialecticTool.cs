using System.Diagnostics;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Abstractions.Domain;
using Nachos.Core.Tokens;

namespace Nachos.Core.Dialectic.Tools;

/// <summary>
/// One tool as one request offers it to the model: it renders the tool's rows within <see cref="MaxResultTokens"/> and
/// what remains of the request's <see cref="InputBudget"/>, charges the result, and records only the rows it rendered.
/// </summary>
/// <remarks>
/// Every result is the compact JSON text the chat client sends as the tool message's content, so the tokens charged
/// are the tokens sent. A <see cref="ToolArgumentException"/> becomes an <see cref="ErrorResult"/> the model can act on,
/// with nothing recorded or charged. Every other exception, cancellation included, propagates. The tool message's
/// envelope (its role and call id) is not charged here: the tool loop reserves it for the whole round.
/// </remarks>
public sealed class BoundDialecticTool : AIFunction
{
    /// <summary>The most a single result may cost, whatever the budget.</summary>
    public const int MaxResultTokens = 4_000;

    /// <summary>The result of a call that returns no row, which the tool loop reserves for each call before it runs.</summary>
    public const string EmptyResult = """{"conclusions":[],"messages":[]}""";

    /// <summary>
    /// The answer to a call that was not run because the input budget is used up. An error, so that the model does not
    /// read it as "nothing is stored".
    /// </summary>
    public const string NotRunResult = """{"error":"this call was not run: the input budget is used up"}""";

    /// <summary>
    /// The result that tells the model why its call failed: <c>{"error": message}</c> as compact JSON text. The tool
    /// loop sends it for every failed call (an argument error here, an unknown tool or unparsable arguments there) and
    /// charges it; a normal result never has an <c>error</c> property.
    /// </summary>
    public static string ErrorResult(string message) => new JsonObject { ["error"] = message }.ToJsonString(ResultText);

    // Model-bound text only, as the Deriver and Summarizer write theirs: an escape spends budget on no information.
    private static readonly JsonSerializerOptions ResultText = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly IDialecticTool _tool;
    private readonly DialecticToolContext _context;
    private readonly ITokenCounter _counter;

    public BoundDialecticTool(IDialecticTool tool, DialecticToolContext context, ITokenCounter counter)
    {
        ArgumentNullException.ThrowIfNull(tool);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(counter);
        _tool = tool;
        _context = context;
        _counter = counter;
    }

    public override string Name => _tool.Name;

    public override string Description => _tool.Description;

    public override JsonElement JsonSchema => _tool.ParametersSchema;

    protected override async ValueTask<object?> InvokeCoreAsync(AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        using var activity = DialecticTelemetry.Source.StartActivity("nachos.dialectic.tool");
        activity?.SetTag("gen_ai.operation.name", "execute_tool");
        activity?.SetTag("gen_ai.tool.name", Name);
        var input = ToJsonObject(arguments);
        ToolResult result;
        try
        {
            result = await _tool.InvokeAsync(_context, input, cancellationToken).ConfigureAwait(false);
        }
        catch (ToolArgumentException ex)
        {
            activity?.SetTag("error.type", nameof(ToolArgumentException));
            // Not charged here: the tool loop charges each error result it sends.
            return ErrorResult(ex.Message);
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error);
            activity?.SetTag("error.type", ex.GetType().FullName);
            throw;
        }

        return Render(input, result);
    }

    private string Render(JsonObject input, ToolResult result)
    {
        var limit = Math.Min(MaxResultTokens, _context.Budget.Remaining);
        var conclusionRows = new JsonArray();
        var messageRows = new JsonArray();
        var rendered = new JsonObject { ["conclusions"] = conclusionRows, ["messages"] = messageRows };
        var text = EmptyResult;
        var tokens = _counter.Count(text);
        var full = tokens > limit;
        var conclusions = new List<ProjectedConclusion>();
        var messages = new List<MessageRecord>();
        var includeSourceIds = Name == DialecticToolNames.GetReasoningChain;
        foreach (var conclusion in result.Conclusions)
        {
            var projected = new ProjectedConclusion(conclusion, conclusion.SourceIds);
            if (full || !TryAppend(conclusionRows, ToolProjection.Conclusion(projected, includeSourceIds)))
            {
                full = true;
                break;
            }

            conclusions.Add(projected);
        }

        foreach (var message in result.Messages)
        {
            if (full || !TryAppend(messageRows, ToolProjection.Message(message)))
            {
                full = true;
                break;
            }

            messages.Add(message);
        }

        var leftOut = conclusions.Count + messages.Count < result.Conclusions.Count + result.Messages.Count;
        if (leftOut && _context.Budget.Remaining < MaxResultTokens)
        {
            _context.Budget.ToolResultCut = true;
        }

        // Charging fails only when not even the empty wrapper fits what remains. That cannot happen under the tool loop:
        // it reserves this call's empty wrapper before any tool runs and refunds it just before this call, so the
        // wrapper always fits. Outside the loop the wrapper is returned uncharged and carries no row.
        _context.Budget.TryCharge(tokens);
        _context.Evidence.RecordConclusions(conclusions);
        _context.Evidence.RecordMessages(messages);
        _context.Evidence.RecordToolCall(Name, input);
        return text;

        bool TryAppend(JsonArray rows, JsonObject row)
        {
            rows.Add(row);
            var withRow = rendered.ToJsonString(ResultText);
            var withRowTokens = _counter.Count(withRow);
            if (withRowTokens > limit)
            {
                rows.RemoveAt(rows.Count - 1);
                return false;
            }

            (text, tokens) = (withRow, withRowTokens);
            return true;
        }
    }

    private static JsonObject ToJsonObject(AIFunctionArguments arguments)
    {
        var input = new JsonObject();
        foreach (var (name, value) in arguments)
        {
            input[name] = value is null
                ? null
                : JsonSerializer.SerializeToNode(value, AIJsonUtilities.DefaultOptions.GetTypeInfo(value.GetType()));
        }

        return input;
    }
}
