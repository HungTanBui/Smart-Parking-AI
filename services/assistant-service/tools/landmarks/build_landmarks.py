"""Builds the assistant's quick-lookup landmark directory (Landmarks.json) from OpenStreetMap.

Users name a place instead of a district ("gần KTX khu B", "gần F-Town 1"); Landmarks.Find() turns that name into
coordinates so get_parking_lots can search around it, offline. This script picks the N best-known named places in the
5 cities that have parking data (5,000 by default) and writes them as an embedded resource of the Application project.

Source: Geofabrik extract of Vietnam (https://download.geofabrik.de/asia/vietnam-latest.osm.pbf),
© OpenStreetMap contributors, ODbL 1.0 – the output carries the same attribution.

How to run (from this folder):
    python -m venv .venv && .venv/Scripts/python -m pip install osmium
    curl -L -o .cache/vietnam-latest.osm.pbf https://download.geofabrik.de/asia/vietnam-latest.osm.pbf
    .venv/Scripts/python build_landmarks.py            # --pbf <file> --total 10000

Ranking: well-known first (has wikidata/wikipedia), then by kind (university > hospital/mall/attraction > market >
school > company > supermarket > hotel > restaurant > cafe > shop), small bonuses for an English name / website.
Restaurants, cafes and shops are kept only with a sign of being known (wikidata, website, English name or brand).
A name used by several places (chain branches, "Trường Tiểu học Kim Đồng" in many districts) is ambiguous:
each branch is kept only as "<name> <street>" ("Highlands Coffee Nguyễn Huệ"); branches without addr:street are dropped.
"""
from __future__ import annotations

import argparse
import json
import re
import sys
import unicodedata
from collections import Counter, defaultdict
from datetime import date
from pathlib import Path

import osmium

HERE = Path(__file__).resolve().parent
DEFAULT_PBF = HERE / ".cache" / "vietnam-latest.osm.pbf"
OUT = HERE.parents[1] / "src/SmartParking.Assistant.Application/Tools/ParkingLots/Data/Landmarks.json"

# (south, west, north, east) – the urban areas the mock parking data covers
CITIES = {
    "hcm": ("TP.HCM", (10.60, 106.50, 11.00, 106.90), 0.45),
    "hanoi": ("Hà Nội", (20.90, 105.50, 21.25, 105.95), 0.35),
    "danang": ("Đà Nẵng", (15.93, 108.10, 16.15, 108.32), 0.10),
    "cantho": ("Cần Thơ", (9.95, 105.65, 10.10, 105.85), 0.05),
    "quynhon": ("Quy Nhơn", (13.70, 109.15, 13.85, 109.30), 0.05),
}

# tag value → (category shown in the data, base weight)
KINDS: dict[str, dict[str, tuple[str, int]]] = {
    "aeroway": {"aerodrome": ("san_bay", 60), "terminal": ("san_bay", 55)},
    "amenity": {
        "university": ("dai_hoc", 60), "college": ("cao_dang", 50), "school": ("truong_hoc", 35),
        "hospital": ("benh_vien", 50), "clinic": ("phong_kham", 20),
        "marketplace": ("cho", 45), "townhall": ("co_quan", 40), "courthouse": ("co_quan", 35),
        "library": ("cong_cong", 40), "theatre": ("cong_cong", 40), "cinema": ("cong_cong", 35),
        "arts_centre": ("cong_cong", 35), "community_centre": ("cong_cong", 25), "place_of_worship": ("ton_giao", 30),
        "bus_station": ("ben_xe", 40), "ferry_terminal": ("ben_xe", 35), "post_office": ("cong_cong", 20),
        "restaurant": ("nha_hang", 20), "cafe": ("cafe", 15), "fast_food": ("nha_hang", 15), "bar": ("nha_hang", 10),
        "bank": ("ngan_hang", 15), "fuel": ("cay_xang", 10),
    },
    "railway": {"station": ("ga_tau", 45)},
    "public_transport": {"station": ("ga_tau", 35)},
    "tourism": {
        "attraction": ("tham_quan", 50), "museum": ("tham_quan", 50), "zoo": ("tham_quan", 50),
        "theme_park": ("tham_quan", 50), "gallery": ("tham_quan", 35), "viewpoint": ("tham_quan", 25),
        "hotel": ("khach_san", 25),
    },
    "historic": {"*": ("di_tich", 45)},
    "leisure": {"park": ("cong_vien", 35), "stadium": ("san_van_dong", 45), "sports_centre": ("the_thao", 25)},
    "shop": {"mall": ("trung_tam_thuong_mai", 50), "department_store": ("trung_tam_thuong_mai", 45),
             "supermarket": ("sieu_thi", 30), "*": ("cua_hang", 10)},
    "office": {"government": ("co_quan", 35), "*": ("cong_ty", 30)},
    "building": {"*": ("toa_nha", 20)},   # only kept when well-known (see NEEDS_FAME)
    "natural": {"water": ("ho", 40)},     # lakes such as Hồ Gươm – only well-known ones
}
NEEDS_FAME = {"nha_hang", "cafe", "cua_hang", "toa_nha", "ngan_hang", "cay_xang", "ho"}

# Names made only of these words say what a place is, not which one ("Trường Tiểu học", "Chợ", "Quán cơm")
GENERIC = set("""
truong tieu hoc trung co so pho thong mam non mau giao dai cao dang hoc vien benh vien phong kham tram y te
cho sieu thi cua hang tap hoa quan com pho bun ca phe cafe coffee nha hang an uong nha thuoc
cong vien san van dong nha van hoa uy ban nhan dan ubnd phuong xa quan huyen thi tran
chua nha tho dinh mieu den thanh that ngan hang atm cay xang tram xang khach san nha nghi
toa nha van phong cong ty tnhh co phan chi nhanh so khu
""".split())


def fold(text: str) -> str:
    text = text.replace("đ", "d").replace("Đ", "D")
    text = "".join(c for c in unicodedata.normalize("NFD", text) if unicodedata.category(c) != "Mn")
    return re.sub(r"\s+", " ", re.sub(r"[^\w\s]", " ", text.lower())).strip()


def is_distinctive(name: str, famous: bool) -> bool:
    words = fold(name).split()
    if not words or len(" ".join(words)) < 4:
        return False
    if all(w in GENERIC or w.isdigit() for w in words):
        return False
    return len(words) >= 2 or (famous and len(words[0]) >= 5)


def kind_of(tags) -> tuple[str, int] | None:
    best = None
    for key, values in KINDS.items():
        value = tags.get(key)
        if value is None:
            continue
        hit = values.get(value) or values.get("*")
        if hit and (best is None or hit[1] > best[1]):
            best = hit
    return best


def city_of(lat: float, lng: float) -> str | None:
    for code, (_, (s, w, n, e), _) in CITIES.items():
        if s <= lat <= n and w <= lng <= e:
            return code
    return None


class Collector(osmium.SimpleHandler):
    def __init__(self, find: list[str]) -> None:
        super().__init__()
        self.places: list[dict] = []
        self.find = [fold(f) for f in find]

    def _add(self, tags, lat: float, lng: float) -> None:
        name = tags.get("name:vi") or tags.get("name")
        if not name or "_" in name:   # "office_ Ủy ban…stories 5": tagging mistakes, not names
            return
        if self.find and any(f in fold(name) for f in self.find):
            print(f"  [find] {name} | {lat:.5f},{lng:.5f} | {dict(tags)}")
        city = city_of(lat, lng)
        if city is None:
            return
        kind = kind_of(tags)
        if kind is None:
            return
        category, weight = kind
        famous = "wikidata" in tags or "wikipedia" in tags
        known = famous or "website" in tags or "contact:website" in tags or "name:en" in tags or "brand" in tags
        if category in NEEDS_FAME and not known:
            return
        score = weight + (100 if famous else 0) + (10 if "name:en" in tags else 0) \
            + (5 if "website" in tags or "contact:website" in tags else 0)
        aliases = [tags.get(k) for k in ("name", "name:vi", "name:en", "short_name", "official_name", "old_name")]
        aliases += (tags.get("alt_name") or "").split(";")
        self.places.append({
            "name": name.strip(), "lat": round(lat, 5), "lng": round(lng, 5), "category": category, "city": city,
            "score": score, "famous": famous, "street": (tags.get("addr:street") or "").strip(),
            "aliases": sorted({a.strip() for a in aliases if a and a.strip()}),
        })

    def node(self, n) -> None:
        if n.tags and n.location.valid():
            self._add(n.tags, n.location.lat, n.location.lon)

    def way(self, w) -> None:
        # closed ways come back as areas (below); open ways (a named street-side building outline, a pier…) are averaged here
        if not w.tags or "name" not in w.tags or w.is_closed():
            return
        pts = [(nd.lat, nd.lon) for nd in w.nodes if nd.location.valid()]
        if pts:
            self._add(w.tags, sum(p[0] for p in pts) / len(pts), sum(p[1] for p in pts) / len(pts))

    def area(self, a) -> None:
        # closed ways and multipolygon relations (airports, lakes, big campuses, towers such as Landmark 81)
        if not a.tags or "name" not in a.tags:
            return
        pts = [(n.lat, n.lon) for ring in a.outer_rings() for n in ring if n.location.valid()]
        if pts:
            self._add(a.tags, sum(p[0] for p in pts) / len(pts), sum(p[1] for p in pts) / len(pts))


def resolve_ambiguous(places: list[dict]) -> list[dict]:
    """Same name more than once (in any of the cities) → keep each only as "<name> <street>" (one per street).
    Counted across cities on purpose: a chain with a single branch in one city must not answer a bare "gần Highlands"."""
    counts = Counter(fold(p["name"]) for p in places)
    kept, seen_branch = [], set()
    for p in places:
        if counts[fold(p["name"])] == 1:
            p["aliases"] = [a for a in p["aliases"] if is_distinctive(a, p["famous"])]
            if p["aliases"]:
                kept.append(p)
            continue
        if not p["street"]:
            continue
        key = (p["city"], fold(p["name"]), fold(p["street"]))
        if key in seen_branch:
            continue
        seen_branch.add(key)
        branch = f'{p["name"]} {p["street"]}'
        kept.append({**p, "name": branch, "aliases": [branch], "branch": True})
    return kept


def pick(places: list[dict], total: int) -> list[dict]:
    by_city = defaultdict(list)
    for p in sorted(places, key=lambda p: (-p["score"], p["name"])):
        by_city[p["city"]].append(p)
    quota = {c: int(total * share) for c, (_, _, share) in CITIES.items()}
    chosen = []
    for c, items in by_city.items():
        chosen += items[: quota[c]]
    # cities without enough places hand their unused quota to the best of the rest
    if len(chosen) < total:
        taken = {id(p) for p in chosen}
        rest = sorted((p for p in places if id(p) not in taken), key=lambda p: (-p["score"], p["name"]))
        chosen += rest[: total - len(chosen)]
    return sorted(chosen, key=lambda p: (-p["score"], p["city"], p["name"]))


def main() -> int:
    ap = argparse.ArgumentParser()
    ap.add_argument("--pbf", default=str(DEFAULT_PBF))
    ap.add_argument("--total", type=int, default=5_000)   # team rule: keep the committed file small (~470 KB)
    ap.add_argument("--out", default=str(OUT))
    ap.add_argument("--find", default="", help="comma-separated names to print while scanning (debug)")
    args = ap.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")

    collector = Collector([f for f in args.find.split(",") if f.strip()])
    collector.apply_file(args.pbf, locations=True)
    print(f"named places in the 5 cities: {len(collector.places)}")

    places = resolve_ambiguous(collector.places)
    chosen = pick(places, args.total)
    print(f"after ambiguity / generic-name filters: {len(places)} → chosen {len(chosen)}")
    print("per city:", dict(Counter(p["city"] for p in chosen)))
    print("per category:", dict(Counter(p["category"] for p in chosen).most_common()))
    print("branches (name + street):", sum(1 for p in chosen if p.get("branch")))

    out = {
        "source": "© OpenStreetMap contributors, ODbL 1.0 (Geofabrik extract of Vietnam)",
        "generated": date.today().isoformat(),
        "count": len(chosen),
        # only what Landmarks.cs reads at run time; category/city are printed above for review
        "places": [
            {"name": p["name"], "lat": p["lat"], "lng": p["lng"],
             **({"aliases": al} if (al := [a for a in p["aliases"] if a != p["name"]]) else {})}
            for p in chosen
        ],
    }
    Path(args.out).parent.mkdir(parents=True, exist_ok=True)
    Path(args.out).write_text(json.dumps(out, ensure_ascii=False, separators=(",", ":")), encoding="utf-8")
    print(f"wrote {args.out} ({Path(args.out).stat().st_size / 1e6:.2f} MB)")
    return 0 if len(chosen) == args.total else 1


if __name__ == "__main__":
    raise SystemExit(main())
