"""Các script đo chất lượng trong eval/: chạy với bộ nhận diện giả trên dữ liệu tạm, không nạp model, không ghi vào repo."""
import csv
import json
import sys
from types import SimpleNamespace

import pytest

from app.domain.plate import ConfidenceStatus
from app.domain.vehicle import BodyType
from tests.test_dataset_tools import _dataset_with_labels, make_image


def _result(plate=None, candidate=None, accepted=False, status=ConfidenceStatus.HIGH, ms=50):
    return SimpleNamespace(plate=plate, plate_candidate=candidate, accepted=accepted, confidence_status=status,
                           elapsed_ms=ms, used_fallback_region=False)


class CyclingRecognizer:
    """Lần lượt trả: đúng & chấp nhận, sai & chấp nhận, review đúng, review sai, không đọc được."""

    def __init__(self, expected):
        self.expected, self.calls = expected, 0

    def execute(self, data):
        k = self.calls
        self.calls += 1
        truth = self.expected[k % len(self.expected)] if self.expected else "51F-888.38"
        return [_result(truth, truth, True),
                _result("99A-999.99", "99A-999.99", True),
                _result(None, truth, False, ConfidenceStatus.MEDIUM),
                _result(None, "88A-888.88", False, ConfidenceStatus.LOW),
                _result(None, None, False, ConfidenceStatus.LOW)][k % 5]


# ───────────────────────── benchmark ─────────────────────────

def test_benchmark_prints_latency_percentiles(tmp_path, monkeypatch, capsys):
    import eval.benchmark as benchmark
    make_image(tmp_path / "a.jpg", 1)
    make_image(tmp_path / "b.png", 2)
    (tmp_path / "notes.txt").write_text("bỏ qua", encoding="utf-8")
    seen = []
    monkeypatch.setattr(benchmark, "IMAGES", tmp_path)
    monkeypatch.setattr(benchmark, "build_recognizer", lambda settings: SimpleNamespace(execute=seen.append))
    monkeypatch.setattr(benchmark, "resolve_runtime", lambda settings: "onnx")
    assert benchmark.main(["--repeat", "2"]) == 0
    assert len(seen) == 1 + 2 * 2                                  # 1 lần khởi động + 2 ảnh × 2 lần
    assert "YOLO onnx" in capsys.readouterr().out


# ───────────────────────── body_type ─────────────────────────

def test_body_type_eval_scores_only_the_test_part(tmp_path, monkeypatch, capsys):
    import eval.body_type as body_type
    ds = _dataset_with_labels(tmp_path)
    rows = ds.load_images()
    with (ds.root / "body_types.csv").open("w", encoding="utf-8", newline="") as f:
        w = csv.writer(f)
        w.writerow(["image_id", "x1", "y1", "x2", "y2", "body_type", "split"])
        w.writerow([rows[0]["image_id"], 0, 0, 100, 100, "SUV", "test"])
        w.writerow([rows[1]["image_id"], 0, 0, 100, 100, "Sedan", "test"])
        w.writerow([rows[2]["image_id"], 0, 0, 100, 100, "Van", "test"])
        w.writerow([rows[3]["image_id"], 0, 0, 100, 100, "SUV", "train"])   # phần train → không chấm

    answers = iter([(BodyType.SUV, 0.9), (BodyType.SUV, 0.8), (BodyType.VAN, 0.3)])
    monkeypatch.setattr(body_type, "Dataset", lambda: ds)
    monkeypatch.setattr(body_type, "OnnxBodyTypeClassifier",
                        lambda path: SimpleNamespace(classify=lambda image: next(answers)))
    assert body_type.main(["--model", str(tmp_path / "m.onnx")]) == 0
    out = capsys.readouterr().out
    assert "3 xe: đúng 2/3" in out and "Sedan→SUV×1" in out


# ───────────────────────── run_eval ─────────────────────────

def test_vehicle_kind_tells_motorbikes_from_cars():
    from eval.run_eval import vehicle_kind
    assert vehicle_kind("51F-888.38") == "ô tô"
    assert vehicle_kind("59X1-123.45") == "xe máy"
    assert vehicle_kind("90H5-0741") == "xe máy"


def test_dataset_rows_keep_only_verified_single_plate_images(tmp_path):
    from dataset.split import split
    from eval.run_eval import dataset_rows
    ds = _dataset_with_labels(tmp_path)
    split(ds, val=0.0, test=0.5, seed=1)
    plates = ds.load_plates()
    plates[0]["readable"] = "0"
    ds.save_plates(plates)
    test_rows = dataset_rows(ds, "test")
    train_rows = dataset_rows(ds, "train")
    assert all(r["expected_plate"] for r in test_rows + train_rows)
    assert len(test_rows) + len(train_rows) == 3


def test_run_eval_on_the_labelled_images(tmp_path, monkeypatch, capsys):
    import eval.run_eval as run_eval
    labels = list(csv.DictReader(open(run_eval.HERE / "labels.csv", encoding="utf-8")))
    monkeypatch.setattr(run_eval, "build_recognizer", lambda settings: CyclingRecognizer([r["expected_plate"] for r in labels]))
    out = tmp_path / "res.json"
    monkeypatch.setattr(sys, "argv", ["run_eval", "--out", str(out)])
    assert run_eval.main() == 0
    summary = json.loads(out.read_text(encoding="utf-8"))["summary"]
    assert summary["total"] == len(labels)
    assert summary["correct_accepted"] >= 1 and summary["wrong_accepted"] >= 1 and summary["not_read"] >= 1
    assert 0 < summary["auto_accept_precision"] < 1
    assert "SAI mà vẫn chấp nhận" in capsys.readouterr().out


def test_run_eval_on_a_dataset_split_reports_per_vehicle(tmp_path, monkeypatch, capsys):
    import eval.run_eval as run_eval
    from dataset.split import split
    ds = _dataset_with_labels(tmp_path)
    plates = ds.load_plates()
    plates[3]["plate_text"] = "59X1-123.45"                       # 1 xe máy → có thống kê theo loại xe
    plates[2]["layout"] = "2line"
    ds.save_plates(plates)
    split(ds, val=0.0, test=0.0, seed=1)
    monkeypatch.setattr(run_eval, "Dataset", lambda: ds)
    monkeypatch.setattr(run_eval, "build_recognizer", lambda settings: CyclingRecognizer([]))
    monkeypatch.setattr(sys, "argv", ["run_eval", "--split", "train"])
    assert run_eval.main() == 0
    result = json.loads((ds.reports / "e2e_train.json").read_text(encoding="utf-8"))
    assert set(result["summary"]["by_vehicle"]) == {"ô tô", "xe máy"}
    assert "read_correctly_2line" in result["summary"]
    out = capsys.readouterr().out
    assert "xe máy: đọc đúng" in out and "2line: đọc đúng" in out


# ───────────────────────── spots_pklot ─────────────────────────

SPACE_XML = """<?xml version="1.0"?>
<parking id="x">
  <space id="1" occupied="1"><contour><point x="0" y="0"/><point x="50" y="0"/><point x="50" y="50"/><point x="0" y="50"/></contour></space>
  <space id="2" occupied="0"><contour><point x="60" y="0"/><point x="110" y="0"/><point x="110" y="50"/><point x="60" y="50"/></contour></space>
  <space id="3"><contour><point x="0" y="0"/><point x="1" y="1"/><point x="2" y="0"/></contour></space>
  <space id="4" occupied="1"><contour><point x="0" y="0"/><point x="1" y="1"/></contour></space>
</parking>"""


def _pklot(tmp_path):
    root = tmp_path / "PKLot"
    for lot in ("PUCPR", "UFPR04"):
        for day in ("2012-09-11", "2012-09-12"):
            folder = root / lot / "Sunny" / day
            for k in range(2):
                img = folder / f"{day}_{k}.jpg"
                make_image(img, hash((lot, day, k)) % 1000)
                img.with_suffix(".xml").write_text(SPACE_XML, encoding="utf-8")
        (root / lot / "notes.txt").write_text("không phải thư mục", encoding="utf-8")
    return root


def test_read_spots_skips_spaces_without_state_or_polygon(tmp_path):
    from eval.spots_pklot import read_spots
    xml = tmp_path / "a.xml"
    xml.write_text(SPACE_XML, encoding="utf-8")
    spots = read_spots(xml)
    assert [(s.spot_id, occupied) for s, occupied in spots] == [("1", True), ("2", False)]


def test_sample_keeps_tune_and_report_days_apart(tmp_path):
    from eval.spots_pklot import sample
    root = _pklot(tmp_path)
    report = sample(root, 5, "report", seed=1)
    tune = sample(root, 5, "tune", seed=1)
    assert report and tune
    assert {p.parent.name for p in report}.isdisjoint({p.parent.name for p in tune})


def test_spots_pklot_cli_writes_accuracy_per_lot(tmp_path, monkeypatch, capsys):
    import app.main as main_module
    import eval.spots_pklot as spots

    class Analyzer:
        def execute(self, data, spot_list):
            # ô 1 có xe → báo có xe; ô 2 trống → báo nhầm có xe (1 fp)
            return SimpleNamespace(elapsed_ms=120, spots=[SimpleNamespace(occupied=True) for _ in spot_list])

    monkeypatch.setattr(main_module, "build_spot_analyzer", lambda settings: Analyzer())
    out = tmp_path / "res" / "spots.json"
    assert spots.main(["--root", str(_pklot(tmp_path)), "--images", "20", "--out", str(out)]) == 0
    summary = json.loads(out.read_text(encoding="utf-8"))
    assert summary["Tất cả"]["tp"] == summary["Tất cả"]["fp"] > 0 and summary["Tất cả"]["recall"] == 1.0
    assert set(summary) >= {"PUCPR", "UFPR04", "images", "p50_ms"}
    assert "| Tất cả |" in capsys.readouterr().out


def test_spots_pklot_prints_progress_every_twenty_images(tmp_path, monkeypatch, capsys):
    import app.main as main_module
    import eval.spots_pklot as spots
    monkeypatch.setattr(main_module, "build_spot_analyzer",
                        lambda settings: SimpleNamespace(execute=lambda d, s: SimpleNamespace(elapsed_ms=1, spots=[])))
    monkeypatch.setattr(spots, "sample", lambda root, n, part, seed: [tmp_path / "L" / "Sunny" / "d" / "x.jpg"] * 20)
    folder = tmp_path / "L" / "Sunny" / "d"
    make_image(folder / "x.jpg", 3)
    (folder / "x.xml").write_text(SPACE_XML, encoding="utf-8")
    assert spots.main(["--root", str(tmp_path), "--out", str(tmp_path / "o.json")]) == 0
    assert "20/20 ảnh" in capsys.readouterr().out


@pytest.mark.parametrize("module", ["eval.benchmark", "eval.body_type", "eval.run_eval", "eval.spots_pklot"])
def test_eval_scripts_have_a_docstring_usage(module):
    import importlib
    assert "python -m eval." in importlib.import_module(module).__doc__
