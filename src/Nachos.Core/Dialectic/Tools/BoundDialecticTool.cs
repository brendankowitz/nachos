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
/// A row that does not fit is skipped, not the next one, until a second does not fit; when none is sent, the first is sent
/// shortened; and the result says in <c>rows_left_out</c> how many the model did not get. Counting tokens is synchronous
/// processor time, so one call counts at most <see cref="MaxCountedCharacters"/> characters, each row once, and checks for
/// cancellation before each count.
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

    /// <summary>The most characters one call gives the token counter; rows it cannot afford to count are left out.</summary>
    public const int MaxCountedCharacters = 100_000;

    // How many rows that do not fit end the search: a few long rows may hide a short one, but not be worth counting all.
    private const int MaxRowsThatDoNotFit = 2;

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
    internal static string LongestResultWithoutRows(ITokenCounter counter, CancellationToken cancellationToken = default) =>
        counter.Count(NotRunResult, cancellationToken) > counter.Count(LeftOutResult(9_999), cancellationToken)
            ? NotRunResult
            : LeftOutResult(9_999);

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

        return Render(input, result, cancellationToken);
    }

    private string Render(JsonObject input, ToolResult result, CancellationToken cancellationToken)
    {
        var limit = Math.Min(MaxResultTokens, _context.Budget.Remaining);
        var meter = new Meter(_counter, cancellationToken);
        var candidates = Candidates(result);
        var total = candidates.Count;
        var (empty, comma) = (meter.Count(EmptyResult), meter.Count(","));
        var rows = Fill(candidates, meter, limit, empty, comma);
        if (rows.Sent < total)
        {
            // Again, with room for the note that says how many rows the model did not get. Rows are not counted again.
            rows = Fill(candidates, meter, limit - (meter.Count(LeftOutResult(total)) - empty), empty, comma);
            if (rows.Sent == 0 && total > 0)
            {
                Shorten(rows, candidates[0], meter, limit, total);
            }
        }

        // The rows were chosen by their own counts; the text sent is counted whole, and gives up rows until it fits.
        string text;
        int tokens;
        while (true)
        {
            text = rows.Text(total - rows.Sent);
            var fits = text == rows.Counted.Text
                ? (tokens = rows.Counted.Tokens) <= limit
                : meter.TryCount(text, out tokens) && tokens <= limit;
            if (fits)
            {
                break;
            }

            if (rows.Sent == 0)
            {
                (text, tokens) = (EmptyResult, empty);
                break;
            }

            rows.RemoveLast();
        }

        if ((rows.Sent < total || rows.Shortened) && _context.Budget.Remaining < MaxResultTokens)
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

    /// <summary>The result's rows in rank order, conclusions first.</summary>
    private List<Candidate> Candidates(ToolResult result)
    {
        var includeSourceIds = Name == DialecticToolNames.GetReasoningChain;
        var candidates = new List<Candidate>(result.Conclusions.Count + result.Messages.Count);
        foreach (var conclusion in result.Conclusions)
        {
            var projected = new ProjectedConclusion(conclusion, conclusion.SourceIds);
            candidates.Add(new Candidate(ToolProjection.Conclusion(projected, includeSourceIds), projected, null));
        }

        candidates.AddRange(result.Messages.Select(m => new Candidate(ToolProjection.Message(m), null, m)));
        return candidates;
    }

    /// <summary>Every row, in rank order, that fits <paramref name="limit"/> beside those before it.</summary>
    private static Rows Fill(List<Candidate> candidates, Meter meter, int limit, int empty, int comma)
    {
        var rows = new Rows();
        var (used, length, misses) = (empty, EmptyResult.Length, 0);
        foreach (var candidate in candidates)
        {
            meter.ThrowIfCancelled();
            var row = candidate.Json;
            if (candidate.Tokens is null)
            {
                var alone = row.ToJsonString(ResultText);
                candidate.Length = alone.Length;
                // Worth counting only if the whole text with this row can still be counted afterwards.
                if (meter.Affords((2L * alone.Length) + length) && meter.TryCount(alone, out var counted))
                {
                    candidate.Tokens = counted;
                }
            }

            var array = candidate.Conclusion is not null ? rows.ConclusionRows : rows.MessageRows;
            var cost = candidate.Tokens + (array.Count > 0 ? comma : 0);
            if (cost is null || used + cost > limit || !meter.Affords((long)length + candidate.Length + 1))
            {
                if (++misses == MaxRowsThatDoNotFit)
                {
                    break;
                }

                continue;
            }

            // A node has one parent, and the candidate may be offered again.
            rows.Add(candidate, (JsonObject)row.DeepClone());
            (used, length) = (used + cost.Value, length + candidate.Length + 1);
        }

        return rows;
    }

    /// <summary>
    /// Sends the first row with as much of its content as fits, marked <c>truncated</c>, so that a result whose rows are
    /// all too long does not read as "nothing is stored". Sends nothing when not even one character of it fits.
    /// </summary>
    private static void Shorten(Rows rows, Candidate first, Meter meter, int limit, int total)
    {
        var row = (JsonObject)first.Json.DeepClone();
        var content = first.Conclusion?.Record.Content ?? first.Message!.Content;
        row["truncated"] = true;
        rows.Add(first with { Conclusion = first.Conclusion is null ? null : first.Conclusion with { Shortened = true } }, row);

        // The longest prefix that fits, found by doubling from a character a token and then halving, so that prefixes far
        // past what could be sent are not counted. No token stands for more than a few characters of real text.
        var (low, high) = (0, (int)Math.Min(content.Length, (long)limit * 8));
        var probe = Math.Min(high, limit);
        var (best, doubling) = ((Content: "", Text: (string?)null, Tokens: 0), true);
        while (low < high)
        {
            meter.ThrowIfCancelled();
            var prefix = Prefix(content, probe);
            row["content"] = prefix;
            var text = rows.Text(total - 1);
            if (meter.TryCount(text, out var tokens) && tokens <= limit)
            {
                (low, best) = (probe, (prefix, text, tokens));
            }
            else
            {
                (high, doubling) = (probe - 1, false);
            }

            probe = doubling ? (int)Math.Min(high, 2L * probe) : (low + high + 1) / 2;
        }

        if (best.Content.Length == 0)
        {
            rows.RemoveLast();
            return;
        }

        row["content"] = best.Content;
        rows.Shortened = true;
        rows.Counted = (best.Text, best.Tokens);
    }

    private static string Prefix(string content, int length) =>
        content[..(length > 0 && length < content.Length && char.IsHighSurrogate(content[length - 1]) ? length - 1 : length)];

    private static string LeftOutResult(int leftOut) => new Rows().Text(leftOut);

    /// <summary>A row that may be sent: its rendering, the record it stands for, and its cost once counted.</summary>
    private sealed record Candidate(JsonObject Json, ProjectedConclusion? Conclusion, MessageRecord? Message)
    {
        public int Length { get; set; }

        public int? Tokens { get; set; }
    }

    /// <summary>The token counter, held to <see cref="MaxCountedCharacters"/> for one call.</summary>
    private sealed class Meter(ITokenCounter counter, CancellationToken cancellationToken)
    {
        private long _counted;

        public void ThrowIfCancelled() => cancellationToken.ThrowIfCancellationRequested();

        public bool Affords(long characters) => _counted + characters <= MaxCountedCharacters;

        /// <summary>For the few fixed texts, which the allowance always covers.</summary>
        public int Count(string text)
        {
            ThrowIfCancelled();
            _counted += text.Length;
            return counter.Count(text, cancellationToken);
        }

        public bool TryCount(string text, out int tokens)
        {
            var affordable = Affords(text.Length);
            tokens = affordable ? Count(text) : 0;
            return affordable;
        }
    }

    /// <summary>The rows of one result as they are rendered, and the records they stand for.</summary>
    private sealed class Rows
    {
        private readonly JsonObject _result;
        private readonly List<Candidate> _sent = [];

        public Rows() => _result = new JsonObject { ["conclusions"] = ConclusionRows, ["messages"] = MessageRows };

        public JsonArray ConclusionRows { get; } = [];

        public JsonArray MessageRows { get; } = [];

        public IEnumerable<ProjectedConclusion> Conclusions => _sent.Select(c => c.Conclusion).OfType<ProjectedConclusion>();

        public IEnumerable<MessageRecord> Messages => _sent.Select(c => c.Message).OfType<MessageRecord>();

        public bool Shortened { get; set; }

        /// <summary>The text of a shortened result as it was counted, and its tokens.</summary>
        public (string? Text, int Tokens) Counted { get; set; }

        public int Sent => _sent.Count;

        public void Add(Candidate candidate, JsonObject row)
        {
            (candidate.Conclusion is not null ? ConclusionRows : MessageRows).Add(row);
            _sent.Add(candidate);
        }

        public void RemoveLast()
        {
            var array = _sent[^1].Conclusion is not null ? ConclusionRows : MessageRows;
            array.RemoveAt(array.Count - 1);
            _sent.RemoveAt(_sent.Count - 1);
            if (_sent.Count == 0)
            {
                Shortened = false;
            }
        }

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
