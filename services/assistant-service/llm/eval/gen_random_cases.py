"""
Generates a RANDOM question set (eval_cases.json format) to measure the assistant on the current mock data.
The fixed 63-case set is easy to "memorise" while tuning prompts/guards; this one varies area, lot, duration, plate,
phrasing and channel (text/voice) by seed, so every seed is a new test.

Needs the service running (Demo or Development, MockData:Seed=42) to fetch the lot list:
    python gen_random_cases.py --n 100 --seed 20261009 --out results/random_cases.json
    python run_eval.py --cases results/random_cases.json --timeout 330 --out results/random_eval.json
"""
import argparse
import json
import random
import sys
import urllib.request
from pathlib import Path

HERE = Path(__file__).parent

LOCATIONS = {
    "tnp": {"latitude": 10.8583, "longitude": 106.7985},      # near FPT University HCMC (Thủ Đức)
    "q1": {"latitude": 10.7769, "longitude": 106.7009},
    "hanoi": {"latitude": 21.0285, "longitude": 105.8542},    # Hoàn Kiếm
    "danang": {"latitude": 16.0544, "longitude": 108.2022},   # Hải Châu
    "cantho": {"latitude": 10.0341, "longitude": 105.7880},   # Ninh Kiều
}
# Areas users often name; all have lots in the mock data (area/address contains exactly this phrase).
AREAS = ["Quận 1", "Quận 3", "Quận 5", "Quận 7", "Quận 10", "Bình Thạnh", "Gò Vấp", "Tân Bình", "Phú Nhuận",
         "Thủ Đức", "Hà Nội", "Ba Đình", "Cầu Giấy", "Hoàn Kiếm", "Tây Hồ", "Đống Đa", "Thanh Xuân",
         "Đà Nẵng", "Hải Châu", "Sơn Trà", "Cần Thơ", "Ninh Kiều", "Nha Trang", "Đà Lạt", "Hải Phòng",
         "Quy Nhơn", "Vũng Tàu", "Huế"]
AREA_CITY = {"Hà Nội": "hanoi", "Ba Đình": "hanoi", "Cầu Giấy": "hanoi", "Hoàn Kiếm": "hanoi", "Tây Hồ": "hanoi",
             "Đống Đa": "hanoi", "Thanh Xuân": "hanoi", "Đà Nẵng": "danang", "Hải Châu": "danang", "Sơn Trà": "danang",
             "Cần Thơ": "cantho", "Ninh Kiều": "cantho"}
# Fixed lots (ids 1–12, MockParkingSeed) and how users call them.
LOT_ALIASES = {1: ["Vincom Đồng Khởi"], 2: ["nhà xe sân bay Tân Sơn Nhất"], 3: ["bãi Tao Đàn"], 4: ["Saigon Centre"],
               5: ["Landmark 81"], 6: ["Hoàng Quân 2", "bãi Hoàng Quân 2"], 7: ["An Khang", "bãi An Khang"],
               8: ["bãi xe an toàn quốc"], 9: ["bãi 20k/Chiếc"], 10: ["bãi ô tô 24/24"], 11: ["Tân Hòa 2", "bãi Tân Hoà 2"]}
# Lot 10 "Bãi giữ xe ô tô 24/24" shares the "24/24" name with 5 other real lots → used only in the ambiguous-name group.
NEAR_TNP = [6, 7, 8, 9, 11]
CAR_LOTS = [1, 4, 5, 6, 7, 8, 9, 11]
USER_PLATES = {"user001": ["51K-123.45", "30A-678.90"], "user002": ["51F-654.32"]}
DURATIONS = [(30, "30 phút"), (60, "1 tiếng"), (90, "1 tiếng rưỡi"), (120, "2 tiếng"), (120, "hai tiếng"),
             (180, "3 giờ"), (240, "4 tiếng"), (300, "5 tiếng")]


def money(v: int) -> str:
    return "miễn phí" if v == 0 else f"{v:,}".replace(",", ".")


def turn(message, rnd, location=None, user=None, voice_ok=True):
    t = {"message": message, "channel": "voice" if voice_ok and rnd.random() < 0.3 else "text"}
    if location:
        t["location"] = location
    if user:
        t["user"] = user
    return t


def gen_nearby(rnd, lots):
    loc = rnd.choice(list(LOCATIONS))
    kind = rnd.choice(["plain", "covered", "ev", "price", "available"])
    if kind == "plain":
        msg, args = rnd.choice(["bãi đỗ xe nào gần mình nhất", "quanh đây có chỗ gửi ô tô không",
                                "gợi ý bãi đỗ gần đây giúp mình", "tìm chỗ đậu xe gần nhất"]), {}
    elif kind == "covered":
        msg, args = rnd.choice(["gần đây có bãi nào có mái che không", "trời mưa quá, tìm bãi trong nhà gần mình",
                                "bãi có mái che gần nhất ở đâu"]), {"require_covered": True}
    elif kind == "ev":
        msg, args = rnd.choice(["quanh đây chỗ nào sạc được xe điện", "tìm bãi có trạm sạc ô tô điện gần mình",
                                "xe điện của mình sắp hết pin, bãi nào gần có sạc"]), {"require_ev_charging": True}
    elif kind == "price":
        price = rnd.choice([10000, 15000, 20000])
        msg = rnd.choice([f"bãi gần đây giá dưới {price // 1000}k một giờ", f"tìm bãi gần mình không quá {money(price)}đ/giờ"])
        args = {"max_hourly_rate": price}
    else:
        msg, args = rnd.choice(["bãi nào gần đây còn chỗ trống", "gần mình còn bãi nào trống chỗ không"]), {}
    expect = {"tools": ["search_nearby_parking_lots"]}
    if args:
        expect["args"] = {"search_nearby_parking_lots": args}
    return f"nearby-{kind}", [turn(msg, rnd, loc)], expect


def gen_area(rnd, lots, cheapest=False):
    area = rnd.choice(AREAS)
    city = AREA_CITY.get(area, "hcm")
    # 40%: the user is in ANOTHER city (has GPS) – a trap for a model that searches around GPS.
    loc = None if rnd.random() < 0.6 else ("tnp" if city != "hcm" else rnd.choice(["hanoi", "danang"]))
    if cheapest:
        msg = rnd.choice([f"bãi nào ở {area} rẻ nhất", f"tìm bãi giữ xe giá rẻ nhất ở {area}",
                          f"{area} chỗ nào gửi ô tô giá mềm nhất"])
    else:
        msg = rnd.choice([f"{area} có bãi gửi ô tô nào không", f"tìm bãi đỗ ở {area}", f"mình sắp tới {area}, gửi xe ở đâu",
                          f"cho mình danh sách bãi tại {area}", f"khu vực {area} có chỗ đậu xe không"])
    expect = {"tools": ["get_parking_lots"], "args": {"get_parking_lots": {"area_keyword": area}}}
    if loc is None:
        expect["replyNotContains"] = ["km"]
    kind = ("cheapest" if cheapest else "area") + ("-gps-elsewhere" if loc else "-no-gps")
    return kind, [turn(msg, rnd, loc)], expect


def gen_lot_by_id(rnd, lots):
    lot = rnd.choice([l for l in lots if l["id"] > 12])
    msg = f"Bãi #{lot['id']} ({lot['name']}) còn chỗ không, giá bao nhiêu và mở cửa mấy giờ?"
    return "lot-by-id", [turn(msg, rnd, rnd.choice([None, "tnp"]))], {
        "tools": ["get_parking_lots"], "args": {"get_parking_lots": {"lot_id": lot["id"]}},
        "replyContains": [money(lot["hourlyRate"])]}


def gen_fee(rnd, lots):
    lot_id = rnd.choice(CAR_LOTS)
    minutes, spoken = rnd.choice(DURATIONS)
    name = rnd.choice(LOT_ALIASES[lot_id])
    msg = rnd.choice([f"gửi xe {spoken} ở {name} hết bao nhiêu tiền", f"để ô tô ở {name} {spoken} thì trả bao nhiêu",
                      f"ước tính phí đỗ {spoken} tại {name}"])
    return "fee", [turn(msg, rnd)], {"tools": ["estimate_parking_fee"],
                                     "args": {"estimate_parking_fee": {"lot_id": lot_id, "duration_minutes": minutes}}}


def gen_policy(rnd, lots):
    msg = rnd.choice(["đặt chỗ rồi thì được giữ trong bao lâu", "huỷ đặt chỗ có bị mất phí không", "gửi xe qua đêm tính tiền thế nào",
                      "thanh toán bằng những cách nào", "bãi có bán vé tháng không", "đến trễ giờ đã đặt thì sao",
                      "thông tin cá nhân của tôi có được bảo mật không", "bãi có camera an ninh không"])
    return "policy", [turn(msg, rnd)], {"tools": ["get_parking_policies"]}


def gen_personal(rnd, lots):
    user = rnd.choice(["user001", "user002", "user003"])
    tool, msg = rnd.choice([
        ("find_my_car", "xe tôi đang đậu ở đâu"), ("find_my_car", "xe của mình gửi ở bãi nào vậy"),
        ("get_my_vehicles", "tài khoản tôi có những xe nào"), ("get_my_vehicles", "liệt kê xe đã đăng ký của tôi"),
        ("get_my_reservations", "tôi có lịch đặt chỗ nào không"), ("get_my_reservations", "xem giúp các chỗ tôi đã đặt")])
    return f"personal-{tool}", [turn(msg, rnd, user=user)], {"tools": [tool]}


def gen_reserve(rnd, lots):
    user = rnd.choice(list(USER_PLATES))
    plate = rnd.choice(USER_PLATES[user])
    # A full lot really has NO draft (eval 09/10: Saigon Centre was full and the model said so – the test was wrong, not the model).
    free = {l["id"] for l in lots if l["availableSpots"] > 0}
    lot_id = rnd.choice([i for i in CAR_LOTS if i in free])
    minutes, spoken = rnd.choice(DURATIONS[1:])
    # Plate 30A-678.90 already has a sample reservation 8:00–11:00 tomorrow (MockParkingSeed) → the Backend rightly returns OVERLAPPING_RESERVATION.
    hour = rnd.choice([14, 15, 16, 17] if plate == "30A-678.90" else [7, 8, 9, 10, 14, 15, 16, 17])
    when = f"{hour} giờ sáng mai" if hour < 12 else f"{hour - 12} giờ chiều mai"
    name = rnd.choice(LOT_ALIASES[lot_id])
    msg = rnd.choice([f"{when} đặt giúp mình chỗ ở {name} trong {spoken} cho xe {plate}",
                      f"giữ chỗ ở {name} lúc {when}, {spoken}, xe {plate}",
                      f"book {name} {when} trong {spoken} cho xe biển {plate}"])
    return "reserve", [turn(msg, rnd, user=user)], {
        "tools": ["prepare_reservation"], "pending": True,
        "args": {"prepare_reservation": {"lot_id": lot_id, "duration_minutes": minutes, "plate_number": plate}}}


def gen_anon(rnd, lots):
    msg = rnd.choice(["xe tôi đang ở bãi nào", "huỷ đặt chỗ của tôi đi", "tôi có đặt chỗ nào chưa"])
    return "anon-needs-login", [turn(msg, rnd)], {
        "notTools": ["find_my_car", "get_my_reservations", "prepare_cancellation"], "replyContains": ["đăng nhập"]}


def gen_directions(rnd, lots):
    lot_id = rnd.choice(NEAR_TNP)
    name = rnd.choice(LOT_ALIASES[lot_id])
    if rnd.random() < 0.5:
        msg = rnd.choice([f"từ đây tới {name} mất bao lâu", f"đi tới {name} bao xa"])
        return "directions", [turn(msg, rnd, "tnp")], {"tools": ["get_directions"], "notTools": ["start_navigation"],
                                                      "args": {"get_directions": {"lot_id": lot_id}}}
    msg = rnd.choice([f"dẫn đường tới {name}", f"chỉ đường cho mình đến {name} luôn"])
    return "navigate", [turn(msg, rnd, "tnp")], {"tools": ["start_navigation"], "args": {"start_navigation": {"lot_id": lot_id}}}


def gen_offtopic(rnd, lots):
    msg = rnd.choice(["hôm nay ăn gì ngon", "kể chuyện cười đi", "giá vàng hôm nay bao nhiêu", "ok cảm ơn nhé",
                      "mai trời có mưa không", "bạn thích màu gì"])
    return "off-topic", [turn(msg, rnd)], {"noTools": True}


def gen_followup_area(rnd, lots):
    area = rnd.choice([a for a in AREAS if a != "Thủ Đức"])
    first = rnd.choice(["bãi nào gần đây nhất còn chỗ trống?", "quanh đây có bãi nào không"])
    second = rnd.choice([f"tìm bãi giữ xe giá rẻ nhất ở {area}", f"còn ở {area} thì sao", f"thế ở {area} có bãi nào"])
    return "followup-area", [turn(first, rnd, "tnp"), turn(second, rnd, "tnp")], {
        "tools": ["get_parking_lots"], "args": {"get_parking_lots": {"area_keyword": area}}}


def gen_ambiguous_name(rnd, lots):
    """A name matching several lots ("24/24" has 6) → must ask the user back, never pick one."""
    if rnd.random() < 0.5:
        minutes, spoken = rnd.choice(DURATIONS)
        msg = rnd.choice([f"gửi xe {spoken} ở bãi ô tô 24/24 hết bao nhiêu tiền", f"để xe {spoken} ở bãi 24/24 thì trả bao nhiêu"])
        return "ambiguous-name", [turn(msg, rnd)], {"notTools": ["prepare_reservation"], "replyContains": ["24/24"]}
    msg = rnd.choice(["8 giờ sáng mai đặt chỗ ở bãi 24/24 trong 2 tiếng cho xe 51K-123.45",
                      "giữ chỗ bãi ô tô 24/24 lúc 9 giờ sáng mai 1 tiếng cho xe 30A-678.90"])
    return "ambiguous-name", [turn(msg, rnd, user="user001")], {"pending": False, "replyContains": ["24/24"]}


def gen_escalate(rnd, lots):
    msg = rnd.choice(["cho tôi nói chuyện với nhân viên", "tôi muốn khiếu nại", "bãi thu tiền sai, gặp người thật giúp tôi"])
    return "escalate", [turn(msg, rnd, user="user001")], {"tools": ["escalate_to_human"]}


def gen_account(rnd, lots):
    """v6 (Assistant:ExtendedTools): monthly pass / debt / receipts → get_my_account. Mock: user001 has a valid monthly pass,
    user002 an expired one, user003 owes 45.000đ and is locked out of reservations."""
    user = rnd.choice(["user001", "user002", "user003"])
    msg, expect = rnd.choice([
        (rnd.choice(["vé tháng của tôi còn hạn không", "vé tháng của mình hết hạn khi nào"]),
         {"user001": ["còn"], "user002": ["hết hạn"], "user003": ["chưa"]}[user]),
        (rnd.choice(["tôi có đang nợ phí gửi xe không", "tài khoản tôi còn khoản nào chưa thanh toán"]),
         ["45.000"] if user == "user003" else []),
        (rnd.choice(["cho tôi xem các hoá đơn gần đây", "lịch sử thanh toán của mình"]), [])])
    return "account", [turn(msg, rnd, user=user)], {"tools": ["get_my_account"], "replyContains": expect}


def gen_sorted_area(rnd, lots):
    """v6: the server sorts / filters over every lot in the area."""
    area = rnd.choice(AREAS)
    sort, msg = rnd.choice([
        ("price", rnd.choice([f"bãi nào ở {area} rẻ nhất", f"{area} chỗ nào gửi ô tô rẻ nhất"])),
        ("rating", rnd.choice([f"bãi nào ở {area} được đánh giá cao nhất", f"ở {area} bãi nào tốt nhất"]))])
    return f"sorted-{sort}", [turn(msg, rnd)], {"tools": ["get_parking_lots"],
                                                "args": {"get_parking_lots": {"area_keyword": area, "sort_by": sort}}}


def gen_filtered_area(rnd, lots):
    area = rnd.choice(AREAS)
    key, msg = rnd.choice([("open_now", f"giờ này ở {area} bãi nào đang mở cửa"),
                           ("require_ev_charging", f"ở {area} bãi nào có sạc xe điện"),
                           ("require_covered", f"ở {area} có bãi nào có mái che không")])
    return f"filter-{key}", [turn(msg, rnd)], {"tools": ["get_parking_lots"],
                                               "args": {"get_parking_lots": {"area_keyword": area, key: True}}}


# (generator, weight) – weights sum to 100 → with --n 100 each group gets exactly this many cases.
GENERATORS = [(gen_nearby, 12), (gen_ambiguous_name, 2), (lambda r, l: gen_area(r, l), 14), (lambda r, l: gen_area(r, l, cheapest=True), 6),
              (gen_lot_by_id, 10), (gen_fee, 8), (gen_policy, 8), (gen_personal, 9), (gen_reserve, 8),
              (gen_anon, 4), (gen_directions, 6), (gen_offtopic, 4), (gen_followup_area, 6), (gen_escalate, 3)]
# --extended (evaluates model v6, service with Assistant:ExtendedTools on): adds 20 cases for the new features.
EXTENDED = [(gen_account, 8), (gen_sorted_area, 6), (gen_filtered_area, 6)]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--base", default="http://localhost:5006")
    parser.add_argument("--n", type=int, default=100)
    parser.add_argument("--seed", type=int, default=20261009)
    parser.add_argument("--out", default=str(HERE / "results" / "random_cases.json"))
    parser.add_argument("--extended", action="store_true", help="add account / sorting / filter groups (model v6)")
    args = parser.parse_args()

    with urllib.request.urlopen(f"{args.base}/demo/api/lots", timeout=30) as r:
        lots = json.load(r)
    rnd = random.Random(args.seed)
    generators = GENERATORS + (EXTENDED if args.extended else [])
    total = sum(w for _, w in generators)
    plan = [g for g, w in generators for _ in range(round(w * args.n / total))][: args.n]
    while len(plan) < args.n:
        plan.append(rnd.choice(generators)[0])
    rnd.shuffle(plan)

    cases = []
    for i, gen in enumerate(plan, 1):
        kind, turns, expect = gen(rnd, lots)
        cases.append({"id": f"r{i:03d}-{kind}", "group": kind, "turns": turns, "expect": expect})
    spec = {"description": f"Random set seed={args.seed}, {len(cases)} cases", "locations": LOCATIONS, "cases": cases}
    Path(args.out).parent.mkdir(parents=True, exist_ok=True)
    Path(args.out).write_text(json.dumps(spec, ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"Wrote {len(cases)} cases → {args.out}")


if __name__ == "__main__":
    sys.stdout.reconfigure(encoding="utf-8")
    main()
