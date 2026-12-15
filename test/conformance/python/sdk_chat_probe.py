"""Task 8 Step 0: black-box probe of the pinned honcho-ai SDK's documented chat calls.

Not collected by pytest (the name matches neither `test_*.py` nor `*_test.py`). Re-run it when the SDK pin moves:

    python sdk_chat_probe.py            # JSON report on stdout, exit 0 when the probe itself ran

The probe starts its own loopback fixture server on an ephemeral port, points the unmodified SDK at it and calls only
what the public Chat and Evidence pages show. It never contacts a Nachos host, Azure or a model. A call is
*fixture-confirmed* when the SDK exposes it, sends `POST /v3/workspaces/{w}/peers/{p}/chat` with the documented body and
returns what the canned answer gives; each report entry states the reason.

No SDK source was read. Each call below comes from an example on a public Honcho docs page; the quoted snippet is the
shape the page shows (as recorded in the M4 plan's Global Constraints):

* `chat`: Chat page, Basic Usage, https://honcho.dev/docs/v3/documentation/features/chat#basic-usage:
  "`answer = peer.chat(query)`".
* `chat_stream`: Chat page, same URL: "`peer.chat(query, stream=True)` then `response_stream.iter_text()`".
* `chat_structured`: Chat page, same URL: "`peer.chat(query, response_format=...)`".
* `chat_evidence`: Chat page, same URL: "`peer.chat("...", include_evidence=True)` with `result.content` and
  `result.evidence`".
* `chat_stream_evidence`: Evidence page, https://honcho.dev/docs/v3/documentation/features/advanced/evidence:
  "`peer.chat_stream("...", include_evidence=True)` with `stream.evidence` after draining".

`observe()` is informational and confirms nothing; its neighbouring variants are not documented calls.
"""

import datetime
import json
import sys
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import honcho
from honcho import Honcho

WORKSPACE = "probe-ws"
PEER = "alice"
QUERY = "What does alice like?"
ANSWER_PARTS = ["canned ", "answer"]
ANSWER = "".join(ANSWER_PARTS)
SCHEMA = {
    "type": "object",
    "properties": {"answer": {"type": "string"}},
    "required": ["answer"],
}
STRUCTURED_ANSWER = '{"answer":"canned"}'
EVIDENCE = {
    "conclusions": [
        {
            "id": "c1",
            "content": "alice likes tea",
            "created_at": "2026-01-01T00:00:00Z",
            "level": "explicit",
            "observed_id": PEER,
            "observer_id": PEER,
            "session_id": None,
            "source_ids": [],
        }
    ],
    "messages": [
        {"id": "m1", "session_id": "s1", "peer_id": PEER, "created_at": "2026-01-01T00:00:00Z"}
    ],
    "tool_calls": [{"tool_name": "search_memory", "tool_input": {"query": "tea"}}],
    "reasoning_trace_id": None,
}
NOW = "2026-01-01T00:00:00Z"


class Fixture:
    """Loopback HTTP server that answers just enough routes and records every request."""

    def __init__(self) -> None:
        self.requests: list[dict] = []
        fixture = self

        class Handler(BaseHTTPRequestHandler):
            protocol_version = "HTTP/1.1"

            def log_message(self, *args):  # keep stdout for the report
                pass

            def _handle(self):
                length = int(self.headers.get("Content-Length") or 0)
                raw = self.rfile.read(length) if length else b""
                try:
                    body = json.loads(raw) if raw else None
                except ValueError:
                    body = {"unparseable": raw.decode("utf-8", "replace")}
                path = self.path.split("?")[0]
                fixture.requests.append({"method": self.command, "path": path, "body": body})
                if path.endswith("/chat") and self.command == "POST":
                    return self._chat(body or {})
                if "/peers" in path:
                    return self._json({"id": PEER, "uid": "u-peer", "workspace_id": WORKSPACE,
                                       "metadata": {}, "configuration": {}, "created_at": NOW})
                if "/workspaces" in path:
                    return self._json({"id": WORKSPACE, "uid": "u-ws", "metadata": {},
                                       "configuration": {}, "created_at": NOW})
                return self._json({"detail": "fixture: unknown route"}, 404)

            do_GET = do_POST = do_PUT = do_DELETE = do_PATCH = _handle

            def _json(self, payload, status=200):
                data = json.dumps(payload).encode()
                self.send_response(status)
                self.send_header("Content-Type", "application/json")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

            def _chat(self, body):
                evidence = {"evidence": EVIDENCE} if body.get("include_evidence") else {}
                content = STRUCTURED_ANSWER if body.get("response_format") else ANSWER
                if not body.get("stream"):
                    return self._json({"content": content, **evidence})
                frames = [{"delta": {"content": part}, "done": False} for part in
                          ([content] if body.get("response_format") else ANSWER_PARTS)]
                frames.append({"done": True, **evidence})
                data = "".join(f"data: {json.dumps(f)}\n\n" for f in frames).encode()
                self.send_response(200)
                self.send_header("Content-Type", "text/event-stream")
                self.send_header("Cache-Control", "no-cache")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        self.url = f"http://127.0.0.1:{self.server.server_address[1]}"
        threading.Thread(target=self.server.serve_forever, daemon=True).start()

    def close(self) -> None:
        self.server.shutdown()
        self.server.server_close()


def plain(value):
    """JSON-comparable view of an SDK return value, using only public shape (dicts, models, attributes)."""
    if value is None or isinstance(value, (str, int, float, bool)):
        return value
    if isinstance(value, datetime.datetime):
        return value.astimezone(datetime.timezone.utc).strftime('%Y-%m-%dT%H:%M:%SZ')
    if isinstance(value, (list, tuple)):
        return [plain(v) for v in value]
    if isinstance(value, dict):
        return {k: plain(v) for k, v in value.items()}
    if hasattr(value, "model_dump"):
        return plain(value.model_dump())
    if hasattr(value, "__dict__"):
        return {k: plain(v) for k, v in vars(value).items() if not k.startswith("_")}
    return repr(value)


def evidence_matches(actual) -> bool:
    """Equal to the canned evidence, ignoring keys the SDK may add with a null/empty default."""
    def subset(expected, got):
        if isinstance(expected, dict):
            return isinstance(got, dict) and all(subset(v, got.get(k)) for k, v in expected.items())
        if isinstance(expected, list):
            return isinstance(got, list) and len(expected) == len(got) and all(subset(e, g) for e, g in zip(expected, got))
        return expected == got
    return subset(EVIDENCE, plain(actual))


def chat_requests(fixture: Fixture) -> list[dict]:
    return [r for r in fixture.requests if r["path"].endswith("/chat")]


def check_request(requests, expect_stream, extra) -> list[str]:
    """Return the list of ways the sent request departs from the documented shape (empty = as documented)."""
    if len(requests) != 1:
        return [f"{len(requests)} chat requests sent (expected exactly 1)"]
    r, problems = requests[0], []
    path = f"/v3/workspaces/{WORKSPACE}/peers/{PEER}/chat"
    if r["method"] != "POST" or r["path"] != path:
        problems.append(f"sent {r['method']} {r['path']}, expected POST {path}")
    body = r["body"] if isinstance(r["body"], dict) else {}
    if body.get("query") != QUERY:
        problems.append(f"body.query = {body.get('query')!r}")
    if bool(body.get("stream", False)) != expect_stream:
        problems.append(f"body.stream = {body.get('stream')!r}, expected {expect_stream}")
    for key, value in extra.items():
        if body.get(key) != value:
            problems.append(f"body.{key} = {body.get(key)!r}, expected {value!r}")
    return problems


def run_call(fixture: Fixture, name: str, invocation: str, expect_stream: bool, extra: dict, act, verify) -> dict:
    """`act()` performs the whole SDK interaction and returns what the SDK gave; `verify(result)` lists return problems."""
    fixture.requests.clear()
    entry = {"sdk": "python", "call": name, "invocation": invocation, "exposed": True}
    try:
        result = act()
    except (AttributeError, TypeError) as error:
        entry.update(exposed=False, error=f"{type(error).__name__}: {error}")
        problems = [f"not exposed or documented arguments rejected: {error}"]
        result = None
    except Exception as error:  # noqa: BLE001 - black-box probe: report every failure
        entry.update(error=f"{type(error).__name__}: {error}")
        problems = [f"call raised {type(error).__name__}: {error}"]
        result = None
    else:
        problems = []
    requests = chat_requests(fixture)
    if entry.get("error") and not requests:
        entry["exposed"] = False  # the documented call failed before any request left the SDK
    entry["requests"] = requests
    if entry.get("error") is None:
        problems += check_request(requests, expect_stream, extra)
        entry["return"] = plain(result[1]) if isinstance(result, tuple) else plain(result)
        problems += verify(result)
    entry["confirmed"] = not problems
    entry["reason"] = "request has the documented shape and the return is the canned answer" if not problems else "; ".join(problems)
    return entry


def probe(fixture: Fixture) -> list[dict]:
    client = Honcho(base_url=fixture.url, workspace_id=WORKSPACE, api_key="probe-key", timeout=10)
    peer = client.peer(PEER)
    out = []

    def want(expected):
        return lambda got: [] if got == expected else [f"returned {got!r}, expected {expected!r}"]

    out.append(run_call(fixture, "chat", "peer.chat(query)", False, {},
                        lambda: peer.chat(QUERY), want(ANSWER)))

    def stream_text():
        stream = peer.chat(QUERY, stream=True)
        return "".join(stream.iter_text())
    out.append(run_call(fixture, "chat_stream", "peer.chat(query, stream=True) read with .iter_text()", True, {},
                        stream_text, want(ANSWER)))

    out.append(run_call(fixture, "chat_structured", "peer.chat(query, response_format=<JSON-schema dict>)", False,
                        {"response_format": SCHEMA},
                        lambda: peer.chat(QUERY, response_format=SCHEMA), want(STRUCTURED_ANSWER)))

    def evidence():
        result = peer.chat(QUERY, include_evidence=True)
        return result.content, result.evidence
    out.append(run_call(fixture, "chat_evidence", "peer.chat(query, include_evidence=True) -> .content, .evidence",
                        False, {"include_evidence": True}, evidence,
                        lambda got: ([] if got[0] == ANSWER else [f"content {got[0]!r}"]) +
                                    ([] if evidence_matches(got[1]) else [f"evidence {plain(got[1])!r}"])))

    def stream_evidence():
        stream = peer.chat_stream(QUERY, include_evidence=True)
        text = "".join(stream)  # ordinary iteration drains it; evidence is read after draining
        return text, stream.evidence
    out.append(run_call(fixture, "chat_stream_evidence",
                        "peer.chat_stream(query, include_evidence=True), drained by ordinary iteration, then .evidence",
                        True, {"include_evidence": True}, stream_evidence,
                        lambda got: ([] if got[0] == ANSWER else [f"text {got[0]!r}"]) +
                                    ([] if evidence_matches(got[1]) else [f"evidence {plain(got[1])!r}"])))
    return out


def observe(fixture: Fixture) -> list[dict]:
    """Informational only, never confirms a call: what the documented-but-unconfirmed calls' neighbours do.

    Reports the public attribute names of a returned object and whether plain iteration drains it, so the PR can say
    what a documented call would need; nothing here is listed in sdk-expected-calls.json.
    """
    client = Honcho(base_url=fixture.url, workspace_id=WORKSPACE, api_key="probe-key", timeout=10)
    peer = client.peer(PEER)
    out = []
    for label, make in (
        ("peer.chat_stream(query) iterated with for", lambda: peer.chat_stream(QUERY)),
        ("peer.chat_stream(query, include_evidence=True) iterated with for, then .evidence",
         lambda: peer.chat_stream(QUERY, include_evidence=True)),
    ):
        fixture.requests.clear()
        item = {"informational": True, "invocation": label}
        try:
            stream = make()
            item["public_attributes"] = sorted(n for n in dir(stream) if not n.startswith("_"))
            item["text"] = "".join(stream)
            item["evidence"] = plain(getattr(stream, "evidence", None))
            item["evidence_matches_canned"] = evidence_matches(item["evidence"])
        except Exception as error:  # noqa: BLE001
            item["error"] = f"{type(error).__name__}: {error}"
        item["requests"] = chat_requests(fixture)
        out.append(item)
    return out


def main() -> int:
    fixture = Fixture()
    try:
        report = {"sdk": "python", "package": "honcho-ai", "version": getattr(honcho, "__version__", None),
                  "fixture_url": fixture.url, "calls": probe(fixture), "observations": observe(fixture)}
    finally:
        fixture.close()
    json.dump(report, sys.stdout, indent=2)
    sys.stdout.write("\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())
