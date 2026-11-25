"""Gán nhãn bằng Label Studio (chạy trên máy, ảnh không rời máy – khác Roboflow bản miễn phí là project công khai).

    python -m dataset.labelstudio config                  # in giao diện gán nhãn (dán vào Settings → Labeling Interface)
    python -m dataset.labelstudio tasks [--source X]      # → data/dataset/labelstudio/tasks.json (kèm khung gợi ý nếu có)
    python -m dataset.labelstudio import export.json      # export JSON từ Label Studio → nhãn YOLO + plates.csv

Label Studio đọc ảnh trực tiếp từ data/dataset (Local files), đặt trước khi chạy `label-studio start`:
    $env:LABEL_STUDIO_LOCAL_FILES_SERVING_ENABLED = "true"
    $env:LABEL_STUDIO_LOCAL_FILES_DOCUMENT_ROOT = "<đường dẫn tuyệt đối tới services/vision-service/data/dataset>"
"""
from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path
from urllib.parse import parse_qs, urlparse

from dataset.common import (COLORS, LAYOUTS, LIGHTINGS, Dataset, plates_by_image, read_yolo, write_yolo)
from dataset.plate_label import UNREADABLE, canonical_plate

URL_PREFIX = "/data/local-files/?d="

CONFIG = f"""<View>
  <Header value="1) Vẽ khung từng biển số  2) Chọn khung → nhập chữ (không đọc được: {UNREADABLE}) + kiểu biển + màu  3) Chọn ngày/đêm"/>
  <Image name="image" value="$image" zoom="true" zoomControl="true" rotateControl="false"/>
  <RectangleLabels name="plate" toName="image">
    <Label value="license_plate" background="#F59E0B"/>
  </RectangleLabels>
  <TextArea name="plate_text" toName="image" perRegion="true" editable="true" required="true"
            placeholder="51F-888.38" displayMode="region-list"/>
  <Choices name="layout" toName="image" perRegion="true" required="true" choice="single-radio">
{chr(10).join(f'    <Choice value="{v}"/>' for v in sorted(LAYOUTS))}
  </Choices>
  <Choices name="color" toName="image" perRegion="true" required="true" choice="single-radio">
{chr(10).join(f'    <Choice value="{v}"/>' for v in ("white", "yellow", "blue", "red", "other"))}
  </Choices>
  <Choices name="lighting" toName="image" required="true" choice="single-radio" showInline="true">
    <Choice value="day"/>
    <Choice value="night"/>
  </Choices>
</View>
"""


def _region(rid: str, from_name: str, kind: str, geometry: dict, w: int, h: int, **value) -> dict:
    return {"id": rid, "from_name": from_name, "to_name": "image", "type": kind, "original_width": w,
            "original_height": h, "image_rotation": 0, "value": {**geometry, **value}}


def build_tasks(ds: Dataset, source: str | None = None, only_unverified: bool = True) -> list[dict]:
    plates = plates_by_image(ds.load_plates())
    tasks = []
    for row in ds.load_images():
        if source and row["source"] != source:
            continue
        mine = plates.get(row["image_id"], [])
        if only_unverified and mine and all(p["verified"] == "1" for p in mine):
            continue
        w, h = int(row["width"]), int(row["height"])
        result = []
        label = ds.label_path(row)
        for k, (_, cx, cy, bw, bh) in enumerate(read_yolo(label) if label.is_file() else []):
            geom = {"x": (cx - bw / 2) * 100, "y": (cy - bh / 2) * 100, "width": bw * 100, "height": bh * 100,
                    "rotation": 0}
            rid = f"{row['image_id']}_{k}"
            result.append(_region(rid, "plate", "rectanglelabels", geom, w, h, rectanglelabels=["license_plate"]))
            info = mine[k] if k < len(mine) else {}
            if info.get("plate_text"):
                result.append(_region(rid, "plate_text", "textarea", geom, w, h, text=[info["plate_text"]]))
            for field in ("layout", "color"):
                if info.get(field):
                    result.append(_region(rid, field, "choices", geom, w, h, choices=[info[field]]))
        if row.get("lighting") in ("day", "night"):
            result.append({"id": f"{row['image_id']}_light", "from_name": "lighting", "to_name": "image",
                           "type": "choices", "value": {"choices": [row["lighting"]]}})
        task = {"data": {"image": URL_PREFIX + row["file"], "image_id": row["image_id"]}}
        if result:
            task["predictions"] = [{"model_version": "prelabel", "result": result}]
        tasks.append(task)
    return tasks


def _image_id_of(task: dict) -> str:
    data = task.get("data", {})
    if data.get("image_id"):
        return data["image_id"]
    path = parse_qs(urlparse(data.get("image", "")).query).get("d", [""])[0]
    return Path(path).stem


def import_export(export_file: Path, ds: Dataset) -> dict:
    """Ghi đè nhãn YOLO + các dòng plates.csv của những ảnh có trong export (đã được người duyệt → verified=1)."""
    tasks = json.loads(export_file.read_text(encoding="utf-8"))
    images = {r["image_id"]: r for r in ds.load_images()}
    plates = [p for p in ds.load_plates()]
    stats = {"images": 0, "boxes": 0, "skipped": 0, "bad_text": []}

    for task in tasks:
        image_id = _image_id_of(task)
        anns = [a for a in task.get("annotations", []) if not a.get("was_cancelled")]
        if image_id not in images or not anns:
            stats["skipped"] += 1
            continue
        result = anns[-1]["result"]
        row = images[image_id]
        w, h = int(row["width"]), int(row["height"])
        regions: dict[str, dict] = {}
        for item in result:
            if item.get("from_name") == "lighting":
                choice = item["value"]["choices"][0]
                row["lighting"] = choice if choice in LIGHTINGS else row["lighting"]
                continue
            region = regions.setdefault(item["id"], {})
            v = item["value"]
            if item["type"] == "rectanglelabels":
                region["box"] = (v["x"], v["y"], v["width"], v["height"])
            elif item["type"] == "textarea":
                region["text"] = " ".join(v.get("text", [])).strip()
            elif item["type"] == "choices":
                region[item["from_name"]] = v["choices"][0]

        boxes, rows = [], []
        for region in (r for r in regions.values() if "box" in r):
            x, y, bw, bh = region["box"]
            boxes.append((0, (x + bw / 2) / 100, (y + bh / 2) / 100, bw / 100, bh / 100))
            text = canonical_plate(region.get("text"))
            if text is None:
                stats["bad_text"].append(f"{image_id}: '{region.get('text', '')}'")
            rows.append({"image_id": image_id, "box_index": len(rows), "plate_text": text or region.get("text", ""),
                         "layout": region.get("layout", "") if region.get("layout") in LAYOUTS else "",
                         "color": region.get("color", "") if region.get("color") in COLORS else "",
                         "readable": "0" if text == UNREADABLE else "1", "verified": "1" if text else "0",
                         "notes": "" if text else "chữ chưa đúng mẫu biển VN"})
        # Thứ tự khung trái → phải để box_index ổn định giữa các lần import.
        order = sorted(range(len(boxes)), key=lambda i: boxes[i][1])
        write_yolo(ds.label_path(row), [boxes[i] for i in order])
        plates = [p for p in plates if p["image_id"] != image_id]
        plates += [{**rows[i], "box_index": k} for k, i in enumerate(order)]
        stats["images"] += 1
        stats["boxes"] += len(boxes)

    ds.save_images(list(images.values()))
    ds.save_plates(plates)
    return stats


def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    sub.add_parser("config")
    t = sub.add_parser("tasks")
    t.add_argument("--source")
    t.add_argument("--all", action="store_true", help="kể cả ảnh đã duyệt")
    t.add_argument("--out", type=Path)
    i = sub.add_parser("import")
    i.add_argument("export", type=Path)
    for p in (t, i):
        p.add_argument("--root", type=Path, default=Dataset().root)
    args = ap.parse_args(argv)

    if args.cmd == "config":
        print(CONFIG)
        return 0
    ds = Dataset(args.root)
    if args.cmd == "tasks":
        tasks = build_tasks(ds, args.source, only_unverified=not args.all)
        out = args.out or ds.root / "labelstudio" / "tasks.json"
        out.parent.mkdir(parents=True, exist_ok=True)
        out.write_text(json.dumps(tasks, ensure_ascii=False, indent=1), encoding="utf-8")
        boxed = sum(any(r["type"] == "rectanglelabels" for r in t.get("predictions", [{}])[0].get("result", []))
                    for t in tasks)
        print(f"{len(tasks)} task ({boxed} có khung gợi ý) → {out}")
        return 0
    s = import_export(args.export, ds)
    print(f"Nhập {s['images']} ảnh, {s['boxes']} khung · bỏ qua {s['skipped']} task chưa gán/không khớp ảnh")
    for bad in s["bad_text"]:
        print(f"  ! chữ không đúng mẫu biển VN – sửa lại trong Label Studio: {bad}")
    return 1 if s["bad_text"] else 0


if __name__ == "__main__":
    raise SystemExit(main())
