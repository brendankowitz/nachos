using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;
using Nachos.Abstractions.Domain;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.Tools;
using Nachos.Core.Llm;
using Nachos.Core.Tokens;

namespace Nachos.Core.Dreaming;

/// <summary>
/// The Nachos-owned tool loop of the dream specialists (§11.1, M4 D1; no Agent Framework): it calls the agent's model with
/// the tools offered, runs every call of a turn in order, feeds the results back and stops at the first answer without a
/// tool call. It is smaller than the dialectic's loop on purpose: no streaming, no evidence, no synthesis, and a hard cap.
/// </summary>
/// <remarks>
/// <para>
/// Every call of a run carries <c>nachos.agent</c>, <c>nachos.workspace</c> and <c>nachos.prompt</c>
/// (<see cref="AgentCallTags"/>) and one <see cref="FallbackPin"/>, so a run stays on the provider that answered it first
/// (M4 D12). The pipeline is <see cref="NachosChatClients.ForAgent"/>, so <c>Llm:Agents:{agent}</c> picks its profile.
/// </para>
/// <para>
/// Everything sent is charged to the run's <see cref="InputBudget"/> before it is sent, in <see cref="ModelInputRendering"/>
/// tokens, as the dialectic's loop does: the prompt, the context and the declarations first, then each round whole, its
/// calls answered with a placeholder until they run. A read tool (<see cref="BoundDialecticTool"/>) renders within what
/// remains and charges its own result; every other result is charged here. When a round does not fit, none of it runs
/// and the agent answers once more without tools; a result that no longer fits after its tool ran ends the run with a
/// <see cref="DreamSpecialistException"/>, because the tool may have staged a change the agent would never see.
/// </para>
/// <para>
/// One reply runs at most <see cref="DreamOptions.MaxToolCallsPerRound"/> of its calls, and none after a result was cut for
/// the budget: each of the others is answered with a fixed error and stages nothing.
/// </para>
/// <para>
/// Failures: a call the adapter could not parse or that names a tool not offered is answered with
/// <see cref="BoundDialecticTool.ErrorResult"/>, as in M4; running past <see cref="DreamOptions.MaxToolRounds"/> rounds of
/// tool calls throws <see cref="DreamSpecialistException"/> with <see cref="DreamPartialReason.ToolRoundCap"/>; an answer
/// that is blank, missing, still calls a tool after the tools were withdrawn, or that the provider marked as cut short
/// (finish reason <c>length</c> or <c>content_filter</c>, message code
/// <see cref="DreamSpecialistException.FinalAnswerIncomplete"/>) throws it with no reason. Each names its cause with a
/// <see cref="FailureReasons"/> code for the logs. Nothing else
/// is caught: provider failures (transient ones included, so the queue can release without charging an attempt),
/// <c>LeaseLostException</c> and cancellation propagate unchanged.
/// </para>
/// </remarks>
public sealed class DreamAgentLoop
{
    public const string DeductionAgent = "dream-deduction";
    public const string InductionAgent = "dream-induction";
    public const string CardRefreshAgent = "dream-card-refresh";

    private const string PromptPrefix = "Nachos.Core.Dreaming.Prompts.";
    private const string InvalidArguments = "the arguments are not valid JSON";
    private const string UnknownTool = "unknown tool";

    private static readonly PromptTemplate DeductionPrompt = Load("dream-deduction.v1.md");
    private static readonly PromptTemplate InductionPrompt = Load("dream-induction.v1.md");
    private static readonly PromptTemplate CardRefreshPrompt = Load("dream-card-refresh.v1.md");

    private readonly NachosChatClients _chatClients;
    private readonly ITokenCounter _tokenCounter;
    private readonly int _maxToolRounds;
    private readonly int _maxToolCallsPerRound;

    public DreamAgentLoop(NachosChatClients chatClients, ITokenCounter tokenCounter, IOptions<DreamOptions> options)
    {
        ArgumentNullException.ThrowIfNull(chatClients);
        ArgumentNullException.ThrowIfNull(tokenCounter);
        ArgumentNullException.ThrowIfNull(options);
        _chatClients = chatClients;
        _tokenCounter = tokenCounter;
        _maxToolRounds = options.Value.MaxToolRounds;
        _maxToolCallsPerRound = options.Value.MaxToolCallsPerRound;
    }

    /// <summary>The dream agents, as the <c>nachos.agent</c> tag and <c>Llm:Agents</c> name them (D8).</summary>
    public static IReadOnlyList<string> Agents { get; } = [DeductionAgent, InductionAgent, CardRefreshAgent];

    /// <summary>The system prompt of <paramref name="agent"/>, whose id is the agent's name (<c>{agent}.v1.md</c>).</summary>
    /// <exception cref="ArgumentException"><paramref name="agent"/> is not one of <see cref="Agents"/>.</exception>
    public static PromptTemplate Prompt(string agent) => agent switch
    {
        DeductionAgent => DeductionPrompt,
        InductionAgent => InductionPrompt,
        CardRefreshAgent => CardRefreshPrompt,
        _ => throw new ArgumentException($"'{agent}' is not a dream agent.", nameof(agent)),
    };

    /// <summary>
    /// Runs one specialist: <paramref name="systemPrompt"/>, then <paramref name="userContext"/> as the first user message,
    /// with <paramref name="toolset"/> (as <see cref="DreamToolset.For"/> bound it for this run) offered, until the model
    /// answers without calling a tool. <paramref name="budget"/> is the run's, sized by <see cref="DreamOptions.MaxInputTokens"/>.
    /// </summary>
    /// <param name="inputExhausted">Called once when the budget ends the tool rounds before the model did.</param>
    /// <returns>The final answer's text, never blank.</returns>
    /// <exception cref="ArgumentException"><paramref name="agent"/> is not one of <see cref="Agents"/>.</exception>
    /// <exception cref="DreamSpecialistException">
    /// The model still called tools after <see cref="DreamOptions.MaxToolRounds"/> rounds, the prompt and context do not fit
    /// <paramref name="budget"/>, a result no longer fit after its tool ran, or the run ended without a final answer (blank
    /// or missing text, a tool call when no tools were offered, or an answer marked as cut short).
    /// </exception>
    public async Task<string> RunAsync(
        string agent,
        PromptTemplate systemPrompt,
        DreamAgentContext userContext,
        IReadOnlyList<AIFunction> toolset,
        InputBudget budget,
        CancellationToken ct,
        Action? inputExhausted = null)
    {
        ArgumentNullException.ThrowIfNull(systemPrompt);
        ArgumentNullException.ThrowIfNull(userContext);
        ArgumentNullException.ThrowIfNull(toolset);
        ArgumentNullException.ThrowIfNull(budget);
        if (!Agents.Contains(agent, StringComparer.Ordinal))
        {
            throw new ArgumentException($"'{agent}' is not a dream agent.", nameof(agent));
        }

        var offered = toolset.ToDictionary(tool => tool.Name, StringComparer.Ordinal);
        List<ChatMessage> transcript =
        [
            new(ChatRole.System, systemPrompt.Render(new Dictionary<string, string>())),
            new(ChatRole.User, userContext.ToUserMessage()),
        ];
        if (!budget.TryCharge(Count(transcript, toolset, ct)))
        {
            throw FailureReasons.With(
                new DreamSpecialistException($"The {agent} prompt, context and tool declarations do not fit Dream:MaxInputTokens.", reason: null),
                FailureReasons.DreamPromptTooLong);
        }

        var options = AgentCallTags.CreateOptions(agent, userContext.WorkspaceName, systemPrompt);
        options.AdditionalProperties![FallbackPin.PropertyKey] = new FallbackPin();
        if (toolset.Count > 0)
        {
            options.Tools = [.. toolset];
            options.ToolMode = ChatToolMode.Auto;
        }

        var pipeline = _chatClients.ForAgent(agent);
        for (var round = 0; ; round++)
        {
            var response = await pipeline.GetResponseAsync(transcript, options, ct).ConfigureAwait(false);
            var reply = LastAssistantMessage(response);
            var calls = reply.Contents.OfType<FunctionCallContent>().ToList();
            if (calls.Count == 0)
            {
                return FinalAnswer(agent, reply, response.FinishReason);
            }

            if (round == _maxToolRounds)
            {
                throw new DreamSpecialistException(
                    $"The {agent} specialist still called tools after {_maxToolRounds} rounds (Dream:MaxToolRounds).",
                    DreamPartialReason.ToolRoundCap);
            }

            // Its calls are not run: what a filtered reply asks for must not stage a change (as the dialectic, M4).
            if (response.FinishReason == ChatFinishReason.ContentFilter)
            {
                throw CutShort(agent, ChatFinishReason.ContentFilter);
            }

            var toolMessage = await RunRoundAsync(reply, calls, offered, userContext.Reads, budget, ct).ConfigureAwait(false);
            if (toolMessage is null)
            {
                break;
            }

            transcript.Add(reply);
            transcript.Add(toolMessage);
            if (budget.ToolResultCut || budget.Remaining == 0)
            {
                break;
            }
        }

        inputExhausted?.Invoke();
        // No room for another round: the agent answers from what it has read. The declarations it no longer gets were
        // charged with the fixed part, so this call fits.
        var final = options.Clone();
        final.Tools = null;
        final.ToolMode = null;
        var answer = await pipeline.GetResponseAsync(transcript, final, ct).ConfigureAwait(false);
        return FinalAnswer(agent, LastAssistantMessage(answer), answer.FinishReason);
    }

    /// <summary>
    /// The text of <paramref name="reply"/> when it is a final answer: some text, no tool call, and not marked by the
    /// provider as cut short. Anything else ends the run, so a specialist never reports success, and its staged changes
    /// are never committed, without one. A missing <paramref name="finishReason"/> is accepted: not every client reports it.
    /// </summary>
    private static string FinalAnswer(string agent, ChatMessage reply, ChatFinishReason? finishReason)
    {
        if (finishReason is { } cut && (cut == ChatFinishReason.Length || cut == ChatFinishReason.ContentFilter))
        {
            throw CutShort(agent, cut);
        }

        return string.IsNullOrWhiteSpace(reply.Text) || reply.Contents.OfType<FunctionCallContent>().Any()
            ? throw FailureReasons.With(
                new DreamSpecialistException($"The {agent} specialist ended without a final answer.", reason: null), FailureReasons.NoFinalAnswer)
            : reply.Text;
    }

    private static DreamSpecialistException CutShort(string agent, ChatFinishReason reason) => FailureReasons.With(
        new DreamSpecialistException(
            $"{DreamSpecialistException.FinalAnswerIncomplete}: the {agent} specialist's answer stopped with finish reason "
            + $"'{reason.Value}'.",
            reason: null),
        reason == ChatFinishReason.Length ? FailureReasons.CutAtProfileLimit : FailureReasons.ContentFiltered);

    /// <summary>
    /// Answers every call of <paramref name="reply"/> in order, admitting the round whole before any tool runs.
    /// </summary>
    /// <returns>The tool message answering every call, or null when the round does not fit and nothing ran.</returns>
    private async Task<ChatMessage?> RunRoundAsync(
        ChatMessage reply,
        List<FunctionCallContent> calls,
        Dictionary<string, AIFunction> offered,
        EvidenceCollector reads,
        InputBudget budget,
        CancellationToken ct)
    {
        // A call that may run is held at the longest answer it can get without sending a row, so that answer always fits.
        var mayRun = BoundDialecticTool.LongestResultWithoutRows(_tokenCounter, ct);
        var planned = calls.Select((call, index) =>
        {
            // A call that will not run is answered with a fixed error; one that may run is held until it does.
            var tool = call.Exception is null && index < _maxToolCallsPerRound ? offered.GetValueOrDefault(call.Name) : null;
            var held = tool is not null
                ? mayRun
                : index >= _maxToolCallsPerRound
                    ? BoundDialecticTool.OverLimitResult(_maxToolCallsPerRound)
                    : BoundDialecticTool.ErrorResult(call.Exception is not null ? InvalidArguments : UnknownTool);
            return (Call: call, Tool: tool, Held: held);
        }).ToList();
        var reserve = new ChatMessage(ChatRole.Tool, [.. planned.Select(p => new FunctionResultContent(p.Call.CallId, p.Held))]);
        if (!budget.TryCharge(Count([reply, reserve], ct: ct)))
        {
            return null;
        }

        // ModelInputRendering counts a message as the sum of its parts, so the running charges below sum to exactly the
        // round's count: the reply, the tool message's role and call ids, and each result as sent.
        // What this round's calls read is not shown to the model until the round's message reaches it, so it counts for none
        // of them: a deletion cannot rest on a read made in the same reply. The rows of a round
        // that throws are never sent.
        reads.BeginRound();
        try
        {
            var results = new List<AIContent>(planned.Count);
            foreach (var (call, tool, held) in planned)
            {
                var result = held;
                if (tool is not null && budget.ToolResultCut)
                {
                    // No longer than what the call was held at.
                    result = BoundDialecticTool.NotRunResult;
                    budget.Refund(_tokenCounter.Count(held, ct) - _tokenCounter.Count(result, ct));
                }
                else if (tool is not null)
                {
                    budget.Refund(_tokenCounter.Count(held, ct));
                    result = ModelInputRendering.ResultJson(
                        await tool.InvokeAsync(new AIFunctionArguments(call.Arguments), ct).ConfigureAwait(false));
                    // A read tool charged its normal result on its exact text; an error, or any other tool's result, is charged here.
                    var charged = tool is BoundDialecticTool && !IsError(result);
                    if (!charged && !budget.TryCharge(_tokenCounter.Count(result, ct)))
                    {
                        throw FailureReasons.With(
                            new DreamSpecialistException($"The {call.Name} result did not fit Dream:MaxInputTokens after the tool ran.", reason: null),
                            FailureReasons.DreamToolResultTooLong);
                    }
                }

                results.Add(new FunctionResultContent(call.CallId, result));
            }

            reads.CommitRound();
            return new ChatMessage(ChatRole.Tool, results);
        }
        catch
        {
            reads.DiscardRound();
            throw;
        }
    }

    /// <summary>The response's last assistant message, keeping only the content kinds the budget measures.</summary>
    private static ChatMessage LastAssistantMessage(ChatResponse response)
    {
        var last = response.Messages.LastOrDefault(message => message.Role == ChatRole.Assistant);
        return new ChatMessage(ChatRole.Assistant,
            [.. last?.Contents.Where(content => content is TextContent or FunctionCallContent).Select(DialecticService.Writable) ?? []]);
    }

    private static bool IsError(string result) => JsonNode.Parse(result) is JsonObject json && json.ContainsKey("error");

    private int Count(IEnumerable<ChatMessage> messages, IEnumerable<AITool>? tools = null, CancellationToken ct = default) =>
        ModelInputRendering.Count(_tokenCounter, messages, tools, ct);

    private static PromptTemplate Load(string file) =>
        PromptTemplate.LoadEmbedded(typeof(DreamAgentLoop).Assembly, PromptPrefix + file);
}
