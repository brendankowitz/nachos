// Smoke conformance: the unmodified @honcho-ai/sdk, used through its documented API, against a running Nachos.
// Configured only by the environment file that eng/conformance/start-nachos-for-conformance.sh (Linux/macOS) or
// eng/conformance/Start-NachosForConformance.ps1 (Windows) writes; `--run` / `-Run` exports it. To run by hand in bash:
// `set -a; . <file>; set +a; npm ci; npm test`.
import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';
import { test as nodeTest } from 'node:test';
import { AuthenticationError, Honcho } from '@honcho-ai/sdk';
import { loadExpectedCalls, sdkOrRaw, writeRecord } from './sdk-exceptions.mjs';

const env = process.env;
for (const name of ['NACHOS_BASE_URL', 'NACHOS_ADMIN_KEY']) {
  if (!env[name]) {
    throw new Error(`${name} is not set: run eng/conformance/start-nachos-for-conformance.sh --run`);
  }
}
const authMode = env.NACHOS_AUTH_MODE ?? 'disabled';
const authWorkspace = env.NACHOS_AUTH_WORKSPACE ?? 'conformance-auth';
const authPeer = env.NACHOS_AUTH_PEER ?? 'member';

const client = (workspaceId, { apiKey = env.NACHOS_ADMIN_KEY, ...options } = {}) =>
  new Honcho({ baseURL: env.NACHOS_BASE_URL, workspaceId, apiKey, timeout: 10_000, ...options });

// One named record per smoke scenario that passed, so the CI gate requires each by name, not by a count that the
// harness's own tests also feed.
const test = (name, ...rest) => {
  const scenario = rest.pop();
  nodeTest(name, ...rest, async (t) => {
    await scenario(t);
    writeRecord({ record: 'SMOKE', sdk: 'typescript', scenario: name });
  });
};

// A fresh workspace per test: scenarios never see each other's rows.
const freshWorkspace = () => `ts-${randomUUID().replaceAll('-', '').slice(0, 12)}`;

test('workspace get-or-create and metadata', async () => {
  const honcho = client(freshWorkspace());
  // The SDK creates the workspace lazily on the first call, so the first metadata read is the get-or-create.
  assert.deepEqual(await honcho.getMetadata(), {});
  await honcho.setMetadata({ owner: 'conformance', n: 1 });
  assert.deepEqual(await honcho.getMetadata(), { owner: 'conformance', n: 1 });
  await honcho.setMetadata({ n: 2 });
  assert.deepEqual(await honcho.getMetadata(), { n: 2 });
});

test('peer get-or-create and metadata', async () => {
  const honcho = client(freshWorkspace());
  const created = await honcho.peer('alice', { metadata: { role: 'user' } });
  assert.equal(created.id, 'alice');
  const again = await honcho.peer('alice');
  assert.equal(again.id, 'alice');
  assert.deepEqual(await again.getMetadata(), { role: 'user' });
  await again.setMetadata({ role: 'admin', n: 3 });
  assert.deepEqual(await (await honcho.peer('alice')).getMetadata(), { role: 'admin', n: 3 });
});

test('session get-or-create and metadata', async () => {
  const honcho = client(freshWorkspace());
  const created = await honcho.session('s1', { metadata: { topic: 'intro' } });
  assert.equal(created.id, 's1');
  const again = await honcho.session('s1');
  assert.deepEqual(await again.getMetadata(), { topic: 'intro' });
  await again.setMetadata({ topic: 'budget' });
  assert.deepEqual(await (await honcho.session('s1')).getMetadata(), { topic: 'budget' });
});

test('list auto-paginates over 25 sessions', async () => {
  const honcho = client(freshWorkspace());
  const expected = new Set(Array.from({ length: 25 }, (_, n) => `s${String(n).padStart(2, '0')}`));
  for (const id of expected) {
    await honcho.session(id, { metadata: { batch: 'b1' } });
  }

  const page = await honcho.sessions({ filters: { metadata: { batch: 'b1' } }, size: 10 });
  assert.deepEqual([page.total, page.pages, page.items.length], [25, 3, 10]);
  // Iterating the page follows the remaining pages on its own.
  const seen = new Set();
  for await (const session of page) {
    seen.add(session.id);
  }
  assert.deepEqual(seen, expected);

  // This SDK's unfiltered list is accepted by Nachos, as honcho-ai 2.5.1's empty-body list is (test_list_without_filters).
  assert.deepEqual((await honcho.sessions()).items.length, 25);
  assert.ok((await honcho.workspaces()).total >= 1);
});

test('session peers add, set and remove; peer configuration get and set', async () => {
  const honcho = client(freshWorkspace());
  const [alice, bob, carol] = await Promise.all(['alice', 'bob', 'carol'].map((id) => honcho.peer(id)));
  const session = await honcho.session('s1');
  const members = async () => new Set((await session.peers()).map((peer) => peer.id));

  await session.addPeers([alice, bob]);
  assert.deepEqual(await members(), new Set(['alice', 'bob']));
  await session.setPeers([bob, carol]);
  assert.deepEqual(await members(), new Set(['bob', 'carol']));
  await session.removePeers([bob]);
  assert.deepEqual(await members(), new Set(['carol']));

  // Peer-level configuration.
  assert.equal((await alice.getConfiguration()).observeMe ?? null, null);
  await alice.setConfiguration({ observeMe: false });
  assert.equal((await alice.getConfiguration()).observeMe, false);

  // Session-level peer configuration.
  await session.addPeers([alice]);
  await session.setPeerConfiguration(alice, { observeOthers: true });
  assert.equal((await session.getPeerConfiguration(alice)).observeOthers, true);
  await session.setPeerConfiguration(alice, { observeMe: false });
  assert.equal((await session.getPeerConfiguration(alice)).observeMe, false);
});

test('batch messages: create, list, get and metadata update', async () => {
  const honcho = client(freshWorkspace());
  const alice = await honcho.peer('alice');
  const session = await honcho.session('s1');
  await session.addPeers([alice]);

  const created = await session.addMessages(
    Array.from({ length: 20 }, (_, n) => alice.message(`message ${n}`, { metadata: { n } })),
  );
  assert.deepEqual(created.map((m) => m.content), Array.from({ length: 20 }, (_, n) => `message ${n}`));
  assert.equal(new Set(created.map((m) => m.id)).size, 20);

  const listed = await (await session.messages({ size: 7 })).toArray();
  assert.deepEqual(new Set(listed.map((m) => m.id)), new Set(created.map((m) => m.id)));

  const fetched = await session.getMessage(created[3].id);
  assert.deepEqual([fetched.id, fetched.content, fetched.peerId], [created[3].id, 'message 3', 'alice']);

  await session.updateMessage(created[3].id, { edited: true });
  assert.deepEqual((await session.getMessage(created[3].id)).metadata, { edited: true });
});

test('conclusions: create, list, get and delete', async () => {
  const honcho = client(freshWorkspace());
  const [alice, bob] = await Promise.all(['alice', 'bob'].map((id) => honcho.peer(id)));
  const session = await honcho.session('s1');
  await session.addPeers([alice, bob]);
  const aboutBob = alice.conclusionsOf('bob');

  const created = await aboutBob.create([
    { content: 'Bob prefers dark mode', sessionId: 's1' },
    { content: 'Bob works at Acme', sessionId: 's1' },
  ]);
  assert.deepEqual(created.map((c) => c.content), ['Bob prefers dark mode', 'Bob works at Acme']);
  const ids = async (view) => {
    const page = await view.list();
    const seen = [];
    for await (const conclusion of page) {
      seen.push(conclusion.id);
    }
    return seen;
  };
  assert.deepEqual(new Set(await ids(aboutBob)), new Set(created.map((c) => c.id)));
  assert.deepEqual(await ids(alice.conclusions), []);

  assert.equal((await aboutBob.get(created[0].id)).content, 'Bob prefers dark mode');
  await aboutBob.delete(created[0].id);
  assert.deepEqual(await ids(aboutBob), [created[1].id]);
});

test('conclusions: semantic query', async () => {
  // The conformance host runs the offline fake AI: its deterministic embeddings put identical text at distance 0, so the
  // query that repeats a conclusion verbatim must rank it first. That checks the wire shape and the embed-on-create path,
  // not retrieval quality.
  const honcho = client(freshWorkspace());
  const [alice, bob] = await Promise.all(['alice', 'bob'].map((id) => honcho.peer(id)));
  const session = await honcho.session('s1');
  await session.addPeers([alice, bob]);
  const aboutBob = alice.conclusionsOf('bob');
  const created = await aboutBob.create([
    { content: 'Bob prefers dark mode', sessionId: 's1' },
    { content: 'Bob works at Acme', sessionId: 's1' },
  ]);

  const found = await aboutBob.query('Bob works at Acme', 2);
  assert.equal(found[0].id, created[1].id);
  assert.equal(found[0].content, 'Bob works at Acme');
  assert.ok(found.length <= 2);
  assert.deepEqual(await alice.conclusions.query('Bob works at Acme'), []);
});

test('peer card get and set', async () => {
  const honcho = client(freshWorkspace());
  const alice = await honcho.peer('alice');
  // @honcho-ai/sdk 2.5.1 sends PUT P/card without creating the target first, and Nachos answers 404 for a missing
  // target (open parity question, spec §9.3), so the target is created explicitly.
  await honcho.peer('bob');

  assert.equal(await alice.getCard(), null);
  assert.deepEqual(await alice.setCard(['Likes TypeScript', 'Lives in NYC']), ['Likes TypeScript', 'Lives in NYC']);
  await alice.setCard(['Works at Acme'], 'bob');
  assert.deepEqual(await alice.getCard(), ['Likes TypeScript', 'Lives in NYC']);
  assert.deepEqual(await alice.getCard('bob'), ['Works at Acme']);
});

test('idempotent replay returns the same batch', async () => {
  // @honcho-ai/sdk takes extra request headers per client (`defaultHeaders`), so a dedicated client replays one batch
  // under one Idempotency-Key. Spec 9.1: the replay returns the stored response and performs no second mutation.
  const honcho = client(freshWorkspace(), { defaultHeaders: { 'Idempotency-Key': `ts-${randomUUID()}` } });
  const alice = await honcho.peer('alice');
  const session = await honcho.session('s1');
  await session.addPeers([alice]);

  const batch = Array.from({ length: 3 }, (_, n) => alice.message(`replayed ${n}`));
  const first = await session.addMessages(batch);
  const second = await session.addMessages(batch);

  assert.deepEqual(second.map((m) => m.id), first.map((m) => m.id));
  assert.equal((await (await session.messages()).toArray()).length, 3);

  // Contrast: without the header the same batch is stored twice (spec 9.1: such requests behave exactly like Honcho),
  // so the assertions above are not satisfied by a server that merely ignores repeated batches.
  const plain = client(freshWorkspace());
  const plainAlice = await plain.peer('alice');
  const plainSession = await plain.session('s2');
  await plainSession.addPeers([plainAlice]);
  const unkeyed = Array.from({ length: 3 }, (_, n) => plainAlice.message(`unkeyed ${n}`));
  const unkeyedFirst = await plainSession.addMessages(unkeyed);
  const unkeyedSecond = await plainSession.addMessages(unkeyed);
  assert.equal(new Set([...unkeyedFirst, ...unkeyedSecond].map((m) => m.id)).size, 6);
  assert.equal((await (await plainSession.messages()).toArray()).length, 6);
});

test('session context and search', async () => {
  const honcho = client(freshWorkspace());
  const [alice, bob] = await Promise.all(['alice', 'bob'].map((id) => honcho.peer(id)));
  const session = await honcho.session('s1');
  await session.addPeers([alice, bob]);
  const contents = ['I like green tea', 'The train was late', 'See you tomorrow'];
  await session.addMessages([alice.message(contents[0]), bob.message(contents[1]), alice.message(contents[2])]);

  // Three messages are under every summary threshold, so the context is the messages alone, oldest first.
  const context = await session.context({ summary: true, tokens: 2000 });
  assert.deepEqual(context.messages.map((m) => m.content), contents);
  assert.equal(context.summary ?? null, null);

  // The conformance host is in-memory, where lexical search sees a message as soon as it is stored (on SQL the full-text
  // index populates asynchronously). Vector matches may add other messages, so only membership is checked.
  assert.ok(Array.from(await session.search('green tea'), (m) => m.content).includes(contents[0]));
  assert.ok(Array.from(await bob.search('green tea'), (m) => m.content).includes(contents[0]));
});

test('session delete is accepted and blocks writes', async () => {
  const workspaceId = freshWorkspace();
  const honcho = client(workspaceId);
  const alice = await honcho.peer('alice');
  const doomed = await honcho.session('s1');
  await doomed.addPeers([alice]);
  await doomed.addMessages([alice.message('soon gone')]);
  const kept = await honcho.session('s2');
  await kept.addPeers([alice]);

  // 202 with no body: the SDK call resolves.
  await doomed.delete();

  // Plain fetch, because the SDK handles re-create a session on first use. A write under the deleted session is a 409
  // while its job runs, or a 404 once the job has removed it.
  const base = `${env.NACHOS_BASE_URL}/v3/workspaces/${workspaceId}`;
  const headers = { Authorization: `Bearer ${env.NACHOS_ADMIN_KEY}`, 'Content-Type': 'application/json' };
  const late = await fetch(`${base}/sessions/s1/messages`, {
    method: 'POST',
    headers,
    body: JSON.stringify({ messages: [{ content: 'late', peer_id: 'alice' }] }),
  });
  assert.ok([404, 409].includes(late.status), `expected 404 or 409, got ${late.status}`);
  const jobs = await fetch(`${base}/jobs`, { headers });
  assert.equal(jobs.status, 200);
  assert.deepEqual((await jobs.json()).items.map((job) => [job.type, job.target]), [['deletion', { kind: 'session', id: 's1' }]]);

  // Honcho's DELETE W: "Returns 409 Conflict if the workspace contains active sessions."
  await assert.rejects(honcho.deleteWorkspace(workspaceId), (error) => {
    assert.equal(error?.status, 409);
    return true;
  });

  await kept.delete();
  await honcho.deleteWorkspace(workspaceId);
});

// The peer chat scenarios. The conformance host runs the offline fake AI: its deriver turns each message into a
// conclusion with the message's own text, and its dialectic answer joins the prefetched conclusions, so the answer and
// the evidence must name every seeded message. Each SDK call goes through `sdkOrRaw`: a fixture-confirmed call
// (sdk-expected-calls.json) runs through the SDK with a raw-HTTP twin for the exception path; any other call is raw-HTTP
// wire-only coverage. Terminal SSE frames are asserted on raw HTTP only, never through an SDK text iterator.
//
// No SDK source was read. Each SDK call below is cited to an example on a public Honcho docs page; the quoted snippets
// come from the cited pages:
// - chat: Chat page, Basic Usage, https://honcho.dev/docs/v3/documentation/features/chat#basic-usage:
//   "`const answer = await peer.chat(query);`".
// - chat_structured: Chat page, same URL: "`peer.chat(query, { responseFormat: ... })`".
// - chat_evidence: Chat page, same URL: "`peer.chat("...", { includeEvidence: true })` returning `{ content, evidence }`".
// - chat_stream_evidence: Evidence page, https://honcho.dev/docs/v3/documentation/features/advanced/evidence:
//   "`peer.chatStream("...", { includeEvidence: true })`".
// - chat_stream (Chat page: "`peer.chat(query, { stream: true })` then `responseStream.iter_text()`") is documented but
//   not fixture-confirmed, so it has no SDK call here: one raw-HTTP request covers it, and a guard refuses a manifest entry.
const CHAT_QUERY = 'What do you know about me?';
const SEEDED = ['I like green tea', 'I walk to work'];
const LIKES_SCHEMA = {
  type: 'object',
  properties: { likes: { type: 'string' }, count: { type: 'integer' } },
  required: ['likes'],
};
const adminHeaders = { Authorization: `Bearer ${env.NACHOS_ADMIN_KEY}`, 'Content-Type': 'application/json' };

const seedAndDrain = async (workspaceId) => {
  const honcho = client(workspaceId);
  const alice = await honcho.peer('alice');
  const session = await honcho.session('s1');
  await session.addPeers([alice]);
  await session.addMessages(SEEDED.map((text) => alice.message(text)));

  const deadline = performance.now() + 30_000;
  for (;;) {
    const status = await fetch(`${env.NACHOS_BASE_URL}/v3/workspaces/${workspaceId}/queue/status`, { headers: adminHeaders });
    assert.equal(status.status, 200);
    const units = await status.json();
    if (units.total_work_units > 0 && units.pending_work_units === 0 && units.in_progress_work_units === 0) {
      return alice;
    }
    assert.ok(performance.now() < deadline, `the deriver queue did not drain within 30s: ${JSON.stringify(units)}`);
    await new Promise((resolve) => setTimeout(resolve, 200));
  }
};

const rawChat = (workspaceId, body) =>
  fetch(`${env.NACHOS_BASE_URL}/v3/workspaces/${workspaceId}/peers/alice/chat`, {
    method: 'POST',
    headers: adminHeaders,
    body: JSON.stringify({ query: CHAT_QUERY, ...body }),
    signal: AbortSignal.timeout(30_000),
  });

const rawJson = async (workspaceId, body = {}) => {
  const response = await rawChat(workspaceId, { ...body, stream: false });
  const text = await response.text();
  assert.equal(response.status, 200, text);
  assert.ok(response.headers.get('content-type')?.startsWith('application/json'), response.headers.get('content-type'));
  return JSON.parse(text);
};

// Reads the SSE body strictly: every event is a single `data: <json>` line, every frame before the last is exactly
// {"delta":{"content":<string>},"done":false}. Resolves to the concatenated delta text and the terminal frame.
const rawStream = async (workspaceId, body = {}) => {
  const response = await rawChat(workspaceId, { ...body, stream: true });
  const text = await response.text();
  assert.equal(response.status, 200, text);
  assert.ok(response.headers.get('content-type')?.startsWith('text/event-stream'), response.headers.get('content-type'));
  assert.ok(text.endsWith('\n\n'), `the stream does not end with a complete event: ${JSON.stringify(text.slice(-80))}`);
  const frames = text
    .slice(0, -2)
    .split('\n\n')
    .map((event) => {
      assert.ok(event.startsWith('data: ') && !event.includes('\n'), `malformed SSE event: ${JSON.stringify(event)}`);
      return JSON.parse(event.slice('data: '.length));
    });
  const terminal = frames.pop();
  for (const frame of frames) {
    assert.deepEqual(Object.keys(frame).sort(), ['delta', 'done'], JSON.stringify(frame));
    assert.equal(frame.done, false);
    assert.deepEqual(Object.keys(frame.delta), ['content'], JSON.stringify(frame));
    assert.equal(typeof frame.delta.content, 'string');
  }
  return { text: frames.map((frame) => frame.delta.content).join(''), terminal };
};

const assertAnswer = (content) => {
  assert.equal(typeof content, 'string');
  for (const text of SEEDED) {
    assert.ok(content.includes(text), `${JSON.stringify(text)} missing from the answer ${JSON.stringify(content)}`);
  }
};

const assertLikes = (content) => {
  const value = JSON.parse(content);
  assert.ok(value !== null && typeof value === 'object' && !Array.isArray(value), content);
  assert.equal(typeof value.likes, 'string', content);
  if ('count' in value) {
    assert.ok(Number.isInteger(value.count), content);
  }
};

const assertEvidence = (conclusions) => {
  const contents = conclusions.map((conclusion) => conclusion.content);
  for (const text of SEEDED) {
    assert.ok(contents.includes(text), `the evidence does not list the prefetched conclusions: ${JSON.stringify(contents)}`);
  }
};

test('peer chat: JSON and stream', async () => {
  const workspaceId = freshWorkspace();
  const alice = await seedAndDrain(workspaceId);
  const reference = await rawJson(workspaceId);
  assert.ok(!('evidence' in reference), JSON.stringify(reference));
  const answer = reference.content;
  assertAnswer(answer);

  const rawStreamPlain = async () => {
    const { text, terminal } = await rawStream(workspaceId);
    assert.equal(text, answer);
    assert.deepEqual(terminal, { done: true });
  };

  await sdkOrRaw(
    'typescript',
    'chat',
    async () => assert.equal(await alice.chat(CHAT_QUERY), answer),
    async () => assert.equal((await rawJson(workspaceId)).content, answer),
  );
  // No SDK implementation exists for chat_stream, so listing it would make `sdkOrRaw` record the raw twin as an SDK pass.
  assert.ok(
    !loadExpectedCalls().has('typescript/chat_stream'),
    'typescript chat_stream is listed in sdk-expected-calls.json but has no SDK call: add one citing the public docs first',
  );
  // The terminal frame of a plain stream is exactly {"done":true}, with no evidence: checked on raw HTTP.
  await rawStreamPlain();
});

test('peer chat: structured and evidence', async () => {
  const workspaceId = freshWorkspace();
  const alice = await seedAndDrain(workspaceId);

  await sdkOrRaw(
    'typescript',
    'chat_structured',
    async () => assertLikes(await alice.chat(CHAT_QUERY, { responseFormat: LIKES_SCHEMA })),
    async () => assertLikes((await rawJson(workspaceId, { response_format: LIKES_SCHEMA })).content),
  );

  const rawStreamEvidence = async () => {
    const { text, terminal } = await rawStream(workspaceId, { include_evidence: true });
    assertAnswer(text);
    assert.deepEqual(Object.keys(terminal).sort(), ['done', 'evidence'], JSON.stringify(terminal));
    assert.equal(terminal.done, true);
    assertEvidence(terminal.evidence.conclusions);
  };

  await sdkOrRaw(
    'typescript',
    'chat_evidence',
    async () => {
      const result = await alice.chat(CHAT_QUERY, { includeEvidence: true });
      assertAnswer(result.content);
      assertEvidence(result.evidence.conclusions);
    },
    async () => {
      const body = await rawJson(workspaceId, { include_evidence: true });
      assertAnswer(body.content);
      assertEvidence(body.evidence.conclusions);
    },
  );
  await sdkOrRaw(
    'typescript',
    'chat_stream_evidence',
    async () => {
      const stream = await alice.chatStream(CHAT_QUERY, { includeEvidence: true });
      let text = '';
      for await (const chunk of stream) {
        text += chunk;
      }
      assertAnswer(text);
      // The evidence arrives with the terminal frame, so it is read only once the stream is drained.
      assertEvidence(stream.evidence.conclusions);
    },
    rawStreamEvidence,
  );
  // The terminal frame of an evidence stream carries the evidence: checked on raw HTTP every time.
  await rawStreamEvidence();
});

test('an unimplemented route surfaces 501 promptly', async () => {
  // Raw HTTP: the 501 probe is a wire check, not an SDK call. Session clone is still unimplemented in this version.
  const started = performance.now();
  const response = await fetch(`${env.NACHOS_BASE_URL}/v3/workspaces/${freshWorkspace()}/sessions/s1/clone`, {
    method: 'POST',
    headers: adminHeaders,
    signal: AbortSignal.timeout(3_000),
  });
  assert.equal(response.status, 501, await response.text());
  assert.ok(performance.now() - started < 3_000);
});

test(
  'a peer-scoped key reads member messages but cannot list workspaces',
  { skip: authMode === 'enforced' ? false : 'authentication is disabled (launcher run with --allow-auth-disabled)' },
  async () => {
    const suffix = randomUUID().slice(0, 8);
    const admin = client(authWorkspace);
    const member = await admin.peer(authPeer);
    const session = await admin.session(`ts-auth-${suffix}`);
    await session.addPeers([member]);
    await session.addMessages([member.message('visible to the member')]);
    // A session the key's peer is not a member of.
    const stranger = await admin.peer(`stranger-${suffix}`);
    const other = await admin.session(`ts-auth-other-${suffix}`);
    await other.addPeers([stranger]);
    await other.addMessages([stranger.message('not for the member')]);

    const isAuthenticationError401 = (error) => {
      assert.ok(error instanceof AuthenticationError, `expected AuthenticationError, got ${error?.constructor?.name}`);
      assert.equal(error.status, 401);
      return true;
    };

    // The SDK's high-level handles (`session()`, `peer()`) first get-or-create the workspace, which is a write. A
    // peer-scoped key must not have workspace-wide access (narrowest-scope rule), so Nachos answers 401 and the SDK
    // throws its authentication error.
    const scoped = client(authWorkspace, { apiKey: env.NACHOS_PEER_KEY });
    await assert.rejects(scoped.session(session.id), isAuthenticationError401);

    // REST AUTHORIZATION CHECK, not an SDK read: a peer-scoped key may read the sessions its peer is an active member
    // of, over the documented REST route, so that is checked with plain fetch. The public SDK reference documents no
    // handle that avoids the get-or-create above ("`peer()` and `session()` always make a get-or-create API call"),
    // so the SDK cannot make this read with a peer-scoped key (limitation tracked under issue #11).
    const read = (sessionId) =>
      fetch(`${env.NACHOS_BASE_URL}/v3/workspaces/${authWorkspace}/sessions/${sessionId}/messages/list`, {
        method: 'POST',
        headers: { Authorization: `Bearer ${env.NACHOS_PEER_KEY}`, 'Content-Type': 'application/json' },
        body: '{}',
      });
    const memberRead = await read(session.id);
    assert.equal(memberRead.status, 200);
    assert.deepEqual((await memberRead.json()).items.map((m) => m.content), ['visible to the member']);

    // A session the peer is not a member of is refused with the same 401 as a missing one, so membership cannot be probed.
    assert.equal((await read(other.id)).status, 401);

    await assert.rejects(scoped.workspaces(), isAuthenticationError401);
    // Named record, so the CI gate requires this scenario's denials by name rather than inferring them from counts.
    writeRecord({ record: 'SCOPED-DENIAL', sdk: 'typescript', status: 'passed' });
  },
);
