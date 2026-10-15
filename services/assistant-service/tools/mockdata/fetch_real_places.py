"""Fetches REAL parking places from Google Maps (via SerpApi, google_maps engine) as the catalogue for the mock Backend.

Only name, address, coordinates, phone, rating and opening hours are real; capacity, free spots, price and amenities are
generated randomly by MockParkingGenerator (C#) from a seed.

How to run (the key comes from user-secrets and is NEVER printed):
    cd services/assistant-service/src/SmartParking.Assistant.Api
    $env:SERPAPI_KEY = (dotnet user-secrets list | Select-String '^SerpApi:ApiKey = (.+)$').Matches[0].Groups[1].Value
    python ../../tools/mockdata/fetch_real_places.py

Each (area, keyword) costs 1 SerpApi request (free plan: 250/month). Responses are cached in tools/mockdata/.cache/
(gitignored) → re-runs only call the API for what's missing. --offline: rebuild the catalogue from the cache only.
"""
from __future__ import annotations

import argparse
import json
import math
import os
import re
import sys
import time
import urllib.error
import urllib.parse
import urllib.request
from datetime import date
from pathlib import Path

HERE = Path(__file__).resolve().parent
CACHE = HERE / ".cache"
OUT = HERE.parents[1] / "src/SmartParking.Assistant.Infrastructure/Backend/Mock/Data/real-parking-places.json"

QUERIES = ["bãi đỗ xe ô tô", "bãi giữ xe"]

CITIES = {
    "hcm": "TP.HCM",
    "hanoi": "Hà Nội",
    "danang": "Đà Nẵng",
    "cantho": "Cần Thơ",
    "quynhon": "Quy Nhơn",
    "haiphong": "Hải Phòng",
    "nhatrang": "Nha Trang",
    "vungtau": "Vũng Tàu",
    "dalat": "Đà Lạt",
    "hue": "Huế",
}

# (code, city code, area name, latitude, longitude, kept radius km). Coordinates = centre of the search area.
AREAS = [
    ("hcm-q1", "hcm", "Quận 1 – Bến Thành", 10.7725, 106.6980, 2.5),
    ("hcm-q3", "hcm", "Quận 3", 10.7840, 106.6870, 2.5),
    ("hcm-q5", "hcm", "Quận 5 – Chợ Lớn", 10.7540, 106.6630, 3),
    ("hcm-q7", "hcm", "Quận 7 – Phú Mỹ Hưng", 10.7290, 106.7180, 4),
    ("hcm-q10", "hcm", "Quận 10", 10.7730, 106.6680, 2.5),
    ("hcm-binhthanh", "hcm", "Bình Thạnh", 10.8040, 106.7080, 3.5),
    ("hcm-phunhuan", "hcm", "Phú Nhuận", 10.7990, 106.6800, 2.5),
    ("hcm-tanbinh", "hcm", "Tân Bình – Sân bay Tân Sơn Nhất", 10.8100, 106.6650, 3.5),
    ("hcm-govap", "hcm", "Gò Vấp", 10.8380, 106.6650, 3.5),
    ("hcm-thaodien", "hcm", "Thủ Đức – Thảo Điền, Thủ Thiêm", 10.7950, 106.7350, 3.5),
    ("hcm-fpt", "hcm", "Thủ Đức – Khu Công nghệ cao (gần ĐH FPT)", 10.8411, 106.8099, 5),
    ("hanoi-hoankiem", "hanoi", "Hoàn Kiếm", 21.0285, 105.8542, 2.5),
    ("hanoi-badinh", "hanoi", "Ba Đình", 21.0340, 105.8200, 2.5),
    ("hanoi-dongda", "hanoi", "Đống Đa", 21.0180, 105.8290, 2.5),
    ("hanoi-caugiay", "hanoi", "Cầu Giấy", 21.0330, 105.7940, 3),
    ("hanoi-haibatrung", "hanoi", "Hai Bà Trưng", 21.0060, 105.8580, 2.5),
    ("hanoi-thanhxuan", "hanoi", "Thanh Xuân", 20.9950, 105.8070, 3),
    ("hanoi-mydinh", "hanoi", "Nam Từ Liêm – Mỹ Đình", 21.0280, 105.7660, 3.5),
    ("hanoi-tayho", "hanoi", "Tây Hồ", 21.0680, 105.8180, 3.5),
    ("hanoi-hoalac", "hanoi", "Hòa Lạc (gần ĐH FPT)", 21.0124, 105.5253, 8),
    ("hanoi-noibai", "hanoi", "Sân bay Nội Bài", 21.2190, 105.8040, 6),
    ("danang-haichau", "danang", "Hải Châu", 16.0680, 108.2210, 3),
    ("danang-sontra", "danang", "Sơn Trà – biển Mỹ Khê", 16.0700, 108.2450, 3.5),
    ("danang-airport", "danang", "Sân bay Đà Nẵng", 16.0550, 108.2030, 3),
    ("danang-fpt", "danang", "Ngũ Hành Sơn (gần ĐH FPT)", 15.9689, 108.2609, 6),
    ("cantho-ninhkieu", "cantho", "Ninh Kiều", 10.0340, 105.7880, 3.5),
    ("cantho-fpt", "cantho", "Bình Thủy – An Bình (gần ĐH FPT)", 10.0125, 105.7324, 5),
    ("quynhon-center", "quynhon", "Trung tâm Quy Nhơn", 13.7700, 109.2230, 4),
    ("quynhon-fpt", "quynhon", "Khu đô thị mới (gần ĐH FPT)", 13.8039, 109.2191, 6),
    ("haiphong-center", "haiphong", "Trung tâm Hải Phòng", 20.8560, 106.6830, 4),
    ("nhatrang-center", "nhatrang", "Trung tâm Nha Trang", 12.2450, 109.1940, 4),
    ("vungtau-center", "vungtau", "Trung tâm Vũng Tàu", 10.3460, 107.0840, 4),
    ("dalat-center", "dalat", "Trung tâm Đà Lạt", 11.9400, 108.4380, 4),
    ("hue-center", "hue", "Trung tâm Huế", 16.4640, 107.5860, 4),
]

CAMPUSES = [
    {"code": "hanoi", "city": "Hà Nội", "name": "Trường Đại học FPT Hà Nội",
     "address": "Khu Công Nghệ Cao Hòa Lạc, CT03, Hòa Lạc, Hà Nội, Việt Nam", "latitude": 21.0124167, "longitude": 105.5252892},
    {"code": "hcm", "city": "TP.HCM", "name": "Trường Đại học FPT TP. HCM",
     "address": "7 Đ. D1, Tăng Nhơn Phú, Hồ Chí Minh 700000, Việt Nam", "latitude": 10.8411276, "longitude": 106.809883},
    {"code": "danang", "city": "Đà Nẵng", "name": "Đại học FPT Đà Nẵng",
     "address": "Khu đô thị FPT City, Ngũ Hành Sơn, Đà Nẵng 550000, Việt Nam", "latitude": 15.9688859, "longitude": 108.2608913},
    {"code": "cantho", "city": "Cần Thơ", "name": "Đại học FPT Cần Thơ",
     "address": "600 Nguyễn Văn Cừ Nối Dài, An Bình, Cần Thơ 900000, Việt Nam", "latitude": 10.0124518, "longitude": 105.7324316},
    {"code": "quynhon", "city": "Quy Nhơn", "name": "Đại học FPT Quy Nhơn",
     "address": "R639+HM2, Khu Đô Thị Mới, Quy Nhơn Đông, Gia Lai 55117, Việt Nam", "latitude": 13.8038844, "longitude": 109.2191454},
]

# The 12 fixed lots in MockParkingSeed.cs (ids 1–12, evals call them by name/id) – drop Google places that duplicate them,
# or the assistant would see two "An Khang" lots with different ids. Lots 1–5 have approximate coordinates → 150 m radius.
FIXED_LOTS = [
    (10.778200, 106.701900), (10.814100, 106.664700), (10.774500, 106.692300), (10.772900, 106.701000),
    (10.795000, 106.721800), (10.8616334, 106.8073597), (10.8551586, 106.8113977), (10.865204, 106.800639),
    (10.8630875, 106.8013906), (10.8706175, 106.8143118), (10.8530131, 106.7844900), (10.8438028, 106.7953092),
]
FIXED_LOT_RADIUS_KM = 0.15

# Google place types a real parking lot may have (excluding "Công viên", "Bãi rửa xe ô tô", "Bãi đỗ xe đạp", …)
PARKING_TYPES = {"Bãi đỗ xe", "Gara đỗ xe", "Bãi đỗ xe máy", "Kho giữ xe ô tô", "Bãi đỗ xe miễn phí", "Khu đậu xe công cộng",
                 "Bãi đỗ xe trung chuyển", "Bãi đất đỗ xe", "Bãi đỗ xe tự quản", "Bãi đỗ xe tải",
                 "Dịch vụ đỗ xe có người phục vụ"}
# Names revealing it's not public parking (repair garages, impound lots, taxis, …)
NOT_PARKING_WORDS = ("rửa xe", "sửa", "cứu hộ", "thuê xe", "bán xe", "showroom", "trạm sạc", "gara ô tô", "gara oto",
                     "garage ô tô", "phụ tùng", "đăng kiểm", "taxi", "cho thuê", "vi phạm", "chữa cháy", "xe buýt")
CAR_WORDS = ("ô tô", "ôtô", "oto", "o to", "xe hơi", "4 bánh")
MOTORBIKE_WORDS = ("xe máy", "xe may", "xe đạp")
HOURS_RE = re.compile(r"(\d{1,2})[:.](\d{2})\s*(?:SA|CH|AM|PM)?\s*[–\-đến]+\s*(\d{1,2})[:.](\d{2})\s*(SA|CH|AM|PM)?", re.I)


def haversine_km(lat1: float, lon1: float, lat2: float, lon2: float) -> float:
    r = 6371.0
    p1, p2 = math.radians(lat1), math.radians(lat2)
    dp, dl = p2 - p1, math.radians(lon2 - lon1)
    a = math.sin(dp / 2) ** 2 + math.cos(p1) * math.cos(p2) * math.sin(dl / 2) ** 2
    return 2 * r * math.asin(math.sqrt(a))


def cache_path(area_code: str, query: str) -> Path:
    return CACHE / f"{area_code}__q{QUERIES.index(query)}.json"


def fetched_on() -> date:
    """Date the Google data was actually fetched (newest cache file) – re-running --offline keeps the source date."""
    files = [cache_path(a[0], q) for a in AREAS for q in QUERIES]
    times = [f.stat().st_mtime for f in files if f.exists()]
    return date.fromtimestamp(max(times)) if times else date.today()


def fetch(area: tuple, query: str, key: str | None, offline: bool) -> dict | None:
    code, _, _, lat, lng, _ = area
    path = cache_path(code, query)
    if path.exists():
        return json.loads(path.read_text(encoding="utf-8"))
    if offline:
        return None
    if not key:
        sys.exit("SERPAPI_KEY environment variable is missing (see the docstring at the top).")
    params = {"engine": "google_maps", "q": query, "ll": f"@{lat},{lng},15z", "type": "search",
              "hl": "vi", "gl": "vn", "api_key": key}
    url = "https://serpapi.com/search.json?" + urllib.parse.urlencode(params)
    for attempt in range(3):
        try:
            with urllib.request.urlopen(url, timeout=90) as res:
                data = json.load(res)
            break
        except urllib.error.HTTPError as e:   # never print the URL (it holds the key)
            print(f"  ! {code} '{query}': HTTP {e.code}", file=sys.stderr)
            if e.code in (401, 403, 429) or attempt == 2:
                return None
        except (urllib.error.URLError, TimeoutError) as e:
            print(f"  ! {code} '{query}': {e.__class__.__name__}", file=sys.stderr)
            if attempt == 2:
                return None
        time.sleep(3)
    if data.get("error"):
        print(f"  ! {code} '{query}': {data['error']}", file=sys.stderr)
        return None
    # Cache only what's used (drop search_metadata/parameters)
    slim = {"query": query, "area": code, "local_results": data.get("local_results", [])}
    CACHE.mkdir(exist_ok=True)
    path.write_text(json.dumps(slim, ensure_ascii=False), encoding="utf-8")
    return slim


def to_24h(h: int, m: int, suffix: str | None) -> str:
    s = (suffix or "").upper()
    if s in ("CH", "PM") and h < 12:
        h += 12
    if s in ("SA", "AM") and h == 12:
        h = 0
    return f"{h % 24:02d}:{m:02d}"


def parse_hours(item: dict) -> dict | None:
    days = item.get("operating_hours") or {}
    values = [str(v) for v in days.values()] or ([str(item["hours"])] if item.get("hours") else [])
    if not values:
        return None
    text = " | ".join(values).lower()
    if all("cả ngày" in v.lower() or "24 giờ" in v.lower() for v in values):
        return {"open24h": True}
    m = HOURS_RE.search(text)
    if not m:
        return None
    # Vietnamese SerpApi: "06:00–22:00" or "6:00 SA–10:00 CH"
    h1, m1, h2, m2, suf2 = m.groups()
    suf1_match = re.search(r"\d{1,2}[:.]\d{2}\s*(SA|CH|AM|PM)", text[m.start():m.start() + 12], re.I)
    opens = to_24h(int(h1), int(m1), suf1_match.group(1) if suf1_match else None)
    closes = to_24h(int(h2), int(m2), suf2)
    if closes == "00:00":
        closes = "23:59"            # "6:00–0:00" = open until midnight
    if opens == closes or (opens == "00:00" and closes >= "23:30"):
        return {"open24h": True}
    if closes < opens:              # open overnight (e.g. 18:00–02:00): the mock only supports same-day hours → treat as unknown
        return None
    return {"open24h": False, "opens": opens, "closes": closes}


def clean_name(title: str) -> str:
    """Google sometimes returns truncated names ('Bãi giữ xe Chung Cư C8 - Bãi giữ xe quận (') → drop the dangling bracket and trailing dash."""
    name = title.strip()
    if name.count("(") > name.count(")"):
        name = name[:name.rfind("(")]
    return name.rstrip(" -–,").strip()


def is_parking(item: dict) -> bool:
    name = (item.get("title") or "").lower()
    return item.get("type") in PARKING_TYPES and not any(w in name for w in NOT_PARKING_WORDS)


def build(offline: bool) -> None:
    key = os.environ.get("SERPAPI_KEY")
    best: dict[str, dict] = {}       # place_id → record (keeps the nearest area)
    calls = cached = 0
    skipped_fixed: set[str] = set()
    for area in AREAS:
        for query in QUERIES:
            was_cached = cache_path(area[0], query).exists()
            data = fetch(area, query, key, offline)
            if data is None:
                continue
            cached += was_cached
            calls += not was_cached
            for item in data.get("local_results", []):
                gps = item.get("gps_coordinates") or {}
                pid = item.get("place_id") or item.get("data_id")
                if not pid or "latitude" not in gps or not is_parking(item):
                    continue
                # Assign to the NEAREST area in the same city; drop it outside the radius (fixes results from another province)
                lat, lng = gps["latitude"], gps["longitude"]
                nearest = min(AREAS, key=lambda a: haversine_km(lat, lng, a[3], a[4]))
                dist = haversine_km(lat, lng, nearest[3], nearest[4])
                if dist > nearest[5]:
                    continue
                if any(haversine_km(lat, lng, f[0], f[1]) < FIXED_LOT_RADIUS_KM for f in FIXED_LOTS):
                    skipped_fixed.add(pid)
                    continue
                name = clean_name(item["title"])
                low = name.lower() + " " + (item.get("type") or "").lower()
                record = {
                    "placeId": pid,
                    "area": nearest[0],
                    "city": nearest[1],
                    "areaName": f"{CITIES[nearest[1]]} – {nearest[2]}",
                    "name": name,
                    "address": (item.get("address") or "").strip() or None,
                    "latitude": round(lat, 7),
                    "longitude": round(lng, 7),
                    "phone": item.get("phone"),
                    "rating": item.get("rating"),
                    "reviews": item.get("reviews") or 0,
                    "googleType": item.get("type"),
                    "hours": parse_hours(item),
                    "motorbikeOnly": item.get("type") == "Bãi đỗ xe máy"
                                     or (any(w in low for w in MOTORBIKE_WORDS) and not any(w in low for w in CAR_WORDS)),
                    "free": "miễn phí" in low,
                    "distanceToAreaKm": round(dist, 2),
                }
                if record["address"] is None:
                    continue
                old = best.get(pid)
                if old is None or record["distanceToAreaKm"] < old["distanceToAreaKm"]:
                    best[pid] = record

    places = sorted(best.values(), key=lambda p: ([a[0] for a in AREAS].index(p["area"]), p["distanceToAreaKm"]))
    catalog = {
        "source": f"Google Maps via SerpApi (google_maps engine), fetched on {fetched_on().isoformat()} with "
                  "tools/mockdata/fetch_real_places.py. ONLY name/address/coordinates/phone/rating/hours are real; every other "
                  "attribute (capacity, free spots, price, amenities) is generated randomly by MockParkingGenerator.",
        "campuses": CAMPUSES,
        "areas": [{"code": a[0], "city": a[1], "cityName": CITIES[a[1]], "name": a[2], "latitude": a[3], "longitude": a[4],
                   "radiusKm": a[5]} for a in AREAS],
        "places": places,
    }
    OUT.write_text(json.dumps(catalog, ensure_ascii=False, indent=1) + "\n", encoding="utf-8")

    by_city: dict[str, int] = {}
    for p in places:
        by_city[p["city"]] = by_city.get(p["city"], 0) + 1
    print(f"API calls: {calls} new, {cached} from cache → {len(places)} places after filtering/merging "
          f"(dropped {len(skipped_fixed)} places duplicating fixed lots).")
    print("By city:", ", ".join(f"{CITIES[c]} {n}" for c, n in sorted(by_city.items(), key=lambda kv: -kv[1])))
    print("Ghi:", OUT)


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")   # Windows console defaults to cp1252
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--offline", action="store_true", help="no API calls, rebuild the catalogue from the cache only")
    build(ap.parse_args().offline)
