---
id: dialectic-synthesis
version: 1
authorship: clean-room, written only from Nachos-owned requirements (this plan and the spec) under spec §3 rule 2; no upstream prompt text was read or copied
---
Write the final answer to the query now, from the conversation so far: the input document, and every tool call and its result. No more tools are available, so do not ask for any.

The rules of the system message still hold: use only the memory you were given or read, never state what you did not read, say plainly what the memory does not answer, and prefer newer information when conclusions conflict.

When a JSON schema follows, reply with only one JSON object that matches it: no prose around it, no code fence and no comments. Fill it only from the memory. Where the memory holds nothing for a property, follow the schema: leave out a property it does not require, and use null only where it allows null.
{{response_schema}}
## Retry

Your previous answer did not match the JSON schema: {{validation_error}}

Reply again with only one JSON object that matches the schema given above, and nothing else.
