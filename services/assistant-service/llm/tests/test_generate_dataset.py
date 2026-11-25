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
    assert gd.fold("Đặt Chỗ") == "dat cho"
    assert gd.money(45000) == "45.000đ"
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
