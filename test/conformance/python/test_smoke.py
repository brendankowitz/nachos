"""Smoke conformance: the unmodified honcho-ai SDK, used through its documented API, against a running Nachos."""

import json
import time
import uuid

import httpx
import pytest
from honcho import AuthenticationError, Honcho
from honcho.api_types import SessionPeerConfig

from conftest import MATCH_ALL
from sdk_exceptions import load_expected_calls, sdk_or_raw, write_record


def test_workspace_get_or_create_and_metadata(honcho: Honcho):
    # The SDK creates the workspace lazily on the first call, so the first metadata read is the get-or-create.
    assert honcho.get_metadata() == {}
    honcho.set_metadata({"owner": "conformance", "n": 1})
    assert honcho.get_metadata() == {"owner": "conformance", "n": 1}
    honcho.set_metadata({"n": 2})
    assert honcho.get_metadata() == {"n": 2}


def test_peer_get_or_create_and_metadata(honcho: Honcho):
    created = honcho.peer("alice", metadata={"role": "user"})
    assert created.id == "alice"
    again = honcho.peer("alice")
    assert again.id == "alice"
    assert again.get_metadata() == {"role": "user"}
    again.set_metadata({"role": "admin", "n": 3})
    assert honcho.peer("alice").get_metadata() == {"role": "admin", "n": 3}


def test_session_get_or_create_and_metadata(honcho: Honcho):
    created = honcho.session("s1", metadata={"topic": "intro"})
    assert created.id == "s1"
    again = honcho.session("s1")
    assert again.get_metadata() == {"topic": "intro"}
    again.set_metadata({"topic": "budget"})
    assert honcho.session("s1").get_metadata() == {"topic": "budget"}


def test_list_auto_paginates_over_25_sessions(honcho: Honcho):
    expected = {f"s{n:02d}" for n in range(25)}
    for session_id in expected:
        honcho.session(session_id, metadata={"batch": "b1"})

    page = honcho.sessions(filters={"metadata": {"batch": "b1"}}, size=10)
    assert (page.total, page.pages, len(page.items)) == (25, 3, 10)
    # Iterating the page follows the remaining pages on its own.
    assert {s.id for s in page} == expected

    assert honcho.workspaces(filters=MATCH_ALL).total >= 1


# honcho-ai 2.5.1 sends `POST .../list` with Content-Length 0 when no filters are given. Honcho accepts that, and so
# does Nachos (a zero-byte body is `{}`; a malformed or whitespace-only body is still a 422).
def test_list_without_filters(honcho: Honcho):
    honcho.session("s1")
    assert [s.id for s in honcho.sessions()] == ["s1"]


def test_session_peers_add_set_remove_and_peer_config(honcho: Honcho):
    alice, bob, carol = honcho.peer("alice"), honcho.peer("bob"), honcho.peer("carol")
    session = honcho.session("s1")

    def members() -> set[str]:
        return {p.id for p in session.peers()}

    session.add_peers([alice, bob])
    assert members() == {"alice", "bob"}
    session.set_peers([bob, carol])
    assert members() == {"bob", "carol"}
    session.remove_peers([bob])
    assert members() == {"carol"}

    # Peer-level configuration.
    assert alice.get_configuration().observe_me is None
    alice.set_configuration({"observe_me": False})
    assert alice.get_configuration().observe_me is False

    # Session-level peer configuration.
    session.add_peers([(alice, SessionPeerConfig(observe_others=True))])
    assert session.get_peer_configuration(alice).observe_others is True
    session.set_peer_configuration(alice, SessionPeerConfig(observe_me=False))
    assert session.get_peer_configuration(alice).observe_me is False


def test_batch_messages_list_get_and_update(honcho: Honcho):
    alice = honcho.peer("alice")
    session = honcho.session("s1")
    session.add_peers([alice])

    created = session.add_messages([alice.message(f"message {n}", metadata={"n": n}) for n in range(20)])
    assert [m.content for m in created] == [f"message {n}" for n in range(20)]
    assert len({m.id for m in created}) == 20

    listed = list(session.messages(filters=MATCH_ALL, size=7))
    assert {m.id for m in listed} == {m.id for m in created}

    fetched = session.get_message(created[3].id)
    assert (fetched.id, fetched.content, fetched.peer_id) == (created[3].id, "message 3", "alice")

    session.update_message(created[3].id, {"edited": True})
    assert session.get_message(created[3].id).metadata == {"edited": True}


def test_conclusions_create_list_get_delete(honcho: Honcho):
    alice, bob = honcho.peer("alice"), honcho.peer("bob")
    session = honcho.session("s1")
    session.add_peers([alice, bob])
    about_bob = alice.conclusions_of("bob")

    created = about_bob.create([
        {"content": "Bob prefers dark mode", "session_id": "s1"},
        {"content": "Bob works at Acme", "session_id": "s1"},
    ])
    assert [c.content for c in created] == ["Bob prefers dark mode", "Bob works at Acme"]
    assert {c.id for c in about_bob.list()} == {c.id for c in created}
    assert list(alice.conclusions.list()) == []

    assert about_bob.get(created[0].id).content == "Bob prefers dark mode"
    about_bob.delete(created[0].id)
    assert [c.id for c in about_bob.list()] == [created[1].id]


def test_conclusions_semantic_query(honcho: Honcho):
    # The conformance host runs the offline fake AI: its deterministic embeddings put identical text at distance 0, so the
    # query that repeats a conclusion verbatim must rank it first. That checks the wire shape and the embed-on-create path,
    # not retrieval quality.
    alice, bob = honcho.peer("alice"), honcho.peer("bob")
    session = honcho.session("s1")
    session.add_peers([alice, bob])
    about_bob = alice.conclusions_of("bob")
    created = about_bob.create([
        {"content": "Bob prefers dark mode", "session_id": "s1"},
        {"content": "Bob works at Acme", "session_id": "s1"},
    ])

    found = about_bob.query("Bob works at Acme", top_k=2)
    assert found[0].id == created[1].id
    assert found[0].content == "Bob works at Acme"
    assert len(found) <= 2
    assert alice.conclusions.query("Bob works at Acme") == []


def test_peer_card_get_and_set(honcho: Honcho):
    alice = honcho.peer("alice")
    # honcho-ai 2.5.1 sends PUT P/card without creating the target first, and Nachos answers 404 for a missing target
    # (open parity question, spec §9.3), so the target is created explicitly.
    honcho.peer("bob")

    assert alice.get_card() is None
    assert alice.set_card(["Likes Python", "Lives in NYC"]) == ["Likes Python", "Lives in NYC"]
    alice.set_card(["Works at Acme"], target="bob")
    assert alice.get_card() == ["Likes Python", "Lives in NYC"]
    assert alice.get_card(target="bob") == ["Works at Acme"]


def test_idempotent_replay_returns_same_batch(nachos, workspace_id: str):
    # honcho-ai takes extra request headers per client (`default_headers`), so a dedicated client replays one batch
    # under one Idempotency-Key. Spec 9.1: the replay returns the stored response and performs no second mutation.
    replaying = nachos.client(workspace_id, timeout=10, default_headers={"Idempotency-Key": f"py-{uuid.uuid4()}"})
    alice = replaying.peer("alice")
    session = replaying.session("s1")
    session.add_peers([alice])

    batch = [alice.message(f"replayed {n}") for n in range(3)]
    first = session.add_messages(batch)
    second = session.add_messages(batch)

    assert [m.id for m in second] == [m.id for m in first]
    assert len(list(session.messages(filters=MATCH_ALL))) == 3

    # Contrast: without the header the same batch is stored twice (spec 9.1: such requests behave exactly like Honcho),
    # so the assertions above are not satisfied by a server that merely ignores repeated batches.
    plain = nachos.client(workspace_id, timeout=10)
    plain_alice = plain.peer("alice")
    plain_session = plain.session("s2")
    plain_session.add_peers([plain_alice])
    unkeyed = [plain_alice.message(f"unkeyed {n}") for n in range(3)]
    unkeyed_first = plain_session.add_messages(unkeyed)
    unkeyed_second = plain_session.add_messages(unkeyed)
    assert {m.id for m in unkeyed_second}.isdisjoint(m.id for m in unkeyed_first)
    assert len(list(plain_session.messages(filters=MATCH_ALL))) == 6


def test_session_context_and_search(honcho: Honcho):
    alice, bob = honcho.peer("alice"), honcho.peer("bob")
    session = honcho.session("s1")
    session.add_peers([alice, bob])
    contents = ["I like green tea", "The train was late", "See you tomorrow"]
    session.add_messages([alice.message(contents[0]), bob.message(contents[1]), alice.message(contents[2])])

    # Three messages are under every summary threshold, so the context is the messages alone, oldest first.
    context = session.context(summary=True, tokens=2000)
    assert [m.content for m in context.messages] == contents
    assert context.summary is None

    # The conformance host is in-memory, where lexical search sees a message as soon as it is stored (on SQL the full-text
    # index populates asynchronously). Vector matches may add other messages, so only membership is checked.
    assert contents[0] in [m.content for m in session.search("green tea")]
    assert contents[0] in [m.content for m in bob.search("green tea")]


def test_session_delete_is_accepted_and_blocks_writes(nachos, honcho: Honcho, workspace_id: str):
    alice = honcho.peer("alice")
    doomed = honcho.session("s1")
    doomed.add_peers([alice])
    doomed.add_messages([alice.message("soon gone")])
    kept = honcho.session("s2")
    kept.add_peers([alice])

    # 202 with no body: the SDK call returns without raising.
    doomed.delete()

    # Plain HTTP, because the SDK handles re-create a session on first use. A write under the deleted session is a 409
    # while its job runs, or a 404 once the job has removed it.
    base = f"{nachos.base_url}/v3/workspaces/{workspace_id}"
    headers = {"Authorization": f"Bearer {nachos.admin_key}"}
    late = httpx.post(f"{base}/sessions/s1/messages", json={"messages": [{"content": "late", "peer_id": "alice"}]}, headers=headers)
    assert late.status_code in (404, 409)
    jobs = httpx.get(f"{base}/jobs", headers=headers)
    assert jobs.status_code == 200
    assert [(job["type"], job["target"]) for job in jobs.json()["items"]] == [("deletion", {"kind": "session", "id": "s1"})]

    # Honcho's DELETE W: "Returns 409 Conflict if the workspace contains active sessions."
    with pytest.raises(Exception) as conflict:
        honcho.delete_workspace(workspace_id)
    assert getattr(conflict.value, "status", None) == 409

    kept.delete()
    honcho.delete_workspace(workspace_id)


def _admin_headers(nachos) -> dict[str, str]:
    return {"Authorization": f"Bearer {nachos.admin_key}"}


# The peer chat scenarios. The conformance host runs the offline fake AI: its deriver turns each message into a
# conclusion with the message's own text, and its dialectic answer joins the prefetched conclusions, so the answer and
# the evidence must name every seeded message. Each SDK call goes through `sdk_or_raw`: a fixture-confirmed call
# (sdk-expected-calls.json) runs through the SDK with a raw-HTTP twin for the exception path; any other call is raw-HTTP
# wire-only coverage. Terminal SSE frames are asserted on raw HTTP only, never through an SDK text iterator.
#
# No SDK source was read. Each SDK call below comes from an example on a public Honcho docs page; the quoted snippet is
# the shape the page shows (as recorded in the M4 plan's Global Constraints):
#   chat: Chat page, Basic Usage, https://honcho.dev/docs/v3/documentation/features/chat#basic-usage:
#     "`answer = peer.chat(query)`".
#   chat_structured: Chat page, same URL: "`peer.chat(query, response_format=...)`".
#   chat_evidence: Chat page, same URL: "`peer.chat("...", include_evidence=True)` with `result.content` and
#     `result.evidence`".
#   chat_stream_evidence: Evidence page, https://honcho.dev/docs/v3/documentation/features/advanced/evidence:
#     "`peer.chat_stream("...", include_evidence=True)` with `stream.evidence` after draining".
#   chat_stream (Chat page: "`peer.chat(query, stream=True)` then `response_stream.iter_text()`") is documented but not
#     fixture-confirmed, so it has no SDK call here: one raw-HTTP request covers it, and a guard refuses a manifest entry.
CHAT_QUERY = "What do you know about me?"
SEEDED = ("I like green tea", "I walk to work")
LIKES_SCHEMA = {
    "type": "object",
    "properties": {"likes": {"type": "string"}, "count": {"type": "integer"}},
    "required": ["likes"],
}


def _seed_and_drain(nachos, honcho: Honcho, workspace_id: str):
    alice = honcho.peer("alice")
    session = honcho.session("s1")
    session.add_peers([alice])
    session.add_messages([alice.message(text) for text in SEEDED])

    deadline = time.monotonic() + 30
    while True:
        status = httpx.get(f"{nachos.base_url}/v3/workspaces/{workspace_id}/queue/status", headers=_admin_headers(nachos))
        assert status.status_code == 200, status.text
        units = status.json()
        if units["total_work_units"] > 0 and units["pending_work_units"] == 0 and units["in_progress_work_units"] == 0:
            return alice
        assert time.monotonic() < deadline, f"the deriver queue did not drain within 30s: {units}"
        time.sleep(0.2)


def _raw_chat(nachos, workspace_id: str, **body) -> httpx.Response:
    return httpx.post(
        f"{nachos.base_url}/v3/workspaces/{workspace_id}/peers/alice/chat",
        json={"query": CHAT_QUERY, **body},
        headers=_admin_headers(nachos),
        timeout=30,
    )


def _raw_json(nachos, workspace_id: str, **body) -> dict:
    response = _raw_chat(nachos, workspace_id, stream=False, **body)
    assert response.status_code == 200, response.text
    assert response.headers["content-type"].startswith("application/json"), response.headers["content-type"]
    return response.json()


def _raw_stream(nachos, workspace_id: str, **body) -> tuple[str, dict]:
    """Reads the SSE body strictly: every event is a single `data: <json>` line, every frame before the last is exactly
    `{"delta":{"content":<string>},"done":false}`. Returns the concatenated delta text and the terminal frame."""
    response = _raw_chat(nachos, workspace_id, stream=True, **body)
    assert response.status_code == 200, response.text
    assert response.headers["content-type"].startswith("text/event-stream"), response.headers["content-type"]
    assert response.text.endswith("\n\n"), f"the stream does not end with a complete event: {response.text[-80:]!r}"
    frames = []
    for event in response.text[:-2].split("\n\n"):
        assert event.startswith("data: ") and "\n" not in event, f"malformed SSE event: {event!r}"
        frames.append(json.loads(event[len("data: "):]))
    *deltas, terminal = frames
    for frame in deltas:
        assert set(frame) == {"delta", "done"} and frame["done"] is False, frame
        assert set(frame["delta"]) == {"content"} and isinstance(frame["delta"]["content"], str), frame
    return "".join(frame["delta"]["content"] for frame in deltas), terminal


def _assert_answer(content: object) -> None:
    assert isinstance(content, str), content
    for text in SEEDED:
        assert text in content, f"{text!r} missing from the answer {content!r}"


def _assert_likes(content: object) -> None:
    value = json.loads(content)
    assert isinstance(value, dict) and isinstance(value.get("likes"), str), value
    if "count" in value:
        assert isinstance(value["count"], int) and not isinstance(value["count"], bool), value


def _assert_evidence(conclusion_contents) -> None:
    contents = list(conclusion_contents)
    assert set(SEEDED) <= set(contents), f"the evidence does not list the prefetched conclusions: {contents}"


def test_peer_chat_json_and_stream(nachos, honcho: Honcho, workspace_id: str):
    alice = _seed_and_drain(nachos, honcho, workspace_id)
    reference = _raw_json(nachos, workspace_id)
    assert "evidence" not in reference, reference
    answer = reference["content"]
    _assert_answer(answer)

    def raw_stream_plain() -> None:
        text, terminal = _raw_stream(nachos, workspace_id)
        assert text == answer
        assert terminal == {"done": True}

    def sdk_chat() -> None:
        assert alice.chat(CHAT_QUERY) == answer

    def raw_chat() -> None:
        assert _raw_json(nachos, workspace_id)["content"] == answer

    sdk_or_raw("python", "chat", sdk_chat, raw_chat)
    # No SDK implementation exists for chat_stream, so listing it would make `sdk_or_raw` record the raw twin as an SDK pass.
    assert ("python", "chat_stream") not in load_expected_calls(), (
        "python chat_stream is listed in sdk-expected-calls.json but has no SDK call: add one citing the public docs first"
    )
    # The terminal frame of a plain stream is exactly {"done":true}, with no evidence: checked on raw HTTP.
    raw_stream_plain()


def test_peer_chat_structured_and_evidence(nachos, honcho: Honcho, workspace_id: str):
    alice = _seed_and_drain(nachos, honcho, workspace_id)

    sdk_or_raw(
        "python",
        "chat_structured",
        lambda: _assert_likes(alice.chat(CHAT_QUERY, response_format=LIKES_SCHEMA)),
        lambda: _assert_likes(_raw_json(nachos, workspace_id, response_format=LIKES_SCHEMA)["content"]),
    )

    def sdk_evidence() -> None:
        result = alice.chat(CHAT_QUERY, include_evidence=True)
        _assert_answer(result.content)
        _assert_evidence(conclusion.content for conclusion in result.evidence.conclusions)

    def raw_evidence() -> None:
        body = _raw_json(nachos, workspace_id, include_evidence=True)
        _assert_answer(body["content"])
        _assert_evidence(conclusion["content"] for conclusion in body["evidence"]["conclusions"])

    def sdk_stream_evidence() -> None:
        stream = alice.chat_stream(CHAT_QUERY, include_evidence=True)
        _assert_answer("".join(chunk for chunk in stream))
        # The evidence arrives with the terminal frame, so it is read only once the stream is drained.
        _assert_evidence(conclusion.content for conclusion in stream.evidence.conclusions)

    def raw_stream_evidence() -> None:
        text, terminal = _raw_stream(nachos, workspace_id, include_evidence=True)
        _assert_answer(text)
        assert set(terminal) == {"done", "evidence"} and terminal["done"] is True, terminal
        _assert_evidence(conclusion["content"] for conclusion in terminal["evidence"]["conclusions"])

    sdk_or_raw("python", "chat_evidence", sdk_evidence, raw_evidence)
    sdk_or_raw("python", "chat_stream_evidence", sdk_stream_evidence, raw_stream_evidence)
    # The terminal frame of an evidence stream carries the evidence: checked on raw HTTP every time.
    raw_stream_evidence()


def test_unimplemented_route_surfaces_501_promptly(nachos, workspace_id: str):
    # Raw HTTP: the 501 probe is a wire check, not an SDK call. Session clone is still unimplemented in this version.
    started = time.monotonic()
    response = httpx.post(
        f"{nachos.base_url}/v3/workspaces/{workspace_id}/sessions/s1/clone", headers=_admin_headers(nachos), timeout=3
    )
    assert response.status_code == 501, response.text
    assert time.monotonic() - started < 3


def test_peer_scoped_key_reads_members_but_cannot_list_workspaces(nachos):
    if nachos.auth_mode != "enforced":
        pytest.skip("authentication is disabled (launcher run with --allow-auth-disabled)")

    workspace, peer_id = nachos.auth_workspace, nachos.auth_peer
    suffix = uuid.uuid4().hex[:8]
    admin = nachos.client(workspace, timeout=10)
    member = admin.peer(peer_id)
    session = admin.session(f"py-auth-{suffix}")
    session.add_peers([member])
    session.add_messages([member.message("visible to the member")])
    # A session the key's peer is not a member of.
    stranger = admin.peer(f"stranger-{suffix}")
    other = admin.session(f"py-auth-other-{suffix}")
    other.add_peers([stranger])
    other.add_messages([stranger.message("not for the member")])

    # The SDK's high-level handles (`session()`, `peer()`) first get-or-create the workspace, which is a write. A
    # peer-scoped key must not have workspace-wide access (narrowest-scope rule), so Nachos answers 401 and the SDK
    # raises its authentication error.
    scoped = nachos.client(workspace, api_key=nachos.peer_key, timeout=10)
    with pytest.raises(AuthenticationError) as ensure_denied:
        scoped.session(session.id)
    assert ensure_denied.value.status == 401

    # REST AUTHORIZATION CHECK, not an SDK read: a peer-scoped key may read the sessions its peer is an active member
    # of, over the documented REST route, so that is checked with a plain HTTP client. The public SDK reference
    # documents no handle that avoids the get-or-create above ("`peer()` and `session()` always make a get-or-create
    # API call"), so the SDK cannot make this read with a peer-scoped key (limitation tracked under issue #11).
    headers = {"Authorization": f"Bearer {nachos.peer_key}"}
    member_read = httpx.post(
        f"{nachos.base_url}/v3/workspaces/{workspace}/sessions/{session.id}/messages/list", json={}, headers=headers
    )
    assert member_read.status_code == 200
    assert [m["content"] for m in member_read.json()["items"]] == ["visible to the member"]

    # A session the peer is not a member of is refused with the same 401 as a missing one, so membership cannot be probed.
    stranger_read = httpx.post(
        f"{nachos.base_url}/v3/workspaces/{workspace}/sessions/{other.id}/messages/list", json={}, headers=headers
    )
    assert stranger_read.status_code == 401

    with pytest.raises(AuthenticationError) as denied:
        list(scoped.workspaces(filters=MATCH_ALL))
    assert denied.value.status == 401
    # Named record, so the CI gate requires this scenario's denials by name rather than inferring them from counts.
    write_record({"record": "SCOPED-DENIAL", "sdk": "python", "status": "passed"})
