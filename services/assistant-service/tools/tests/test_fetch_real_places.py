"""fetch_real_places.py với SerpApi giả và cache tạm: lọc bãi thật, giờ mở cửa, gộp trùng – không tốn quota, không cần khoá."""
import io
import json
import urllib.error

import pytest

import fetch_real_places as frp

AREA = frp.AREAS[0]           # Quận 1 – Bến Thành


class FakeResponse(io.BytesIO):
    def __enter__(self):
        return self

    def __exit__(self, *exc):
        return False


@pytest.fixture
def sandbox(tmp_path, monkeypatch):
    monkeypatch.setattr(frp, "CACHE", tmp_path / ".cache")
    monkeypatch.setattr(frp, "OUT", tmp_path / "real-parking-places.json")
    monkeypatch.setattr(frp.time, "sleep", lambda s: None)
    monkeypatch.delenv("SERPAPI_KEY", raising=False)
    return tmp_path


# ───────────────────────── helpers ─────────────────────────

def test_distance_and_cache_names():
    assert frp.haversine_km(10.7725, 106.6980, 10.7725, 106.6980) == 0
    assert 1.0 < frp.haversine_km(10.7725, 106.6980, 10.7825, 106.6980) < 1.2
    assert frp.cache_path("hcm-q1", frp.QUERIES[1]).name == "hcm-q1__q1.json"


@pytest.mark.parametrize("h, m, suffix, expected", [
    (6, 0, None, "06:00"), (10, 30, "CH", "22:30"), (12, 0, "SA", "00:00"), (12, 0, "PM", "12:00"), (24, 0, None, "00:00")])
def test_to_24h(h, m, suffix, expected):
    assert frp.to_24h(h, m, suffix) == expected


@pytest.mark.parametrize("item, expected", [
    ({}, None),
    ({"operating_hours": {"thứ hai": "Mở cửa cả ngày", "thứ ba": "24 giờ"}}, {"open24h": True}),
    ({"operating_hours": {"thứ hai": "06:00–22:00"}}, {"open24h": False, "opens": "06:00", "closes": "22:00"}),
    ({"hours": "6:00 SA–10:00 CH"}, {"open24h": False, "opens": "06:00", "closes": "22:00"}),
    ({"hours": "6:00–0:00"}, {"open24h": False, "opens": "06:00", "closes": "23:59"}),
    ({"hours": "0:00–23:45"}, {"open24h": True}),
    ({"hours": "18:00–02:00"}, None),                 # overnight → unknown for the mock
    ({"hours": "theo lịch hẹn"}, None),
])
def test_parse_hours(item, expected):
    assert frp.parse_hours(item) == expected


def test_names_and_parking_filter():
    assert frp.clean_name(" Bãi giữ xe Chung Cư C8 - Bãi giữ xe quận ( ") == "Bãi giữ xe Chung Cư C8 - Bãi giữ xe quận"
    assert frp.clean_name("Bãi xe (Tầng hầm) -") == "Bãi xe (Tầng hầm)"
    assert frp.is_parking({"title": "Bãi xe Bến Thành", "type": "Bãi đỗ xe"})
    assert not frp.is_parking({"title": "Rửa xe Bến Thành", "type": "Bãi đỗ xe"})
    assert not frp.is_parking({"title": "Công viên 23/9", "type": "Công viên"})


def test_fetched_on_uses_the_newest_cache_file(sandbox):
    assert frp.fetched_on() == frp.date.today()
    path = frp.cache_path(AREA[0], frp.QUERIES[0])
    path.parent.mkdir(parents=True)
    path.write_text("{}", encoding="utf-8")
    assert frp.fetched_on() == frp.date.today()


# ───────────────────────── fetch ─────────────────────────

def test_fetch_reads_the_cache_and_stays_offline(sandbox):
    assert frp.fetch(AREA, frp.QUERIES[0], None, offline=True) is None
    with pytest.raises(SystemExit, match="SERPAPI_KEY"):
        frp.fetch(AREA, frp.QUERIES[0], None, offline=False)

    path = frp.cache_path(AREA[0], frp.QUERIES[0])
    path.parent.mkdir(parents=True)
    path.write_text('{"local_results": [1]}', encoding="utf-8")
    assert frp.fetch(AREA, frp.QUERIES[0], None, offline=True) == {"local_results": [1]}


def test_fetch_calls_serpapi_once_and_caches_a_slim_copy(sandbox, monkeypatch):
    urls = []

    def urlopen(url, timeout):
        urls.append(url)
        return FakeResponse(json.dumps({"search_metadata": {"id": "x"}, "local_results": [{"title": "Bãi A"}]}).encode())

    monkeypatch.setattr(frp.urllib.request, "urlopen", urlopen)
    data = frp.fetch(AREA, frp.QUERIES[1], "test-key", offline=False)

    assert data == {"query": frp.QUERIES[1], "area": AREA[0], "local_results": [{"title": "Bãi A"}]}
    assert "engine=google_maps" in urls[0] and "api_key=test-key" in urls[0]
    assert json.loads(frp.cache_path(AREA[0], frp.QUERIES[1]).read_text(encoding="utf-8")) == data


def test_fetch_retries_server_errors_and_gives_up_on_quota_errors(sandbox, monkeypatch, capsys):
    answers = [urllib.error.HTTPError("u", 500, "boom", {}, None), urllib.error.URLError("dns"),
               FakeResponse(b'{"local_results": []}')]

    def flaky(url, timeout):
        item = answers.pop(0)
        if isinstance(item, Exception):
            raise item
        return item

    monkeypatch.setattr(frp.urllib.request, "urlopen", flaky)
    assert frp.fetch(AREA, frp.QUERIES[0], "test-key", offline=False)["local_results"] == []

    def quota(url, timeout):
        raise urllib.error.HTTPError("u", 429, "quota", {}, None)

    monkeypatch.setattr(frp.urllib.request, "urlopen", quota)
    assert frp.fetch(frp.AREAS[1], frp.QUERIES[0], "test-key", offline=False) is None

    def down(url, timeout):
        raise TimeoutError()

    monkeypatch.setattr(frp.urllib.request, "urlopen", down)
    assert frp.fetch(frp.AREAS[2], frp.QUERIES[0], "test-key", offline=False) is None

    monkeypatch.setattr(frp.urllib.request, "urlopen", lambda url, timeout: FakeResponse(b'{"error": "Invalid API key."}'))
    assert frp.fetch(frp.AREAS[3], frp.QUERIES[0], "test-key", offline=False) is None

    err = capsys.readouterr().err
    assert "HTTP 429" in err and "TimeoutError" in err and "Invalid API key." in err
    assert "test-key" not in err                                     # the URL (with the key) is never printed


# ───────────────────────── build ─────────────────────────

def _place(pid, title, lat, lng, **extra):
    return {"place_id": pid, "title": title, "type": "Bãi đỗ xe", "address": "1 Lê Lợi, Quận 1",
            "gps_coordinates": {"latitude": lat, "longitude": lng}, **extra}


def test_build_filters_merges_and_writes_the_catalogue(sandbox, capsys):
    q1 = [
        _place("p1", "Bãi giữ xe ô tô Bến Thành", 10.7730, 106.6985, rating=4.5, reviews=10,
               operating_hours={"thứ hai": "06:00–22:00"}),
        _place("p2", "Bãi giữ xe máy chợ", 10.7720, 106.6975),
        _place("p3", "Bãi đỗ xe miễn phí công viên", 10.7740, 106.6990, type="Bãi đỗ xe miễn phí"),
        _place("p4", "Sửa xe Minh", 10.7730, 106.6980),                                   # not a parking lot
        _place("p5", "Bãi trùng bãi cố định", 10.778200, 106.701900),                    # duplicates fixed lot 1
        _place("p6", "Bãi tận Vũng Tàu", 10.3460, 107.0840 + 0.5),                        # outside every radius
        _place("p7", "Bãi không địa chỉ", 10.7731, 106.6981, address=" "),
        {"title": "Không có id", "type": "Bãi đỗ xe", "gps_coordinates": {"latitude": 10.77, "longitude": 106.69}},
        {"place_id": "p8", "title": "Không có toạ độ", "type": "Bãi đỗ xe", "gps_coordinates": {}},
    ]
    q3 = [_place("p1", "Bãi giữ xe ô tô Bến Thành", 10.7730, 106.6985)]     # same place found from another area → keep nearest
    frp.CACHE.mkdir()
    frp.cache_path(AREA[0], frp.QUERIES[0]).write_text(json.dumps({"local_results": q1}, ensure_ascii=False), encoding="utf-8")
    frp.cache_path(frp.AREAS[1][0], frp.QUERIES[0]).write_text(json.dumps({"local_results": q3}, ensure_ascii=False), encoding="utf-8")

    frp.build(offline=True)

    catalog = json.loads(frp.OUT.read_text(encoding="utf-8"))
    places = {p["placeId"]: p for p in catalog["places"]}
    assert set(places) == {"p1", "p2", "p3"}
    assert places["p1"]["area"] == "hcm-q1" and places["p1"]["hours"] == {"open24h": False, "opens": "06:00", "closes": "22:00"}
    assert places["p2"]["motorbikeOnly"] and not places["p1"]["motorbikeOnly"]
    assert places["p3"]["free"]
    assert len(catalog["campuses"]) == 5 and len(catalog["areas"]) == len(frp.AREAS)
    out = capsys.readouterr().out
    assert "0 new, 2 from cache → 3 places" in out and "dropped 1 places duplicating fixed lots" in out
