// The SDK exception path of the conformance smoke (M4 Q12).
//
// `sdkCall` runs one fixture-confirmed SDK interaction and reports it as one JSON line in the results file named by
// NACHOS_SDK_RESULTS. An SDK failure fails the smoke unless that exact (sdk, call) tuple is listed in
// test/conformance/sdk-exceptions.json; a listed failure is reported `excepted` (never `passed`) only after the same
// request over raw HTTP passes. The exceptions file is owner-approved data: no report adds, extends or justifies an
// entry. Nothing is printed, so no runner output can prefix a record.
import { appendFileSync, readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';

export const SDKS = Object.freeze(['python', 'typescript']);
export const SDK_CALLS = Object.freeze(['chat', 'chat_stream', 'chat_structured', 'chat_evidence', 'chat_stream_evidence']);
export const MINIMUM_CALLS = Object.freeze(['chat', 'chat_stream', 'chat_structured']);
export const RESULTS_VARIABLE = 'NACHOS_SDK_RESULTS';
export const EXCEPTIONS_PATH = fileURLToPath(new URL('../sdk-exceptions.json', import.meta.url));
export const EXPECTED_CALLS_PATH = fileURLToPath(new URL('../sdk-expected-calls.json', import.meta.url));

const EXCEPTION_FIELDS = ['call', 'date', 'owner', 'reason', 'sdk'];
const EXPECTED_FIELDS = ['call', 'sdk'];
const PASSED = ['passed', 'passed (stale exception)'];

const key = (sdk, call) => `${sdk}/${call}`;

/** The listed `sdk/call` keys. Throws for a malformed entry or a duplicate tuple. */
export function loadExceptions(path = EXCEPTIONS_PATH) {
  return distinct(
    entries(path).map((entry) => {
      requireFields(entry, EXCEPTION_FIELDS, path);
      if (!EXCEPTION_FIELDS.every((field) => typeof entry[field] === 'string' && entry[field].trim() !== '')) {
        throw new Error(`${path}: every field of an exception must be a nonempty string: ${JSON.stringify(entry)}`);
      }
      if (!isIsoDate(entry.date)) {
        throw new Error(`${path}: date must be a real YYYY-MM-DD day: ${JSON.stringify(entry)}`);
      }
      return known(entry.sdk, entry.call, path);
    }),
    path,
  );
}

/** The fixture-confirmed `sdk/call` keys recorded from the Step 0 probe report. */
export function loadExpectedCalls(path = EXPECTED_CALLS_PATH) {
  return distinct(
    entries(path).map((entry) => {
      requireFields(entry, EXPECTED_FIELDS, path);
      return known(entry.sdk, entry.call, path);
    }),
    path,
  );
}

/** Appends one record as a single JSON line to the results file. Throws when no file is named. */
export function writeRecord(record) {
  appendFileSync(resultsPath(), `${JSON.stringify(record)}\n`, 'utf8');
}

/**
 * Runs `runSdk` (the whole SDK interaction: request, stream drain and response validation, rejecting on any failure)
 * and reports it. Resolves to the record written.
 */
export async function sdkCall(sdk, call, runSdk, runRaw, { exceptionsPath = EXCEPTIONS_PATH } = {}) {
  known(sdk, call, 'sdkCall');
  resultsPath();
  const listed = loadExceptions(exceptionsPath).has(key(sdk, call));
  let record;
  try {
    await runSdk();
    record = sdkCallRecord(sdk, call, listed ? 'passed (stale exception)' : 'passed', 'passed', null);
  } catch (sdkError) {
    if (!listed) {
      throw sdkError;
    }
    try {
      await runRaw();
    } catch (rawError) {
      record = sdkCallRecord(sdk, call, 'excepted', describe(sdkError), describe(rawError));
      writeRecord(record);
      throw new Error(`${sdk} ${call}: the SDK failure is excepted, but the same request over raw HTTP failed: ${record.raw_result}`, {
        cause: rawError,
      });
    }
    record = sdkCallRecord(sdk, call, 'excepted', describe(sdkError), 'passed');
  }
  writeRecord(record);
  return record;
}

/**
 * A fixture-confirmed call goes through `sdkCall`; any other call is wire-only coverage: `runRaw` alone, with no
 * SDK-CALL record, so no record names a tuple outside the expected list.
 */
export async function sdkOrRaw(sdk, call, runSdk, runRaw, { expectedPath = EXPECTED_CALLS_PATH, exceptionsPath = EXCEPTIONS_PATH } = {}) {
  if (loadExpectedCalls(expectedPath).has(key(sdk, call))) {
    await sdkCall(sdk, call, runSdk, runRaw, { exceptionsPath });
  } else {
    known(sdk, call, 'sdkOrRaw');
    await runRaw();
  }
}

export function readRecords(path) {
  return readFileSync(path, 'utf8')
    .split('\n')
    .filter((line) => line !== '')
    .map((line) => JSON.parse(line));
}

/**
 * `withdrawn` when any minimum call was excepted, `claimed` when all three passed through the SDK, otherwise
 * `wire-only` (a minimum call was not fixture-confirmed and ran over raw HTTP). Evidence calls never affect it.
 */
export function section20Claim(records, sdk) {
  const statuses = new Map(records.filter((r) => r.record === 'SDK-CALL' && r.sdk === sdk).map((r) => [r.call, r.status]));
  if (MINIMUM_CALLS.some((call) => statuses.get(call) === 'excepted')) {
    return 'withdrawn';
  }
  if (MINIMUM_CALLS.every((call) => PASSED.includes(statuses.get(call)))) {
    return 'claimed';
  }
  return 'wire-only';
}

function resultsPath() {
  const value = process.env[RESULTS_VARIABLE];
  if (!value) {
    throw new Error(`${RESULTS_VARIABLE} is not set: run eng/conformance/start-nachos-for-conformance.sh --run`);
  }
  return value;
}

function entries(path) {
  const parsed = JSON.parse(readFileSync(path, 'utf8'));
  if (!Array.isArray(parsed)) {
    throw new Error(`${path}: expected a JSON array`);
  }
  return parsed;
}

function requireFields(entry, fields, path) {
  const isObject = entry !== null && typeof entry === 'object' && !Array.isArray(entry);
  if (!isObject || Object.keys(entry).sort().join() !== fields.join()) {
    throw new Error(`${path}: an entry must have exactly the fields ${fields.join(', ')}: ${JSON.stringify(entry)}`);
  }
}

function known(sdk, call, source) {
  if (!SDKS.includes(sdk) || !SDK_CALLS.includes(call)) {
    throw new Error(`${source}: unknown (sdk, call) (${sdk}, ${call}); sdk is one of ${SDKS}, call one of ${SDK_CALLS}`);
  }
  return key(sdk, call);
}

function distinct(keys, path) {
  const set = new Set(keys);
  if (set.size !== keys.length) {
    throw new Error(`${path}: a (sdk, call) tuple is listed more than once`);
  }
  return set;
}

function isIsoDate(text) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(text)) {
    return false;
  }
  const parsed = new Date(`${text}T00:00:00Z`);
  return !Number.isNaN(parsed.getTime()) && parsed.toISOString().startsWith(text);
}

function sdkCallRecord(sdk, call, status, sdkResult, rawResult) {
  return { record: 'SDK-CALL', sdk, call, status, sdk_result: sdkResult, raw_result: rawResult };
}

function describe(error) {
  return error instanceof Error ? `${error.name}: ${error.message}` : String(error);
}
