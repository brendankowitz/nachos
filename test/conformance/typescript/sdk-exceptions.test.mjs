// Harness tests for the SDK exception helper. They need no Nachos host and no SDK: each test points the helper at its
// own temporary exceptions file and its own temporary NACHOS_SDK_RESULTS file and uses fake SDK and raw-HTTP callables,
// so no fake result reaches the results file the smoke run echoes. Run alone with `node --test sdk-exceptions.test.mjs`.
import assert from 'node:assert/strict';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { afterEach, beforeEach, test } from 'node:test';
import {
  EXCEPTIONS_PATH,
  EXPECTED_CALLS_PATH,
  MINIMUM_CALLS,
  RESULTS_VARIABLE,
  SDK_CALLS,
  SDKS,
  loadExceptions,
  loadExpectedCalls,
  readRecords,
  sdkCall,
  sdkOrRaw,
  section20Claim,
  writeRecord,
} from './sdk-exceptions.mjs';

const entry = (sdk, call) => ({ sdk, call, owner: 'Test Owner', reason: 'harness fixture', date: '2026-12-15' });

let scratch;
let results;
const savedResults = process.env[RESULTS_VARIABLE];

beforeEach(() => {
  scratch = mkdtempSync(join(tmpdir(), 'nachos-sdk-exceptions-'));
  results = join(scratch, 'sdk-results.jsonl');
  writeFileSync(results, '');
  process.env[RESULTS_VARIABLE] = results;
});

afterEach(() => {
  rmSync(scratch, { recursive: true, force: true });
  if (savedResults === undefined) {
    delete process.env[RESULTS_VARIABLE];
  } else {
    process.env[RESULTS_VARIABLE] = savedResults;
  }
});

const exceptionsFile = (...entries) => {
  const path = join(scratch, 'sdk-exceptions.json');
  writeFileSync(path, JSON.stringify(entries));
  return path;
};

const expectedFile = (entries) => {
  const path = join(scratch, 'sdk-expected-calls.json');
  writeFileSync(path, JSON.stringify(entries));
  return path;
};

const recordsIn = (path) =>
  readFileSync(path, 'utf8')
    .split('\n')
    .filter((line) => line !== '')
    .map((line) => JSON.parse(line));

// A fake SDK or raw-HTTP interaction that counts its runs and rejects when given an error.
const calls = (error) => {
  const fake = async () => {
    fake.count += 1;
    if (error) {
      throw error;
    }
  };
  fake.count = 0;
  return fake;
};

test('listed failing call: reported excepted', async () => {
  const listed = exceptionsFile(entry('typescript', 'chat'));
  const runRaw = calls();

  const record = await sdkCall('typescript', 'chat', calls(new Error('sdk rejected the answer')), runRaw, {
    exceptionsPath: listed,
  });

  assert.equal(runRaw.count, 1);
  assert.deepEqual(recordsIn(results), [record]);
  assert.deepEqual(record, {
    record: 'SDK-CALL',
    sdk: 'typescript',
    call: 'chat',
    status: 'excepted',
    sdk_result: 'Error: sdk rejected the answer',
    raw_result: 'passed',
  });
});

test('listed failing call with a failing raw twin: fails', async () => {
  const listed = exceptionsFile(entry('typescript', 'chat'));

  await assert.rejects(
    sdkCall('typescript', 'chat', calls(new Error('sdk')), calls(new TypeError('raw 500')), { exceptionsPath: listed }),
    /raw HTTP/,
  );

  // The record keeps the SDK failure and the raw-HTTP failure apart, and never says either passed.
  const [record] = recordsIn(results);
  assert.deepEqual([record.status, record.sdk_result, record.raw_result], ['excepted', 'Error: sdk', 'TypeError: raw 500']);
});

test('unlisted failing call: fails the smoke', async () => {
  const sdkError = new Error('sdk broke');
  const runRaw = calls();

  await assert.rejects(sdkCall('typescript', 'chat_stream', calls(sdkError), runRaw, { exceptionsPath: exceptionsFile() }), (error) => {
    assert.equal(error, sdkError);
    return true;
  });

  assert.equal(runRaw.count, 0);
  assert.deepEqual(recordsIn(results), []);
});

for (const [name, other] of [
  ['other SDK', entry('python', 'chat_structured')],
  ['other call', entry('typescript', 'chat')],
]) {
  test(`exception binds the exact tuple: ${name} leaves the call unexcepted`, async () => {
    const runRaw = calls();

    await assert.rejects(
      sdkCall('typescript', 'chat_structured', calls(new Error('sdk')), runRaw, { exceptionsPath: exceptionsFile(other) }),
      /sdk/,
    );

    assert.equal(runRaw.count, 0);
    assert.deepEqual(recordsIn(results), []);
  });
}

// SDK interactions whose call resolves, but whose stream drain or response validation then fails.
const afterReturn = {
  drain: async () => {
    const stream = (async function* () {
      yield 'first chunk';
      throw new Error('stream ended before its terminal frame');
    })();
    let text = '';
    for await (const chunk of stream) {
      text += chunk;
    }
    return text;
  },
  validation: async () => {
    const returned = await Promise.resolve('not json');
    JSON.parse(returned);
  },
};

for (const [name, runSdk] of Object.entries(afterReturn)) {
  test(`failure after the SDK call returns (${name}): unlisted, not reported passed`, async () => {
    await assert.rejects(sdkCall('typescript', 'chat_stream', runSdk, calls(), { exceptionsPath: exceptionsFile() }));

    assert.deepEqual(recordsIn(results), []);
  });

  test(`failure after the SDK call returns (${name}): listed, reported excepted`, async () => {
    const listed = exceptionsFile(entry('typescript', 'chat_stream'));

    const record = await sdkCall('typescript', 'chat_stream', runSdk, calls(), { exceptionsPath: listed });

    assert.equal(record.status, 'excepted');
    assert.deepEqual(recordsIn(results), [record]);
  });
}

test('records: one JSON object per line', async () => {
  const listed = exceptionsFile(entry('typescript', 'chat_structured'));

  await sdkCall('typescript', 'chat', calls(), calls(), { exceptionsPath: listed });
  await sdkCall('typescript', 'chat_structured', calls(new Error('two\nlines')), calls(), { exceptionsPath: listed });
  writeRecord({ record: 'SCOPED-DENIAL', sdk: 'typescript', status: 'passed' });

  const lines = readFileSync(results, 'utf8').split('\n');
  assert.equal(lines.at(-1), '');
  const parsed = lines.slice(0, -1).map((line) => JSON.parse(line));
  assert.deepEqual(
    parsed.map((r) => [r.record, r.call ?? null, r.status]),
    [
      ['SDK-CALL', 'chat', 'passed'],
      ['SDK-CALL', 'chat_structured', 'excepted'],
      ['SCOPED-DENIAL', null, 'passed'],
    ],
  );
  assert.equal(parsed[1].sdk_result, 'Error: two\nlines');
});

test('listed passing call: reported passed and stale', async () => {
  const listed = exceptionsFile(entry('typescript', 'chat_evidence'));
  const runRaw = calls();

  const record = await sdkCall('typescript', 'chat_evidence', calls(), runRaw, { exceptionsPath: listed });

  assert.equal(runRaw.count, 0);
  assert.deepEqual(recordsIn(results), [record]);
  assert.deepEqual([record.status, record.sdk_result, record.raw_result], ['passed (stale exception)', 'passed', null]);
});

test('unlisted passing call: reported passed', async () => {
  const record = await sdkCall('typescript', 'chat', calls(), calls(), { exceptionsPath: exceptionsFile() });

  assert.deepEqual([record.status, record.sdk_result, record.raw_result], ['passed', 'passed', null]);
});

for (const excepted of SDK_CALLS) {
  test(`excepted ${excepted}: ${MINIMUM_CALLS.includes(excepted) ? 'withdraws' : 'keeps'} the section 20 claim`, async () => {
    const listed = exceptionsFile(entry('typescript', excepted));
    for (const call of SDK_CALLS) {
      await sdkCall('typescript', call, call === excepted ? calls(new Error('sdk')) : calls(), calls(), { exceptionsPath: listed });
    }
    for (const call of SDK_CALLS) {
      await sdkCall('python', call, calls(), calls(), { exceptionsPath: listed });
    }

    const records = readRecords(results);

    assert.equal(section20Claim(records, 'typescript'), MINIMUM_CALLS.includes(excepted) ? 'withdrawn' : 'claimed');
    assert.equal(section20Claim(records, 'python'), 'claimed');
  });
}

test('stale exception pass keeps the claim', async () => {
  const listed = exceptionsFile(entry('typescript', 'chat'));
  for (const call of MINIMUM_CALLS) {
    await sdkCall('typescript', call, calls(), calls(), { exceptionsPath: listed });
  }

  assert.equal(section20Claim(readRecords(results), 'typescript'), 'claimed');
});

for (const missing of MINIMUM_CALLS) {
  test(`minimum call ${missing} without an SDK record: wire-only`, async () => {
    for (const call of MINIMUM_CALLS.filter((c) => c !== missing)) {
      await sdkCall('typescript', call, calls(), calls(), { exceptionsPath: exceptionsFile() });
    }

    assert.equal(section20Claim(readRecords(results), 'typescript'), 'wire-only');
  });
}

test('sdkOrRaw: an expected call runs through the SDK', async () => {
  const [runSdk, runRaw] = [calls(), calls()];

  await sdkOrRaw('typescript', 'chat', runSdk, runRaw, {
    expectedPath: expectedFile([{ sdk: 'typescript', call: 'chat' }]),
    exceptionsPath: exceptionsFile(),
  });

  assert.deepEqual([runSdk.count, runRaw.count], [1, 0]);
  assert.deepEqual(recordsIn(results).map((r) => r.call), ['chat']);
});

test('sdkOrRaw: an unconfirmed call runs over raw HTTP only', async () => {
  const [runSdk, runRaw] = [calls(), calls()];

  await sdkOrRaw('typescript', 'chat', runSdk, runRaw, {
    expectedPath: expectedFile([{ sdk: 'python', call: 'chat' }]),
    exceptionsPath: exceptionsFile(),
  });

  // Wire-only coverage: no SDK-CALL record, so nothing outside the expected list is reported.
  assert.deepEqual([runSdk.count, runRaw.count], [0, 1]);
  assert.deepEqual(recordsIn(results), []);
});

test('sdkOrRaw: an unconfirmed call whose raw request fails fails', async () => {
  await assert.rejects(
    sdkOrRaw('typescript', 'chat', calls(), calls(new TypeError('raw')), {
      expectedPath: expectedFile([]),
      exceptionsPath: exceptionsFile(),
    }),
    TypeError,
  );
});

for (const [name, value] of [
  ['unset', undefined],
  ['empty', ''],
]) {
  test(`results variable ${name}: fails before the SDK runs`, async () => {
    if (value === undefined) {
      delete process.env[RESULTS_VARIABLE];
    } else {
      process.env[RESULTS_VARIABLE] = value;
    }
    const runSdk = calls();

    await assert.rejects(sdkCall('typescript', 'chat', runSdk, calls(), { exceptionsPath: exceptionsFile() }), new RegExp(RESULTS_VARIABLE));
    assert.throws(() => writeRecord({ record: 'SCOPED-DENIAL', sdk: 'typescript', status: 'passed' }), new RegExp(RESULTS_VARIABLE));
    assert.equal(runSdk.count, 0);
  });
}

const withoutOwner = (({ owner, ...rest }) => rest)(entry('typescript', 'chat'));
for (const [name, entries] of [
  ['not an array', { sdk: 'typescript', call: 'chat' }],
  ['missing field', [withoutOwner]],
  ['empty field', [{ ...entry('typescript', 'chat'), owner: '' }]],
  ['extra field', [{ ...entry('typescript', 'chat'), approved: true }]],
  ['unknown call', [entry('typescript', 'chat_scoped')]],
  ['unknown sdk', [entry('go', 'chat')]],
  ['bad date', [{ ...entry('typescript', 'chat'), date: '15/12/2026' }]],
  ['no such day', [{ ...entry('typescript', 'chat'), date: '2026-02-30' }]],
  ['duplicate tuple', [entry('typescript', 'chat'), { ...entry('typescript', 'chat'), reason: 'again' }]],
]) {
  test(`malformed exceptions fail the load: ${name}`, () => {
    const path = join(scratch, 'bad-exceptions.json');
    writeFileSync(path, JSON.stringify(entries));

    assert.throws(() => loadExceptions(path));
  });
}

for (const [name, entries] of [
  ['missing field', [{ sdk: 'typescript' }]],
  ['extra field', [{ sdk: 'typescript', call: 'chat', extra: 1 }]],
  ['unknown call', [{ sdk: 'typescript', call: 'nope' }]],
  ['duplicate tuple', [{ sdk: 'typescript', call: 'chat' }, { sdk: 'typescript', call: 'chat' }]],
]) {
  test(`malformed expected calls fail the load: ${name}`, () => {
    assert.throws(() => loadExpectedCalls(expectedFile(entries)));
  });
}

test('unknown SDK or call: rejected before the SDK runs', async () => {
  const runSdk = calls();

  await assert.rejects(sdkCall('typescript', 'chat_scoped', runSdk, calls(), { exceptionsPath: exceptionsFile() }));
  await assert.rejects(sdkCall('ruby', 'chat', runSdk, calls(), { exceptionsPath: exceptionsFile() }));
  assert.equal(runSdk.count, 0);
});

test('committed files: load and name known calls', () => {
  const raw = JSON.parse(readFileSync(EXCEPTIONS_PATH, 'utf8'));
  assert.ok(Array.isArray(raw));
  assert.equal(loadExceptions().size, raw.length);

  const rawExpected = JSON.parse(readFileSync(EXPECTED_CALLS_PATH, 'utf8'));
  assert.ok(Array.isArray(rawExpected));
  const expected = loadExpectedCalls();
  assert.equal(expected.size, rawExpected.length);
  for (const key of expected) {
    const [sdk, call] = key.split('/');
    assert.ok(SDKS.includes(sdk) && SDK_CALLS.includes(call), key);
  }
});
