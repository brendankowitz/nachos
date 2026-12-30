# ADR-0005: Nachos owns its tool loops

## Status

Accepted. Date: 2026-12-11 (the M4 plan's date). Extracted from the M4 plan and the design spec. The M5 plan, dated 2026-12-17,
applied the same decision to dreams.

## Context

The original request named Microsoft Agent Framework for the agent layer. Nachos builds on `Microsoft.Extensions.AI`, which
also has a ready-made tool loop, `FunctionInvokingChatClient`. Replacing the hand-written loops with either one looks like an
easy cleanup.

## Decision

Nachos runs its own loops over `IChatClient`, with plain `AIFunction` tools. It uses neither Agent Framework nor
`FunctionInvokingChatClient`. The spec records these reasons, checked in `Microsoft.Extensions.AI` 10.10.0:

- At its iteration limit, `FunctionInvokingChatClient` makes one more model call itself, without tools. Nachos needs a separate
  final call that can stream and stays on the same provider.
- It returns all turns in one response. Nachos measures each round and admits it against a token budget.
- It turns a tool's exception into a result for the model, until too many rounds in a row fail. In chat, an unexpected tool
  exception must fail the request.
- Agent Framework's `ChatClientAgent` wraps the same client. Chat keeps no state between requests, so an agent type adds
  nothing. It would also add packages that need a license review.

Chat and dreams have separate loops. The M5 plan judged two small loops cheaper than one generic loop, because their needs differ:
dreams stage changes and have a hard round cap, and they do not stream.

## What must stay true

- Model input is charged to the request's or run's `InputBudget` before it is sent.
- After the first successful call, a request stays on the provider that answered (`FallbackPin`). `FallbackChatClientTests`
  covers this.
- One model reply runs at most the configured number of tool calls (`Dialectic:MaxToolCallsPerRound`,
  `Dream:MaxToolCallsPerRound`). A call over the limit, or after a result was cut because the budget ran out, gets a fixed error
  and does not run. No call of a reply that the provider's content filter stopped runs.
- A tool's argument error goes back to the model. Any other tool exception leaves the loop.
- In a dream, transient provider failures leave the loop unchanged, so the queue can release the work without charging an attempt.
- Tools stay plain `AIFunction`s, which keeps a later move to an agent framework possible.

`DialecticToolLoopTests` covers tool errors, exceptions and the call limit in chat. `DreamAgentLoopTests` covers the round cap, the
call limit, the budget and transient failures in dreams. No test forbids the framework packages directly.

## Consequences

Nachos maintains the loop code, and gets no framework features for free. If a newer library version removes the reasons
above, write a new record before replacing a loop.

## Sources

- Spec: [11.1 LLM layer](../superpowers/specs/2026-10-07-nachos-design.md#111-llm-layer).
- Plans: M4 [divergences D1, D12 and D22](../superpowers/plans/2026-12-11-nachos-m4-dialectic.md#spec-vs-code-divergences-resolved-by-this-plan); M5 [reuse decisions](../superpowers/plans/2026-12-17-nachos-m5-dreaming.md#interfaces-and-seams-contract-for-all-tasks).
- Code: [`DialecticService`](../../src/Nachos.Core/Dialectic/DialecticService.cs) (`RunToolLoopAsync`),
  [`BoundDialecticTool`](../../src/Nachos.Core/Dialectic/Tools/BoundDialecticTool.cs),
  [`DreamAgentLoop`](../../src/Nachos.Core/Dreaming/DreamAgentLoop.cs),
  [`FallbackPin`](../../src/Nachos.Core/Llm/FallbackPin.cs).
- Tests: [`DreamAgentLoopTests`](../../test/Nachos.Core.Tests/Dreaming/DreamAgentLoopTests.cs),
  [`DialecticToolLoopTests`](../../test/Nachos.Core.Tests/Dialectic/DialecticToolLoopTests.cs),
  [`FallbackChatClientTests`](../../test/Nachos.Core.Tests/Llm/FallbackChatClientTests.cs).
