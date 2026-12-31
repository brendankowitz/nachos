# ADR-0006: One visibility policy for every memory read

## Status

Accepted. Date: 2026-10-07 (the design spec's date). Extracted from the design spec.

## Context

Memory is read in many places: representations, peer cards, context, summaries, search, chat prompts and agent tools. A small
check inside each new endpoint or tool looks harmless.

The spec's cross-check also notes an independent report that Honcho scopes peer cards inconsistently in peer chat. The policy's
peer card rule avoids that.

## Decision

`VisibilityPolicy` decides what one request may read from memory: conclusions, peer cards, summaries, message search, and the
messages in a session context. Every such read passes through it, including the reads that feed chat and dreams. The exemptions
are listed below. The routes that list one session's messages, or get one by id, name that session in the path, and route
authorization decides who may call them. New features use the policy and may add rules to it. They never add a parallel check.

A dream starts from the unrestricted policy, because its agents read as the observer and not on behalf of a caller.

With a session allowlist, the policy shows only:

- explicit conclusions stated in an allowed session;
- messages and summaries of an allowed session.

Peer cards are left out, because a card combines all sessions and cannot be attributed to the allowed ones.

A scope's view (`ForScope`) holds the messages and explicit conclusions of the scope's member sessions and what the scope's
observer derived from them. The store applies it, in the statement that reads the row. The scope's peer card is shown only
while no removal is outstanding.

## What must stay true

- An empty allowlist shows nothing. It never means "no restriction".
- Narrowing a policy (`Narrow`) can only remove access.
- Conclusion lists and queries, and message searches, apply the policy twice: the store query is narrowed (`Restrict`,
  `RestrictMessages`), and each returned row is checked again (`Allows`). Narrowing in the store keeps their totals and page sizes
  correct. A lookup by id or by source checks the returned rows.
- A request that names a scope reads that scope's view, or is refused. It is never read without its restriction.
- A method that reads the conclusion, peer card, message search or summary store takes a `VisibilityPolicy`.
  `ArchitectureTests.MemoryReads_RequireVisibilityPolicy` checks the compiled code, with a short list of exemptions for the
  deriver's deduplication and the summarizer.

## Consequences

A new read path takes the policy as a parameter. Add a negative test that proves hidden data stays hidden. Changing the
exemption list in the architecture test changes this decision, so it needs the same review.

## Sources

- Spec: [11.8 Visibility policy](../superpowers/specs/2026-10-07-nachos-design.md#118-visibility-policy-δ-centralized) and
  [5. Cross-check](../superpowers/specs/2026-10-07-nachos-design.md#5-cross-check-against-the-independent-astra-mapping) (scope visibility row).
- Code: [`VisibilityPolicy`](../../src/Nachos.Core/Memory/VisibilityPolicy.cs),
  [`HybridSearchService`](../../src/Nachos.Core/Search/HybridSearchService.cs),
  [`ConclusionService`](../../src/Nachos.Core/Memory/ConclusionService.cs).
- Tests: [`ArchitectureTests`](../../test/Nachos.Architecture.Tests/ArchitectureTests.cs),
  [`VisibilityNegativeTests`](../../test/Nachos.Core.Tests/Memory/VisibilityNegativeTests.cs),
  [`ScopeViewContractTests`](../../test/Nachos.Testing/ScopeViewContractTests.cs),
  [`SearchVisibilityNegativeTests`](../../test/Nachos.Core.Tests/Search/SearchVisibilityNegativeTests.cs),
  [`DialecticVisibilityNegativeTests`](../../test/Nachos.Core.Tests/Dialectic/DialecticVisibilityNegativeTests.cs).
