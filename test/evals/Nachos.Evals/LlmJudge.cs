using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.AI;
using Nachos.Core.Llm;

namespace Nachos.Evals;

/// <summary>
/// The live run's judge (D17): grades each answer <c>correct</c>, <c>incorrect</c> or <c>abstained</c> against the corpus's
/// gold answer, and each derived explicit conclusion supported or not by the corpus facts. Each grade is one model call
/// with the <c>eval-judge</c> prompt and a JSON schema, and its answer is parsed strictly. Offline runs never use it.
/// </summary>
internal sealed class LlmJudge
{
    public const string AgentName = "eval-judge";

    private const string PromptResource = "Nachos.Evals.Prompts.eval-judge.v1.md";

    private static readonly PromptTemplate Prompt = PromptTemplate.LoadEmbedded(typeof(LlmJudge).Assembly, PromptResource);
    private static readonly string SystemPrompt = Prompt.Render(new Dictionary<string, string>());
    private static readonly JsonElement VerdictSchema = Schema("""{"type":"string","enum":["correct","incorrect","abstained"]}""", "verdict");
    private static readonly JsonElement SupportedSchema = Schema("""{"type":"boolean"}""", "supported");

    private readonly IChatClient _client;

    /// <param name="client">The run's chat pipeline for <see cref="AgentName"/>, so the judge's calls are counted as its own prompt.</param>
    public LlmJudge(IChatClient client)
    {
        _client = client;
    }

    /// <summary>
    /// The verdict on <paramref name="content"/>, a non-null answer to <paramref name="question"/>. For an abstention
    /// question, declining is the right answer, so only an answer the judge finds <c>incorrect</c> is wrong.
    /// </summary>
    /// <exception cref="InvalidDataException">The judge's reply is not exactly <c>{"verdict": ...}</c> with a known verdict.</exception>
    public async Task<AnswerVerdict> GradeAnswerAsync(string workspace, EvalQuestion question, string content, CancellationToken ct)
    {
        var document = new JsonObject
        {
            ["task"] = "grade_answer",
            ["question"] = question.Question,
            ["gold_answer"] = question.Answer,
            ["gold_values"] = question.AnswerValues?.DeepClone(),
            ["answer"] = content,
        };
        var (text, value) = await AskAsync(workspace, document, VerdictSchema, "verdict", ct).ConfigureAwait(false);
        var verdict = value.GetValueKind() == JsonValueKind.String
            ? value.GetValue<string>() switch
            {
                "correct" => AnswerVerdict.Correct,
                "incorrect" => AnswerVerdict.Incorrect,
                "abstained" => AnswerVerdict.Abstained,
                _ => throw NotTheExpectedReply(text, "verdict"),
            }
            : throw NotTheExpectedReply(text, "verdict");
        return question.Kind != QuestionKind.Abstention ? verdict
            : verdict == AnswerVerdict.Incorrect ? AnswerVerdict.Incorrect : AnswerVerdict.Correct;
    }

    /// <summary>
    /// Whether <paramref name="facts"/>, the gold facts of <paramref name="observer"/> about <paramref name="observed"/>,
    /// support <paramref name="conclusion"/>. A pair with no gold fact supports nothing, and the model is not asked.
    /// </summary>
    /// <exception cref="InvalidDataException">The judge's reply is not exactly <c>{"supported": true|false}</c>.</exception>
    public async Task<bool> IsSupportedAsync(string workspace, string observer, string observed, string conclusion,
        IReadOnlyList<EvalFact> facts, CancellationToken ct)
    {
        if (facts.Count == 0)
        {
            return false;
        }

        var document = new JsonObject
        {
            ["task"] = "check_conclusion",
            ["observer"] = observer,
            ["observed"] = observed,
            ["conclusion"] = conclusion,
            ["facts"] = new JsonArray([.. facts.Select(fact => JsonValue.Create(fact.Text))]),
        };
        var (text, value) = await AskAsync(workspace, document, SupportedSchema, "supported", ct).ConfigureAwait(false);
        return value.GetValueKind() switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => throw NotTheExpectedReply(text, "supported"),
        };
    }

    private async Task<(string Text, JsonNode Value)> AskAsync(
        string workspace, JsonObject document, JsonElement schema, string property, CancellationToken ct)
    {
        var options = AgentCallTags.CreateOptions(AgentName, workspace, Prompt);
        options.ResponseFormat = ChatResponseFormat.ForJsonSchema(schema, property);
        var response = await _client.GetResponseAsync(
            [new ChatMessage(ChatRole.System, SystemPrompt), new ChatMessage(ChatRole.User, document.ToJsonString())], options, ct)
            .ConfigureAwait(false);
        var text = response.Text;
        JsonNode? reply;
        try
        {
            reply = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { AllowDuplicateProperties = false });
        }
        catch (JsonException ex)
        {
            throw NotTheExpectedReply(text, property, ex);
        }

        return reply is JsonObject { Count: 1 } answer && answer[property] is { } value
            ? (text, value)
            : throw NotTheExpectedReply(text, property);
    }

    private static InvalidDataException NotTheExpectedReply(string text, string property, Exception? inner = null) =>
        new($"The judge's reply is not the JSON object {{\"{property}\": ...}} its schema asks for: {text}", inner);

    private static JsonElement Schema(string propertySchema, string property)
    {
        using var schema = JsonDocument.Parse(
            $$"""{"type":"object","properties":{"{{property}}":{{propertySchema}}},"required":["{{property}}"],"additionalProperties":false}""");
        return schema.RootElement.Clone();
    }
}
