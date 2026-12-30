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
/// A row that does not fit is skipped, not the rows after it; when none fits, the first is sent shortened; and the result
/// says in <c>rows_left_out</c> how many the model did not get.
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

    /// <summary>The result of a call that returns no row.</summary>
    public const string EmptyResult = """{"conclusions":[],"messages":[]}""";

    /// <summary>
    /// The answer to a call that was not run because the input budget is used up. An error, so that the model does not
    /// read it as "nothing is stored".
    /// </summary>
    public const string NotRunResult = """{"error":"this call was not run: the input budget is used up"}""";

    /// <summary>The answer to a call that was not run because its round already ran <paramref name="limit"/> calls.</summary>
    internal static string OverLimitResult(int limit) =>
        ErrorResult($"at most {limit} tool calls run in one round; this call was not run");

    /// <summary>
    /// The longest answer a call can get without sending a row, which the tool loop reserves for each call before it runs:
    /// <see cref="NotRunResult"/>, or the note that every row was left out.
    /// </summary>
    internal static string LongestResultWithoutRows(ITokenCounter counter) =>
        counter.Count(NotRunResult) > counter.Count(LeftOutResult(9_999)) ? NotRunResult : LeftOutResult(9_999);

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
        var total = result.Conclusions.Count + result.Messages.Count;
        var rows = Fill(result, limit);
        if (rows.Sent < total)
        {
            // Again, with room for the note that says how many rows the model did not get.
            rows = Fill(result, limit - (_counter.Count(LeftOutResult(total)) - _counter.Count(EmptyResult)));
            if (rows.Sent == 0)
            {
                Shorten(rows, result, limit, total);
            }
        }

        var leftOut = total - rows.Sent;
        var text = rows.Text(leftOut);
        // The last row that was appended already counted this exact text, unless a note was added since.
        var tokens = text == rows.Counted.Text ? rows.Counted.Tokens : _counter.Count(text);
        if (tokens > limit)
        {
            text = EmptyResult;
            tokens = _counter.Count(text);
        }

        if ((leftOut > 0 || rows.Shortened) && _context.Budget.Remaining < MaxResultTokens)
        {
            _context.Budget.ToolResultCut = true;
        }

        // Charging fails only when not even the empty wrapper fits what remains. That cannot happen under the tool loop:
        // it reserves this call's answer before any tool runs and refunds it just before this call, so the wrapper and
        // its note always fit. Outside the loop the wrapper is returned uncharged and carries no row.
        _context.Budget.TryCharge(tokens);
        _context.Evidence.RecordConclusions(rows.Conclusions);
        _context.Evidence.RecordMessages(rows.Messages);
        _context.Evidence.RecordToolCall(Name, input);
        return text;
    }

    /// <summary>Every row, in rank order, that fits <paramref name="limit"/> beside those before it.</summary>
    private Rows Fill(ToolResult result, int limit)
    {
        var rows = new Rows();
        var includeSourceIds = Name == DialecticToolNames.GetReasoningChain;
        foreach (var conclusion in result.Conclusions)
        {
            var projected = new ProjectedConclusion(conclusion, conclusion.SourceIds);
            if (TryAppend(rows, rows.ConclusionRows, ToolProjection.Conclusion(projected, includeSourceIds), limit))
            {
                rows.Conclusions.Add(projected);
            }
        }

        foreach (var message in result.Messages)
        {
            if (TryAppend(rows, rows.MessageRows, ToolProjection.Message(message), limit))
            {
                rows.Messages.Add(message);
            }
        }

        return rows;
    }

    private bool TryAppend(Rows rows, JsonArray array, JsonObject row, int limit)
    {
        array.Add(row);
        var text = rows.Text(leftOut: 0);
        var tokens = _counter.Count(text);
        if (tokens <= limit)
        {
            rows.Counted = (text, tokens);
            return true;
        }

        array.RemoveAt(array.Count - 1);
        return false;
    }

    /// <summary>
    /// Sends the first row with as much of its content as fits, marked <c>truncated</c>, so that a result whose rows are
    /// all too long does not read as "nothing is stored". Sends nothing when not even one character of it fits.
    /// </summary>
    private void Shorten(Rows rows, ToolResult result, int limit, int total)
    {
        var projected = result.Conclusions.Count > 0
            ? new ProjectedConclusion(result.Conclusions[0], result.Conclusions[0].SourceIds)
            : null;
        var row = projected is not null
            ? ToolProjection.Conclusion(projected, Name == DialecticToolNames.GetReasoningChain)
            : ToolProjection.Message(result.Messages[0]);
        var array = projected is not null ? rows.ConclusionRows : rows.MessageRows;
        var content = projected?.Record.Content ?? result.Messages[0].Content;
        row["truncated"] = true;
        array.Add(row);

        // The longest prefix that fits. No token stands for more than a few characters of real text, so the search does
        // not count prefixes far past what could be sent.
        var (low, high) = (0, (int)Math.Min(content.Length, (long)limit * 8));
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            row["content"] = Prefix(content, middle);
            (low, high) = _counter.Count(rows.Text(total - 1)) <= limit ? (middle, high) : (low, middle - 1);
        }

        var sent = Prefix(content, low);
        if (sent.Length == 0)
        {
            array.RemoveAt(array.Count - 1);
            return;
        }

        row["content"] = sent;
        rows.Shortened = true;
        if (projected is not null)
        {
            rows.Conclusions.Add(projected);
        }
        else
        {
            rows.Messages.Add(result.Messages[0]);
        }
    }

    private static string Prefix(string content, int length) =>
        content[..(length > 0 && length < content.Length && char.IsHighSurrogate(content[length - 1]) ? length - 1 : length)];

    private static string LeftOutResult(int leftOut) => new Rows().Text(leftOut);

    /// <summary>The rows of one result as they are rendered, and the records they stand for.</summary>
    private sealed class Rows
    {
        private readonly JsonObject _result;

        public Rows() => _result = new JsonObject { ["conclusions"] = ConclusionRows, ["messages"] = MessageRows };

        public JsonArray ConclusionRows { get; } = [];

        public JsonArray MessageRows { get; } = [];

        public List<ProjectedConclusion> Conclusions { get; } = [];

        public List<MessageRecord> Messages { get; } = [];

        public bool Shortened { get; set; }

        /// <summary>The text of the rows as last appended, and its tokens.</summary>
        public (string? Text, int Tokens) Counted { get; set; }

        public int Sent => Conclusions.Count + Messages.Count;

        /// <summary>The result text, with <c>rows_left_out</c> when <paramref name="leftOut"/> is not zero.</summary>
        public string Text(int leftOut)
        {
            _result.Remove("rows_left_out");
            if (leftOut > 0)
            {
                _result["rows_left_out"] = leftOut;
            }

            return _result.ToJsonString(ResultText);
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
