# Nachos memory evals

The eval harness runs synthetic conversations through Nachos hosted in-process, asks questions about what each peer should
remember, and records the answers, a few memory-quality metrics and the model calls' tokens and cost. It has two parts:

- `Nachos.Evals`: a console app that runs the corpora (`--mode offline` or, owner-gated, `--mode live`) and re-prices a
  recorded run (`report`).
- `Nachos.Evals.Tests`: the corpus checks, the scripted run, the fake-AI smoke, scoring, usage, results-file and live-guard
  tests. They run in CI's portable lane and never touch a network.

**Agents never run live mode.** They never set `NACHOS_EVALS_LIVE_APPROVED`, never dispatch `evals-live.yml` and never create,
store or rotate the credentials it uses. Live runs are the owner's (spec §18.3).

## The corpora

`corpora/*.json`, one file per corpus, named for its `id`. Every person, place and conversation is invented for this harness
and no text comes from a third-party dataset; each file says so in its `authorship` field.

| Corpus | Peers | Sessions | Questions | What it covers |
| --- | --- | --- | --- | --- |
| `household-preferences` | 3 | 3 | 7 | Stated preferences, a peer's allergy, a dated conversation, a fact spread over two sessions, a structured answer with a retry, a peer the observer never met. |
| `team-project` | 4 | 3 | 7 | Ownership, a deadline that moves, a decision spread over two sessions, a structured roster, a session-scoped fact, another peer's working preference, a peer never met. |
| `travel-timeline` | 3 | 4 | 7 | Dates read from a time window, a date that changes, details spread over sessions, a peer's diet, a structured answer with a retry, a peer never met. |
| `cross-session-dreaming` | 2 | 4 | 1 | Early-morning exercise before work, which no single message states: it is spread over separate sessions, and the question carries an offline `dream` script. Compared, not scored: see below. |

A corpus is `{ id, version, description, authorship, peers, sessions, facts, questions }` (checked by `EvalCorpus.Parse`):

- `sessions[].messages[]` are `{ peer, content, created_at }`. The harness makes every speaker of a session a member with
  `observe_others: true` before it appends any message, so every speaker observes every other.
- `facts[]` (`{ observer, observed, text }`) is the gold set for conclusion precision: every durable fact each observer should
  come to hold about each peer.
- `questions[]` are `{ id, observer, target?, session_id?, question, answer, kind, response_format?, answer_values?, offline }`.
  `kind` is `fact`, `temporal`, `cross-session`, `cross-peer`, `structured` (with a `response_format` and gold
  `answer_values`) or `abstention` (the answer is not in the observer's memory). `answer` is the complete reference answer,
  giving everything the question asks for and nothing it does not (for an abstention, why it is not in memory): the live
  judge grades against it, and is told not to require a reference detail the question did not ask for.
- `offline` is the question's deterministic script for the scripted run: `steps[]`, one per model call at the `low` level,
  each `{ role: loop|synthesis|retry, calls?: [{ tool, arguments }], answer? }`, and the `expected` outcome
  (`answer_contains`, the ordered `tool_calls`, and `content: null` for an abstention). `answer_contains` is the offline
  containment string: the scripted answer must contain it, offline scoring checks it, and, except for a structured question,
  the reference `answer` contains it too. A cross-session question may also carry `offline.dream`
  (`{ pattern, premises[] }`): the dream conclusion the scripted dreamer returns and the two or more explicit messages it
  cites: at least two distinct messages, each said by the observed peer (`target`, otherwise the observer) in a session the
  observer also speaks in, so the observer holds it. Together they span at least two sessions; two of them may share one
  (checked by `EvalCorpus.Parse`).

## Running offline

Offline runs need no network and no credentials. There are two checks, and neither is a quality number:

1. **The scripted run** (`OfflineScriptedRunTests`): the real Deriver (on the fake AI) builds each corpus's memory, then each
   question's `offline` script is played by `ScriptedChatClient` through the real dialectic loop, and its expected outcome,
   tool calls and exact token totals per prompt are asserted.

   ```sh
   dotnet test test/evals/Nachos.Evals.Tests
   ```

2. **The fake-AI smoke**: the console app end to end with the fake AI and the deterministic embeddings, proving the harness
   and the results format.

   ```sh
   dotnet run --project test/evals/Nachos.Evals -- --mode offline --corpora-dir test/evals/corpora --levels low --out artifacts/evals
   ```

Command line:

```text
Nachos.Evals --mode offline|live --corpora-dir <dir> [--corpus <id>[,<id>...]] --levels <level>[,<level>...]
             --out <dir> [--pricing <path>]
Nachos.Evals report --results <run-id>.json --pricing <path>
```

- Without `--corpus` every corpus in the directory runs, except that a live run skips a corpus whose every question is an offline `dream` comparison (`cross-session-dreaming`), and `--corpus` naming one in a live run is refused (exit `2`), alone or with others. `--levels` takes any of `minimal`, `low`, `medium`, `high`, `max`;
  every question is asked at every level given.
- Exit codes: `0` succeeded, `1` the run or report failed (message on standard error; in a live run this includes a model
  provider error or timeout or an Azure authentication failure), `2` invalid arguments, `3` live mode refused.
- Configuration comes from environment variables (`AzureOpenAI__Endpoint` is `AzureOpenAI:Endpoint`). The harness's own host
  settings make every Deriver unit due at once and run the worker one unit at a time (`Nachos:Deriver:EligibilityTokens=1`,
  `Nachos:Deriver:MaxAge=00:00:00`, `Worker:MaxConcurrency=1`, short worker and reconciler polls); an environment variable
  overrides any of them.

How a run works: one in-process host (`AddNachos` with the in-memory provider, `AddNachosWorker`) gets a fresh workspace per
corpus. It creates the peers and the sessions with their members, appends every message with its `created_at`, starts the
worker, and waits until the queue has no outstanding work (pending or in progress; a dream not yet due and not leased is not counted, so a future-dated one cannot stall the wait) and nothing is left to embed. It then stops the
worker and the reconciler and waits for them to finish, because the Deriver publishes a batch's dedup sample only after the
commit that drains the queue; the usage recorder stays attached throughout, so the last batch's sample is counted. A timeout,
a dead-lettered work item, or an embedding the reconciler gave up on and marked failed (its text would be missing from vector
reads) fails the run, as soon as it is seen, as does work still outstanding once the worker has stopped. So does a hosted
service (the worker or the reconciler) whose work faults, or is cancelled other than by its stop, or whose stop itself fails: it is seen at the next
poll or when the services stop, and reported by name once every service has stopped; no results are written. Then it asks every
question at every level through `NachosService.ChatAsync` with `include_evidence: true`.

Once the memory is built, a model call that fails does not end the run. The answer gets the verdict `failed` with a
`failure` category (`provider-unavailable`, `provider-error`, `authentication`, `unusable-answer` or
`unreadable-judge-reply`), never the provider's text. A conclusion the judge cannot be asked about is counted in
`conclusion_precision.failed`. Failed ones are left out of accuracy and precision, not counted as wrong. The run exits
`1` only when more than 10% of the answers, or of the conclusion judgments, failed, because the figures left no longer
measure the run; the results are written either way. After each answer the run rewrites `<run-id>.partial.json`, so a
run that stops early keeps what it paid for; a finished run removes it.

### Offline dream comparison

An offline run compares every question that carries `offline.dream` (`DreamComparison.RunAsync`), apart from ordinary scoring:
the question is neither asked at the run's levels nor counted in `metrics`, and a corpus with no other question is not
built for the ordinary run at all, so the ordinary metrics, questions and usage of an offline run are the same whether or
not such a corpus is selected. The corpus still appears in `corpora`. The comparison asks the question twice over the same
memory: a without-dream arm, then, after a manual dream (`EvalHost.DreamAsync`) with scripted models, a with-dream arm. The
models are replayed by a small eval-local client (`ReplayChatClient`) because `Nachos.Testing`, which the tests use, pulls API
and test packages into this console app. The result is the optional `dream_comparisons` of the results JSON, absent when
nothing was compared (so a live run, and results written before comparisons existed, are unchanged), and the section
"Dream comparisons (offline wiring evidence)" of the Markdown. Each comparison lists the premises the scripted dream cites and,
per arm, the conclusions the actual dialectic prefetch held and the evidence of the answer, with the answer's verdict from
`AnswerScorer`.

It is **offline wiring evidence**: it shows that a dream conclusion, with its explicit premises, reaches the prefetch within
the combined ranked/derived cap (10 at `minimal`, 25 otherwise) and is cited in the evidence. It does not measure model
quality, makes no comparison with M4, and says nothing about how often the pattern holds: the corpus's three separated
mornings show that Ravi exercises before work, not how often. `DreamComparison.RunAsync` refuses any mode other than offline,
and a live run neither takes up such a corpus nor accepts it by name. It is exercised by `DreamComparisonTests` and
`DreamComparisonRunTests`.

## Running live (owner only)

Live mode uses Azure OpenAI through `UseAzureOpenAI` and `DefaultAzureCredential`, and `LlmJudge` (prompt
`Prompts/eval-judge.v1.md`) grades each answer that is not scored without it (a `content: null` answer is
scored as offline, and a structured answer that ends as the API's `422` is `incorrect`) and every derived
explicit conclusion. It refuses to start, before building anything, unless `NACHOS_EVALS_LIVE_APPROVED` is
exactly `azure-live`, `AzureOpenAI:Endpoint` is an absolute https URI, and `AzureOpenAI:ChatDeployment` and
`AzureOpenAI:EmbeddingDeployment` are set. Only settings that passed both checks (`LiveSettings`) can select
Azure OpenAI, and the run uses exactly those values.

`AzureOpenAI:ChatDeployment` is the guarded default, not a list of every deployment the run may call: a model profile with
no `Model` of its own is given the chat deployment, but a profile configured with one (`Llm:Profiles:<name>:Model`, from the
run's environment) keeps it, and the agents routed to that profile call that deployment instead. The results record the
guarded deployments in `model_deployments`, and what actually answered in `usage[].model`.

**A live run is public.** This repository is public, so
[any signed-in GitHub user can download](https://docs.github.com/en/actions/how-tos/manage-workflow-runs/download-workflow-artifacts)
the `evals-live-results` artifact, and can read the run's logs. The results hold the answers, the token counts and the
deployment and model names. The logs show the endpoint, the deployment names and the Azure client, tenant and subscription
IDs, because the workflow reads them as variables, which
[GitHub renders unmasked](https://docs.github.com/en/actions/concepts/workflows-and-actions/variables); a failed run can
also print a provider's error message. GitHub
[redacts secrets from workflow logs](https://docs.github.com/en/actions/concepts/security/secrets), without guaranteeing
it, and that does nothing for the files in an artifact. The reviewed workflow reads no secrets, so keeping a value out of
the logs takes storing it as a secret and changing the workflow and its reviewed profile to read it. Use names you are
content to publish.

The owner runs it by dispatching `.github/workflows/evals-live.yml` from `main` (inputs `corpora`, default `all`, and `levels`,
default `low`). Its single job runs in the `azure-live` GitHub environment.

**Before the first dispatch**, the owner sets these protection rules on `azure-live` (repository Settings > Environments >
`azure-live`), and keeps them for every later dispatch. They are what binds a live run (D17):

- **Required reviewers**: the owner, so every job in `azure-live` waits for the owner's approval of that run before it
  starts, and so before any credential is issued. Leave **Prevent self-review** cleared: the owner both dispatches the run
  and approves its job, and with that setting on GitHub refuses the dispatcher's own approval (the run would then need a
  second required reviewer to approve it).
- **Deployment branches and tags**: "Selected branches and tags", with `main` as the only rule, so a job dispatched from any
  other branch or tag cannot use the environment: it fails before it starts, without the environment's variables.
- **Administrator bypass**: off. Clear "Allow administrators to bypass configured protection rules", so that no one, the
  owner and every other repository administrator included, can run a job in `azure-live` past the two rules above.

The workflow's own first step, which refuses any ref but `refs/heads/main`, is not a substitute: it lives in the workflow
revision being dispatched, so a branch that changes the workflow can change the check. Do not dispatch until all three are
in place.

The owner also creates these **environment variables** on `azure-live` (no secret is needed: `azure/login` uses OIDC):

| `azure-live` variable | Used as |
| --- | --- |
| `AZURE_CLIENT_ID` | `azure/login` `client-id` (the federated identity; it needs the Cognitive Services OpenAI User role on the resource) |
| `AZURE_TENANT_ID` | `azure/login` `tenant-id` |
| `AZURE_SUBSCRIPTION_ID` | `azure/login` `subscription-id` |
| `AZURE_OPENAI_ENDPOINT` | `AzureOpenAI__Endpoint` in the run step's environment |
| `AZURE_OPENAI_CHAT_DEPLOYMENT` | `AzureOpenAI__ChatDeployment` in the run step's environment |
| `AZURE_OPENAI_EMBEDDING_DEPLOYMENT` | `AzureOpenAI__EmbeddingDeployment` in the run step's environment |

The run step also sets `NACHOS_EVALS_LIVE_APPROVED: azure-live`; nothing else does. It passes no `--pricing`: the results
directory is uploaded as an artifact, and the owner may price it afterwards (optional; see below).

**Each live run** takes three separate owner acts (spec §18.3), none a substitute for another:

1. **Consent comment.** Before dispatching, post an untagged comment on the issue or PR that names the action (a live eval
   run of `evals-live.yml`) and the target (`azure-live`). It covers that one run; a changed action or target needs a new
   comment. A tagged agent comment never counts.
2. **Dispatch** `.github/workflows/evals-live.yml` from `main` (see above). Only the owner dispatches it.
3. **Approve the waiting job.** The `live` job waits in GitHub for the `azure-live` required reviewer: open the run, choose
   Review deployments, and approve it. The comment is not this approval, and this approval is not the comment.

Only the third act is a GitHub control. The consent comment and the rule that only the owner dispatches are this procedure's
own rules, not enforced by GitHub: anyone with write access can dispatch the workflow, and no check reads the comment. What
GitHub enforces is the environment's rules above, so a dispatch by anyone else still waits for the owner's approval.

Then download the `evals-live-results` artifact, and, if you want a cost, price it (below).

## Pricing a run

Pricing is optional. Prices are the owner's and are never committed; without a pricing file the report
says "not priced". A pricing file maps a model name to its prices per million tokens. The name is matched,
ignoring case, against a usage row's `model` exactly as the run recorded it, with no other lookup: there is
no fallback from that name to a deployment name or alias. A chat row's `model` is the model the response named
(`gen_ai.response.model`; Azure OpenAI usually names the underlying model and version there, not the deployment),
and only when the response named none is it the answering profile's configured model, which in a live run is
the chat deployment unless the profile sets its own. An embeddings row's `model` is likewise the response's model,
else the requested embedding deployment. So read the `model` values from the recorded run's `usage` and price
each of those:

```json
{
  "my-chat-model": { "input_per_million": 2.5, "output_per_million": 10 },
  "my-embedding-model": { "input_per_million": 0.02, "output_per_million": 0 }
}
```

Pass it to a run with `--pricing`, or re-price a recorded run:

```sh
dotnet run --project test/evals/Nachos.Evals -- report --results <run-id>.json --pricing prices.json
```

`report` writes `<run-id>.priced.json` and `<run-id>.priced.md` beside the recorded run and never changes it. A model the file
does not list, "unknown model", a row with any `incomplete_calls`, and a row of unknown completeness (`incomplete_calls: null`)
are reported as not priced. A cost covers measured usage only.

## Results

A run writes `<out>/<run-id>.json` and a Markdown summary `<out>/<run-id>.md`, rendered from the same record. Neither is ever
overwritten. The JSON (snake_case) holds:

- `run_id`, `mode` (`offline` or `live`), `git_sha` (`GITHUB_SHA`, else the working tree's `HEAD`), `started_at`,
  `completed_at`, `corpora` (`id` and `version` of each), `levels`, `prompts` (every prompt id and version the run's chat
  calls carried, such as `dialectic@1`), and `model_deployments` (live: `chat` and `embedding`, the deployments the live
  guard approved; `chat` is the default every profile without its own `Model` uses, not necessarily every deployment the
  run called, which `usage[].model` shows; null offline).
- `metrics`:
  - `accuracy`: `by_level` and `by_kind`, each row `{ key, correct, total, accuracy }`. Offline, an answer is correct by
    normalized containment of its `answer_contains` (every gold value for a structured answer), and an abstention is correct
    exactly when the answer is `content: null`. Live, the judge grades it against the complete reference `answer`.
  - `conclusion_precision`: `{ supported, total, precision }`, the share of derived explicit conclusions the judge found
    supported by the corpus `facts`; null offline.
  - `dedup_ratio_mean`: the mean of the worker's `nachos.dedup.ratio` over the run; null when nothing was committed.
- `usage`: one row per operation, prompt and model, `{ operation, prompt, model, calls, input_tokens, output_tokens, cost,
  incomplete_calls }`.
  `operation: chat` rows are read from every chat span of the run (`gen_ai.usage.*`, attributed to the response's model,
  else the answering profile's configured model, else "unknown model"). The loop's calls count under `dialectic@1`, the
  synthesis and its retry under `dialectic-synthesis@1`, the Deriver's under `deriver@1` and the judge's under
  `eval-judge@1`. `operation: embeddings` rows, one per model with `prompt: null`, count every call of the run's embedding
  generator (the reconciler's, the Deriver's, the dialectic's query embeddings and the startup check's), from its
  `embeddings` spans: input tokens only, attributed to the response's model, else the requested one. `cost` is null when
  not priced. Tokens are what the calls reported: a call whose span has no `gen_ai.usage.input_tokens` (or, for chat, no
  `gen_ai.usage.output_tokens`) adds nothing to them and is counted in `incomplete_calls` instead, and a row with any
  incomplete call is never priced (the summary says "not priced: N calls reported no usage"), because its true usage is
  unknown, not zero. A run recorded before rows named their operation had only chat rows, so `report` reads a row without
  `operation` as `chat`. A run recorded before incomplete calls were counted wrote a missing token count as 0, so `report`
  reads a row without `incomplete_calls` as of unknown completeness (`incomplete_calls: null`) and never prices it (the
  summary says "not priced (completeness unknown)").
- `questions`: one row per question and level, `{ corpus, question, kind, level, verdict, content, evidence, input_tokens,
  output_tokens }`, where `verdict` is `correct`, `incorrect` or `abstained`, `evidence` counts the conclusions, messages and
  tool calls the answer was built from, and the tokens are that question's dialectic calls (null, shown as "unknown", when
  any of them reported no count). A structured answer that still
  does not match its schema after the retry (the API's `422`) is `incorrect` with no content.
