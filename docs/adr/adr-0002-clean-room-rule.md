# ADR-0002: Clean-room rule for Honcho

## Status

Accepted. Date: 2026-10-07 (the design spec's date). Extracted from the design spec.

## Context

Nachos offers an API that is mostly compatible with Honcho v3. When behavior is unclear, reading Honcho's source looks like
the fastest answer. Honcho is licensed under AGPL-3.0 and Nachos under MIT. The spec notes that writing in another language
is not a licensing boundary.

## Decision

- People and agents who build Nachos do not read Honcho source: its server, its SDKs or its MCP server.
- They work from the Nachos spec, Honcho's public documentation and OpenAPI description, and the behavior seen by running
  Honcho and its SDKs.
- No prompt text is copied. Every Nachos prompt is written from the requirements in the spec.
- Route paths, JSON field names, header names, JWT claim names and default numbers may match. The spec treats them as facts.
- The upstream SDKs are used only as external test clients. They are installed from their package registries, never copied
  into this repository.

## What must stay true

- Every prompt file carries an authorship note. `DialecticPromptTests` checks the note in the two dialectic prompts. No test
  covers the notes in the other prompt files directly.
- Honcho's raw OpenAPI document is never committed. Only a generated manifest of interface facts is, in
  `test/contracts/honcho-v3-wire.json`. The generator leaves out descriptions, examples and other prose.
- The spec's research appendix cites Honcho source lines as evidence for the author of the spec. It is not guidance for
  implementers.

## Consequences

Some questions about compatibility take longer, because they need public documentation or a black-box test. When neither
gives an answer, choose the behavior and record it as a deviation in the spec. Do not settle it by reading the source.

## Sources

- Spec: [3. Clean-room and licensing rules](../superpowers/specs/2026-10-07-nachos-design.md#3-clean-room-and-licensing-rules),
  [9.4 Intentional deviations](../superpowers/specs/2026-10-07-nachos-design.md#94-intentional-deviations-δ-summary) and row R4 of
  [21. Risks and open questions](../superpowers/specs/2026-10-07-nachos-design.md#21-risks-and-open-questions).
- Code: the `Prompts` folders under `src/Nachos.Core`, for example
  [`deriver.v1.md`](../../src/Nachos.Core/Deriver/Prompts/deriver.v1.md);
  [`Export-WireManifest.ps1`](../../eng/contracts/Export-WireManifest.ps1);
  [the wire manifest](../../test/contracts/honcho-v3-wire.json).
- Tests: [`DialecticPromptTests`](../../test/Nachos.Core.Tests/Dialectic/DialecticPromptTests.cs).
