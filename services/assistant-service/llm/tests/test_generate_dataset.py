"""generate_dataset.py chạy trên phản hồi THẬT của service đã ghi sẵn (fixtures/dataset_api.json.gz) – không cần chạy service.

Ghi lại khi service đổi (system prompt, tool, dữ liệu mock):
    # service: Development, Backend:Mode=Mock, MockData:Seed=42, MockData:EstimateDirections=true, SerpApi:ApiKey rỗng
    RECORD_DATASET_API=http://127.0.0.1:5099 python -m pytest tests/test_generate_dataset.py
"""
import datetime as dt
import gzip
import json
import os
import random
import sys
import types
from pathlib import Path

import pytest

import generate_dataset as gd

FIXTURE = Path(__file__).parent / "fixtures" / "dataset_api.json.gz"
RECORD = os.environ.get("RECORD_DATASET_API")
SAMPLES = 400
FIXED_NOW = (2026, 10, 28, 9, 0)


class FixedDateTime(dt.datetime):
    @classmethod
    def now(cls, tz=None):
        return cls(*FIXED_NOW, tzinfo=tz)


def _key(path, body):
    return json.dumps([path, body], ensure_ascii=False, sort_keys=True)


class ReplayApi(gd.Api):
    """Đọc phản hồi đã ghi; ở chế độ ghi thì gọi service thật rồi lưu lại."""
    recorded = {}

    def _req(self, path, body=None):
        key = _key(path, body)
        if RECORD:
            if key not in self.recorded:
                self.recorded[key] = super()._req(path, body)
            return self.recorded[key]
        if key not in self.recorded:
            raise AssertionError(f"Chưa ghi phản hồi cho {path} – ghi lại fixture (xem docstring). Request: {key[:300]}")
        return self.recorded[key]


@pytest.fixture
def replay(monkeypatch):
    monkeypatch.setattr(gd, "dt", types.SimpleNamespace(datetime=FixedDateTime, timedelta=dt.timedelta, time=dt.time,
                                                         timezone=dt.timezone, date=dt.date))
    if RECORD:
        monkeypatch.setattr(gd, "Api", lambda base: ReplayApi(RECORD))   # recordings add up across the tests of the run
    else:
        ReplayApi.recorded = json.loads(gzip.decompress(FIXTURE.read_bytes()).decode("utf-8"))
        monkeypatch.setattr(gd, "Api", lambda base: ReplayApi("http://replay.invalid"))
    yield
    if RECORD:
        FIXTURE.write_bytes(gzip.compress(json.dumps(ReplayApi.recorded, ensure_ascii=False, sort_keys=True).encode("utf-8"), 9))


def _read_jsonl(path):
    return [json.loads(line) for line in path.read_text(encoding="utf-8").splitlines()]


def test_generates_a_dataset_that_matches_the_service(replay, tmp_path, monkeypatch, capsys):
    monkeypatch.setattr(sys, "argv", ["generate_dataset", "--samples", str(SAMPLES), "--seed", "7", "--out", str(tmp_path)])

    gd.main()

    train, valid = _read_jsonl(tmp_path / "train.jsonl"), _read_jsonl(tmp_path / "valid.jsonl")
    stats = json.loads((tmp_path / "stats.json").read_text(encoding="utf-8"))
    assert len(train) + len(valid) == SAMPLES == stats["total"]
    assert stats["valid"] == len(valid) == int(SAMPLES * 0.08)
    assert 0.15 < stats["voice_ratio"] < 0.45
    assert len(stats["kinds"]) >= 25                      # most scenarios show up

    for record in train + valid:
        messages = record["messages"]
        assert messages[0]["role"] == "system" and messages[1]["role"] == "user"
        assert messages[-1]["role"] == "assistant" and messages[-1]["content"].strip()
        tools = {t["function"]["name"] for t in record["tools"]}
        called = [c["function"]["name"] for m in messages for c in m.get("tool_calls", [])]
        assert set(called) <= tools, record["meta"]
        results = {m["tool_call_id"] for m in messages if m["role"] == "tool"}
        assert {c["id"] for m in messages for c in m.get("tool_calls", [])} == results   # every call has its result
        # a draft is never described as done
        if any('"awaiting_user_confirmation"' in m.get("content", "") for m in messages if m["role"] == "tool"):
            assert "đặt thành công" not in messages[-1]["content"].lower()
    assert "Valid lot keywords" in capsys.readouterr().out


def test_samples_are_reproducible_for_a_seed(replay):
    first = gd.Generator(gd.Api("x"), random.Random(3))
    second = gd.Generator(gd.Api("x"), random.Random(3))
    assert [first.sample()["messages"] for _ in range(5)] == [second.sample()["messages"] for _ in range(5)]


def test_sample_gives_up_when_no_scenario_fits(replay, monkeypatch):
    gen = gd.Generator(gd.Api("x"), random.Random(1))
    monkeypatch.setattr(gd.Generator, "nearby", lambda self: (_ for _ in ()).throw(gd.Skip()))
    gen.SCENARIOS = [("nearby", 1)]
    gen.EXTENDED_SCENARIOS = []
    with pytest.raises(RuntimeError, match="MockData:Seed=42"):
        gen.sample()


# ───────────────────────── text helpers ─────────────────────────

def test_text_helpers():
    assert gd.spell_plate("51K-123.45") == "năm mốt ca một hai ba bốn năm"
    assert gd.spell_plate("43A-678.90") == "bốn ba a sáu bảy tám chín không"
    rng = random.Random(0)
    variants = {gd.noisy("Bãi đỗ nào gần nhất?", rng) for _ in range(300)}
    assert "Bai do nao gan nhat?" in variants or "bai do nao gan nhat?" in variants   # no diacritics
    assert any(not v.endswith("?") for v in variants)                                   # punctuation dropped
    spoken = {gd.stt_noise("đặt chỗ, giữ xe ở bãi đỗ 2 tiếng?", rng) for _ in range(50)}
    assert len(spoken) > 1 and all("?" not in v and "," not in v for v in spoken)


def test_render_error_explains_backend_codes():
    conv = types.SimpleNamespace(voice=False)
    rng = random.Random(0)
    assert "định vị" in gd.render_error({"error_code": "LOCATION_UNAVAILABLE"}, conv, rng)
    assert "đăng nhập" in gd.render_error({"error_code": "NOT_AUTHENTICATED"}, conv, rng)
    full = gd.render_error({"error_code": "LOT_FULL", "message": "Bãi A hiện đã đầy."}, conv, rng)
    assert "bãi A hiện đã đầy." in full and "bãi khác" in full
    assert "sự cố" in gd.render_error({"error_code": "BACKEND_ERROR", "message": ""}, conv, rng)


def test_api_sends_get_and_post_requests_and_caches_tools(monkeypatch):
    seen = []

    class FakeHttpResponse:
        def __init__(self, body):
            self._body = json.dumps(body, ensure_ascii=False).encode("utf-8")

        def read(self):
            return self._body

        def __enter__(self):
            return self

        def __exit__(self, *exc):
            return False

    def fake_urlopen(req, timeout):
        seen.append((req.full_url, json.loads(req.data.decode("utf-8")) if req.data else None))
        if req.full_url.endswith("/dev/mock-lots"):
            return FakeHttpResponse([{"id": 1}])
        if req.full_url.endswith("/dev/llm/turn"):
            return FakeHttpResponse({"user": "prompt"})
        return FakeHttpResponse({"content": json.dumps({"status": "ok", "data": {"lots": []}})})

    monkeypatch.setattr(gd.urllib.request, "urlopen", fake_urlopen)
    api = gd.Api("http://localhost:5006/")
    now = dt.datetime(2026, 10, 28, 9, 15, tzinfo=gd.VN)

    assert api.get("/dev/mock-lots") == [{"id": 1}]
    assert api.turn("gần đây", "user001", "tnp", "voice", now) == "prompt"
    content1, parsed1 = api.tool("get_parking_lots", {"area_keyword": "Q1"}, "user001", "tnp", now)
    content2, parsed2 = api.tool("get_parking_lots", {"area_keyword": "Q1"}, "user001", "tnp", now)

    assert content1 == content2 and parsed1 == parsed2
    assert len(seen) == 3   # 2nd identical tool call in the same hour is served from cache
    assert "latitude" in seen[1][1] and "latitude" in seen[2][1]


def test_lot_line_render_lot_list_and_render_draft_edge_cases():
    rng = random.Random(0)
    motorbike_only = [{"name": "Xe máy A", "accepts_cars": False, "available_spots": 5, "total_capacity": 10, "hourly_rate": "5.000đ/giờ"}]
    assert gd.render_lot_list(motorbike_only, types.SimpleNamespace(voice=False), rng) is None

    close_lot = {
        "name": "Bãi Gần",
        "distance_km": 0.05,
        "available_spots": 12,
        "total_capacity": 40,
        "hourly_rate": "20.000đ/giờ",
        "operating_hours": "06:00 - 22:00",
        "amenities": ["Mái che"],
    }
    line = gd.lot_line(close_lot, voice=False)
    assert "ngay gần bạn, " in line and "mở 06:00 - 22:00" in line and "Mái che" in line

    voice_out = gd.render_lot_list([close_lot], types.SimpleNamespace(voice=True), rng)
    assert "ngay gần bạn" in voice_out and "một giờ" in voice_out

    assert "bản nháp" in gd.render_draft({"status": "awaiting_user_confirmation", "data": {"draft_summary": "Tóm tắt"}}, types.SimpleNamespace(voice=False), rng)
    assert "bấm Xác nhận" in gd.render_draft({"status": "awaiting_user_confirmation", "data": {"draft_summary": "Tóm tắt"}}, types.SimpleNamespace(voice=True), rng)
    assert "định vị" in gd.render_draft({"status": "error", "error_code": "LOCATION_UNAVAILABLE"}, types.SimpleNamespace(voice=False), rng)


def test_render_account_and_rate_cover_empty_locked_and_voice_truncation():
    gen = gd.Generator.__new__(gd.Generator)
    assert gen._rate({"hourly_rate": "miễn phí"}) == 0
    assert gen._rate({"hourly_rate": "25.000đ/giờ"}) == 25000

    payload = {
        "subscriptions": [
            {"type": "chỗ cố định", "lot_name": "Bãi A", "slot_code": "A1", "plate_number": "51K-123.45", "valid_until": "01/12", "days_left": 10, "status": "còn hạn"},
            {"type": "chỗ ngẫu nhiên", "lot_name": "Bãi B", "plate_number": "30A-678.90", "valid_until": "01/10", "status": "hết hạn"},
        ],
        "outstanding_payments": [{"reason": "Phí quá giờ", "created_at": "20/10"}],
        "total_outstanding": "50.000đ",
        "booking_locked": True,
        "recent_receipts": [
            {"paid_at": "10/10", "description": "Gửi 1h", "lot_name": "Bãi A", "amount": "20.000đ", "payment_method": "MoMo"},
            {"paid_at": "11/10", "description": "Gửi 2h", "lot_name": "Bãi B", "amount": "40.000đ", "payment_method": "VNPay"},
            {"paid_at": "12/10", "description": "Gửi 3h", "lot_name": "Bãi C", "amount": "60.000đ", "payment_method": "ZaloPay"},
        ],
    }
    text_reply = gen._render_account(payload, types.SimpleNamespace(voice=False))
    assert "còn hạn đến 01/12" in text_reply and "đã hết hạn từ 01/10" in text_reply
    assert "bị khoá đặt chỗ" in text_reply and "Gửi 3h" in text_reply

    voice_reply = gen._render_account(payload, types.SimpleNamespace(voice=True))
    assert "Gửi 2h" in voice_reply and "Gửi 3h" not in voice_reply

    empty_reply = gen._render_account(
        {"subscriptions": [], "outstanding_payments": [], "recent_receipts": []},
        types.SimpleNamespace(voice=False),
    )
    assert "chưa có vé tháng" in empty_reply and "không có khoản phí" in empty_reply and "chưa có hoá đơn" in empty_reply


def test_cheapest_non_extended_and_directions_error_or_budget_exhausted(replay):
    gen = gd.Generator(gd.Api("x"), random.Random(1))
    gen.extended = False
    sample_lots = [
        {"name": "Bãi Rẻ", "accepts_cars": True, "hourly_rate": "10.000đ/giờ", "available_spots": 5, "total_capacity": 50, "rating": "4.0/5"},
        {"name": "Bãi Tốt", "accepts_cars": True, "hourly_rate": "30.000đ/giờ", "available_spots": 20, "total_capacity": 50, "rating": "4.9/5"},
    ]
    gen.api = types.SimpleNamespace(
        turn=lambda *a: "u",
        tool=lambda name, args, *_: (json.dumps({"status": "ok", "data": {"lots": sample_lots}}), {"status": "ok", "data": {"lots": sample_lots}}),
    )

    class FixedRandom(random.Random):
        def __init__(self, crit):
            super().__init__(1)
            self._crit = crit

        def choice(self, seq):
            return self._crit if seq == ["rẻ", "chỗ", "đánh giá"] else seq[0]

        def random(self):
            return 0.9

    for crit, expected_best in [("rẻ", "Bãi Rẻ"), ("chỗ", "Bãi Tốt"), ("đánh giá", "Bãi Tốt")]:
        gen.rng = FixedRandom(crit)
        rec = gen.cheapest()
        assert expected_best in rec["messages"][-1]["content"]

    gen.rng = random.Random(1)
    gen.api = types.SimpleNamespace(
        turn=lambda *a: "u",
        tool=lambda *a: ("{}", {"status": "ok", "data": {"lots": [sample_lots[0]]}}),
    )
    with pytest.raises(gd.Skip):
        gen.cheapest()

    gen.directions_budget = 0
    gen.directions_lots = set()
    gen.api = types.SimpleNamespace(
        turn=lambda *a: "u",
        tool=lambda *a: ("{}", {"status": "ok", "data": {"lots": [{"lot_id": 6, "name": "HQ2"}]}}),
    )
    with pytest.raises(gd.Skip):
        gen.directions()

    gen.directions_budget = 1
    calls = iter([
        ("{}", {"status": "ok", "data": {"lots": [{"lot_id": 6, "name": "HQ2"}]}}),
        ("{}", {"status": "error", "error_code": "BACKEND_ERROR", "message": "Không tìm thấy tuyến."}),
    ])
    gen.api = types.SimpleNamespace(turn=lambda *a: "u", tool=lambda *a: next(calls))
    rec_err = gen.directions()
    assert rec_err["meta"]["kind"] == "directions_error"

