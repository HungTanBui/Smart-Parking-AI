"""Chấm bộ đọc cà vẹt trên bộ ảnh có nhãn: đọc từng ảnh bằng bộ đọc thật (RapidOCR) rồi phân loại từng trường.

    python -m training.registration.eval_registration --data D:/smart-parking/data/cavet-synth-300 \
        --data D:/smart-parking/data/cavet-samples --out D:/smart-parking/data/eval-baseline

Mỗi thư mục `--data` chứa `labels.csv` (file,brand,model_code,color,plate) và ảnh – hoặc trong `images/` (ảnh sinh bằng
synth.py) hoặc ngay cạnh labels.csv (bộ ảnh thật). So khớp đúng/sai giống tests/test_integration_registration.py.

Phân loại mỗi trường:
- `right_ok`        đọc đúng, không gắn cần xem lại;
- `right_flagged`   đọc đúng nhưng bị gắn cần xem lại (lãng phí – mục tiêu chính là giảm loại này ở số loại);
- `wrong_flagged`   đọc sai nhưng có gắn cần xem lại (an toàn);
- `wrong_ok`        đọc sai mà tự chấp nhận (NGUY HIỂM);
- `empty`           không đọc ra giá trị nào.
Với dòng có nhãn rỗng (mẫu trống / biển mờ): `none_ok`, `value_flagged`, `value_returned` (trả giá trị mà không gắn cờ).

Ghi `<out>/per_image.csv` và `<out>/summary.md`, in bản tóm tắt ra stdout. Hoàn toàn tất định, không ngẫu nhiên.
"""
from __future__ import annotations

import argparse
import csv
import math
import statistics
import sys
import time
from dataclasses import dataclass
from pathlib import Path

FIELDS = ("plate", "brand", "model_code", "color")
CLASSES = ("right_ok", "right_flagged", "wrong_flagged", "wrong_ok", "empty")
EMPTY_EXPECTED_CLASSES = ("none_ok", "value_flagged", "value_returned")
CSV_FIELDS = ("file", "field", "expected", "got", "confidence", "needs_review", "class", "ms")
EMPTY, INVALID_IMAGE, REGISTRATION_UNREADABLE = "empty", "INVALID_IMAGE", "REGISTRATION_UNREADABLE"


@dataclass(frozen=True)
class ImageRun:
    """Một ảnh đã chạy qua bộ đọc: các dòng kết quả + thời gian + mã lỗi (rỗng = đọc được)."""
    dataset: str
    file: str
    rows: tuple["Row", ...]
    ms: float
    error: str = ""


@dataclass(frozen=True)
class Row:
    file: str
    field: str
    expected: str
    got: str | None
    confidence: float | None
    needs_review: bool
    klass: str
    ms: float


def _same(field: str, got: str | None, expected: str) -> bool:
    """Cùng quy tắc với tests/test_integration_registration.py: nhãn hiệu bỏ "-", màu so có dấu, còn lại bỏ khoảng trắng."""
    if got is None:
        return False
    if field == "brand":
        return got.upper().replace("-", "") == expected.upper().replace("-", "")
    if field == "color":
        return got == expected
    return got.replace(" ", "") == expected.replace(" ", "")


def classify(field: str, expected: str, reading) -> str:
    """Một trường đọc được (FieldReading) → một trong các nhãn phân loại ở docstring đầu file."""
    if not expected:
        if reading.value is None:
            return "none_ok"
        return "value_flagged" if reading.needs_review else "value_returned"
    if reading.value is None:
        return EMPTY
    right = _same(field, reading.value, expected)
    if right:
        return "right_flagged" if reading.needs_review else "right_ok"
    return "wrong_flagged" if reading.needs_review else "wrong_ok"


def resolve_layout(data_dir: Path) -> tuple[Path, Path]:
    """Thư mục dữ liệu → (thư mục ảnh, labels.csv). Hỗ trợ ảnh trong images/ và ảnh nằm cạnh labels.csv."""
    labels = data_dir / "labels.csv"
    if not labels.is_file():
        raise SystemExit(f"không thấy {labels} – cần labels.csv (file,brand,model_code,color,plate) trong thư mục --data")
    images = data_dir / "images"
    return (images if images.is_dir() else data_dir), labels


def read_labels(labels: Path) -> list[dict[str, str]]:
    with labels.open(encoding="utf-8-sig", newline="") as fh:
        return list(csv.DictReader(fh))


def run_image(reader, data_dir: Path, images_dir: Path, row: dict[str, str], dataset: str) -> ImageRun:
    """Đọc một ảnh bằng bộ đọc thật rồi phân loại 4 trường. Lỗi nghiệp vụ → mọi trường coi như không đọc được."""
    from app.application.read_registration import RegistrationError

    relative = Path(row["file"])
    path = images_dir / relative
    file_name = f"{images_dir.name}/{relative}" if images_dir.name == "images" else str(relative)
    data = path.read_bytes()
    started = time.perf_counter()
    error = ""
    try:
        reading = reader.execute(data).fields
    except RegistrationError as exc:
        error = exc.code
        reading = None
    ms = (time.perf_counter() - started) * 1000
    rows = []
    for field in FIELDS:
        expected = (row.get(field) or "").strip()
        item = getattr(reading, field) if reading is not None else None
        value = item.value if item is not None else None
        confidence = item.confidence if item is not None else None
        needs_review = item.needs_review if item is not None else True
        if reading is None:
            klass = "none_ok" if not expected else EMPTY
        else:
            klass = classify(field, expected, item)
        rows.append(Row(file_name, field, expected, value, confidence, needs_review, klass, ms))
    return ImageRun(dataset, file_name, tuple(rows), ms, error)


def evaluate(reader, data_dir: Path, limit: int = 0, progress: bool = True) -> tuple[list[ImageRun], list[str]]:
    """Chạy cả thư mục dữ liệu; trả (kết quả từng ảnh, cảnh báo). Không ngẫu nhiên: đi theo thứ tự labels.csv."""
    images_dir, labels_path = resolve_layout(data_dir)
    dataset = data_dir.resolve().name
    labels = read_labels(labels_path)
    if limit:
        labels = labels[:limit]
    missing_labels = {p.name for p in images_dir.iterdir() if p.is_file() and p.name != "labels.csv"} - {
        Path(r["file"]).name for r in labels}
    warnings = []
    if missing_labels:
        warnings.append(f"{dataset}: bỏ qua {len(missing_labels)} ảnh không có nhãn ({', '.join(sorted(missing_labels)[:5])})")
    runs: list[ImageRun] = []
    for index, row in enumerate(labels, start=1):
        path = images_dir / row["file"]
        if not path.is_file():
            warnings.append(f"{dataset}: thiếu ảnh {row['file']} – bỏ qua")
            continue
        run = run_image(reader, data_dir, images_dir, row, dataset)
        runs.append(run)
        if progress:
            status = run.error or "ok"
            print(f"[{dataset} {index}/{len(labels)}] {row['file']} – {status} ({run.ms:.0f} ms)",
                  file=sys.stderr, flush=True)
    return runs, warnings


# ───────────────────────────── Tóm tắt ─────────────────────────────

def _p90(values: list[float]) -> float:
    """Bách phân vị 90 kiểu nearest-rank."""
    ordered = sorted(values)
    return ordered[max(0, math.ceil(0.9 * len(ordered)) - 1)]


def _counts(rows: list[Row]) -> dict[str, dict[str, int]]:
    """field → lớp → số lượng (cả các lớp nhãn rỗng, chỉ hiện khi có)."""
    table = {field: {} for field in FIELDS}
    for row in rows:
        table[row.field][row.klass] = table[row.field].get(row.klass, 0) + 1
    return table


def _overview_table(rows: list[Row]) -> list[str]:
    table = _counts(rows)
    lines = ["| Trường | Có nhãn | right_ok | right_flagged | wrong_ok | wrong_flagged | empty | Đúng | Đúng & tự nhận |",
             "|---|---|---|---|---|---|---|---|---|"]
    for field in FIELDS:
        counts = table[field]
        labelled = sum(counts.get(name, 0) for name in CLASSES)
        right = counts.get("right_ok", 0) + counts.get("right_flagged", 0)
        lines.append(
            f"| {field} | {labelled} | {counts.get('right_ok', 0)} | {counts.get('right_flagged', 0)} | "
            f"{counts.get('wrong_ok', 0)} | {counts.get('wrong_flagged', 0)} | {counts.get('empty', 0)} | "
            f"{right}/{labelled} | {counts.get('right_ok', 0)}/{labelled} |")
    return lines


def _empty_table(rows: list[Row]) -> list[str]:
    table = _counts(rows)
    lines = ["| Trường | Nhãn rỗng | none_ok | value_flagged | value_returned |", "|---|---|---|---|---|"]
    for field in FIELDS:
        counts = table[field]
        total = sum(counts.get(name, 0) for name in EMPTY_EXPECTED_CLASSES)
        if not total:
            continue
        lines.append(f"| {field} | {total} | {counts.get('none_ok', 0)} | {counts.get('value_flagged', 0)} | "
                     f"{counts.get('value_returned', 0)} |")
    return lines if len(lines) > 2 else []


def _listing(rows: list[Row], klass: str, field: str) -> list[str]:
    picked = [row for row in rows if row.field == field and row.klass == klass]
    lines = [f"### {('Số loại đọc đúng nhưng bị gắn cờ' if klass == 'right_flagged' else 'Số loại tự chấp nhận nhưng SAI')}"
             f" – {len(picked)}", ""]
    if not picked:
        return lines + ["(không có)", ""]
    for row in picked:
        confidence = "" if row.confidence is None else f", conf {row.confidence:.2f}"
        lines.append(f"- `{row.file}`: `{row.got}` (mong `{row.expected}`{confidence})")
    return lines + [""]


def render_dataset(runs: list[ImageRun], data_dir: Path, warnings: list[str]) -> list[str]:
    dataset = data_dir.resolve().name
    rows = [row for run in runs for row in run.rows]
    times = [run.ms for run in runs]
    errors = [run for run in runs if run.error]
    lines = [f"## {dataset} – {len(runs)} ảnh", "", f"Thư mục: `{data_dir}`", ""]
    if times:
        lines.append(f"Thời gian: p50 **{statistics.median(times):.0f} ms** · p90 **{_p90(times):.0f} ms** · "
                     f"tổng {sum(times) / 1000:.1f} s · trung bình {statistics.mean(times):.0f} ms")
    else:
        lines.append("Thời gian: (không có ảnh)")
    if errors:
        detail = ", ".join(f"{run.file} ({run.error})" for run in errors)
        lines.append(f"Ảnh lỗi: {len(errors)} – {detail}")
    if warnings:
        lines.extend(f"- {warning}" for warning in warnings)
    lines += ["", *_overview_table(rows), ""]
    empty = _empty_table(rows)
    if empty:
        lines += ["Nhãn rỗng (mẫu trống / biển mờ):", "", *empty, ""]
    lines += _listing(rows, "wrong_ok", "model_code")
    lines += _listing(rows, "right_flagged", "model_code")
    return lines


def render_summary(runs_by_dataset: list[tuple[Path, list[ImageRun], list[str]]]) -> str:
    all_runs = [run for _, runs, _ in runs_by_dataset for run in runs]
    lines = ["# Đánh giá bộ đọc cà vẹt", "", "Phân loại đúng/sai theo tests/test_integration_registration.py "
             "(`_same`); needs_review là cờ cần xem lại do bộ đọc trả về.", ""]
    if len(runs_by_dataset) > 1:
        lines += ["## Tổng hợp mọi bộ dữ liệu", "", *_overview_table([r for run in all_runs for r in run.rows]), ""]
    for data_dir, runs, warnings in runs_by_dataset:
        lines += render_dataset(runs, data_dir, warnings) + [""]
    return "\n".join(lines).rstrip() + "\n"


def write_csv(path: Path, runs_by_dataset: list[tuple[Path, list[ImageRun], list[str]]]) -> None:
    with path.open("w", encoding="utf-8", newline="") as fh:
        writer = csv.writer(fh)
        writer.writerow(CSV_FIELDS)
        for _, runs, _ in runs_by_dataset:
            for run in runs:
                for row in run.rows:
                    writer.writerow([
                        row.file, row.field, row.expected,
                        "" if row.got is None else row.got,
                        "" if row.confidence is None else f"{row.confidence:.3f}",
                        "true" if row.needs_review else "false", row.klass, f"{row.ms:.0f}",
                    ])


# ───────────────────────────── CLI ─────────────────────────────

def main(argv: list[str] | None = None) -> int:
    if hasattr(sys.stdout, "reconfigure"):
        sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(
        description="Chấm bộ đọc cà vẹt trên bộ ảnh có nhãn, ghi per_image.csv + summary.md.")
    parser.add_argument("--data", type=Path, action="append", required=True,
                        help="thư mục có labels.csv (+ images/ hoặc ảnh ngay cạnh); lặp lại được")
    parser.add_argument("--out", type=Path, required=True, help="thư mục ghi per_image.csv và summary.md")
    parser.add_argument("--limit", type=int, default=0, help="chỉ chạy N ảnh đầu mỗi bộ (0 = tất cả; để thử nhanh)")
    args = parser.parse_args(argv)
    if args.limit < 0:
        parser.error("--limit phải >= 0")

    # Dựng bộ đọc y như app/main.py build_registration_reader (nhánh rapidocr).
    from app.application.read_registration import ReadRegistration
    from app.infrastructure.imaging.opencv_images import OpenCvImages
    from app.infrastructure.ocr.document_rapidocr import RapidOcrDocumentReader

    reader = ReadRegistration(RapidOcrDocumentReader(), OpenCvImages())
    result: list[tuple[Path, list[ImageRun], list[str]]] = []
    for data_dir in args.data:
        runs, warnings = evaluate(reader, data_dir, limit=args.limit)
        result.append((data_dir, runs, warnings))

    args.out.mkdir(parents=True, exist_ok=True)
    write_csv(args.out / "per_image.csv", result)
    summary = render_summary(result)
    (args.out / "summary.md").write_text(summary, encoding="utf-8")
    print(summary)
    print(f"đã ghi {args.out / 'per_image.csv'} và {args.out / 'summary.md'}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
