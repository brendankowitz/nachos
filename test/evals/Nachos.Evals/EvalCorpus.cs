using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Nachos.Abstractions;
using Nachos.Core.Configuration;
using Nachos.Core.Dialectic;
using Nachos.Core.Dialectic.StructuredOutput;

namespace Nachos.Evals;

/// <summary>
/// One eval corpus: the peers, the sessions and their messages to append, the gold facts for conclusion precision, and
/// the questions to ask. <see cref="Parse"/> is the only way one is made, and it rejects a corpus that breaks any rule.
/// </summary>
internal sealed record EvalCorpus(
    string Id,
    int Version,
    string Description,
    string Authorship,
    IReadOnlyList<string> Peers,
    IReadOnlyList<EvalSession> Sessions,
    IReadOnlyList<EvalFact> Facts,
    IReadOnlyList<EvalQuestion> Questions)
{
    /// <summary>
    /// The questions ordinary scoring asks: every one that scripts no dream. A question whose <c>offline.dream</c> is set is
    /// compared before and after its dream instead (<see cref="DreamComparison"/>), which only an offline run does.
    /// </summary>
    [JsonIgnore]
    public IReadOnlyList<EvalQuestion> OrdinaryQuestions => [.. Questions.Where(question => question.Offline.Dream is null)];

    /// <summary>
    /// Whether every question is a dream comparison, so the corpus has nothing to ask live: a live run neither ingests it nor
    /// accepts it by name (<see cref="ForMode"/>).
    /// </summary>
    [JsonIgnore]
    public bool ComparisonOnly => Questions.Count > 0 && OrdinaryQuestions.Count == 0;

    /// <summary>
    /// The corpora a run of <paramref name="mode"/> takes up: every one offline, and live all but the comparison-only ones,
    /// which have no live question. Pure, so it applies before any host is built or model called.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// A live run is left with nothing to ask because every corpus given is comparison-only: refused here, before any provider
    /// is created, rather than run as an empty live run.
    /// </exception>
    public static IReadOnlyList<EvalCorpus> ForMode(IReadOnlyList<EvalCorpus> corpora, EvalMode mode)
    {
        if (mode != EvalMode.Live)
        {
            return corpora;
        }

        var live = corpora.Where(corpus => !corpus.ComparisonOnly).ToList();
        return live.Count == 0 && corpora.Count > 0
            ? throw new InvalidOperationException(
                "A live run needs at least one corpus with an ordinary question; every selected corpus is offline-only "
                + $"({string.Join(", ", corpora.Select(corpus => corpus.Id))} hold only dream-comparison questions).")
            : live;
    }
    /// <exception cref="InvalidDataException">The JSON is malformed, or the corpus breaks a rule; the message lists every problem.</exception>
    public static EvalCorpus Parse(string json)
    {
        EvalCorpus? corpus;
        try
        {
            corpus = JsonSerializer.Deserialize<EvalCorpus>(json, EvalJson.Options);
        }
        catch (JsonException ex)
        {
            throw new InvalidDataException($"The corpus does not match the corpus format: {ex.Message}", ex);
        }

        if (corpus is null)
        {
            throw new InvalidDataException("The corpus is JSON null.");
        }

        var problems = corpus.Problems();
        return problems.Count == 0
            ? corpus
            : throw new InvalidDataException(
                $"Corpus '{corpus.Id}' is invalid:{Environment.NewLine}- {string.Join($"{Environment.NewLine}- ", problems)}");
    }

    /// <summary>Every <c>*.json</c> corpus in <paramref name="directory"/>, by file name; each file is named for its corpus id.</summary>
    /// <exception cref="InvalidDataException">A corpus is invalid, misnamed, or the directory holds none.</exception>
    /// <exception cref="DirectoryNotFoundException">The directory does not exist.</exception>
    public static IReadOnlyList<EvalCorpus> LoadDirectory(string directory)
    {
        var files = Directory.GetFiles(directory, "*.json").Order(StringComparer.Ordinal).ToList();
        if (files.Count == 0)
        {
            throw new InvalidDataException($"No *.json corpus in '{directory}'.");
        }

        var corpora = new List<EvalCorpus>(files.Count);
        foreach (var file in files)
        {
            var name = Path.GetFileName(file);
            EvalCorpus corpus;
            try
            {
                corpus = Parse(File.ReadAllText(file));
            }
            catch (InvalidDataException ex)
            {
                throw new InvalidDataException($"{name}: {ex.Message}", ex);
            }

            // Naming the file for the id makes ids unique across the directory and lets --corpus select by file.
            if (corpus.Id != Path.GetFileNameWithoutExtension(file))
            {
                throw new InvalidDataException($"{name} holds corpus '{corpus.Id}'; a corpus file is named for its id.");
            }

            corpora.Add(corpus);
        }

        return corpora;
    }

    private List<string> Problems()
    {
        // The deserializer does not check collection elements against nullable annotations, so null elements are found
        // here first, and the rules below may assume none.
        var nulls = NullElements();
        if (nulls.Count > 0)
        {
            return nulls;
        }

        var problems = new List<string>();
        RequireName(problems, "id", Id);
        if (Version < 1)
        {
            problems.Add("version must be at least 1.");
        }

        if (string.IsNullOrWhiteSpace(Description) || string.IsNullOrWhiteSpace(Authorship))
        {
            problems.Add("description and authorship must not be empty.");
        }

        var peers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var peer in Peers)
        {
            RequireName(problems, "peer", peer);
            if (!peers.Add(peer))
            {
                problems.Add($"peer '{peer}' is listed twice.");
            }
        }

        var sessions = new Dictionary<string, EvalSession>(StringComparer.Ordinal);
        foreach (var session in Sessions)
        {
            RequireName(problems, "session", session.Id);
            if (!sessions.TryAdd(session.Id, session))
            {
                problems.Add($"session '{session.Id}' is listed twice.");
            }

            if (session.Messages.Count == 0)
            {
                problems.Add($"session '{session.Id}' has no messages.");
            }

            foreach (var message in session.Messages)
            {
                if (!peers.Contains(message.Peer))
                {
                    problems.Add($"session '{session.Id}' has a message from unknown peer '{message.Peer}'.");
                }

                if (string.IsNullOrWhiteSpace(message.Content))
                {
                    problems.Add($"session '{session.Id}' has an empty message.");
                }
            }
        }

        // Who can observe whom: the runner makes every speaker of a session a member that observes the others.
        var sharesASession = Sessions
            .SelectMany(session => session.Messages.Select(m => m.Peer).SelectMany(a => session.Messages.Select(b => (a, b.Peer))))
            .ToHashSet();
        foreach (var fact in Facts)
        {
            if (!peers.Contains(fact.Observer) || !peers.Contains(fact.Observed))
            {
                problems.Add($"fact '{fact.Text}' names an unknown peer ('{fact.Observer}' about '{fact.Observed}').");
            }
            else if (!sharesASession.Contains((fact.Observer, fact.Observed)))
            {
                problems.Add($"fact '{fact.Text}': '{fact.Observer}' never shares a session with '{fact.Observed}', so it observes nothing of it.");
            }

            if (string.IsNullOrWhiteSpace(fact.Text))
            {
                problems.Add($"a fact of '{fact.Observer}' about '{fact.Observed}' has no text.");
            }
        }

        var questions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var question in Questions)
        {
            if (!questions.Add(question.Id))
            {
                problems.Add($"question '{question.Id}' is listed twice.");
            }

            problems.AddRange(question.Problems(peers, sessions).Select(problem => $"question '{question.Id}': {problem}"));
        }

        return problems;
    }

    private List<string> NullElements()
    {
        var problems = new List<string>();
        RequireElements(problems, "peers", Peers);
        RequireElements(problems, "sessions", Sessions);
        for (var i = 0; i < Sessions.Count; i++)
        {
            if (Sessions[i] is { } session)
            {
                RequireElements(problems, $"sessions[{i}].messages", session.Messages);
            }
        }

        RequireElements(problems, "facts", Facts);
        RequireElements(problems, "questions", Questions);
        for (var i = 0; i < Questions.Count; i++)
        {
            if (Questions[i] is not { } question)
            {
                continue;
            }

            var offline = $"questions[{i}].offline";
            RequireElements(problems, $"{offline}.steps", question.Offline.Steps);
            for (var j = 0; j < question.Offline.Steps.Count; j++)
            {
                if (question.Offline.Steps[j] is { Calls: { } calls })
                {
                    RequireElements(problems, $"{offline}.steps[{j}].calls", calls);
                }
            }

            RequireElements(problems, $"{offline}.expected.tool_calls", question.Offline.Expected.ToolCalls);
            if (question.Offline.Dream is { } dream)
            {
                RequireElements(problems, $"{offline}.dream.premises", dream.Premises);
            }
        }

        return problems;
    }

    private static void RequireElements<T>(List<string> problems, string path, IReadOnlyList<T?> items)
        where T : class
    {
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i] is null)
            {
                problems.Add($"{path}[{i}] is null.");
            }
        }
    }

    /// <summary>Ids are created through the API, which accepts <c>^[a-zA-Z0-9_-]+$</c> up to 512 characters.</summary>
    internal static void RequireName(List<string> problems, string what, string name)
    {
        if (name.Length is 0 or > 512 || !name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'))
        {
            problems.Add($"{what} '{name}' must match ^[a-zA-Z0-9_-]+$ (1 to 512 characters).");
        }
    }
}

internal sealed record EvalSession(string Id, IReadOnlyList<EvalMessage> Messages);

internal sealed record EvalMessage(string Peer, string Content, DateTimeOffset CreatedAt);

/// <summary>
/// A gold explicit conclusion: what <see cref="Observer"/> should come to hold about <see cref="Observed"/>. The gold set
/// follows the Deriver's rules (spec §11.2): one durable fact a peer states about itself in its own message, or details it
/// explicitly agrees to, held by every member of that session, since the runner makes each speaker a member that
/// observes the others. It lists every such fact, so a correctly derived conclusion is never judged unsupported.
/// </summary>
internal sealed record EvalFact(string Observer, string Observed, string Text);

/// <param name="Target">The peer asked about; the observer itself when null.</param>
/// <param name="SessionId">The session the question is restricted to, if any.</param>
/// <param name="Answer">
/// The complete reference answer the live judge grades against, giving everything the question asks for; for an
/// abstention, a note on why it is not in memory. Offline scoring uses <see cref="ExpectedOutcome.AnswerContains"/>
/// instead (structured answers, <paramref name="AnswerValues"/>), which an unstructured reference must contain.
/// </param>
/// <param name="ResponseFormat">The JSON schema of a structured question; null for every other kind.</param>
/// <param name="AnswerValues">
/// A structured question's gold value for every property of <paramref name="ResponseFormat"/>, each checked on its own
/// (<see cref="AnswerScorer.MatchesValues"/>); null for every other kind.
/// </param>
internal sealed record EvalQuestion(
    string Id,
    string Observer,
    string Question,
    string Answer,
    QuestionKind Kind,
    OfflineScript Offline,
    string? Target = null,
    string? SessionId = null,
    JsonObject? ResponseFormat = null,
    JsonObject? AnswerValues = null)
{
    public string Observed => Target ?? Observer;

    /// <summary>
    /// The content the scripted run must return: null for an abstention, the validated (normalized) JSON of the last
    /// answer for a structured question, else the last answer. Defined for a question <see cref="EvalCorpus.Parse"/> accepted.
    /// </summary>
    public string? ScriptedContent()
    {
        if (Kind == QuestionKind.Abstention)
        {
            return null;
        }

        var last = Offline.Steps[^1].Answer!;
        return ResponseFormat is null
            ? last
            : ((StructuredOutputResult.Valid)ResponseFormatSchema.Parse(ResponseFormat).Validate(last)).Content;
    }

    internal IEnumerable<string> Problems(HashSet<string> peers, Dictionary<string, EvalSession> sessions)
    {
        var problems = new List<string>();
        EvalCorpus.RequireName(problems, "id", Id);
        if (!peers.Contains(Observer))
        {
            problems.Add($"observer '{Observer}' is not a peer.");
        }

        if (Target is not null && !peers.Contains(Target))
        {
            problems.Add($"target '{Target}' is not a peer.");
        }

        if (SessionId is not null)
        {
            if (!sessions.TryGetValue(SessionId, out var session))
            {
                problems.Add($"session_id '{SessionId}' is not a session.");
            }
            else if (!session.Messages.Any(message => message.Peer == Observer))
            {
                problems.Add($"observer '{Observer}' never speaks in session '{SessionId}', so it is not a member.");
            }
        }

        if (string.IsNullOrWhiteSpace(Question) || string.IsNullOrWhiteSpace(Answer))
        {
            problems.Add("question and answer must not be empty.");
        }

        var schemaProblems = new List<string>();
        var schema = SchemaProblems(schemaProblems);
        problems.AddRange(schemaProblems);
        var scriptProblems = Offline.Problems(Kind, schema, SessionId is not null).ToList();
        problems.AddRange(scriptProblems);
        if (Offline.Dream is { } dream)
        {
            problems.AddRange(dream.Problems(this, sessions));
        }

        // The outcome is defined only for a script the loop would play and a gold answer it can be scored against.
        if (scriptProblems.Count == 0 && schemaProblems.Count == 0)
        {
            problems.AddRange(OutcomeProblems());
        }

        return problems;
    }

    private ResponseFormatSchema? SchemaProblems(List<string> problems)
    {
        var structured = Kind == QuestionKind.Structured;
        if (structured != (ResponseFormat is not null))
        {
            problems.Add("a structured question, and only a structured one, has a response_format.");
        }

        if (structured != (AnswerValues is not null))
        {
            problems.Add("a structured question, and only a structured one, has answer_values.");
        }

        if (ResponseFormat is null)
        {
            return null;
        }

        ResponseFormatSchema schema;
        try
        {
            schema = ResponseFormatSchema.Parse(ResponseFormat);
        }
        catch (RequestValidationException ex)
        {
            problems.Add($"response_format is outside the supported schema subset: {string.Join("; ", ex.Errors.Select(error => error.Msg))}");
            return null;
        }

        var hasProperties = schema.ModelSchema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object;

        if (AnswerValues is not null)
        {
            // Every value the question asks for is gold, so an answer wrong in any one of them is scored wrong. The values asked
            // for are read from the resolved schema, where a root $ref is already inlined.
            if (AnswerValues.Count == 0)
            {
                problems.Add("answer_values names no gold value, so any JSON object would be scored correct.");
            }

            // Properties declared inside a root anyOf/oneOf branch would escape the coverage check below, so the gold values
            // would not be known to cover them; nested values may still use a union, e.g. for nullability.
            foreach (var union in new[] { "anyOf", "oneOf" })
            {
                if (schema.ModelSchema.TryGetProperty(union, out _))
                {
                    problems.Add($"response_format.{union}: the root object must declare its properties directly, not in {union} branches, so every one is covered by answer_values.");
                }
            }

            if (hasProperties)
            {
                foreach (var property in properties.EnumerateObject())
                {
                    if (!AnswerValues.ContainsKey(property.Name))
                    {
                        problems.Add($"answer_values has no value for '{property.Name}'.");
                    }
                }

                foreach (var answerValue in AnswerValues)
                {
                    if (!properties.TryGetProperty(answerValue.Key, out _))
                    {
                        problems.Add($"answer_values names undeclared root property '{answerValue.Key}'.");
                    }
                }
            }

            if (schema.Validate(AnswerValues.ToJsonString()) is not StructuredOutputResult.Valid)
            {
                problems.Add("answer_values does not match response_format.");
            }
        }

        if (structured && (!hasProperties || !properties.EnumerateObject().Any()))
        {
            problems.Add("response_format.properties: the root object must declare at least one property.");
        }

        return schema;
    }

    private IEnumerable<string> OutcomeProblems()
    {
        var expected = Offline.Expected;
        if (expected.Content.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null))
        {
            yield return "expected.content may only be null.";
        }

        if (expected.ContentNull != (Kind == QuestionKind.Abstention))
        {
            yield return "an abstention, and only an abstention, expects content: null.";
        }

        if (!expected.ToolCalls.SequenceEqual(Offline.ToolCalls.Select(call => call.Tool), StringComparer.Ordinal))
        {
            yield return $"expected.tool_calls [{string.Join(", ", expected.ToolCalls)}] are not the scripted calls.";
        }

        if (Kind == QuestionKind.Abstention)
        {
            if (expected.AnswerContains is not null)
            {
                yield return "an abstention expects no answer_contains.";
            }

            yield break;
        }

        if (string.IsNullOrWhiteSpace(expected.AnswerContains))
        {
            yield return "a question other than an abstention expects a non-blank answer_contains.";
            yield break;
        }

        var content = ScriptedContent()!;
        if (Kind == QuestionKind.Structured && !AnswerScorer.MatchesValues(AnswerValues!, content))
        {
            yield return "the scripted answer does not match answer_values.";
        }

        if (!AnswerScorer.Contains(content, expected.AnswerContains))
        {
            yield return $"the scripted answer does not contain answer_contains '{expected.AnswerContains}'.";
        }

        // So the offline check never passes on something the reference does not say. A structured reference is prose,
        // and its answer_contains a piece of the JSON answer.
        if (Kind != QuestionKind.Structured && !AnswerScorer.Contains(Answer, expected.AnswerContains))
        {
            yield return $"the reference answer does not contain answer_contains '{expected.AnswerContains}'.";
        }
    }
}

internal enum QuestionKind
{
    Fact,
    Temporal,
    CrossSession,
    CrossPeer,
    Structured,
    Abstention,
}

/// <summary>
/// What the model does for one question when the offline scripted run plays it through the real dialectic loop at
/// <see cref="Level"/>: each step is one model call, declared by its role, so the expected token use per prompt is known
/// without reading any telemetry. A loop step either asks for tools or answers early (ending the loop); a synthesis step
/// and its retry answer with no tools.
/// </summary>
/// <param name="Dream">
/// The omni dream that runs before the question in the dream comparison's with-dream arm (<see cref="DreamComparison"/>);
/// absent for a question every other run plays as it is.
/// </param>
internal sealed record OfflineScript(IReadOnlyList<ScriptStep> Steps, ExpectedOutcome Expected, DreamScript? Dream = null)
{
    /// <summary>The reasoning level every script is written for: its round cap and the tools it offers decide the roles.</summary>
    public const string Level = "low";

    /// <summary>Every scripted tool call, in call order.</summary>
    public IReadOnlyList<ScriptedToolCall> ToolCalls => [.. Steps.SelectMany(step => step.Calls ?? [])];

    public int CallsIn(StepRole role) => Steps.Count(step => step.Role == role);

    public bool PlaysRetry => CallsIn(StepRole.Retry) > 0;

    /// <summary>
    /// Whether the dialectic loop at <see cref="Level"/> makes exactly these calls in these roles: the loop either answers
    /// early or uses every round, an unstructured question is synthesized only when the loop did not answer, a structured
    /// one always is (and retried only after an invalid answer), and an abstention ends without one.
    /// </summary>
    /// <param name="schema">The parsed response format of a structured question; null when it has none or it did not parse.</param>
    /// <param name="sessionScoped">Whether the question has a <c>session_id</c>, which narrows the tools the loop offers.</param>
    internal IEnumerable<string> Problems(QuestionKind kind, ResponseFormatSchema? schema, bool sessionScoped)
    {
        if (Steps.Count == 0)
        {
            yield return "the offline script has no steps.";
            yield break;
        }

        var shapeIsValid = true;
        for (var i = 0; i < Steps.Count; i++)
        {
            var step = Steps[i];
            var hasCalls = step.Calls is { Count: > 0 };
            var valid = step.Role == StepRole.Loop
                ? hasCalls != (step.Answer is not null) && step.Calls is null or { Count: > 0 }
                : step.Calls is null && step.Answer is not null;
            if (!valid)
            {
                shapeIsValid = false;
                yield return $"step {i + 1} ({EvalJson.Name(step.Role)}) must have "
                    + (step.Role == StepRole.Loop ? "either calls or an answer." : "an answer and no calls.");
            }

            foreach (var call in step.Calls ?? [])
            {
                foreach (var problem in DialecticToolContracts.Problems(call.Tool, call.Arguments, sessionScoped))
                {
                    yield return $"step {i + 1} calls {call.Tool}: {problem}";
                }
            }
        }

        if (!shapeIsValid)
        {
            yield break;
        }

        var loop = Steps.TakeWhile(step => step.Role == StepRole.Loop).ToList();
        var afterLoop = Steps.Skip(loop.Count).Select(step => step.Role).ToList();
        var rounds = LevelOptions.MaxToolIterations;
        var answeredEarly = loop.Count > 0 && loop[^1].Answer is not null;
        var loopProblem = loop switch
        {
            [] => "the script starts with a loop step: the loop always calls the model first.",
            _ when loop.SkipLast(1).Any(step => step.Answer is not null) => "a loop step follows the early answer, which ends the loop.",
            _ when loop.Count > rounds => $"{loop.Count} loop steps exceed the {rounds} rounds of level '{Level}'.",
            _ when !answeredEarly && loop.Count < rounds =>
                $"the loop neither answers early nor uses all {rounds} rounds of level '{Level}', so the model would be asked again.",
            _ => null,
        };
        if (loopProblem is not null)
        {
            yield return loopProblem;
            yield break;
        }

        StepRole[] expected = kind switch
        {
            QuestionKind.Structured when afterLoop is [StepRole.Synthesis, StepRole.Retry] => [StepRole.Synthesis, StepRole.Retry],
            QuestionKind.Structured => [StepRole.Synthesis],
            QuestionKind.Abstention => [],
            _ => answeredEarly ? [] : [StepRole.Synthesis],
        };
        if (!afterLoop.SequenceEqual(expected))
        {
            yield return $"after the loop a {EvalJson.Name(kind)} question's script has [{string.Join(", ", expected.Select(EvalJson.Name))}], "
                + $"not [{string.Join(", ", afterLoop.Select(EvalJson.Name))}].";
            yield break;
        }

        if (kind != QuestionKind.Structured || schema is null)
        {
            yield break;
        }

        // The synthesis is retried only when its answer is invalid, and the retry is the last chance to be valid.
        var answers = Steps.Skip(loop.Count).Select(step => schema.Validate(step.Answer!)).ToList();
        if (answers[^1] is not StructuredOutputResult.Valid)
        {
            yield return "the last structured answer does not match response_format.";
        }

        if (answers.Count == 2 && answers[0] is StructuredOutputResult.Valid)
        {
            yield return "the synthesis answer matches response_format, so the scripted retry would never be asked for.";
        }
    }

    private static DialecticLevelOptions LevelOptions => new DialecticLevels().For(ReasoningLevels.Parse(Level)!.Value);
}

internal enum StepRole
{
    Loop,
    Synthesis,
    Retry,
}

/// <summary>
/// What the scripted omni dream concludes: one inductive <see cref="Pattern"/> about the question's observed peer, citing the
/// explicit conclusions the Deriver made from the <see cref="Premises"/>, each the text of one message (the offline Deriver
/// keeps a message's text as its conclusion). The pattern is stated in no single message.
/// </summary>
internal sealed record DreamScript(string Pattern, IReadOnlyList<string> Premises)
{
    internal IEnumerable<string> Problems(EvalQuestion question, Dictionary<string, EvalSession> sessions)
    {
        if (question.Kind != QuestionKind.CrossSession)
        {
            yield return "a dream belongs to a cross-session question.";
        }

        if (string.IsNullOrWhiteSpace(Pattern))
        {
            yield return "the dream's pattern must not be empty.";
        }

        if (Premises.Distinct(StringComparer.Ordinal).Count() < 2)
        {
            yield return "the dream must cite at least two different premises.";
        }

        // The observer holds what the observed peer says in every session both speak in.
        var visible = sessions.Values
            .Where(session => session.Messages.Any(m => m.Peer == question.Observer))
            .Select(session => (session.Id, Texts: session.Messages.Where(m => m.Peer == question.Observed).Select(m => m.Content).ToHashSet()))
            .ToList();
        var premiseSessions = new HashSet<string>(StringComparer.Ordinal);
        foreach (var premise in Premises)
        {
            var found = visible.Where(v => v.Texts.Contains(premise)).ToList();
            if (found.Count == 0)
            {
                yield return $"premise '{premise}' is not a message of '{question.Observed}' that '{question.Observer}' holds.";
            }

            premiseSessions.UnionWith(found.Select(v => v.Id));
        }

        if (premiseSessions.Count < 2)
        {
            yield return "the dream's premises must come from at least two sessions.";
        }
    }
}

/// <summary>One model call: tool calls (a loop round) or an answer.</summary>
internal sealed record ScriptStep(StepRole Role, IReadOnlyList<ScriptedToolCall>? Calls = null, string? Answer = null);

internal sealed record ScriptedToolCall(string Tool, JsonObject Arguments);

/// <param name="ToolCalls">The tool names the evidence must list, in call order; required, and empty when no tool runs.</param>
/// <param name="AnswerContains">Text the answer must contain: required and non-blank, except for an abstention, which has none.</param>
/// <param name="Content">Present and <c>null</c> for an abstention, whose answer is <c>content: null</c>; absent otherwise.</param>
internal sealed record ExpectedOutcome(IReadOnlyList<string> ToolCalls, string? AnswerContains = null, JsonElement Content = default)
{
    public bool ContentNull => Content.ValueKind == JsonValueKind.Null;
}
