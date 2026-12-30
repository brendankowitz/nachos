<div align="center">
  <img src="docs/assets/nachos-logo.svg" alt="Nachos logo: a gold chip linking three teal memory nodes" width="220"/>

  <h1>Nachos</h1>
  <p>
    <b>Memory for stateful agents, built on .NET and Azure.</b>
  </p>

[![.NET](https://img.shields.io/badge/.NET-10-512BD4)](global.json)
[![SQL Server](https://img.shields.io/badge/SQL%20Server-2025%20%7C%20Azure%20SQL-CC2927)](src/DataLayer/Nachos.DataLayer.SqlServer)
[![Status](https://img.shields.io/badge/status-pre--release%20MVP-f5ae32)](https://github.com/brendankowitz/nachos/issues/2)
[![CI](https://github.com/brendankowitz/nachos/actions/workflows/ci.yml/badge.svg)](https://github.com/brendankowitz/nachos/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/license-MIT-green.svg)](LICENSE)

</div>

---

> **Status: pre-release source MVP (milestone M5).** No packages are published: no NuGet packages, no container images, no tagged release. Build it from this repository. The [documentation site](https://brendankowitz.github.io/nachos/) is published from `main`. Azure definitions in [`infra/`](infra) are validated offline only. The project is developed with AI agents under manual review, and it is a clean-room implementation of the [Honcho](https://honcho.dev) v3 API shape. No Honcho source is included; see [License](#-license) below.

---

## Overview

**Nachos** is an independent, MIT-licensed .NET 10 memory service for stateful agents. It stores workspaces, peers, sessions and messages, forms conclusions from those messages in the background, and you can embed it in a process or run it as an HTTP API you host yourself.

The same `INachosClient` surface is implemented in-process and over HTTP. Storage is either a non-durable in-memory provider or SQL Server, with the schema owned by a database project. Authentication fails closed unless you explicitly disable it for local development.

A background worker turns messages into conclusions, peer representations and rolling session summaries. Messages can be searched (vector and full-text, fused), a session context is assembled within a hard token budget, and sessions and workspaces are deleted by background jobs. A peer can also be asked a question: dialectic chat answers from what Nachos knows about that peer, as JSON or as server-sent events, at a chosen reasoning level. An experimental background dream can reason over stored conclusions to draw deductions and inductions and refresh peer cards where the workspace allows it. MCP clients can use the same memory through tools, at `/mcp` on the API or through `nachos mcp`. Workspace chat, webhooks and scopes answer `501 Not Implemented`. The [design spec](docs/superpowers/specs/2026-10-07-nachos-design.md) describes that later end state. The [documentation site](https://brendankowitz.github.io/nachos/) is built from [`docs/site`](docs/site).

## ✨ What works today

### 🔌 Honcho-shaped API

- **Workspaces, peers, sessions and messages** under `/v3`: get-or-create, list, update, session membership and per-peer session config.
- **Idempotent message batches.** An `Idempotency-Key` replays the captured response for 24 hours when the body and target match.
- **Stable gaps.** Routes that are not built yet return `501`, not `404`, so clients can tell "later" from "unknown".
- **Local inspectability.** In `Development`: `/health`, `/health/live`, `/health/ready`, and OpenAPI at `/openapi/v1.json`.

### 🧠 Memory formation

- **Conclusions.** A worker claims queued messages, asks a chat model for facts about each speaker, drops near-duplicates, and commits the new conclusions together with the queue update. `POST /v3/workspaces/{id}/conclusions` (create), `/list`, `/query` (semantic), `GET` and `DELETE` by id.
- **Peer cards and representations.** Get and put a peer `card`; `POST .../peers/{id}/representation` and `GET .../peers/{id}/context` read what is known about a peer. `GET .../queue/status` reports pending work.
- **Where the worker runs.** With SQL Server, `Nachos.Worker` is its own host; replicas share the queue through leases. With the in-memory provider the API runs the loops itself, because another process cannot see in-memory state.
- **Azure OpenAI or fake AI.** Set `AzureOpenAI:Endpoint` to use your own Azure OpenAI resource with managed identity or `az login` (`DefaultAzureCredential`; never a key). Without an endpoint every local (Development) host runs the **fake AI**, which copies each message into a conclusion with a deterministic embedding. It exercises the pipeline offline and is **not a memory-quality mode**. Outside Development a host without an endpoint refuses to start unless `Nachos:Ai:Mode=Fake` asks for the fake AI explicitly.
- **Local embeddings.** `Nachos:Ai:Embeddings=Local` embeds in-process on the CPU with a small ONNX model (`bge-small-en-v1.5` by default, or `all-minilm-l6-v2`), fetched once with `nachos models fetch`, so embeddings need no paid service; chat still needs Azure OpenAI or the fake AI. A database is stamped with one embedding model and hosts refuse another until `nachos embeddings reset` re-embeds it. See the [local embeddings guide](https://brendankowitz.github.io/nachos/guides/local-embeddings/).
- **SQL Server needs the M5 schema.** For an existing pre-release database, drain and stop old API and worker revisions, review `nachos schema report`, then run `nachos schema upgrade` with the M5 CLI before starting any M5 host. Besides M4's changes it adds the column `PeerCards.EntrySources`, which M5 hosts require, the index `IX_Collections_DreamDue` and the table `FencingTokens`, which the API and worker also require. All three are additive and auto-safe. Follow [Upgrade to M5](https://brendankowitz.github.io/nachos/guides/schema-upgrades/#upgrade-to-m5) and [Lease tokens](https://brendankowitz.github.io/nachos/guides/schema-upgrades/#lease-tokens).

See [Memory formation](https://brendankowitz.github.io/nachos/concepts/memory-formation/) and [Run the worker](https://brendankowitz.github.io/nachos/guides/run-the-worker/).

### 🔎 Recall and deletion

- **Hybrid search.** `POST .../search` on a workspace, a session or a peer (the messages the peer could have seen while it was a member). Vector and lexical results are fused with reciprocal rank fusion. A message is chunked when it is stored and embedded by the worker's reconciler; until then it is still found by its words. On SQL Server the lexical half uses a full-text index that Nachos creates at runtime where Full-Text Search is installed, and falls back to `LIKE` where it is not. Without an embedding model, search is lexical only. Vector distances are exact, but a workspace search compares at most `Nachos:Search:MaxVectorCandidates` chunks (100,000 by default), the most recently stored first, so a very large workspace can miss old messages in its vector half (session and peer searches are not capped); the [M3 benchmark](research/m3-search-benchmark.md) records the cost at scale and the reason for the cap.
- **Summaries.** The worker keeps a short summary every 20 messages and a long one every 60 per session, cumulatively. `GET .../sessions/{id}/summaries` reads them.
- **Session context within a hard budget.** `GET .../sessions/{id}/context` returns the newest messages, the best summary that fits and, with `peer_target`, the peer's representation and card, and **never exceeds `tokens`** (1 to 100,000, counted as content tokens).
- **Deletion as background jobs.** `DELETE` on a session or workspace answers `202`, blocks writes at once (`409` while it runs), and a resumable job removes the data. `GET .../jobs` (a Nachos extension) lists the jobs with their status and error.

See [Search](https://brendankowitz.github.io/nachos/concepts/search/), [Session context](https://brendankowitz.github.io/nachos/concepts/session-context/) and [Delete sessions and workspaces](https://brendankowitz.github.io/nachos/guides/delete-data/).

### 💬 Dialectic chat

- **Ask a peer a question.** `POST /v3/workspaces/{id}/peers/{peer}/chat` answers from what the peer's observer knows, as `{"content": "..."}` or, with `"stream": true`, as server-sent events. `target` asks about another peer; `session_id` or a `filters` session allowlist narrows what may be read.
- **Reasoning levels.** `reasoning_level` is `minimal`, `low` (the default), `medium`, `high` or `max`. Each level has its own model profile, tool-call budget and output cap, set under `Nachos:Dialectic:Levels`.
- **A bounded tool loop.** The model can search conclusions and messages, read around a conclusion, grep messages, read a date range, and request a reasoning chain, through seven tools. A reasoning chain follows a conclusion's premises, the conclusions drawn from it, or both (`direction`); an explicit conclusion has no premises, so its chain is itself. Nachos owns the loop (it uses `Microsoft.Extensions.AI`, not Agent Framework), and every read goes through the same visibility policy as search.
- **Structured output and evidence.** `response_format` takes a JSON Schema (a conservative subset) and returns a validated JSON answer. `include_evidence` adds the conclusions, message references and tool calls the answer was based on. A structured answer that stays invalid after one retry is a `422`.
- **Needs a chat model on the API host.** The chat runs in the API, not the worker. Outside Development, the shipped API requires Azure OpenAI configuration or explicit fake AI at startup. Workspace chat (`POST /v3/workspaces/{id}/chat`) is still `501`.

See [Dialectic chat and reasoning levels](https://brendankowitz.github.io/nachos/concepts/dialectic-chat/).

### 🌙 Dreaming (experimental)

- **Background reasoning.** A scheduler in the worker finds observer and observed pairs that are due, and an omni dream asks a chat model to draw deductions and inductions from stored conclusions. The workspace's `peer_card.create` overrides the deployment default: when it resolves to `false`, omni dreams cannot write the card and card-only refreshes are cancelled. The separate `dream.enabled` and `reasoning.enabled` switches enable or disable both dream types. A pair is due only when all three gates pass: enough new explicit conclusions (`Dream:MinNewExplicit`, 50 by default), enough idle time (`Dream:IdleMinutes`, 60) and enough time since the last dream (`Dream:MinIntervalHours`, 8). The count is the persisted `NewExplicitCount` of the pair's collection, not a fresh count of conclusions. Before the gates, a pair with a derivation still pending is not due.
- **`schedule_dream`.** `POST /v3/workspaces/{id}/schedule_dream` queues a dream now (`omni` or `card_refresh`, optionally scoped to a session). A repeated request is deduplicated, a manual request promotes a dream that has not started, and the answer is `204`. The statuses are `422` for a bad body, `404` for an unknown workspace, `422` when dreaming is switched off, `409` when the workspace or session is being deleted, then `404` for an unknown peer or session. Under heavy contention the answer is a generic `500`, not a `409`.
- **Deletion stays honest.** Deleting a conclusion or session tombstones what was built on it, with no round limit, and queues one delayed (five-minute) card refresh per affected pair. Deletion itself never erases card entries; the refresh rewrites the card later. If the card write of that refresh keeps being refused, for example because the card changed meanwhile, the last attempt removes only the entries whose recorded evidence was deleted. The queued refresh counts as `Pending`; when `peer_card.create` is `false`, it ends without a model call and leaves the card unchanged. `W/jobs` lists deletion jobs only; a dream never appears there, and the dream-run routes (`dreams/list`, `dreams/{run_id}`) answer `501`.
- **Evidence.** The offline eval comparison is wiring evidence only: it measures no model quality and does not compare with M4. The live M4-versus-M5 comparison is **outstanding** and is a release prerequisite: a controlled comparison on matched scenarios with the same models and settings, which the current harness and the default live workflow and settings do not produce (a default live run does not schedule a dream) and which needs an owner-decided scenario set and procedure outside M5. Nothing here claims that dreaming improves answers.

See [Dreaming](https://brendankowitz.github.io/nachos/concepts/dreaming/).

### 🔧 MCP server

- **Memory as tools.** An MCP client can use the same memory at `/mcp` on the API, or through `nachos mcp` on your machine. The API authorizes every call with the caller's own key.
- **Deletes and dreams are off** until you turn them on.

See [Connect an MCP client](https://brendankowitz.github.io/nachos/guides/mcp/).

### 🧩 Embeddable .NET library

- In-process hosting with `AddNachos` and a scoped `INachosClient`.
- The same interface over HTTP with `AddNachosClient`, including bounded retries for requests that are safe to repeat.
- Reference the projects directly. Nothing is on NuGet yet.

### 🗄️ Storage you can choose

- **In-memory** for tests and local experiments. It is not durable, and it warns at startup outside `Development`.
- **SQL Server**, with DDL owned by database projects and deployed from an embedded dacpac.
- An [Aspire](https://aspire.dev) AppHost that starts SQL Server 2025, the API and the worker (fake AI by default) for local development.

### 🔐 Authentication that fails closed

- **NachosKey** bearer tokens and **Microsoft Entra** bearer tokens. An unauthenticated `/v3` call is rejected.
- Offline key minting and role grants from the `nachos` CLI, plus `POST /v3/keys` and `POST /v3/admin/grants`.
- `Nachos:Auth:Enabled=false` is accepted only when `ASPNETCORE_ENVIRONMENT` is `Development`. Any other environment refuses to start with authentication off.

### ☁️ Azure definitions, not a supported deploy

[`infra/`](infra) and [`azure.yaml`](azure.yaml) describe Container Apps (API and worker) and Azure SQL for `azd`, and take an existing Azure OpenAI endpoint; they never create the Azure OpenAI account. They have been checked offline. Deploying them creates cloud resources and needs the repository owner's explicit approval. Do not treat that path as verified.

## Still ahead

These are specified and, where a route exists, return **501**:

| Area | Staged surface |
| --- | --- |
| Reasoning | workspace chat (`POST /v3/workspaces/{id}/chat`) |
| Sessions | clone, `messages/upload`; a create with nonempty `scopes` |
| Scopes | create, list, get, status, and scope-session link, list, delete, remove |
| Webhooks | list, create, test, delete |
| Workspace ops | dream runs (list, get) |

The exact method and path pairs live in [`NotImplementedEndpoints.cs`](src/Nachos.Api/Endpoints/NotImplementedEndpoints.cs).

Options on implemented routes that need a staged feature return **422** "... is not supported in this Nachos version" rather than being ignored: `cursor` pagination on every list route (including `jobs`), `scope_id` on `POST /v3/keys`, `include_scopes`, `scope` and `in_no_scope` on the session list, and the conclusion filter fields `source_ids` and `source_message_ids`. A request that omits them, or sends `include_scopes=false`, `"scope": null` or `"in_no_scope": false`, is accepted. Until scopes land, a non-null `scope` is also a `422` on workspace search, session context, peer representation, and peer chat (`POST /v3/workspaces/{id}/peers/{peer_id}/chat`).

The conclusion filter field `times_derived` is a Nachos extension: Honcho's public filter documentation does not list it.

## 🛠️ Quick start

### Prerequisites

- **[.NET SDK 10.0.100](https://dotnet.microsoft.com/download/dotnet/10.0) or a later feature band**, per [`global.json`](global.json) (`rollForward: latestFeature`).
- **Docker**, for the AppHost and for the SQL Server tests (Testcontainers). The in-memory path does not need it.

### Build and test

```bash
dotnet build Nachos.slnx -c Release
NACHOS_DOCSGEN_TEST_ROOT="$PWD" dotnet test Nachos.slnx -c Release
```

The full test run needs `NACHOS_DOCSGEN_TEST_ROOT` set to the repository root. In PowerShell, set `$env:NACHOS_DOCSGEN_TEST_ROOT = $PWD.Path` first and run `dotnet test` without the prefix. SQL Server tests start containers, so Docker must be running. Infrastructure tests that compile Bicep need a Bicep CLI of 0.48.1 or later on `PATH`.

### Run the memory evals

The [memory eval harness](test/evals/README.md) runs synthetic conversations through Nachos. The scripted tests check the dialectic loop against expected answers, tool calls and token counts. The separate fake-AI smoke checks the console harness and its JSON and Markdown output. Neither is a memory-quality measurement, and both run without Azure credentials.

See [Run the memory evals](https://brendankowitz.github.io/nachos/guides/run-evals/) for the offline commands, results and pricing. Live Azure OpenAI evals are owner-only; agents never run them. The first Nachos baseline gates the release tag, not the merge.

### Run the API locally

Authentication is on by default. This demo turns it off **in `Development` only**, binds loopback, and uses the in-memory store because no SQL connection string is set. Data disappears when the process stops. Do not point it at real user data.

PowerShell:

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
$env:Nachos__Auth__Enabled = "false"
dotnet run --project src/Nachos.Api --urls http://127.0.0.1:5080
```

bash / zsh:

```bash
ASPNETCORE_ENVIRONMENT=Development Nachos__Auth__Enabled=false \
  dotnet run --project src/Nachos.Api --urls http://127.0.0.1:5080
```

In another terminal (in PowerShell, call `curl.exe`, not the `curl` alias):

```bash
curl -s -X POST http://127.0.0.1:5080/v3/workspaces \
  -H "Content-Type: application/json" -d '{"id":"demo"}'
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/peers \
  -H "Content-Type: application/json" -d '{"id":"alice"}'
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/sessions \
  -H "Content-Type: application/json" -d '{"id":"s1","peers":{"alice":{}}}'
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/sessions/s1/messages \
  -H "Content-Type: application/json" \
  -d '{"messages":[{"peer_id":"alice","content":"hello"}]}'
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/list \
  -H "Content-Type: application/json" -d '{}'
```

Conclusions appear on their own: with the in-memory provider the API also runs the worker, and the fake AI is on because no Azure OpenAI endpoint is set. Idle polling backs off to 15 seconds, so allow up to about 15 seconds after the message.

```bash
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/conclusions/list   -H "Content-Type: application/json" -d '{}'
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/peers/alice/representation   -H "Content-Type: application/json" -d '{}'
```

Search and session context read the messages back. With the in-memory provider a message is found by its words at once; a short summary appears after 20 messages in a session.

```bash
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/sessions/s1/search -H "Content-Type: application/json" -d '{"query":"hello"}'
curl -s "http://127.0.0.1:5080/v3/workspaces/demo/sessions/s1/context?tokens=500"
```

Dialectic chat answers about a peer from its conclusions. With the fake AI the answer quotes up to five of them, so it is a way to see the route work, not a memory-quality check. Ask once the conclusions above exist (`-N` keeps curl from buffering the stream):

```bash
curl -s -X POST http://127.0.0.1:5080/v3/workspaces/demo/peers/alice/chat -H "Content-Type: application/json" -d '{"query":"What do we know about alice?","include_evidence":true}'
curl -sN -X POST http://127.0.0.1:5080/v3/workspaces/demo/peers/alice/chat -H "Content-Type: application/json" -d '{"query":"What do we know about alice?","stream":true}'
```

To call an authenticated server, configure a signing key and send a NachosKey minted with that same secret. See the [authentication guide](https://brendankowitz.github.io/nachos/guides/auth/).

The API selects SQL Server when `Nachos:SqlServer:ConnectionString` is set, or when `ConnectionStrings:nachos` is set (that is what the AppHost provides). A configured value that is blank or has no database fails startup. It does not fall back to memory.

### Run with Aspire and SQL Server

```bash
dotnet run --project src/Nachos.AppHost --launch-profile http
```

This starts the Aspire dashboard (`http://localhost:15180`; the login URL is printed in the console), a SQL Server 2025 container with a persistent data volume, the API, and the worker, which waits for the API (and so for the schema). Both run the fake AI unless `AzureOpenAI:Endpoint` is configured for the AppHost. In a Development run the AppHost deploys the schema and injects a signing key whose id is `dev`. It does **not** disable authentication, so `/v3` returns `401` until you present a NachosKey minted with that same secret and `--kid dev`. `GET /health/ready` reports `Healthy` once the schema is deployed. The API port is the one Aspire assigns; read it from the dashboard.

Use the in-memory commands above when you want to try the resources without minting a key.

## 💻 Use as a library

Nachos is not on NuGet. Reference the projects: [`Nachos.Hosting`](src/Nachos.Hosting), a provider such as [`Nachos.DataLayer.InMemory`](src/DataLayer/Nachos.DataLayer.InMemory), and optionally [`Nachos.Client`](src/Nachos.Client).

### In process

```csharp
using Microsoft.Extensions.DependencyInjection;
using Nachos.Abstractions;
using Nachos.Abstractions.Contracts;

var services = new ServiceCollection();
services.AddNachos(nachos => nachos.UseInMemory());

await using var provider = services.BuildServiceProvider();
await using var scope = provider.CreateAsyncScope();
var nachos = scope.ServiceProvider.GetRequiredService<INachosClient>();

await nachos.GetOrCreateWorkspaceAsync("demo");
await nachos.GetOrCreatePeerAsync("demo", "alice");
await nachos.GetOrCreateSessionAsync("demo", "s1");
await nachos.AddSessionPeersAsync("demo", "s1", new Dictionary<string, SessionPeerConfig> { ["alice"] = new() });
await nachos.CreateMessagesAsync("demo", "s1", [new MessageCreate("hello", "alice")]);

var page = await nachos.ListMessagesAsync("demo", "s1", filters: null, new PageRequest());
foreach (var message in page.Items)
{
    Console.WriteLine($"{message.PeerId}: {message.Content}");
}
```

`INachosClient` is scoped. In-process callers are trusted application code: the HTTP authentication middleware is not part of this mode. For durable storage, reference [`Nachos.DataLayer.SqlServer`](src/DataLayer/Nachos.DataLayer.SqlServer) and call `UseSqlServer(options => options.ConnectionString = "...")`.

### Over HTTP

```csharp
services.AddNachosClient(options =>
{
    options.BaseAddress = new Uri("https://nachos.example.com"); // your server's root
    options.ApiKey = Environment.GetEnvironmentVariable("NACHOS_API_KEY");
    // options.Credential = ...;      // an Entra TokenCredential (with options.Scopes)
});
```

Register this **instead of** in-process `AddNachos`. Do not embed a key in source.

## Command line

The `nachos` CLI holds the bootstrap tooling and an MCP server for the user's machine. It is run from source (it is not packaged as a .NET tool yet):

```bash
dotnet run --project src/Nachos.Cli -- --help
```

| Command | What it does |
| --- | --- |
| `schema status --connection <cs>` | Prints the database's schema position as JSON. |
| `schema report --connection <cs> [--out <file>]` | Shows what a deploy would change, without changing anything. |
| `schema upgrade --connection <cs> [--report-only] [--approve-reviewed] [--allow-data-loss] [--adopt-unstamped]` | Applies the schema. Exit `0`: applied or nothing to do; `2`: refused; `1`: error. |
| `keys create [--admin] [--workspace <id>] [--peer <id> \| --session <id>] [--kid <id>] [--expires <time>] --signing-secret-env <var>` | Mints a key offline and writes only the token to standard output. |
| `grants add --connection <cs> --object-id <id> --role <Nachos.Admin\|Nachos.Workspace> [--workspace <id>]` | Grants a role (idempotent). |
| `grants remove` (same options as `add`) | Removes a grant (idempotent). |
| `grants list --connection <cs> [--object-id <id>]` | Prints grants as JSON. |
| `embeddings reset --connection <cs> --model <id> [--batch-size <n>]` | Records another embedding model for the database and clears the stored vectors, so that the reconciler embeds again. Stop every API and worker first. |
| `models fetch <model> [--dir <directory>]` | Downloads a local embedding model and checks its files against pinned hashes. |
| `mcp --server <url> [--enable-deletes] [--enable-dreams]` | Runs an MCP server over standard input and output, for an MCP client to start. Takes the key from `NACHOS_API_KEY`. Logs go to standard error, at `Warning` unless `Logging__LogLevel__Default` names another level. |

To connect an MCP client, through `nachos mcp` or to `/mcp` on the API, see [Connect an MCP client](https://brendankowitz.github.io/nachos/guides/mcp/).

Run `--help` on any command for the full options. The API accepts a minted token when its signing ring contains the same key id and secret.

## 🏗️ Architecture

```mermaid
flowchart LR
  subgraph Clients
    HttpClient[Nachos.Client over HTTP]
    InProc[In-process .NET app]
  end
  Api[Nachos.Api<br/>REST /v3 and auth]
  Core[Nachos.Core<br/>services, validation, config]
  Worker[Nachos.Worker<br/>queue consumer, dream scheduler and reconciler]
  Store{{IMemoryStore}}
  Mem[(InMemory)]
  Sql[(SQL Server)]
  AI[Chat and embedding models<br/>Azure OpenAI, local ONNX, fake AI]
  HttpClient --> Api
  Api --> Core
  InProc --> Core
  Core --> Store
  Worker --> Store
  Core --> AI
  Worker --> AI
  Store --> Mem
  Store --> Sql
```

The [Architecture](https://brendankowitz.github.io/nachos/architecture/) page has diagrams of the system, the model calls, the read paths and both deployments. [Observation model](https://brendankowitz.github.io/nachos/concepts/observation-model/) shows who forms memories of whom, and [Memory formation](https://brendankowitz.github.io/nachos/concepts/memory-formation/) walks a message through the queue, the lease and the Deriver.

| Project | Role |
| --- | --- |
| [`Nachos.Abstractions`](src/Nachos.Abstractions) | Domain records, request and response contracts, `INachosClient`, store interfaces, filters. |
| [`Nachos.Core`](src/Nachos.Core) | In-process `INachosClient`, validation, configuration resolution, key issuing, token counting, the LLM layer, the Deriver, the dialectic (chat), dreaming and the worker loops. |
| [`Nachos.Hosting`](src/Nachos.Hosting) | `AddNachos(...)`, the provider builder, and the AI and worker builders (`UseAzureOpenAI`, `UseFakeAI`, `AddNachosWorker`). |
| [`Nachos.DataLayer.InMemory`](src/DataLayer/Nachos.DataLayer.InMemory) | Non-durable provider for tests and development. |
| [`Nachos.DataLayer.SqlServer`](src/DataLayer/Nachos.DataLayer.SqlServer) | SQL Server provider and the `SchemaDeployer`. |
| [`Nachos.DataLayer.SqlServer.Database`](src/DataLayer/Nachos.DataLayer.SqlServer.Database) and [`.Sql2025`](src/DataLayer/Nachos.DataLayer.SqlServer.Database.Sql2025) | Database projects that own the DDL and produce the embedded dacpacs. |
| [`Nachos.Api`](src/Nachos.Api) | ASP.NET Core minimal API for `/v3`, the MCP endpoint `/mcp`, authentication and idempotency. |
| [`Nachos.Mcp`](src/Nachos.Mcp) | The MCP tools, served by the API at `/mcp` and by the CLI over stdio. |
| [`Nachos.Client`](src/Nachos.Client) | HTTP implementation of `INachosClient`. |
| [`Nachos.Cli`](src/Nachos.Cli) | The `nachos` command line: bootstrap tooling and the stdio MCP server. |
| [`Nachos.Worker`](src/Nachos.Worker) | Background host for the queue consumer (Deriver, summarizer, dreams, deletion jobs), the dream scheduler and the reconciler; SQL Server only. |
| [`Nachos.AppHost`](src/Nachos.AppHost) | Aspire local-development host (SQL Server 2025, the API and the worker). |
| [`Nachos.ServiceDefaults`](src/Nachos.ServiceDefaults) | OpenTelemetry, health checks, shared service defaults. |
| [`infra/`](infra), [`azure.yaml`](azure.yaml) | Bicep and `azd` definitions for Azure Container Apps and Azure SQL. |

The full design is in [`docs/superpowers/specs/2026-10-07-nachos-design.md`](docs/superpowers/specs/2026-10-07-nachos-design.md). Milestone plans are in [`docs/superpowers/plans/`](docs/superpowers/plans).

## ✅ Compatibility and limits

A minimal smoke suite drives the upstream Python (`honcho-ai` 2.5.1) and TypeScript (`@honcho-ai/sdk` 2.5.1) SDKs against Nachos from [`test/conformance`](test/conformance). That subset is not full conformance ([#11](https://github.com/brendankowitz/nachos/issues/11)). Dialectic chat is **wire-only** for both SDKs: four calls (`chat`, `chat_structured`, `chat_evidence` and `chat_stream_evidence`) pass through both, but plain `chat_stream` is unconfirmed in either SDK and tested only over raw HTTP. Legacy `/v2` is tracked in [#4](https://github.com/brendankowitz/nachos/issues/4). Intentional behavior differences are listed in section 9.4 of the design spec.

| Limit | What you will see |
| --- | --- |
| Tokenizer | `token_count` counts `o200k_base` tokens as tiktoken 0.14.0 does, with Nachos's own managed counter. It is computed when the message or summary is written and is not recomputed, so rows from earlier builds keep their old counts. Special-token spellings such as `<\|endoftext\|>` count as ordinary text. The embedded vocabulary is checked against a pinned SHA-256 and fails closed if it is missing or altered. The release gate for the tokenizer is tracked in [#10](https://github.com/brendankowitz/nachos/issues/10). |
| SQL filters | A metadata key longer than 4000 UTF-16 code units, or a single filter with more than 2000 SQL parameters, is rejected with `422`. A pathological unmergeable filter, or a long `contains` / `icontains` operand over repetitive text, can hit the 30 second command timeout and surface as `500` rather than `422`: [#18](https://github.com/brendankowitz/nachos/issues/18). |
| Pre-release schema | The version stays `1` until the first release. For an existing database, drain and stop old API and worker revisions, review `nachos schema report`, then run `nachos schema upgrade` with the M5 CLI before starting any M5 host. See [Upgrade to M5](https://brendankowitz.github.io/nachos/guides/schema-upgrades/#upgrade-to-m5), and the [M4 rollout guide](https://brendankowitz.github.io/nachos/guides/schema-upgrades/#roll-out-m4-to-an-existing-sql-database) for older changes that also require `--approve-reviewed`. |

## Third-party licenses

[`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md) records the notices for `Microsoft.SqlServer.DacFx`, the SqlClient SNI runtime, `Microsoft.SqlServer.Types`, the tokenizer and its Unicode 16.0.0 data, and the MCP C# SDK with its license text, among others. Dependencies are expected to use Microsoft or permissive open-source licenses; see section 3 of the design spec. The tokenizer above is a production-release gate ([#10](https://github.com/brendankowitz/nachos/issues/10)).

## Roadmap

| Theme | Issues |
| --- | --- |
| Parity | [#2](https://github.com/brendankowitz/nachos/issues/2) full Honcho v3 parity on .NET and Azure |
| Release gates | [#10](https://github.com/brendankowitz/nachos/issues/10) tokenizer |
| Conformance | [#11](https://github.com/brendankowitz/nachos/issues/11) SDK conformance |
| Storage and hosting | [#18](https://github.com/brendankowitz/nachos/issues/18) pathological SQL filters, [#7](https://github.com/brendankowitz/nachos/issues/7) revision-based Container App deployment |
| Request handling | [#8](https://github.com/brendankowitz/nachos/issues/8) and [#9](https://github.com/brendankowitz/nachos/issues/9) error-location and malformed-Unicode validation |
| Later | [#3](https://github.com/brendankowitz/nachos/issues/3) Honcho data import, [#4](https://github.com/brendankowitz/nachos/issues/4) legacy `/v2` |

Tooling and policy issues: [#13](https://github.com/brendankowitz/nachos/issues/13), [#17](https://github.com/brendankowitz/nachos/issues/17). No date is promised. The M1 plan is [`docs/superpowers/plans/2026-10-07-nachos-m1-foundation.md`](docs/superpowers/plans/2026-10-07-nachos-m1-foundation.md).

## 🤝 Contributing

Issues and pull requests are welcome. Please read the design spec first and see the [code review guidelines](REVIEW.md) for review expectations. The clean-room rule is absolute: do not read or copy Honcho's source, tests or prompt text when contributing. The upstream SDKs are external test clients only.

## 📄 License

Nachos is released under the [MIT License](LICENSE) © 2026 Brendan Kowitz. Third-party components keep their own licences; see [`THIRD-PARTY-NOTICES.md`](THIRD-PARTY-NOTICES.md).

## 🙏 Acknowledgments

Nachos is grateful to [Honcho](https://honcho.dev) and Plastic Labs for the concepts and the public API design it aims to be compatible with. No Honcho source or text is part of this repository.

---

<p align="center">
  <b>Nachos</b> — memory for stateful agents.
</p>
