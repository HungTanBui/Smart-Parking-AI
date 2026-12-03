"""build_landmarks.py với dữ liệu OSM giả: lọc tên, xếp hạng, xử lý tên trùng, chia hạn mức theo thành phố."""
import json
import sys
from types import SimpleNamespace as NS

import osmium
import pytest

import build_landmarks as bl

HCM = (10.7769, 106.7009)
HANOI = (21.0285, 105.8542)
DANANG = (16.0544, 108.2022)


def _loc(lat, lon, valid=True):
    return NS(lat=lat, lon=lon, location=NS(valid=lambda: valid, lat=lat, lon=lon))


def node(tags, lat, lon, valid=True):
    n = _loc(lat, lon, valid)
    n.tags = tags
    return ("node", n)


def way(tags, points, closed=False):
    return ("way", NS(tags=tags, is_closed=lambda: closed, nodes=[_loc(*p) for p in points]))


def area(tags, points):
    return ("area", NS(tags=tags, outer_rings=lambda: [[_loc(*p) for p in points]]))


# ───────────────────────── helpers ─────────────────────────

def test_fold_and_distinctive_names():
    assert bl.fold("Chợ  Bến-Thành!") == "cho ben thanh"
    assert bl.is_distinctive("Chợ Bến Thành", famous=False)
    assert not bl.is_distinctive("Trường Tiểu học", famous=True)      # only generic words
    assert not bl.is_distinctive("Chợ 3", famous=False)
    assert not bl.is_distinctive("abc", famous=True)                  # too short
    assert bl.is_distinctive("Landmark", famous=True) and not bl.is_distinctive("Landmark", famous=False)
    assert not bl.is_distinctive("", famous=True)


def test_kind_and_city():
    assert bl.kind_of({"amenity": "university", "shop": "mall"}) == ("dai_hoc", 60)   # best weight wins
    assert bl.kind_of({"historic": "monument"}) == ("di_tich", 45)
    assert bl.kind_of({"amenity": "bench"}) is None
    assert bl.city_of(*HCM) == "hcm" and bl.city_of(*DANANG) == "danang" and bl.city_of(0, 0) is None


# ───────────────────────── collector ─────────────────────────

FEED = [
    node({"name": "Đại học Bách khoa", "amenity": "university", "wikidata": "Q1", "name:en": "HCMUT",
          "website": "x", "alt_name": "BK;Bách Khoa HCM"}, *HCM),
    node({"name": "Trường THPT Lê Quý Đôn", "amenity": "school"}, *HCM),
    node({"name": "Highlands Coffee", "amenity": "cafe", "brand": "Highlands", "addr:street": "Nguyễn Huệ"}, 10.7740, 106.7030),
    node({"name": "Highlands Coffee", "amenity": "cafe", "brand": "Highlands", "addr:street": "Nguyễn Huệ"}, 10.7741, 106.7031),
    node({"name": "Highlands Coffee", "amenity": "cafe", "brand": "Highlands", "addr:street": "Lê Lợi"}, 10.7730, 106.7000),
    node({"name": "Highlands Coffee", "amenity": "cafe", "brand": "Highlands"}, *HANOI),               # branch without a street
    node({"name": "Quán Cơm Nhà", "amenity": "restaurant"}, *HCM),                                    # not known → dropped
    node({"name": "office_ Ủy ban stories 5", "office": "government"}, *HCM),                         # tagging mistake
    node({"name": "Nhà thờ Lớn Hà Nội", "amenity": "place_of_worship"}, 0.0, 0.0),                    # outside the cities
    node({"name": "Ghế đá", "amenity": "bench"}, *HCM),                                               # unknown kind
    node({"amenity": "university"}, *HCM),                                                            # no name
    node({}, *HCM),                                                                                   # no tags
    node({"name": "Bưu điện Thành phố", "amenity": "post_office"}, *HCM, valid=False),               # bad location
    way({"name": "Cầu tàu Bạch Đằng", "tourism": "attraction"}, [(10.7750, 106.7060), (10.7760, 106.7070)]),
    way({"name": "Khu phố", "building": "yes"}, [(10.77, 106.70)], closed=True),                      # closed → handled as area
    way({"tourism": "attraction"}, [(10.77, 106.70)]),
    area({"name": "Hồ Gươm", "natural": "water", "wikipedia": "vi:Hồ Hoàn Kiếm"}, [HANOI, (21.0290, 105.8530)]),
    area({"name": "Công viên Biển Đông", "leisure": "park"}, [DANANG]),
    area({"leisure": "park"}, [DANANG]),
]


@pytest.fixture
def feed(monkeypatch):
    monkeypatch.setattr(osmium.SimpleHandler, "FEED", FEED, raising=False)


def test_collector_keeps_named_known_places_in_the_cities(feed, capsys):
    collector = bl.Collector(["bach khoa"])
    collector.apply_file("fake.pbf", locations=True)

    names = [p["name"] for p in collector.places]
    assert names == ["Đại học Bách khoa", "Trường THPT Lê Quý Đôn", "Highlands Coffee", "Highlands Coffee", "Highlands Coffee",
                     "Highlands Coffee", "Cầu tàu Bạch Đằng", "Hồ Gươm", "Công viên Biển Đông"]
    bk = collector.places[0]
    assert bk["score"] == 60 + 100 + 10 + 5 and bk["famous"]
    assert {"BK", "Bách Khoa HCM", "HCMUT"} <= set(bk["aliases"])
    assert "[find] Đại học Bách khoa" in capsys.readouterr().out


def test_ambiguous_names_become_name_plus_street_branches(feed):
    collector = bl.Collector([])
    collector.apply_file("fake.pbf")

    kept = bl.resolve_ambiguous(collector.places)

    branches = sorted(p["name"] for p in kept if p.get("branch"))
    assert branches == ["Highlands Coffee Lê Lợi", "Highlands Coffee Nguyễn Huệ"]     # one per street, the Hà Nội one dropped
    assert all(bl.is_distinctive(a, p["famous"]) for p in kept if not p.get("branch") for a in p["aliases"])
    assert "Đại học Bách khoa" in [p["name"] for p in kept]


def test_pick_respects_city_quotas_then_fills_from_the_rest():
    places = [{"name": f"HCM {i}", "city": "hcm", "score": 100 - i} for i in range(10)] + \
             [{"name": "Đà Nẵng 1", "city": "danang", "score": 5}]
    small = bl.pick(places, 6)               # HCM quota 2, Đà Nẵng 0 → the best of the rest fill the other 4
    assert [p["name"] for p in small] == [f"HCM {i}" for i in range(6)]
    big = bl.pick(places, 20)                # Đà Nẵng gets its quota even with a low score
    assert len(big) == 11 and "Đà Nẵng 1" in [p["name"] for p in big]


def test_main_writes_the_runtime_file(feed, tmp_path, monkeypatch, capsys):
    out = tmp_path / "data" / "Landmarks.json"
    monkeypatch.setattr(sys, "argv", ["build", "--pbf", "fake.pbf", "--total", "4", "--out", str(out), "--find", "Hồ Gươm, "])

    assert bl.main() == 0

    data = json.loads(out.read_text(encoding="utf-8"))
    assert data["count"] == 4 and data["source"].startswith("© OpenStreetMap")
    first = data["places"][0]
    assert first["name"] in ("Đại học Bách khoa", "Hồ Gươm") and "aliases" in first
    assert all(set(p) <= {"name", "lat", "lng", "aliases"} for p in data["places"])
    assert "per city:" in capsys.readouterr().out

    monkeypatch.setattr(sys, "argv", ["build", "--pbf", "fake.pbf", "--total", "500", "--out", str(out)])
    assert bl.main() == 1                                                            # not enough places for the target
