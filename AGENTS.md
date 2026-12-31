# Working in Nachos

Nachos is an MIT-licensed .NET 10 memory service for stateful agents. It stores workspaces, peers, sessions and messages, and forms conclusions from them in the background. It runs in process (`INachosClient`) or as an HTTP API that follows the Honcho v3 API shape, on an in-memory or SQL Server store.

It is pre-release and publishes no packages or images. Routes that are not built (workspace chat, webhooks, scopes, session clone, message upload, dream runs) answer `501`; the list is in [`NotImplementedEndpoints.cs`](src/Nachos.Api/Endpoints/NotImplementedEndpoints.cs). See the [README](README.md) for what works today and its limits. The [design spec](docs/superpowers/specs/2026-10-07-nachos-design.md) also describes work that does not exist yet.

## Project map

| Path | Holds |
| --- | --- |
| `src/Nachos.Abstractions` | Domain records, wire contracts, `INachosClient`, store interfaces, filters |
| `src/Nachos.Core` | In-process client, validation, LLM layer, Deriver, dialectic, dreaming, worker loops |
| `src/Nachos.Hosting` | `AddNachos` and the builders |
| `src/DataLayer` | In-memory and SQL Server providers; two database projects that own the DDL |
| `src/Nachos.Api`, `Nachos.Client`, `Nachos.Cli` | HTTP API with `/v3` and `/mcp`, HTTP client, `nachos` command line |
| `src/Nachos.Mcp` | The MCP tools that the API and `nachos mcp` serve |
| `src/Nachos.Worker`, `Nachos.AppHost`, `Nachos.ServiceDefaults` | Background host, Aspire local host, telemetry and health |
| `test` | One test project per area; `Nachos.Testing` (shared contract tests), `Nachos.Benchmarks`, `evals`, `conformance` (Python and TypeScript SDK smoke), `contracts` (wire manifest) |
| `eng` | `ci` scripts and workflow guards, `conformance` launcher, `contracts` exporter, `docker`, `DocsGen`, third-party `licenses` |
| `infra`, `azure.yaml` | Bicep and `azd` definitions, validated offline |
| `docs` | `site` (published docs), `superpowers` (spec and plans), ADRs, invariants |
| `research` | Measurement and feasibility notes |

### Allowed dependencies

[`test/Nachos.Architecture.Tests`](test/Nachos.Architecture.Tests) enforces these:

- `Abstractions` references no other Nachos project, and only `System*`, `netstandard` and `Microsoft.Extensions.*.Abstractions` assemblies.
- `Core` has no dependency on the data layers, `Api`, `Hosting`, `Client`, `Cli` or `Mcp`, and its assembly references no `Microsoft.Data.SqlClient`, EF Core or ASP.NET Core.
- `Hosting` has no dependency on `Api`, `Client`, `Cli` or `Mcp`, and its assembly references no data layer.
- `Client` depends on no Nachos project except `Abstractions`. The same holds for `Mcp`, whose only package is `ModelContextProtocol`.
- `Api` uses `Client` and `Mcp`, but not `Cli`, `Worker` or `AppHost`.
- `Cli` uses `Client` and `Mcp`, but not `Api`, `Worker` or `AppHost`, so it reaches the API only through `Client`.
- Projects under `src/DataLayer` declare no reference to `Api`, `Client`, `Cli` or `Mcp`. They may reference `Core` and `Hosting`.
- Only `Nachos.AppHost.Tests` may reference `Nachos.AppHost`.
- Outside the storage providers and the AppHost, a method that reads memory (conclusions, peer cards, message search, summaries) must take a `VisibilityPolicy`. The few exemptions are listed in `ArchitectureTests.cs`.
- Dialectic code reads no membership windows directly.
- The telemetry names in `ServiceDefaults` match the ones `Core` emits.
- A new `src` project (other than a data layer or the AppHost) fails the tests until `Nachos.Architecture.Tests` references it.

Any other direction, such as what `Worker` references, is convention only.

## Build and test

You need the .NET SDK from [`global.json`](global.json). Times are approximate. "CI" is `ubuntu-24.04`; "local" is a 4-core Linux container after a build.

```bash
dotnet build Nachos.slnx -c Release      # about 70 s on CI
dotnet test test/Nachos.Core.Tests -c Release --filter "FullyQualifiedName~SigningKeyConfigurationTests"   # one test class
```

A full build prints `CS1573` and `CS0419` warnings from the XML export that [DocsGen](eng/DocsGen/README.md) uses. Other warnings are errors.

`dotnet test <project> -c Release` runs one project. Most take seconds; `Nachos.Core.Tests` about 20 s and `Nachos.Api.Tests` about 4 min.

- `Nachos.DocsGen.Tests` needs the repository root: `NACHOS_DOCSGEN_TEST_ROOT="$PWD" dotnet test test/Nachos.DocsGen.Tests -c Release`. In PowerShell, set `$env:NACHOS_DOCSGEN_TEST_ROOT = $PWD.Path` first.
- `Nachos.Core.Tests` skips the real-model tests unless `NACHOS_LOCAL_MODEL_DIR` is set.
- `Nachos.Infra.Tests` needs Bicep CLI 0.48.1+, `bash` and `pwsh`; without them tests skip or fail.
- `Nachos.DataLayer.SqlServer.Tests`, `Nachos.Cli.Tests` and `Nachos.AppHost.Tests` need Docker (together about 67 min on CI when they ran in one job).
- `dotnet test Nachos.slnx -c Release` runs everything, so it needs Docker and the DocsGen variable.
- Store contract tests are written once in `test/Nachos.Testing` and run by both provider test projects. Add store behaviour there.

The SQL Server and CLI tests that the `Portable` slice runs without Docker (bash or PowerShell):

```bash
dotnet test test/Nachos.DataLayer.SqlServer.Tests -c Release --filter 'FullyQualifiedName~.DacpacCatalogTests.|FullyQualifiedName~.DatabaseOptionsTests.|FullyQualifiedName~.DeployReportClassifierTests.|FullyQualifiedName~.DeployScriptAnalysisTests.|FullyQualifiedName~.NoEfMigrationsTests.|FullyQualifiedName~.SchemaDeployerGuardTests.|FullyQualifiedName~.SchemaGateTests.|FullyQualifiedName~.SqlFilterCompilerTests.'
dotnet test test/Nachos.Cli.Tests -c Release --filter 'FullyQualifiedName!~.GrantCommandTests.&FullyQualifiedName!~.SchemaCommandTests.&FullyQualifiedName!~.ServerErrorDisclosureTests.&FullyQualifiedName!~.EmbeddingCommandTests.&FullyQualifiedName!~.McpSqlServerTests.'
```

### The CI slices (PowerShell 7)

[`eng/ci/Invoke-CheckedTests.ps1`](eng/ci/Invoke-CheckedTests.ps1) `-Slice Portable|Sql|Schema|Infra` runs what CI runs. Build Release first.

- `Portable` runs every test project except Infra, without the Docker tests (about 3 min on CI's Ubuntu, longer on Windows).
- `Sql` runs the three Docker projects without filters. `Schema` runs the schema subset (about 32 min on CI when it ran in one job).
- CI splits `Sql` and `Schema` into parallel parts with `-Part <name>`. [`TestParts.ps1`](eng/ci/TestParts.ps1) defines them. The last part of a project takes every test that no earlier part took, and a final job checks that every listed test ran exactly once. Without `-Part`, the script runs the whole slice.
- It fails on skipped tests, except the POSIX-only Infra tests on Windows. For `Portable`, fetch both local models and set `NACHOS_LOCAL_MODEL_DIR`, as [`ci.yml`](.github/workflows/ci.yml) does.
- It refuses stale results. Delete `artifacts/ci/tests/<Slice>` before a rerun.
- A new test project must be added to a lane in this script, or the script stops.

### SDK smoke, docs and generated files

- SDK smoke (Python, Node, bash; CI uses Python 3.13 and Node 24; about 1 min on CI): `./eng/ci/Invoke-SdkSmoke.ps1`, or without PowerShell `bash eng/conformance/start-nachos-for-conformance.sh --run --require-auth`.
- Markdown links and Mermaid (Node 24): `cd .github/scripts && npm ci --ignore-scripts && npm run check`. It checks `README.md` and `docs/`, not this file.
- Docs site: see [`docs/site/README.md`](docs/site/README.md). Its REST, CLI, options and compatibility references are generated at build time and are not committed. Do not edit them.
- [`test/contracts/honcho-v3-wire.json`](test/contracts/honcho-v3-wire.json) is generated. Regenerate it with [`eng/contracts/Export-WireManifest.ps1`](eng/contracts/Export-WireManifest.ps1) only when changing the pinned upstream API document. Do not edit it by hand.

## Docker and the Full-Text Search image

- The SQL Server tests and the AppHost build [`eng/docker/mssql-fts`](eng/docker/mssql-fts/Dockerfile) (SQL Server 2025 plus Full-Text Search) themselves. Some SQL tests and the CLI tests use the stock image.
- Without Docker these tests fail; they do not skip. The image and the test fixtures pin the same SQL Server update, so change them together.

## Rules that are enforced

- [`Directory.Build.props`](Directory.Build.props): `net10.0`, nullable, warnings as errors, latest recommended analyzers.
- Package versions live only in [`Directory.Packages.props`](Directory.Packages.props), with transitive pinning. A `Version` on a `PackageReference` fails restore (`NU1008`). There are no NuGet lock files; npm and Python use lock files.
- The dacpac is the only source of table DDL; the full-text index is created at runtime ([ADR-0001](docs/adr/adr-0001-database-project-owns-the-schema.md)). `NoEfMigrationsTests` rejects EF migrations and schema-creating calls in the SQL Server provider.
- Tests read the wire manifest: every route in it is mapped, routes that are not built answer `501`, and contract shapes are compared with it. A request option whose feature is not built yet answers `422` on a built route (`501` for `scopes` on session creation); some accept their default value. This does not cover stored configuration: some keys, for example `peer_card.use` and `dream.custom_instructions`, are accepted and stored but not used.
- The CLI and API outputs must carry `THIRD-PARTY-NOTICES.md` and the vendor license files byte for byte (`NoticeTests`). Updating one of those packages means updating the paths too.
- Workflow guards in `eng/ci` and `Nachos.Infra.Tests` check workflow shape and reject unattended Azure commands.

Followed in the code, but not enforced: file-scoped namespaces, `sealed` types by default, Shouldly assertions, test names as `Subject_Behavior` (noted in [`.editorconfig`](.editorconfig)), and versioned prompt files (`Prompts/<name>.v1.md`) next to the feature that uses them.

## Where things are written down

Before you change code, read the matching invariant and ADR.

- [Design spec](docs/superpowers/specs/2026-10-07-nachos-design.md) and [milestone plans](docs/superpowers/plans).
- [Invariants](docs/invariants.md): rules a change must keep.
- [Architecture decision records](docs/adr/README.md).
- [Documentation site](https://brendankowitz.github.io/nachos/), built from `docs/site`.
- Review rules: [REVIEW.md](REVIEW.md) and the [security review instructions](.github/instructions/nachos-security.instructions.md).

## Hard limits

- **Clean room** ([spec section 3](docs/superpowers/specs/2026-10-07-nachos-design.md#3-clean-room-and-licensing-rules)). Do not read or copy Honcho source, SDK or MCP server source, tests or prompt text. The upstream SDKs are black-box test clients only.
- **Licenses.** Check the license of any dependency you add or upgrade against spec section 3. Review enforces this, not tooling.
- **Azure and live models** ([spec 18.3](docs/superpowers/specs/2026-10-07-nachos-design.md#183-azure-deployment-consent-owner-rule-normative)). Agents never run live evals; only the owner dispatches and approves them. Run no command that creates, changes or deletes an Azure resource (a schema publish or image push included), and no `what-if` or preview, unless the owner approved that action and target in an untagged issue or pull request comment. A tagged agent comment never approves. One approval covers one run. Agents never create, store or rotate Azure credentials or repository secrets.
- **SDK exceptions.** Only the owner edits `test/conformance/sdk-exceptions.json`. Agents never add, change or remove an entry. If one seems needed, ask the owner to make the edit. This is stricter than the [M4 plan, Task 8](docs/superpowers/plans/2026-12-11-nachos-m4-dialectic.md#task-8-api-route-auth-client-conformance), which let an agent commit an approved entry.
- **Public repository.** No secrets, real user data, or details of unfixed security problems in commits, issues, pull requests or tests.
- **Never weaken or skip** a test or workflow guard to get a green run.

## Before you hand over a change

1. The Release build passes.
2. The tests for what you touched pass, with both storage providers if the change affects storage. Say what you did not run, for example the Docker suites.
3. A behaviour change has a test that fails without it.
4. A wire, route or option change agrees with the wire manifest and is reflected in the docs.
5. README, `docs/` and the invariants or ADRs are still true. Run the Markdown check if you changed them.
6. The diff holds no secrets, generated output or unrelated edits.
