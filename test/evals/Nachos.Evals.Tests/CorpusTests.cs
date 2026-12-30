using System.Text.Json;
using System.Text.Json.Nodes;
using Nachos.Core.Dialectic.Tools;
using Shouldly;

namespace Nachos.Evals.Tests;

public sealed class CorpusTests
{
    internal static string CorporaDirectory => Path.Combine(AppContext.BaseDirectory, "corpora");

    [Fact]
    public void Corpora_AreValid()
    {
        var corpora = EvalCorpus.LoadDirectory(CorporaDirectory);

        corpora.Select(c => c.Id).ShouldBe(["cross-session-dreaming", "household-preferences", "team-project", "travel-timeline"]);
        foreach (var corpus in corpora)
        {
            var peers = corpus.Peers.ToHashSet(StringComparer.Ordinal);
            var sessions = corpus.Sessions.ToDictionary(s => s.Id, StringComparer.Ordinal);
            peers.Count.ShouldBe(corpus.Peers.Count, $"{corpus.Id}: duplicate peer");
            sessions.Count.ShouldBe(corpus.Sessions.Count, $"{corpus.Id}: duplicate session id");
            corpus.Questions.Select(q => q.Id).Distinct(StringComparer.Ordinal).Count()
                .ShouldBe(corpus.Questions.Count, $"{corpus.Id}: duplicate question id");
            corpus.Sessions.SelectMany(s => s.Messages).ShouldAllBe(m => peers.Contains(m.Peer));
            corpus.Facts.ShouldAllBe(f => peers.Contains(f.Observer) && peers.Contains(f.Observed));
            corpus.Facts.ShouldNotBeEmpty();

            foreach (var question in corpus.Questions)
            {
                var where = $"{corpus.Id}/{question.Id}";
                peers.ShouldContain(question.Observer, where);
                peers.ShouldContain(question.Observed, where);
                if (question.SessionId is { } session)
                {
                    sessions.ShouldContainKey(session, where);
                    sessions[session].Messages.ShouldContain(m => m.Peer == question.Observer, where);
                }

                question.Offline.ShouldNotBeNull(where);
                question.Offline.Steps.ShouldNotBeEmpty(where);
                question.Offline.ToolCalls.ShouldAllBe(call => DialecticToolContracts.Problems(call.Tool, call.Arguments, question.SessionId != null).Count == 0, where);
                (question.ResponseFormat is not null).ShouldBe(question.Kind == QuestionKind.Structured, where);
                (question.AnswerValues is not null).ShouldBe(question.Kind == QuestionKind.Structured, where);
                if (question.ResponseFormat?["properties"] is JsonObject requested)
                {
                    question.AnswerValues!.Select(p => p.Key).Order(StringComparer.Ordinal)
                        .ShouldBe(requested.Select(p => p.Key).Order(StringComparer.Ordinal), where);
                }

                // The scripted answer is the one the scripted run returns, so it must score as the question expects.
                var content = question.ScriptedContent();
                AnswerScorer.Score(question, content).ShouldBe(AnswerVerdict.Correct, where);
                question.Offline.Expected.ContentNull.ShouldBe(question.Kind == QuestionKind.Abstention, where);
                question.Offline.Expected.ToolCalls.ShouldBe([.. question.Offline.ToolCalls.Select(call => call.Tool)], where);
                if (question.Kind != QuestionKind.Abstention)
                {
                    question.Offline.Expected.AnswerContains.ShouldNotBeNullOrWhiteSpace(where);
                }
            }
        }

        corpora.SelectMany(c => c.Questions).Select(q => q.Kind).Distinct().Order()
            .ShouldBe(Enum.GetValues<QuestionKind>());
        corpora.SelectMany(c => c.Questions)
            .ShouldContain(q => q.Kind == QuestionKind.Structured && q.Offline.PlaysRetry);
    }

    [Fact]
    public void Corpora_GoldFactsCoverEveryObserverOfEverySpeaker()
    {
        foreach (var corpus in EvalCorpus.LoadDirectory(CorporaDirectory))
        {
            // The runner makes every speaker of a session a member that observes the others, so each member of a session
            // where a peer states something about itself should hold a conclusion about that peer.
            var observed = corpus.Sessions
                .SelectMany(session => session.Messages.Select(m => m.Peer).Distinct()
                    .SelectMany(observer => session.Messages.Select(m => (Observer: observer, Observed: m.Peer))))
                .Distinct()
                .Order();
            var gold = corpus.Facts.Select(f => (f.Observer, f.Observed)).Distinct().Order();

            gold.ShouldBe(observed, corpus.Id);
        }

        var teamProject = EvalCorpus.LoadDirectory(CorporaDirectory).Single(c => c.Id == "team-project");
        foreach (var observer in new[] { "lena", "bram" })
        {
            teamProject.Facts.ShouldContain(
                f => f.Observer == observer && f.Observed == "lena" && f.Text.Contains("written feedback", StringComparison.Ordinal), observer);
        }
    }

    [Fact]
    public void Corpora_HaveAuthorshipNote()
    {
        foreach (var path in Directory.GetFiles(CorporaDirectory, "*.json"))
        {
            var authorship = JsonNode.Parse(File.ReadAllText(path))!["authorship"]!.GetValue<string>();

            authorship.ShouldContain("Nachos's eval harness", Case.Sensitive, path);
            authorship.ShouldContain("Synthetic", Case.Insensitive, path);
            authorship.ShouldContain("no text is taken from any third-party", Case.Insensitive, path);
        }
    }

    [Theory]
    [MemberData(nameof(BrokenCorpora))]
    public void Parse_RejectsBrokenCorpus(string because, Action<JsonObject> breakIt, string expected)
    {
        var corpus = JsonNode.Parse(File.ReadAllText(Path.Combine(CorporaDirectory, "household-preferences.json")))!.AsObject();
        breakIt(corpus);

        var error = Should.Throw<InvalidDataException>(() => EvalCorpus.Parse(corpus.ToJsonString()), because);

        error.Message.ShouldContain(expected, Case.Insensitive, because);
    }

    [Fact]
    public void Parse_AcceptsADreamOfTwoPremisesFromTwoSessionsTheObserverSpeaksIn()
    {
        // The control for the dream cases of BrokenCorpora: each of them differs from this one in one respect.
        var corpus = JsonNode.Parse(File.ReadAllText(Path.Combine(CorporaDirectory, "household-preferences.json")))!.AsObject();
        Dream(corpus, "hp-basil-watering", Pattern, OatMilk, Thermostat);

        var parsed = EvalCorpus.Parse(corpus.ToJsonString());

        parsed.Questions.Single(q => q.Id == "hp-basil-watering").Offline.Dream.ShouldNotBeNull().Premises.ShouldBe([OatMilk, Thermostat]);
    }

    [Fact]
    public void Parse_RejectsAStructuredAnswerWrongInAnyOneValue()
    {
        var checkedValues = 0;
        foreach (var path in Directory.GetFiles(CorporaDirectory, "*.json"))
        {
            var original = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
            foreach (var question in original["questions"]!.AsArray().Where(q => q!["kind"]!.GetValue<string>() == "structured"))
            {
                var id = question!["id"]!.GetValue<string>();
                foreach (var (name, value) in question["answer_values"]!.AsObject())
                {
                    // Schema-valid but factually wrong: one value changed, every other value still right.
                    var corpus = original.DeepClone().AsObject();
                    var steps = Steps(corpus, id);
                    var answer = JsonNode.Parse(steps[^1]!["answer"]!.GetValue<string>())!.AsObject();
                    answer[name] = value!.GetValueKind() == JsonValueKind.String
                        ? WrongEnumValue(Question(corpus, id), name, value.GetValue<string>())
                        : JsonValue.Create(!value.GetValue<bool>());
                    steps[^1]!["answer"] = answer.ToJsonString();

                    Should.Throw<InvalidDataException>(() => EvalCorpus.Parse(corpus.ToJsonString()), $"{id}.{name}")
                        .Message.ShouldContain("does not match answer_values", Case.Sensitive, $"{id}.{name}");
                    checkedValues++;
                }
            }
        }

        checkedValues.ShouldBe(6);
    }

    private static JsonNode WrongEnumValue(JsonObject question, string property, string right) =>
        question["response_format"]!["properties"]![property]!["enum"] is JsonArray allowed
            ? allowed.First(v => v!.GetValue<string>() != right)!.DeepClone()
            : JsonValue.Create("Someone else")!;

    [Fact]
    public void LoadDirectory_RejectsAFileNotNamedForItsCorpus()
    {
        var directory = Directory.CreateTempSubdirectory("nachos-evals-").FullName;
        try
        {
            File.Copy(Path.Combine(CorporaDirectory, "team-project.json"), Path.Combine(directory, "renamed.json"));

            Should.Throw<InvalidDataException>(() => EvalCorpus.LoadDirectory(directory)).Message.ShouldContain("renamed.json");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    public static TheoryData<string, Action<JsonObject>, string> BrokenCorpora() => new()
    {
        { "duplicate question id", c => Question(c, "hp-allergy")["id"] = "hp-milk", "hp-milk" },
        { "duplicate session id", c => Sessions(c)[1]!["id"] = "kitchen-planning", "kitchen-planning" },
        { "duplicate peer", c => c["peers"]!.AsArray().Add("mara"), "mara" },
        { "peer id the API rejects", c => c["peers"]!.AsArray().Add("no spaces"), "no spaces" },
        { "message from an unknown peer", c => Sessions(c)[0]!["messages"]![0]!["peer"] = "zed", "zed" },
        { "fact naming an unknown peer", c => c["facts"]![0]!["observed"] = "zed", "zed" },
        { "fact between peers who never share a session", c => { c["facts"]![0]!["observer"] = "tomas"; c["facts"]![0]!["observed"] = "juno"; }, "'tomas' never shares a session with 'juno'" },
        { "fact without text", c => c["facts"]![0]!["text"] = " ", "a fact of 'mara' about 'mara' has no text" },
        { "unknown observer", c => Question(c, "hp-milk")["observer"] = "zed", "zed" },
        { "unknown target", c => Question(c, "hp-allergy")["target"] = "zed", "zed" },
        { "unknown session", c => Question(c, "hp-cooking-oil")["session_id"] = "attic", "attic" },
        { "observer not in the session", c => Question(c, "hp-cooking-oil")["observer"] = "juno", "never speaks in session 'kitchen-planning'" },
        { "no offline script", c => Question(c, "hp-milk").Remove("offline"), "offline" },
        { "unknown property", c => c["notes"] = "extra", "notes" },
        { "unknown tool", c => FirstCall(c, "hp-milk")["tool"] = "read_minds", "read_minds" },
        { "no steps", c => Script(c, "hp-milk")["steps"] = new JsonArray(), "has no steps" },
        { "script not starting in the loop", c => Script(c, "hp-milk")["steps"] = new JsonArray(Answer("synthesis", "oat milk")), "loop always calls the model first" },
        { "loop step with calls and an answer", c => Steps(c, "hp-milk")[0]!["answer"] = "both", "either calls or an answer" },
        { "loop step after the early answer", c => Steps(c, "hp-milk").Add(LoopCall("search_messages")), "follows the early answer" },
        { "too many rounds for the level", c => InsertRounds(c, "hp-milk", 5), "exceed the 5 rounds" },
        { "tool rounds that never answer", c => Steps(c, "hp-milk").RemoveAt(1), "neither answers early" },
        { "synthesis after an unstructured early answer", c => Steps(c, "hp-milk").Add(Answer("synthesis", "x oat milk")), "has [], not [synthesis]" },
        { "retry on an unstructured question", c => Steps(c, "hp-milk").Add(Answer("retry", "oat milk")), "has [], not [retry]" },
        { "retry of a valid structured answer", c => Steps(c, "hp-food-constraints")[2]!["answer"] = """{"allergy":"peanuts","likes_spicy":true}""", "would never be asked for" },
        { "structured answer still invalid after the retry", c => Steps(c, "hp-food-constraints")[3]!["answer"] = "{}", "last structured answer does not match" },
        { "structured question without a synthesis", c => { Steps(c, "hp-food-constraints").RemoveAt(3); Steps(c, "hp-food-constraints").RemoveAt(2); }, "has [synthesis], not []" },
        { "structured question without a schema", c => Question(c, "hp-food-constraints").Remove("response_format"), "only a structured one, has a response_format" },
        { "schema on another kind", c => Question(c, "hp-milk")["response_format"] = new JsonObject { ["type"] = "object" }, "only a structured one, has a response_format" },
        { "schema outside the subset", c => Question(c, "hp-food-constraints")["response_format"] = new JsonObject { ["type"] = "object", ["oneOf"] = new JsonArray() }, "outside the supported schema subset" },
        { "scripted answer without the offline containment", c => Steps(c, "hp-milk")[1]!["answer"] = "Mara drinks tea.", "scripted answer does not contain answer_contains 'oat milk'" },
        { "reference answer without the offline containment", c => Question(c, "hp-allergy")["answer"] = "Tomas has a nut allergy.", "the reference answer does not contain answer_contains 'peanuts'" },
        { "scripted answer without answer_contains", c => Expected(c, "hp-allergy")["answer_contains"] = "shellfish", "hp-allergy" },
        { "expected tool calls differ from the script", c => Expected(c, "hp-milk")["tool_calls"] = new JsonArray("search_messages"), "are not the scripted calls" },
        { "abstention without content null", c => Expected(c, "hp-never-met").Remove("content"), "only an abstention, expects content: null" },
        { "content null on another kind", c => Expected(c, "hp-milk")["content"] = null, "only an abstention, expects content: null" },
        { "content other than null", c => Expected(c, "hp-never-met")["content"] = "nothing", "may only be null" },
        { "abstention with answer_contains", c => Expected(c, "hp-never-met")["answer_contains"] = "Juno", "expects no answer_contains" },
        { "no expected tool calls", c => Expected(c, "hp-milk").Remove("tool_calls"), "tool_calls" },
        { "expected tool calls null", c => Expected(c, "hp-milk")["tool_calls"] = null, "tool_calls" },
        { "abstention without expected tool calls", c => Expected(c, "hp-never-met").Remove("tool_calls"), "tool_calls" },
        { "no answer_contains", c => Expected(c, "hp-milk").Remove("answer_contains"), "expects a non-blank answer_contains" },
        { "blank answer_contains", c => Expected(c, "hp-allergy")["answer_contains"] = " \t", "expects a non-blank answer_contains" },
        { "structured question without answer_contains", c => Expected(c, "hp-food-constraints").Remove("answer_contains"), "expects a non-blank answer_contains" },
        { "null peer", c => c["peers"]!.AsArray().Add(null), "peers[3] is null" },
        { "null session", c => Sessions(c).Insert(1, null), "sessions[1] is null" },
        { "null message", c => Sessions(c)[2]!["messages"]!.AsArray().Add(null), "sessions[2].messages[4] is null" },
        { "null fact", c => c["facts"]!.AsArray().Insert(0, null), "facts[0] is null" },
        { "null question", c => c["questions"]!.AsArray().Add(null), "questions[7] is null" },
        { "null step", c => Steps(c, "hp-milk").Insert(0, null), "questions[0].offline.steps[0] is null" },
        { "null call", c => Steps(c, "hp-allergy")[0]!["calls"]!.AsArray().Add(null), "questions[2].offline.steps[0].calls[1] is null" },
        { "null expected tool call", c => Expected(c, "hp-never-met")["tool_calls"]!.AsArray().Add(null), "questions[6].offline.expected.tool_calls[1] is null" },
        { "dream on a question that is not cross-session", c => Dream(c, "hp-milk", "Mara likes oat milk and warmth.", OatMilk, Thermostat), "a dream belongs to a cross-session question" },
        { "dream with an empty pattern", c => Dream(c, "hp-basil-watering", " ", OatMilk, Thermostat), "the dream's pattern must not be empty" },
        { "dream with fewer than two distinct premises", c => Dream(c, "hp-basil-watering", Pattern, OatMilk, OatMilk), "the dream must cite at least two different premises" },
        { "dream premise the observer does not hold", c => Dream(c, "hp-basil-watering", Pattern, OatMilk, "Mara never said this."), "premise 'Mara never said this.' is not a message of 'mara' that 'mara' holds" },
        { "dream premise from a peer other than the observed one", c => Dream(c, "hp-basil-watering", Pattern, OatMilk, "Sure. Please keep anything with peanuts out of the basket, I'm allergic to peanuts."), "is not a message of 'mara' that 'mara' holds" },
        { "dream premises from one session", c => Dream(c, "hp-basil-watering", Pattern, OatMilk, "Noted. I'll cook with olive oil instead of butter this week, I prefer it."), "the dream's premises must come from at least two sessions" },
        { "dream with a null premise", c => Dream(c, "hp-basil-watering", Pattern, OatMilk, null), "questions[4].offline.dream.premises[1] is null" },
        { "unknown argument", c => Arguments(c, "hp-milk")["limit"] = 5, "step 1 calls search_conclusions: unknown argument 'limit'" },
        { "missing required argument", c => Arguments(c, "hp-milk").Remove("query"), "search_conclusions: query is required" },
        { "argument of the wrong type", c => Arguments(c, "hp-milk")["query"] = 5, "query must be a string of 1 to 1000 characters" },
        { "empty string argument", c => Arguments(c, "hp-milk")["query"] = "", "query must be a string of 1 to 1000 characters" },
        { "string argument too long", c => Arguments(c, "hp-cooking-oil")["text"] = new string('a', 201), "text must be a string of 1 to 200 characters" },
        { "integer argument out of range", c => Arguments(c, "hp-allergy")["top_k"] = 26, "top_k must be an integer from 1 to 25" },
        { "fractional integer argument", c => Arguments(c, "hp-allergy")["top_k"] = 2.5, "top_k must be an integer from 1 to 25" },
        { "integer argument with a fraction past decimal precision", c => Arguments(c, "hp-allergy")["top_k"] = JsonNode.Parse("2.0000000000000000000000000000000001"), "top_k must be an integer from 1 to 25" },
        { "integer argument too large to read", c => Arguments(c, "hp-allergy")["top_k"] = JsonNode.Parse("1e400"), "top_k must be an integer from 1 to 25" },
        { "integer argument as a string", c => Arguments(c, "hp-allergy")["top_k"] = "5", "top_k must be an integer from 1 to 25" },
        { "null optional argument", c => Arguments(c, "hp-allergy")["top_k"] = null, "top_k must be an integer from 1 to 25" },
        { "boolean argument of the wrong type", c => Arguments(c, "hp-saturday-chat")["newest_first"] = "yes", "newest_first must be true or false" },
        { "time window with neither end", c => { Arguments(c, "hp-saturday-chat").Remove("after"); Arguments(c, "hp-saturday-chat").Remove("before"); }, "give after, before or both" },
        { "time window end not ISO 8601", c => Arguments(c, "hp-saturday-chat")["after"] = "last week", "after must be an ISO 8601 date or date-time" },
        { "time window end not a string", c => Arguments(c, "hp-saturday-chat")["before"] = 20260308, "before must be a string" },
        { "empty time window", c => Arguments(c, "hp-saturday-chat")["before"] = "2026-03-07T00:00:00Z", "after must be earlier than before" },
        { "reversed time window", c => Arguments(c, "hp-saturday-chat")["before"] = "2026-03-06", "after must be earlier than before" },
        { "temporal search without a window", c => FirstCall(c, "hp-milk")["tool"] = "search_messages_temporal", "search_messages_temporal: give after, before or both" },
        { "reasoning chain under a session_id", c => { FirstCall(c, "hp-cooking-oil")["tool"] = "get_reasoning_chain"; FirstCall(c, "hp-cooking-oil")["arguments"] = new JsonObject { ["conclusion_id"] = "c1" }; }, "get_reasoning_chain is not offered to a question with a session_id" },
        { "schema-valid but factually wrong structured answer", c => Steps(c, "hp-food-constraints")[3]!["answer"] = """{"allergy":"peanuts","likes_spicy":false}""", "does not match answer_values" },
        { "structured question without answer_values", c => Question(c, "hp-food-constraints").Remove("answer_values"), "only a structured one, has answer_values" },
        { "answer_values on another kind", c => Question(c, "hp-milk")["answer_values"] = new JsonObject(), "only a structured one, has answer_values" },
        { "answer_values without a requested value", c => Question(c, "hp-food-constraints")["answer_values"]!.AsObject().Remove("likes_spicy"), "answer_values has no value for 'likes_spicy'" },
        { "answer_values outside response_format", c => Question(c, "hp-food-constraints")["answer_values"]!["likes_spicy"] = "yes", "answer_values does not match response_format" },
        { "empty answer_values", c => { Question(c, "hp-food-constraints")["response_format"] = new JsonObject { ["type"] = "object" }; Question(c, "hp-food-constraints")["answer_values"] = new JsonObject(); }, "answer_values names no gold value" },
    };

    [Fact]
    public void Parse_ChecksAnswerValuesAgainstTheResolvedSchema()
    {
        var corpus = JsonNode.Parse(File.ReadAllText(Path.Combine(CorporaDirectory, "household-preferences.json")))!.AsObject();
        var question = Question(corpus, "hp-food-constraints");
        var constraints = question["response_format"]!.DeepClone().AsObject();
        // Optional, so only the coverage check, not schema validation, can notice a gold value left out.
        constraints["required"] = new JsonArray("allergy");
        question["response_format"] = new JsonObject
        {
            ["$ref"] = "#/$defs/constraints",
            ["$defs"] = new JsonObject { ["constraints"] = constraints },
        };
        EvalCorpus.Parse(corpus.ToJsonString()).Questions.Single(q => q.Id == "hp-food-constraints")
            .AnswerValues!.Select(p => p.Key).ShouldBe(["allergy", "likes_spicy"]);

        question["answer_values"]!.AsObject().Remove("likes_spicy");

        Should.Throw<InvalidDataException>(() => EvalCorpus.Parse(corpus.ToJsonString()))
            .Message.ShouldContain("answer_values has no value for 'likes_spicy'");
    }

    [Fact]
    public void Parse_RejectsStructuredQuestionWithoutRootProperties()
    {
        const string id = "hp-food-constraints";
        const string answer = """{"favorite_drink":"tea"}""";
        var corpus = JsonNode.Parse(File.ReadAllText(Path.Combine(CorporaDirectory, "household-preferences.json")))!.AsObject();
        var question = Question(corpus, id);
        question["response_format"] = new JsonObject { ["type"] = "object" };
        question["answer_values"] = JsonNode.Parse(answer)!.AsObject();
        Steps(corpus, id).RemoveAt(3);
        Steps(corpus, id)[2]!["answer"] = answer;
        Expected(corpus, id)["answer_contains"] = "tea";

        var error = Should.Throw<InvalidDataException>(() => EvalCorpus.Parse(corpus.ToJsonString()));

        error.Message.ShouldContain(id);
        error.Message.ShouldContain("response_format.properties");
    }

    [Fact]
    public void Parse_RejectsAnswerValuesForUndeclaredRootProperty()
    {
        const string id = "hp-food-constraints";
        var corpus = JsonNode.Parse(File.ReadAllText(Path.Combine(CorporaDirectory, "household-preferences.json")))!.AsObject();
        var question = Question(corpus, id);
        question["answer_values"]!["unrequested"] = "value";
        var step = Steps(corpus, id)[3]!.AsObject();
        var answer = JsonNode.Parse(step["answer"]!.GetValue<string>())!.AsObject();
        answer["unrequested"] = "value";
        step["answer"] = answer.ToJsonString();

        var error = Should.Throw<InvalidDataException>(() => EvalCorpus.Parse(corpus.ToJsonString()));

        error.Message.ShouldContain(id);
        error.Message.ShouldContain("answer_values");
        error.Message.ShouldContain("unrequested");
    }

    [Theory]
    [InlineData("anyOf")]
    [InlineData("oneOf")]
    public void Parse_RejectsAnOptionalPropertyDeclaredInARootBranchOmittedFromGold(string union)
    {
        var corpus = JsonNode.Parse(File.ReadAllText(Path.Combine(CorporaDirectory, "household-preferences.json")))!.AsObject();
        var question = Question(corpus, "hp-food-constraints");
        var schema = question["response_format"]!.AsObject();
        // likes_spicy moves into a branch, optional, and gold keeps only allergy: schema validation and the top-level
        // coverage check would both pass, so the branch itself must be refused.
        var spicy = schema["properties"]!["likes_spicy"]!.DeepClone();
        schema["properties"]!.AsObject().Remove("likes_spicy");
        schema["required"] = new JsonArray("allergy");
        schema[union] = new JsonArray(
            new JsonObject { ["properties"] = new JsonObject { ["likes_spicy"] = spicy } },
            new JsonObject { ["properties"] = new JsonObject { ["dislikes_spicy"] = spicy.DeepClone() } });
        question["answer_values"]!.AsObject().Remove("likes_spicy");

        var error = Should.Throw<InvalidDataException>(() => EvalCorpus.Parse(corpus.ToJsonString()));

        error.Message.ShouldContain("hp-food-constraints");
        error.Message.ShouldContain($"response_format.{union}");
    }

    [Fact]
    public void ToolContracts_CoverEveryDialecticTool()
    {
        DialecticToolContracts.Names.Order(StringComparer.Ordinal).ShouldBe(DialecticToolNames.All.Order(StringComparer.Ordinal));
        DialecticToolContracts.Problems(DialecticToolNames.GetConclusionContext, new JsonObject { ["conclusion_id"] = "c1", ["radius"] = 0 }, sessionScoped: true)
            .ShouldBeEmpty();
        DialecticToolContracts.Problems(DialecticToolNames.GetMessagesByDateRange, JsonNode.Parse("""{"before":"2026-03-08T09:30:00+02:00","limit":25.0,"newest_first":true}""")!.AsObject(), sessionScoped: false)
            .ShouldBeEmpty();
        // An integer is any integral JSON number however it is spelled, as Core reads one.
        foreach (var integral in new[] { "3", "3.0", "30e-1", "0.3e1", "3.000000000000000000000000000000000000" })
        {
            DialecticToolContracts.Problems(DialecticToolNames.SearchConclusions, JsonNode.Parse($$"""{"query":"q","top_k":{{integral}}}""")!.AsObject(), sessionScoped: false)
                .ShouldBeEmpty(integral);
        }
    }

    private static JsonArray Sessions(JsonObject corpus) => corpus["sessions"]!.AsArray();

    private static JsonObject Question(JsonObject corpus, string id) =>
        corpus["questions"]!.AsArray().Single(q => q!["id"]!.GetValue<string>() == id)!.AsObject();

    private static JsonObject Script(JsonObject corpus, string id) => Question(corpus, id)["offline"]!.AsObject();

    private static JsonArray Steps(JsonObject corpus, string id) => Script(corpus, id)["steps"]!.AsArray();

    private static JsonObject Expected(JsonObject corpus, string id) => Script(corpus, id)["expected"]!.AsObject();

    private static JsonObject FirstCall(JsonObject corpus, string id) => Steps(corpus, id)[0]!["calls"]![0]!.AsObject();

    private static JsonObject Arguments(JsonObject corpus, string id) => FirstCall(corpus, id)["arguments"]!.AsObject();

    // Two messages of mara, in two sessions she speaks in: premises a dream of her may cite.
    private const string Pattern = "Mara looks after her sleep and her food.";
    private const string OatMilk = "Can you add oat milk to the shopping list? I only drink oat milk these days.";
    private const string Thermostat = "Thanks. Could we keep the thermostat at 19 degrees? Anything warmer and I can't sleep.";

    /// <summary>Gives the question a dream of the pattern citing the premises: valid when its kind, and the premises, allow it.</summary>
    private static void Dream(JsonObject corpus, string id, string pattern, params string?[] premises) =>
        Script(corpus, id)["dream"] = new JsonObject
        {
            ["pattern"] = pattern,
            ["premises"] = new JsonArray([.. premises.Select(premise => (JsonNode?)premise)]),
        };

    private static JsonObject LoopCall(string tool) => new()
    {
        ["role"] = "loop",
        ["calls"] = new JsonArray(new JsonObject { ["tool"] = tool, ["arguments"] = new JsonObject { ["query"] = "q" } }),
    };

    private static JsonObject Answer(string role, string answer) => new() { ["role"] = role, ["answer"] = answer };

    private static void InsertRounds(JsonObject corpus, string id, int rounds)
    {
        for (var i = 0; i < rounds; i++)
        {
            Steps(corpus, id).Insert(0, LoopCall(DialecticToolNames.SearchMessages));
            Expected(corpus, id)["tool_calls"]!.AsArray().Insert(0, DialecticToolNames.SearchMessages);
        }
    }
}
