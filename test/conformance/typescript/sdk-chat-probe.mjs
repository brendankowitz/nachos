// Task 8 Step 0: black-box probe of the pinned @honcho-ai/sdk 2.5.1's documented chat calls.
//
// Not collected by `node --test` (the name matches none of its default patterns). Re-run it when the SDK pin moves,
// from a directory where `@honcho-ai/sdk` resolves (`npm ci` in test/conformance/typescript):
//
//   node sdk-chat-probe.mjs      # JSON report on stdout
//
// The probe starts its own loopback fixture server on an ephemeral port, points the unmodified SDK at it and calls only
// what the public Chat and Evidence pages show. It never contacts a Nachos host, Azure or a model. A call is
// fixture-confirmed when the SDK exposes it, sends `POST /v3/workspaces/{w}/peers/{p}/chat` with the documented body and
// returns what the canned answer gives; each report entry states the reason.
//
// No SDK source was read. Each call below comes from an example on a public Honcho docs page; the quoted snippet is the
// shape the page shows (as recorded in the M4 plan's Global Constraints):
//
// - chat: Chat page, Basic Usage, https://honcho.dev/docs/v3/documentation/features/chat#basic-usage:
//   "`const answer = await peer.chat(query);`".
// - chat_stream: Chat page, same URL: "`peer.chat(query, { stream: true })` then `responseStream.iter_text()`".
// - chat_structured: Chat page, same URL: "`peer.chat(query, { responseFormat: ... })`".
// - chat_evidence: Chat page, same URL: "`peer.chat("...", { includeEvidence: true })` returning `{ content, evidence }`".
// - chat_stream_evidence: Evidence page, https://honcho.dev/docs/v3/documentation/features/advanced/evidence:
//   "`peer.chatStream("...", { includeEvidence: true })`" (the plan quotes no TypeScript drain/`.evidence` read; the
//   probe reads `.evidence` after draining and reports whether that holds).
//
// observe() is informational and confirms nothing; its neighbouring variants are not documented calls.
import { createServer } from 'node:http';
import { Honcho } from '@honcho-ai/sdk';

const WORKSPACE = 'probe-ws';
const PEER = 'alice';
const QUERY = 'What does alice like?';
const ANSWER_PARTS = ['canned ', 'answer'];
const ANSWER = ANSWER_PARTS.join('');
const SCHEMA = { type: 'object', properties: { answer: { type: 'string' } }, required: ['answer'] };
const STRUCTURED_ANSWER = '{"answer":"canned"}';
const NOW = '2026-01-01T00:00:00Z';
const EVIDENCE = {
  conclusions: [
    { id: 'c1', content: 'alice likes tea', created_at: NOW, level: 'explicit', observed_id: PEER, observer_id: PEER, session_id: null, source_ids: [] },
  ],
  messages: [{ id: 'm1', session_id: 's1', peer_id: PEER, created_at: NOW }],
  tool_calls: [{ tool_name: 'search_memory', tool_input: { query: 'tea' } }],
  reasoning_trace_id: null,
};

const requests = [];

function fixtureServer() {
  return createServer((req, res) => {
    const chunks = [];
    req.on('data', (c) => chunks.push(c));
    req.on('end', () => {
      const raw = Buffer.concat(chunks).toString('utf8');
      let body = null;
      if (raw) {
        try { body = JSON.parse(raw); } catch { body = { unparseable: raw }; }
      }
      const path = req.url.split('?')[0];
      requests.push({ method: req.method, path, body });
      const json = (payload, status = 200) => {
        const data = JSON.stringify(payload);
        res.writeHead(status, { 'Content-Type': 'application/json', 'Content-Length': Buffer.byteLength(data) });
        res.end(data);
      };
      if (req.method === 'POST' && path.endsWith('/chat')) {
        const b = body ?? {};
        const evidence = b.include_evidence ? { evidence: EVIDENCE } : {};
        const structured = Boolean(b.response_format);
        if (!b.stream) return json({ content: structured ? STRUCTURED_ANSWER : ANSWER, ...evidence });
        const parts = structured ? [STRUCTURED_ANSWER] : ANSWER_PARTS;
        const frames = [...parts.map((p) => ({ delta: { content: p }, done: false })), { done: true, ...evidence }];
        const data = frames.map((f) => `data: ${JSON.stringify(f)}\n\n`).join('');
        res.writeHead(200, { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-cache', 'Content-Length': Buffer.byteLength(data) });
        return res.end(data);
      }
      if (path.includes('/peers')) {
        return json({ id: PEER, uid: 'u-peer', workspace_id: WORKSPACE, metadata: {}, configuration: {}, created_at: NOW });
      }
      if (path.includes('/workspaces')) {
        return json({ id: WORKSPACE, uid: 'u-ws', metadata: {}, configuration: {}, created_at: NOW });
      }
      return json({ detail: 'fixture: unknown route' }, 404);
    });
  });
}

// JSON-comparable view of an SDK return value (Dates become the canned ISO form).
function plain(value) {
  return JSON.parse(JSON.stringify(value, (_k, v) => (v instanceof Date ? v.toISOString().replace(/\.\d+Z$/, 'Z') : v)));
}

function subset(expected, got) {
  if (Array.isArray(expected)) {
    return Array.isArray(got) && expected.length === got.length && expected.every((e, i) => subset(e, got[i]));
  }
  if (expected && typeof expected === 'object') {
    return got && typeof got === 'object' && Object.entries(expected).every(([k, v]) => subset(v, got[k]));
  }
  return expected === got;
}
const evidenceMatches = (actual) => subset(EVIDENCE, plain(actual ?? null));

const chatRequests = () => requests.filter((r) => r.path.endsWith('/chat'));

function checkRequest(sent, expectStream, extra) {
  if (sent.length !== 1) return [`${sent.length} chat requests sent (expected exactly 1)`];
  const [r] = sent;
  const problems = [];
  const path = `/v3/workspaces/${WORKSPACE}/peers/${PEER}/chat`;
  if (r.method !== 'POST' || r.path !== path) problems.push(`sent ${r.method} ${r.path}, expected POST ${path}`);
  const body = r.body ?? {};
  if (body.query !== QUERY) problems.push(`body.query = ${JSON.stringify(body.query)}`);
  if (Boolean(body.stream) !== expectStream) problems.push(`body.stream = ${JSON.stringify(body.stream)}, expected ${expectStream}`);
  for (const [k, v] of Object.entries(extra)) {
    if (JSON.stringify(body[k]) !== JSON.stringify(v)) problems.push(`body.${k} = ${JSON.stringify(body[k])}, expected ${JSON.stringify(v)}`);
  }
  return problems;
}

// `act()` performs the whole SDK interaction and returns what the SDK gave; `verify(result)` lists return problems.
async function runCall(call, invocation, expectStream, extra, act, verify) {
  requests.length = 0;
  const entry = { sdk: 'typescript', call, invocation, exposed: true };
  let result;
  let problems = [];
  try {
    result = await act();
  } catch (error) {
    entry.error = `${error?.name ?? 'Error'}: ${error?.message ?? error}`;
    problems = [`call raised ${entry.error}`];
  }
  const sent = chatRequests();
  if (entry.error && sent.length === 0) entry.exposed = false; // failed before any request left the SDK
  entry.requests = sent;
  if (!entry.error) {
    problems = [...checkRequest(sent, expectStream, extra), ...verify(result)];
    entry.return = plain(result);
  }
  entry.confirmed = problems.length === 0;
  entry.reason = problems.length === 0 ? 'request has the documented shape and the return is the canned answer' : problems.join('; ');
  return entry;
}

const want = (expected) => (got) => (got === expected ? [] : [`returned ${JSON.stringify(got)}, expected ${JSON.stringify(expected)}`]);

async function drain(stream) {
  // The documented reader is `iter_text()`; its absence is itself a finding.
  if (typeof stream?.iter_text !== 'function') {
    throw new TypeError(`stream.iter_text is not a function (typeof ${typeof stream?.iter_text})`);
  }
  let text = '';
  for await (const part of stream.iter_text()) text += part;
  return text;
}

async function probe(peer) {
  const out = [];
  out.push(await runCall('chat', 'peer.chat(query)', false, {}, () => peer.chat(QUERY), want(ANSWER)));
  out.push(await runCall('chat_stream', 'peer.chat(query, { stream: true }) read with iter_text()', true, {},
    async () => drain(await peer.chat(QUERY, { stream: true })), want(ANSWER)));
  out.push(await runCall('chat_structured', 'peer.chat(query, { responseFormat: <JSON schema object> })', false,
    { response_format: SCHEMA }, () => peer.chat(QUERY, { responseFormat: SCHEMA }), want(STRUCTURED_ANSWER)));
  out.push(await runCall('chat_evidence', 'peer.chat(query, { includeEvidence: true }) -> { content, evidence }', false,
    { include_evidence: true },
    async () => { const r = await peer.chat(QUERY, { includeEvidence: true }); return { content: r.content, evidence: r.evidence }; },
    (got) => [...(got.content === ANSWER ? [] : [`content ${JSON.stringify(got.content)}`]),
              ...(evidenceMatches(got.evidence) ? [] : [`evidence ${JSON.stringify(plain(got.evidence))}`])]));
  out.push(await runCall('chat_stream_evidence',
    'peer.chatStream(query, { includeEvidence: true }), drained by ordinary iteration, then .evidence', true,
    { include_evidence: true },
    async () => {
      const s = await peer.chatStream(QUERY, { includeEvidence: true });
      let text = '';
      for await (const part of s) text += part; // ordinary iteration drains it; evidence is read after draining
      return { text, evidence: s.evidence };
    },
    (got) => [...(got.text === ANSWER ? [] : [`text ${JSON.stringify(got.text)}`]),
              ...(evidenceMatches(got.evidence) ? [] : [`evidence ${JSON.stringify(plain(got.evidence))}`])]));
  return out;
}

// Informational only, never confirms a call: public property names of a returned stream and whether plain async
// iteration drains it. Nothing here is listed in sdk-expected-calls.json.
async function observe(peer) {
  const out = [];
  const cases = [
    ['peer.chat(query, { stream: true }) iterated with for await', () => peer.chat(QUERY, { stream: true })],
    ['peer.chatStream(query) iterated with for await', () => peer.chatStream(QUERY)],
    ['peer.chatStream(query, { includeEvidence: true }) iterated with for await, then .evidence', () => peer.chatStream(QUERY, { includeEvidence: true })],
  ];
  for (const [invocation, make] of cases) {
    requests.length = 0;
    const item = { informational: true, invocation };
    try {
      const stream = await make();
      if (typeof stream === 'string') {
        item.returned_type = 'string';
        item.text = stream;
        item.requests = chatRequests();
        out.push(item);
        continue;
      }
      item.public_members = [...new Set([...Object.keys(stream), ...Object.getOwnPropertyNames(Object.getPrototypeOf(stream))])]
        .filter((n) => n !== 'constructor' && !n.startsWith('_')).sort();
      let text = '';
      for await (const part of stream) text += typeof part === 'string' ? part : JSON.stringify(part);
      item.text = text;
      item.evidence = 'evidence' in stream ? plain(stream.evidence) : undefined;
    } catch (error) {
      item.error = `${error?.name ?? 'Error'}: ${error?.message ?? error}`;
    }
    item.requests = chatRequests();
    out.push(item);
  }
  return out;
}

const server = fixtureServer();
await new Promise((resolve) => server.listen(0, '127.0.0.1', resolve));
const url = `http://127.0.0.1:${server.address().port}`;
try {
  const client = new Honcho({ baseURL: url, workspaceId: WORKSPACE, apiKey: 'probe-key', timeout: 10_000 });
  const peer = await client.peer(PEER);
  const report = { sdk: 'typescript', package: '@honcho-ai/sdk', fixture_url: url, calls: await probe(peer), observations: await observe(peer) };
  process.stdout.write(`${JSON.stringify(report, null, 2)}\n`);
} finally {
  server.close();
  server.closeAllConnections?.();
}
