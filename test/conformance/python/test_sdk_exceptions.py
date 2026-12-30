"""Harness tests for the SDK exception helper. They need no Nachos host and no SDK.

Each test points the helper at its own temporary exceptions file and its own temporary NACHOS_SDK_RESULTS file and uses
fake SDK and raw-HTTP callables, so no fake result reaches the results file the smoke run echoes. Outside the launcher,
run them with `pytest --noconftest test_sdk_exceptions.py` (the suite's conftest requires a running host).
"""

import json
from collections.abc import Callable
from pathlib import Path

import pytest

import sdk_exceptions as helper


def entry(sdk: str, call: str) -> dict[str, str]:
    return {"sdk": sdk, "call": call, "owner": "Test Owner", "reason": "harness fixture", "date": "2026-12-15"}


@pytest.fixture
def results(tmp_path: Path, monkeypatch: pytest.MonkeyPatch) -> Path:
    path = tmp_path / "sdk-results.jsonl"
    path.touch()
    monkeypatch.setenv(helper.RESULTS_VARIABLE, str(path))
    return path


@pytest.fixture
def exceptions_file(tmp_path: Path) -> Callable[..., Path]:
    def write(*entries: object) -> Path:
        path = tmp_path / "sdk-exceptions.json"
        path.write_text(json.dumps(list(entries)), encoding="utf-8")
        return path

    return write


def records_in(path: Path) -> list[dict]:
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]


class Calls:
    """A fake SDK or raw-HTTP interaction that counts its runs and raises when given an error."""

    def __init__(self, error: Exception | None = None):
        self.error = error
        self.count = 0

    def __call__(self) -> None:
        self.count += 1
        if self.error is not None:
            raise self.error


def test_listed_failing_call_reported_excepted(results, exceptions_file):
    listed = exceptions_file(entry("python", "chat"))
    run_raw = Calls()

    record = helper.sdk_call("python", "chat", Calls(RuntimeError("sdk rejected the answer")), run_raw, exceptions_path=listed)

    assert run_raw.count == 1
    assert records_in(results) == [record]
    assert record == {
        "record": "SDK-CALL",
        "sdk": "python",
        "call": "chat",
        "status": "excepted",
        "sdk_result": "RuntimeError: sdk rejected the answer",
        "raw_result": "passed",
    }


def test_listed_failing_call_with_failing_raw_twin_fails(results, exceptions_file):
    listed = exceptions_file(entry("python", "chat"))

    with pytest.raises(AssertionError, match="raw HTTP"):
        helper.sdk_call("python", "chat", Calls(RuntimeError("sdk")), Calls(ValueError("raw 500")), exceptions_path=listed)

    # The record keeps the SDK failure and the raw-HTTP failure apart, and never says either passed.
    [record] = records_in(results)
    assert (record["status"], record["sdk_result"], record["raw_result"]) == ("excepted", "RuntimeError: sdk", "ValueError: raw 500")


def test_unlisted_failing_call_fails_smoke(results, exceptions_file):
    sdk_error = RuntimeError("sdk broke")
    run_raw = Calls()

    with pytest.raises(RuntimeError) as raised:
        helper.sdk_call("python", "chat_stream", Calls(sdk_error), run_raw, exceptions_path=exceptions_file())

    assert raised.value is sdk_error
    assert run_raw.count == 0
    assert records_in(results) == []


@pytest.mark.parametrize("other", [entry("typescript", "chat_structured"), entry("python", "chat")], ids=["other-sdk", "other-call"])
def test_exception_binds_exact_tuple_other_sdk_and_other_call_unexcepted(results, exceptions_file, other):
    run_raw = Calls()

    with pytest.raises(RuntimeError):
        helper.sdk_call("python", "chat_structured", Calls(RuntimeError("sdk")), run_raw, exceptions_path=exceptions_file(other))

    assert run_raw.count == 0
    assert records_in(results) == []


def drained_after_return() -> None:
    """An SDK interaction whose call returns, but whose stream fails while it is drained."""

    def stream():
        yield "first chunk"
        raise ConnectionError("stream ended before its terminal frame")

    returned = stream()
    "".join(returned)


def validated_after_return() -> None:
    """An SDK interaction whose call returns, but whose response fails validation."""
    returned = "not json"
    json.loads(returned)


@pytest.mark.parametrize("run_sdk", [drained_after_return, validated_after_return], ids=["drain", "validation"])
def test_failure_after_sdk_call_returns_not_reported_passed_unlisted(results, exceptions_file, run_sdk):
    with pytest.raises(Exception):
        helper.sdk_call("python", "chat_stream", run_sdk, Calls(), exceptions_path=exceptions_file())

    assert records_in(results) == []


@pytest.mark.parametrize("run_sdk", [drained_after_return, validated_after_return], ids=["drain", "validation"])
def test_failure_after_sdk_call_returns_not_reported_passed_listed(results, exceptions_file, run_sdk):
    listed = exceptions_file(entry("python", "chat_stream"))

    record = helper.sdk_call("python", "chat_stream", run_sdk, Calls(), exceptions_path=listed)

    assert record["status"] == "excepted"
    assert records_in(results) == [record]


def test_records_one_json_object_per_line(results, exceptions_file):
    listed = exceptions_file(entry("python", "chat_structured"))

    helper.sdk_call("python", "chat", Calls(), Calls(), exceptions_path=listed)
    helper.sdk_call("python", "chat_structured", Calls(RuntimeError("two\nlines")), Calls(), exceptions_path=listed)
    helper.write_record({"record": "SCOPED-DENIAL", "sdk": "python", "status": "passed"})

    lines = results.read_text(encoding="utf-8").split("\n")
    assert lines[-1] == ""
    parsed = [json.loads(line) for line in lines[:-1]]
    assert [(r["record"], r.get("call"), r["status"]) for r in parsed] == [
        ("SDK-CALL", "chat", "passed"),
        ("SDK-CALL", "chat_structured", "excepted"),
        ("SCOPED-DENIAL", None, "passed"),
    ]
    assert parsed[1]["sdk_result"] == "RuntimeError: two\nlines"


def test_listed_passing_call_reported_passed_and_stale(results, exceptions_file):
    listed = exceptions_file(entry("python", "chat_evidence"))
    run_raw = Calls()

    record = helper.sdk_call("python", "chat_evidence", Calls(), run_raw, exceptions_path=listed)

    assert run_raw.count == 0
    assert records_in(results) == [record]
    assert (record["status"], record["sdk_result"], record["raw_result"]) == ("passed (stale exception)", "passed", None)


def test_unlisted_passing_call_reported_passed(results, exceptions_file):
    record = helper.sdk_call("python", "chat", Calls(), Calls(), exceptions_path=exceptions_file())

    assert (record["status"], record["sdk_result"], record["raw_result"]) == ("passed", "passed", None)


@pytest.mark.parametrize("excepted", helper.SDK_CALLS)
def test_excepted_minimum_call_withdraws_section20_claim(results, exceptions_file, excepted):
    listed = exceptions_file(entry("python", excepted))
    for call in helper.SDK_CALLS:
        run_sdk = Calls(RuntimeError("sdk")) if call == excepted else Calls()
        helper.sdk_call("python", call, run_sdk, Calls(), exceptions_path=listed)
    for call in helper.SDK_CALLS:
        helper.sdk_call("typescript", call, Calls(), Calls(), exceptions_path=listed)

    records = helper.read_records(results)

    expected = "withdrawn" if excepted in helper.MINIMUM_CALLS else "claimed"
    assert helper.section20_claim(records, "python") == expected
    assert helper.section20_claim(records, "typescript") == "claimed"


def test_stale_exception_pass_keeps_claim(results, exceptions_file):
    listed = exceptions_file(entry("python", "chat"))
    for call in helper.MINIMUM_CALLS:
        helper.sdk_call("python", call, Calls(), Calls(), exceptions_path=listed)

    assert helper.section20_claim(helper.read_records(results), "python") == "claimed"


@pytest.mark.parametrize("missing", helper.MINIMUM_CALLS)
def test_minimum_call_without_sdk_record_is_wire_only(results, exceptions_file, missing):
    for call in helper.MINIMUM_CALLS:
        if call != missing:
            helper.sdk_call("python", call, Calls(), Calls(), exceptions_path=exceptions_file())

    assert helper.section20_claim(helper.read_records(results), "python") == "wire-only"


def test_sdk_or_raw_runs_expected_call_through_sdk(results, tmp_path, exceptions_file):
    expected = tmp_path / "expected.json"
    expected.write_text(json.dumps([{"sdk": "python", "call": "chat"}]), encoding="utf-8")
    run_sdk, run_raw = Calls(), Calls()

    helper.sdk_or_raw("python", "chat", run_sdk, run_raw, expected_path=expected, exceptions_path=exceptions_file())

    assert (run_sdk.count, run_raw.count) == (1, 0)
    assert [r["call"] for r in records_in(results)] == ["chat"]


def test_sdk_or_raw_runs_unconfirmed_call_over_raw_http_only(results, tmp_path, exceptions_file):
    expected = tmp_path / "expected.json"
    expected.write_text(json.dumps([{"sdk": "typescript", "call": "chat"}]), encoding="utf-8")
    run_sdk, run_raw = Calls(), Calls()

    helper.sdk_or_raw("python", "chat", run_sdk, run_raw, expected_path=expected, exceptions_path=exceptions_file())

    # Wire-only coverage: no SDK-CALL record, so nothing outside the expected list is reported.
    assert (run_sdk.count, run_raw.count) == (0, 1)
    assert records_in(results) == []


def test_sdk_or_raw_unconfirmed_raw_failure_fails(results, tmp_path, exceptions_file):
    expected = tmp_path / "expected.json"
    expected.write_text("[]", encoding="utf-8")

    with pytest.raises(ValueError):
        helper.sdk_or_raw("python", "chat", Calls(), Calls(ValueError("raw")), expected_path=expected, exceptions_path=exceptions_file())


@pytest.mark.parametrize("value", [None, ""], ids=["unset", "empty"])
def test_results_variable_missing_fails_before_sdk_runs(monkeypatch, exceptions_file, value):
    if value is None:
        monkeypatch.delenv(helper.RESULTS_VARIABLE, raising=False)
    else:
        monkeypatch.setenv(helper.RESULTS_VARIABLE, value)
    run_sdk = Calls()

    with pytest.raises(RuntimeError, match=helper.RESULTS_VARIABLE):
        helper.sdk_call("python", "chat", run_sdk, Calls(), exceptions_path=exceptions_file())
    with pytest.raises(RuntimeError, match=helper.RESULTS_VARIABLE):
        helper.write_record({"record": "SCOPED-DENIAL", "sdk": "python", "status": "passed"})
    assert run_sdk.count == 0


@pytest.mark.parametrize(
    "entries",
    [
        {"sdk": "python", "call": "chat"},
        [{key: value for key, value in entry("python", "chat").items() if key != "owner"}],
        [entry("python", "chat") | {"owner": ""}],
        [entry("python", "chat") | {"approved": True}],
        [entry("python", "chat_scoped")],
        [entry("go", "chat")],
        [entry("python", "chat") | {"date": "15/12/2026"}],
        [entry("python", "chat") | {"date": "2026-02-30"}],
        [entry("python", "chat"), entry("python", "chat") | {"reason": "again"}],
    ],
    ids=["not-array", "missing-field", "empty-field", "extra-field", "unknown-call", "unknown-sdk", "bad-date", "no-such-day", "duplicate"],
)
def test_malformed_exceptions_fail_load(tmp_path, entries):
    path = tmp_path / "sdk-exceptions.json"
    path.write_text(json.dumps(entries), encoding="utf-8")

    with pytest.raises(ValueError):
        helper.load_exceptions(path)


@pytest.mark.parametrize(
    "entries",
    [
        [{"sdk": "python"}],
        [{"sdk": "python", "call": "chat", "extra": 1}],
        [{"sdk": "python", "call": "nope"}],
        [{"sdk": "python", "call": "chat"}, {"sdk": "python", "call": "chat"}],
    ],
    ids=["missing-field", "extra-field", "unknown-call", "duplicate"],
)
def test_malformed_expected_calls_fail_load(tmp_path, entries):
    path = tmp_path / "expected.json"
    path.write_text(json.dumps(entries), encoding="utf-8")

    with pytest.raises(ValueError):
        helper.load_expected_calls(path)


def test_unknown_sdk_or_call_rejected_before_sdk_runs(results, exceptions_file):
    run_sdk = Calls()

    with pytest.raises(ValueError):
        helper.sdk_call("python", "chat_scoped", run_sdk, Calls(), exceptions_path=exceptions_file())
    with pytest.raises(ValueError):
        helper.sdk_call("ruby", "chat", run_sdk, Calls(), exceptions_path=exceptions_file())
    assert run_sdk.count == 0


def test_committed_file_loads_and_names_known_calls():
    raw = json.loads(helper.EXCEPTIONS_PATH.read_text(encoding="utf-8"))
    assert isinstance(raw, list)
    assert len(helper.load_exceptions()) == len(raw)

    raw_expected = json.loads(helper.EXPECTED_CALLS_PATH.read_text(encoding="utf-8"))
    assert isinstance(raw_expected, list)
    expected = helper.load_expected_calls()
    assert len(expected) == len(raw_expected)
    assert all(sdk in helper.SDKS and call in helper.SDK_CALLS for sdk, call in expected)
