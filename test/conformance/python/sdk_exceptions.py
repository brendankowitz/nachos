"""The SDK exception path of the conformance smoke (M4 Q12).

`sdk_call` runs one fixture-confirmed SDK interaction and reports it as one JSON line in the results file named by
NACHOS_SDK_RESULTS. An SDK failure fails the smoke unless that exact `(sdk, call)` tuple is listed in
`test/conformance/sdk-exceptions.json`; a listed failure is reported `excepted` (never `passed`) only after the same
request over raw HTTP passes. The exceptions file is owner-approved data: no report adds, extends or justifies an entry.
Nothing is printed, so no runner output can prefix a record.
"""

import json
import os
import re
from collections.abc import Callable, Iterable, Mapping
from datetime import date
from pathlib import Path

SDKS = ("python", "typescript")
SDK_CALLS = ("chat", "chat_stream", "chat_structured", "chat_evidence", "chat_stream_evidence")
MINIMUM_CALLS = ("chat", "chat_stream", "chat_structured")
RESULTS_VARIABLE = "NACHOS_SDK_RESULTS"
EXCEPTIONS_PATH = Path(__file__).resolve().parent.parent / "sdk-exceptions.json"
EXPECTED_CALLS_PATH = Path(__file__).resolve().parent.parent / "sdk-expected-calls.json"

_EXCEPTION_FIELDS = frozenset({"sdk", "call", "owner", "reason", "date"})
_EXPECTED_FIELDS = frozenset({"sdk", "call"})
_PASSED = ("passed", "passed (stale exception)")
_ISO_DATE = re.compile(r"\d{4}-\d{2}-\d{2}")


def load_exceptions(path: Path = EXCEPTIONS_PATH) -> frozenset[tuple[str, str]]:
    """The listed `(sdk, call)` tuples. Raises ValueError for a malformed entry or a duplicate tuple."""
    tuples = []
    for entry in _entries(path):
        _require_fields(entry, _EXCEPTION_FIELDS, path)
        if not all(isinstance(entry[field], str) and entry[field].strip() for field in _EXCEPTION_FIELDS):
            raise ValueError(f"{path}: every field of an exception must be a nonempty string: {entry}")
        if not _ISO_DATE.fullmatch(entry["date"]):
            raise ValueError(f"{path}: date must be YYYY-MM-DD: {entry}")
        date.fromisoformat(entry["date"])
        tuples.append(_known(entry["sdk"], entry["call"], path))
    return _distinct(tuples, path)


def load_expected_calls(path: Path = EXPECTED_CALLS_PATH) -> frozenset[tuple[str, str]]:
    """The fixture-confirmed `(sdk, call)` tuples recorded from the Step 0 probe report."""
    tuples = []
    for entry in _entries(path):
        _require_fields(entry, _EXPECTED_FIELDS, path)
        tuples.append(_known(entry["sdk"], entry["call"], path))
    return _distinct(tuples, path)


def write_record(record: Mapping[str, object]) -> None:
    """Appends one record as a single JSON line to the results file. Raises RuntimeError when no file is named."""
    with _results_path().open("a", encoding="utf-8", newline="\n") as results:
        results.write(json.dumps(record, separators=(",", ":")) + "\n")


def sdk_call(
    sdk: str,
    call: str,
    run_sdk: Callable[[], object],
    run_raw: Callable[[], object],
    *,
    exceptions_path: Path = EXCEPTIONS_PATH,
) -> dict[str, object]:
    """Runs `run_sdk` (the whole SDK interaction: request, stream drain and response validation, raising on any
    failure) and reports it. Returns the record written."""
    _known(sdk, call, "sdk_call")
    _results_path()
    listed = (sdk, call) in load_exceptions(exceptions_path)
    try:
        run_sdk()
    except Exception as sdk_error:
        if not listed:
            raise
        try:
            run_raw()
        except Exception as raw_error:
            record = _sdk_call_record(sdk, call, "excepted", _describe(sdk_error), _describe(raw_error))
            write_record(record)
            raise AssertionError(
                f"{sdk} {call}: the SDK failure is excepted, but the same request over raw HTTP failed: {record['raw_result']}"
            ) from raw_error
        record = _sdk_call_record(sdk, call, "excepted", _describe(sdk_error), "passed")
    else:
        record = _sdk_call_record(sdk, call, "passed (stale exception)" if listed else "passed", "passed", None)
    write_record(record)
    return record


def sdk_or_raw(
    sdk: str,
    call: str,
    run_sdk: Callable[[], object],
    run_raw: Callable[[], object],
    *,
    expected_path: Path = EXPECTED_CALLS_PATH,
    exceptions_path: Path = EXCEPTIONS_PATH,
) -> None:
    """A fixture-confirmed call goes through `sdk_call`; any other call is wire-only coverage: `run_raw` alone, with no
    SDK-CALL record, so no record names a tuple outside the expected list."""
    if (sdk, call) in load_expected_calls(expected_path):
        sdk_call(sdk, call, run_sdk, run_raw, exceptions_path=exceptions_path)
    else:
        _known(sdk, call, "sdk_or_raw")
        run_raw()


def read_records(path: Path) -> list[dict]:
    return [json.loads(line) for line in Path(path).read_text(encoding="utf-8").splitlines()]


def section20_claim(records: Iterable[Mapping[str, object]], sdk: str) -> str:
    """`withdrawn` when any minimum call was excepted, `claimed` when all three passed through the SDK, otherwise
    `wire-only` (a minimum call was not fixture-confirmed and ran over raw HTTP). Evidence calls never affect it."""
    statuses = {r["call"]: r["status"] for r in records if r.get("record") == "SDK-CALL" and r.get("sdk") == sdk}
    if any(statuses.get(call) == "excepted" for call in MINIMUM_CALLS):
        return "withdrawn"
    if all(statuses.get(call) in _PASSED for call in MINIMUM_CALLS):
        return "claimed"
    return "wire-only"


def _results_path() -> Path:
    value = os.environ.get(RESULTS_VARIABLE)
    if not value:
        raise RuntimeError(f"{RESULTS_VARIABLE} is not set: run eng/conformance/start-nachos-for-conformance.sh --run")
    return Path(value)


def _entries(path: Path) -> list:
    entries = json.loads(Path(path).read_text(encoding="utf-8"))
    if not isinstance(entries, list):
        raise ValueError(f"{path}: expected a JSON array")
    return entries


def _require_fields(entry: object, fields: frozenset[str], path: object) -> None:
    if not isinstance(entry, dict) or set(entry) != fields:
        raise ValueError(f"{path}: an entry must have exactly the fields {sorted(fields)}: {entry}")


def _known(sdk: object, call: object, source: object) -> tuple[str, str]:
    if sdk not in SDKS or call not in SDK_CALLS:
        raise ValueError(f"{source}: unknown (sdk, call) {(sdk, call)}; sdk is one of {SDKS}, call one of {SDK_CALLS}")
    return sdk, call


def _distinct(tuples: list[tuple[str, str]], path: Path) -> frozenset[tuple[str, str]]:
    distinct = frozenset(tuples)
    if len(distinct) != len(tuples):
        raise ValueError(f"{path}: a (sdk, call) tuple is listed more than once")
    return distinct


def _sdk_call_record(sdk: str, call: str, status: str, sdk_result: str, raw_result: str | None) -> dict[str, object]:
    return {"record": "SDK-CALL", "sdk": sdk, "call": call, "status": status, "sdk_result": sdk_result, "raw_result": raw_result}


def _describe(error: BaseException) -> str:
    return f"{type(error).__name__}: {error}"
