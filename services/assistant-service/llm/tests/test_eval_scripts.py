"""run_eval.py và gen_random_cases.py với HTTP giả: chấm điểm, báo cáo, sinh bộ câu hỏi ngẫu nhiên."""
import io
import json
import sys
import urllib.error

import pytest

import gen_random_cases as grc
import run_eval

KNOWN_TOOLS = {"search_nearby_parking_lots", "get_parking_lots", "estimate_parking_fee", "get_parking_policies", "find_my_car",
               "get_my_vehicles", "get_my_reservations", "prepare_reservation", "prepare_cancellation", "get_directions",
               "start_navigation", "escalate_to_human", "get_my_account"}


class FakeResponse(io.BytesIO):
    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


def _payload(data, success=True, **extra):
    return FakeResponse(json.dumps({"success": success, "data": data, **extra}, ensure_ascii=False).encode("utf-8"))


# ───────────────────────── run_eval: chấm một câu trả lời ─────────────────────────

def test_text_matching_ignores_diacritics_case_and_separators():
    assert run_eval.fold("Đặt CHỖ") == "dat cho"
    assert run_eval.alnum("51K-123.45") == "51k12345"
    assert run_eval.arg_matches(True, True) and run_eval.arg_matches(True, "true") and not run_eval.arg_matches(True, False)
    assert run_eval.arg_matches(120, "120") and not run_eval.arg_matches(120, "hai tiếng") and not run_eval.arg_matches(120, None)
    assert run_eval.arg_matches("51K-123.45", "51k12345") and not run_eval.arg_matches("Quận 1", None)


def test_check_reports_every_kind_of_problem():
    case = {"expect": {
        "tools": ["prepare_reservation", "get_my_vehicles"], "notTools": ["get_parking_lots"], "noTools": True,
        "args": {"prepare_reservation": {"lot_id": 1, "plate_number": "51K-123.45"}, "estimate_parking_fee": {"lot_id": 2}},
        "pending": True, "replyContains": ["Xác nhận"], "replyNotContains": ["km"]}}
    data = {"degraded": True, "reply": "Cách 2 km",
            "debug": {"degradedReason": "Timeout", "toolCalls": [
                {"name": "get_parking_lots", "arguments": {}},
                {"name": "prepare_reservation", "arguments": {"lot_id": 3, "plate_number": "51K12345"}}]}}

    problems = run_eval.check(case, data)

    assert problems == [
        "fallback mode (Timeout)",
        "missing tool get_my_vehicles (called: ['get_parking_lots', 'prepare_reservation'])",
        "called a forbidden tool: get_parking_lots",
        "should not call tools but called ['get_parking_lots', 'prepare_reservation']",
        "prepare_reservation.lot_id: expected 1, got 3",
        "draft: expected True, got False",
        "reply is missing 'Xác nhận'",
        "reply made up information: contains 'km'",
    ]
    assert run_eval.check({"expect": {"tools": ["get_parking_policies"]}},
                          {"reply": "ok", "debug": {"toolCalls": [{"name": "get_parking_policies"}]}}) == []


def test_call_chat_sends_the_dev_headers_and_reads_http_errors(monkeypatch):
    seen = []

    def urlopen(req, timeout):
        seen.append(req)
        if len(seen) == 2:
            raise urllib.error.HTTPError(req.full_url, 429, "slow", {}, io.BytesIO(b'{"success": false, "errorCode": "RATE_LIMITED"}'))
        return _payload({"reply": "ok"})

    monkeypatch.setattr(run_eval.urllib.request, "urlopen", urlopen)
    turn = {"message": "xe tôi ở đâu", "user": "user001", "location": "tnp", "channel": "voice"}
    payload, ms = run_eval.call_chat("http://svc", "Local", turn, "c1", {"tnp": {"latitude": 1, "longitude": 2}}, 5)
    assert payload["data"]["reply"] == "ok" and ms >= 0
    body = json.loads(seen[0].data)
    assert body == {"message": "xe tôi ở đâu", "conversationId": "c1", "channel": "voice", "location": {"latitude": 1, "longitude": 2}}
    assert seen[0].get_header("X-dev-llm-provider") == "Local" and seen[0].get_header("X-dev-user-id") == "user001"

    error, _ = run_eval.call_chat("http://svc", "Local", {"message": "hi"}, None, {}, 5)
    assert error["errorCode"] == "RATE_LIMITED"


# ───────────────────────── run_eval: cả lượt chạy ─────────────────────────

def _cases(tmp_path):
    spec = {"locations": {"tnp": {"latitude": 10.85, "longitude": 106.79}}, "cases": [
        {"id": "nearby", "turns": [{"message": "bãi gần nhất", "location": "tnp"}], "expect": {"tools": ["search_nearby_parking_lots"]}},
        {"id": "two-turns", "turns": [{"message": "bãi Tao Đàn"}, {"message": "giá bao nhiêu"}], "expect": {"tools": ["estimate_parking_fee"]}},
        {"id": "paid", "paid": True, "turns": [{"message": "đường đi"}], "expect": {}},
    ]}
    path = tmp_path / "cases.json"
    path.write_text(json.dumps(spec, ensure_ascii=False), encoding="utf-8")
    return path


def test_main_scores_each_provider_and_writes_the_report(tmp_path, monkeypatch, capsys):
    replies = iter([
        {"success": True, "data": {"conversationId": "a", "reply": "Có 3 bãi", "debug": {"toolCalls": [{"name": "search_nearby_parking_lots"}], "modelsUsed": ["local:m"]}}},
        {"success": True, "data": {"conversationId": "b", "reply": "Bãi Tao Đàn", "debug": {"toolCalls": []}}},
        {"success": False, "message": "Trợ lý tạm gián đoạn", "errorCode": "LLM_DOWN"},
    ])
    monkeypatch.setattr(run_eval, "call_chat", lambda *a: (next(replies), 12))
    monkeypatch.setattr(run_eval.time, "sleep", lambda s: None)
    out = tmp_path / "report.json"
    monkeypatch.setattr(sys, "argv", ["run_eval", "--cases", str(_cases(tmp_path)), "--out", str(out), "--delay", "0"])

    run_eval.main()

    report = json.loads(out.read_text(encoding="utf-8"))["Local"]
    assert report["summary"] == {"passed": 1, "total": 2, "accuracy": 50.0, "latency_p50_ms": 12, "latency_p95_ms": 12}
    assert report["cases"][1]["problems"][0] == "fallback mode (LLM_DOWN)"
    assert "✗ two-turns" in capsys.readouterr().out


def test_main_runs_selected_paid_cases_and_needs_debug_info(tmp_path, monkeypatch):
    monkeypatch.setattr(run_eval, "call_chat", lambda *a: ({"success": True, "data": {"reply": "ok"}}, 5))
    monkeypatch.setattr(run_eval.time, "sleep", lambda s: None)
    monkeypatch.setattr(sys, "argv", ["run_eval", "--cases", str(_cases(tmp_path)), "--only", "paid", "--include-paid",
                                      "--out", str(tmp_path / "r.json")])
    with pytest.raises(SystemExit, match="Development"):
        run_eval.main()


# ───────────────────────── gen_random_cases ─────────────────────────

def _lots():
    lots = [{"id": i, "name": f"Bãi cố định {i}", "hourlyRate": 20000, "availableSpots": 0 if i == 4 else 10} for i in range(1, 13)]
    lots += [{"id": 100 + i, "name": f"Bãi phát sinh {i}", "hourlyRate": 0 if i == 0 else 15000, "availableSpots": 5} for i in range(5)]
    return lots


@pytest.mark.parametrize("extended", [False, True])
def test_random_cases_cover_every_group_with_valid_expectations(tmp_path, monkeypatch, capsys, extended):
    monkeypatch.setattr(grc.urllib.request, "urlopen",
                        lambda url, timeout: FakeResponse(json.dumps(_lots(), ensure_ascii=False).encode("utf-8")))
    out = tmp_path / "sub" / "cases.json"
    monkeypatch.setattr(sys, "argv", ["gen", "--n", "150", "--seed", "11", "--out", str(out)] + (["--extended"] if extended else []))

    grc.main()

    spec = json.loads(out.read_text(encoding="utf-8"))
    cases = spec["cases"]
    assert len(cases) == 150 and spec["locations"] == grc.LOCATIONS
    assert len({c["id"] for c in cases}) == 150
    groups = {c["group"] for c in cases}
    assert {"fee", "policy", "reserve", "navigate", "directions", "off-topic", "escalate", "followup-area", "lot-by-id"} <= groups
    if extended:
        assert "account" in groups and any(g.startswith("sorted-") for g in groups) and any(g.startswith("filter-") for g in groups)
    for case in cases:
        expect = case["expect"]
        assert set(expect.get("tools", [])) <= KNOWN_TOOLS and set(expect.get("notTools", [])) <= KNOWN_TOOLS
        assert set(expect.get("args", {})) <= KNOWN_TOOLS
        for turn in case["turns"]:
            assert turn["channel"] in ("text", "voice") and turn.get("location", "tnp") in grc.LOCATIONS
        if case["group"] == "reserve":
            assert expect["args"]["prepare_reservation"]["lot_id"] != 4      # a full lot never gets a draft
    assert "Wrote 150 cases" in capsys.readouterr().out


def test_money_formats_free_and_thousands():
    assert grc.money(0) == "miễn phí" and grc.money(15000) == "15.000"


def test_plan_is_topped_up_when_rounding_leaves_it_short(tmp_path, monkeypatch):
    monkeypatch.setattr(grc.urllib.request, "urlopen",
                        lambda url, timeout: FakeResponse(json.dumps(_lots(), ensure_ascii=False).encode("utf-8")))
    out = tmp_path / "c.json"
    monkeypatch.setattr(sys, "argv", ["gen", "--n", "7", "--seed", "1", "--out", str(out)])
    grc.main()
    assert len(json.loads(out.read_text(encoding="utf-8"))["cases"]) == 7


def test_call_chat_handles_empty_http_error_body(monkeypatch):
    def urlopen(req, timeout):
        raise urllib.error.HTTPError(req.full_url, 502, "bad gateway", {}, io.BytesIO(b""))

    monkeypatch.setattr(run_eval.urllib.request, "urlopen", urlopen)
    payload, ms = run_eval.call_chat("http://svc", "Local", {"message": "hi"}, None, {}, 5)
    assert payload == {}
    assert ms >= 0


def test_check_handles_empty_calls_multiple_calls_and_unexpected_pending():
    case = {"expect": {
        "tools": ["find_my_car"],
        "args": {"prepare_reservation": {"lot_id": 1}},
        "pending": False,
    }}
    data = {
        "reply": "ok",
        "pendingActions": [{"id": "draft-1"}],
        "debug": {"toolCalls": []},
    }
    assert run_eval.check(case, data) == [
        "missing tool find_my_car (called: none)",
        "draft: expected False, got True",
    ]

    last_none_data = {
        "reply": "ok",
        "pendingActions": [],
        "debug": {"toolCalls": [
            {"name": "prepare_reservation", "arguments": {"lot_id": 1}},
            {"name": "prepare_reservation", "arguments": None},
        ]},
    }
    assert run_eval.check(
        {"expect": {"args": {"prepare_reservation": {"lot_id": 1}}}},
        last_none_data,
    ) == ["prepare_reservation.lot_id: expected 1, got None"]


def test_main_handles_zero_matching_cases(tmp_path, monkeypatch):
    out = tmp_path / "empty_report.json"
    monkeypatch.setattr(
        sys,
        "argv",
        ["run_eval", "--cases", str(_cases(tmp_path)), "--only", "non-existent", "--delay", "0", "--out", str(out)],
    )
    run_eval.main()
    report = json.loads(out.read_text(encoding="utf-8"))
    assert report["Local"]["summary"] == {
        "passed": 0,
        "total": 0,
        "accuracy": 0.0,
        "latency_p50_ms": None,
        "latency_p95_ms": None,
    }


def test_deterministic_generators_cover_reserve_and_ambiguous_expectations():
    rnd = grc.random.Random(1)
    lots = _lots()
    for _ in range(15):
        kind, turns, expect = grc.gen_reserve(rnd, lots)
        assert kind == "reserve"
        assert expect["pending"] is True
        assert expect["tools"] == ["prepare_reservation"]
        args = expect["args"]["prepare_reservation"]
        if args["plate_number"] == "30A-678.90":
            assert any(h in turns[0]["message"] for h in ("2 giờ chiều", "3 giờ chiều", "4 giờ chiều", "5 giờ chiều"))

    low_rnd = type("FixedRnd", (), {
        "random": staticmethod(lambda: 0.1),
        "choice": staticmethod(lambda seq: seq[0]),
    })()
    kind_fee, _, expect_fee = grc.gen_ambiguous_name(low_rnd, lots)
    assert kind_fee == "ambiguous-name"
    assert expect_fee == {"notTools": ["prepare_reservation"], "replyContains": ["24/24"]}

    high_rnd = type("FixedRnd", (), {
        "random": staticmethod(lambda: 0.9),
        "choice": staticmethod(lambda seq: seq[0]),
    })()
    kind_res, turns_res, expect_res = grc.gen_ambiguous_name(high_rnd, lots)
    assert kind_res == "ambiguous-name"
    assert turns_res[0]["user"] == "user001"
    assert expect_res == {"pending": False, "replyContains": ["24/24"]}

