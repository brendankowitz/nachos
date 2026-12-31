using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Nachos.Abstractions.Contracts;
using Nachos.Core.Configuration;
using Nachos.Core.Deletion;
using Nachos.Core.Dreaming;
using Nachos.Core.Llm;
using Nachos.Core.Worker;
using Nachos.DataLayer.SqlServer.Schema;
using Nachos.Hosting;
using Nachos.Hosting.LocalEmbeddings;

namespace Nachos.DocsGen;

internal static class OptionsReference
{
    internal static string Render(Inputs inputs)
    {
        var assemblies = new[]
        {
            (typeof(NachosOptions).Assembly, "src/Nachos.Core"),
            (typeof(SqlServerOptions).Assembly, "src/DataLayer/Nachos.DataLayer.SqlServer"),
            (typeof(ReasoningConfiguration).Assembly, "src/Nachos.Abstractions"),
            (typeof(AzureOpenAIOptions).Assembly, "src/Nachos.Hosting"),
        };
        var docs = new Dictionary<string, XElement>(StringComparer.Ordinal);
        foreach (var (assembly, project) in assemblies)
        {
            var name = assembly.GetName().Name!;
            var stem = $"{project}/bin/{inputs.Configuration}/net10.0/{name}";
            _ = inputs.Read(stem + ".dll");
            using var stream = new MemoryStream(inputs.Read($"artifacts/docsgen/obj/options-xml/{inputs.Configuration}/{name}.xml"));
            using var reader = XmlReader.Create(stream, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 8 * 1024 * 1024,
            });
            var xml = XDocument.Load(reader);
            if (xml.Root?.Element("assembly")?.Element("name")?.Value != name) throw new InvalidDataException();
            foreach (var member in xml.Root.Element("members")!.Elements("member"))
                docs.Add(name + ":" + member.Attribute("name")!.Value, member);
        }
        var text = new StringBuilder("---\ntitle: Configuration options\n---\n\n");
        text.Append("Pure constructor defaults and compiler-generated first-party XML documentation; no host, configuration provider, credential discovery, or database is started.\n\n");
        text.Append("## Core options consumed by the API\n\n");
        text.Append("The API binds `NachosOptions` from `Nachos` (`src/Nachos.Api/Program.cs`). Keys below are .NET configuration paths, not snake_case wire fields. Environment-variable binding uses `__` in place of `:`. Null remains unspecified/inherited, not false.\n\n");
        AppendObject(new NachosOptions(), "Nachos", text, docs);
        text.Append("## Dialectic chat\n\n");
        text.Append("`Nachos:Dialectic` (above) configures the dialectic chat. `CustomInstructions` keeps its configuration path. Each reasoning level `Minimal`, `Low`, `Medium`, `High` and `Max` has its own `Nachos:Dialectic:Levels:<level>` table with a model profile, a cap on tool rounds before the answer is written, an output-token cap and a tool list. A null `Profile` uses the `dialectic` agent's profile; a null `Tools` offers every tool (two at `Minimal`), and a configured list replaces that default rather than adding to it. `MaxInputTokens` bounds what one model call sends as Nachos measures it, not as a provider tokenizes it, and startup fails when it is below the computed floor.\n\n");
        text.Append("## SQL provider options\n\n");
        text.Append("`Nachos:SqlServer` is `SqlServerOptions.SectionName`. The API and the worker select SQL when `Nachos:SqlServer:ConnectionString` or Aspire's `ConnectionStrings:nachos` exists; the canonical key wins. They bind the SQL section and then apply the selected connection. A blank, malformed or database-less selected value fails startup rather than falling back. With neither key, the API uses in-memory storage and the worker refuses to start. A displayed empty connection string is a pure default, never a discovered connection. These binding facts come from `src/DataLayer/Nachos.DataLayer.SqlServer/SqlServerConnectionSelection.cs` and `src/Nachos.Api/Providers/ProviderSelection.cs`; no configuration or database is read by DocsGen.\n\n");
        AppendObject(new SqlServerOptions(), SqlServerOptions.SectionName, text, docs);
        text.Append("## Memory formation: AI, worker and reconciler\n\n");
        text.Append("`Nachos:Deriver` (above) is the Deriver's own tuning and is bound with `Nachos` by the API and the worker. The sections below bind from the top-level sections `Llm`, `Embeddings` (and `Embeddings:Local`), `AzureOpenAI`, `Worker` and `Reconciler`, by `UseChatClient`, `UseEmbeddingGenerator`, `UseLocalEmbeddings`, `UseAzureOpenAI` and `AddNachosWorker`. `Nachos:Ai:Mode` is read by `UseConfiguredAI`: Azure OpenAI is used when `AzureOpenAI:Endpoint` is set unless the mode is `Fake`; with no endpoint the fake AI runs, which is not a memory-quality mode. Outside the Development environment the fake AI runs only when `Nachos:Ai:Mode` is `Fake`; a host with neither an endpoint nor that mode fails at startup. `Nachos:Ai:Embeddings` set to `Local` replaces either backend's embeddings with an in-process ONNX model (`UseLocalEmbeddings`, bound from `Embeddings:Local`), whose calibrated `Nachos:Deriver:DedupMaxDistance` applies unless that key is set. A database holds one embedding model's vectors and is stamped with it; every host checks the stamp at startup and refuses another model until `nachos embeddings reset` re-embeds the database. Each conclusion's vector also records its model in internal metadata (`embedding_model`). While the fake AI is active the Deriver defaults to `Nachos:Deriver:EligibilityTokens` = 1 and `Nachos:Deriver:MaxAge` = 0 (any pending message is due at once) instead of the values above; a due-when-either rule means both keys must be set explicitly to restore a delay. Azure OpenAI always authenticates with `DefaultAzureCredential` (managed identity in Azure), never a key.\n\n");
        text.Append("`Llm:Profiles` maps a profile name to a model profile and `Llm:Agents` maps an agent name (for example the Deriver) to the profile it uses; an agent without an entry uses the profile named `default`, which is added with no settings when not configured, so it uses the provider's default chat model (`AzureOpenAI:ChatDeployment`). Both are dictionaries keyed by name, so the table shows one entry.\n\n");
        AppendObject(new ModelProfile(), "Llm:Profiles:{name}", text, docs);
        AppendObject(new EmbeddingOptions(), "Embeddings", text, docs);
        AppendObject(new LocalEmbeddingOptions(), "Embeddings:Local", text, docs);
        AppendObject(new AzureOpenAIOptions(), "AzureOpenAI", text, docs);
        AppendObject(new WorkerOptions(), "Worker", text, docs);
        AppendObject(new ReconcilerOptions(), "Reconciler", text, docs);
        text.Append("## Recall: summaries, chunking, deletion, search and context\n\n");
        text.Append("Summaries are tuned by `Nachos:Summary` (above, bound with `Nachos`); a workspace's or session's `summary` configuration overrides `Enabled`, the two cadences and `CustomInstructions`. Message chunking for search is set by `Embeddings:ChunkTokens` (above), capped by the embedding model's own limit, and `Reconciler:BackfillBatch` chunks messages stored before chunking existed. Deletion jobs bind `Deletion` (below) in `AddNachosWorker`, so on the worker host with SQL Server and in the API process with the in-memory provider. Search has one deployment option, `Nachos:Search:MaxVectorCandidates` (above, bound with `Nachos`), which bounds the chunks one workspace-scoped vector search compares, most recently stored first (session and peer searches are not capped); a search `limit` is a wire rule, 1 to 100 (default 10), and each of its vector and full-text retrievals takes 4 × `limit` results. Session context has no deployment options: its `tokens` budget is 1 to 100,000 (100,000 when absent).\n\n");
        AppendObject(new DeletionOptions(), "Deletion", text, docs);
        text.Append("## Dreaming\n\n");
        text.Append("Dreaming is experimental. `Dream` is bound by `AddDreamer` and validated when the host starts. These deployment settings apply to every collection. A workspace's `dream.enabled`, together with `reasoning.enabled`, switches dreaming on or off (the deployment defaults are `Nachos:Dream:Enabled` and `Nachos:Reasoning:Enabled`). Whether a dream may write the peer card is a separate switch: the workspace's `peer_card.create` (the deployment default is `Nachos:PeerCard:Create`; unset means true). When it is false, an `omni` dream still runs and commits its conclusions but its specialists are not offered `update_peer_card`, and a `card_refresh` dream runs no model and ends as `cancelled_disabled`; the card then changes only when the refresh was queued by a deletion, which removes the entries that rest on deleted conclusions. Dreams resolve only workspace configuration: a session's `dream` settings and `peer_card.create` are ignored. `peer_card.use` and `dream.custom_instructions` at any level do not affect dreams. Manual dreams bypass the idle, minimum-new-conclusions and minimum-interval gates.\n\n");
        AppendObject(new DreamOptions(), "Dream", text, docs);
        text.Append("## API and AppHost boundaries\n\n");
        text.Append("The API implements NachosKey and Microsoft Entra bearer authentication. `Nachos:Auth:Enabled` defaults to true; false is allowed only in Development. These authentication settings are outside the option types above. Configure the ordered `Nachos:Auth:NachosKey:Keys` ring with `Kid` and `Secret` fields; the first key signs and all configured keys validate. Entra binds from `Nachos:Auth:Entra` and requires explicit workspace grants. The `/v3` gate fails closed for unauthenticated callers. Declaration generation does not exercise authentication or grant authority.\n\n");
        text.Append("AppHost-generated keys, connection references, ports and transient orchestration settings are not these defaults. Signing-key material is not read. Client options are outside this reference. Core reasoning and dream settings do not imply their staged routes are implemented.\n");
        _ = inputs.Read("src/Nachos.Api/Program.cs");
        _ = inputs.Read("src/Nachos.Api/Providers/ProviderSelection.cs");
        _ = inputs.Read("src/DataLayer/Nachos.DataLayer.SqlServer/SqlServerConnectionSelection.cs");
        _ = inputs.Read("src/Nachos.Api/Auth/AuthenticationRegistration.cs");
        _ = inputs.Read("src/Nachos.Hosting/NachosSigningKeyConfigurationExtensions.cs");
        return text.ToString();
    }

    private static readonly Dictionary<Type, string> ScalarNames = new()
    {
        [typeof(bool)] = "bool",
        [typeof(int)] = "int",
        [typeof(double)] = "double",
        [typeof(float)] = "float",
        [typeof(string)] = "string",
        [typeof(string[])] = "string[]",
        [typeof(TimeSpan)] = "TimeSpan",
        [typeof(Uri)] = "Uri",
    };

    private static void AppendObject(object value, string prefix, StringBuilder text, Dictionary<string, XElement> docs)
    {
        var type = value.GetType();
        var assemblyPrefix = type.Assembly.GetName().Name + ":";
        var summary = Summary(docs, assemblyPrefix + "T:" + type.FullName);
        if (summary is null) throw new InvalidDataException();
        text.Append("### `").Append(type.Name).Append("` — `").Append(prefix).Append("`\n\n");
        text.Append(summary ?? "No type XML summary; member documentation follows.").Append("\n\n");
        text.Append("| Configuration path | Type | Default | XML summary |\n| --- | --- | --- | --- |\n");
        var nested = new List<(object Value, string Prefix)>();
        foreach (var property in type.GetProperties(BindingFlags.Instance | BindingFlags.Public).OrderBy(p => p.Name, StringComparer.Ordinal))
        {
            var member = property.GetValue(value);
            var path = prefix + ":" + property.Name;
            var scalar = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
            if (!ScalarNames.TryGetValue(scalar, out var typeName))
            {
                if (member is null || scalar.Assembly != typeof(NachosOptions).Assembly &&
                    scalar.Assembly != typeof(ReasoningConfiguration).Assembly) throw new InvalidDataException();
                nested.Add((member, path));
                continue;
            }
            if (Nullable.GetUnderlyingType(property.PropertyType) is not null ||
                new NullabilityInfoContext().Create(property).ReadState == NullabilityState.Nullable) typeName += "?";
            text.Append("| `").Append(path).Append("` | `").Append(typeName).Append("` | `")
                .Append(JsonSerializer.Serialize(member)).Append("` | ")
                .Append(Summary(docs, assemblyPrefix + "P:" + type.FullName + "." + property.Name) ?? "No member XML summary.")
                .Append(" |\n");
        }
        text.Append('\n');
        foreach (var child in nested) AppendObject(child.Value, child.Prefix, text, docs);
    }

    private static string? Summary(Dictionary<string, XElement> docs, string id)
    {
        if (!docs.TryGetValue(id, out var member) || member.Element("summary") is not { } summary) return null;
        var clone = new XElement(summary);
        foreach (var see in clone.Descendants("see").ToArray())
            see.ReplaceWith(see.Attribute("cref")?.Value is { } cref ? cref[(cref.LastIndexOf('.') + 1)..] : see.Attribute("langword")?.Value ?? see.Value);
        var text = string.Join(' ', clone.Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return text.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal).Replace("|", "&#124;", StringComparison.Ordinal);
    }
}
