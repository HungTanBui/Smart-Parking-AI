"""Công cụ dataset/ chạy qua dòng lệnh (main) và các nhánh lỗi: dataset tạm nhỏ, không model, không mạng.

Model (YOLO / EasyOCR) được thay bằng bản giả qua monkeypatch / sys.modules.
"""
import json
import sys
import types
import zipfile

import cv2
import numpy as np
import pytest

from app.application.ports import Detection
from app.domain.plate import TextSegment
from dataset.common import Dataset, read_yolo, write_yolo
from dataset.plate_label import UNREADABLE
from tests.test_dataset_tools import _dataset_with_labels, make_image


class FakePlateDetector:
    """Trả 1 khung cố định ở giữa ảnh (ảnh test 320x240)."""

    def __init__(self, *args, **kwargs):
        self.args = args

    def detect(self, image):
        h, w = image.shape[:2]
        return [Detection((w * .35, h * .45, w * .65, h * .55), 0.9), Detection((0, 0, 4, 4), 0.1)]


class FakeOcr:
    def read(self, plate_image):
        return [TextSegment("51F-888.38", 0.95)]


@pytest.fixture
def fake_yolo_module(monkeypatch):
    monkeypatch.setitem(sys.modules, "app.infrastructure.detection.yolo",
                        types.SimpleNamespace(YoloPlateDetector=FakePlateDetector))


def _night_two_line(ds):
    """Đánh dấu 1 ảnh đêm + 1 biển 2 dòng để báo cáo/thống kê có đủ nhóm."""
    images = ds.load_images()
    images[0]["lighting"] = "night"
    ds.save_images(images)
    plates = ds.load_plates()
    plates[1]["layout"] = "2line"
    ds.save_plates(plates)


# ───────────────────────── stats ─────────────────────────

def test_stats_report_and_cli(tmp_path, capsys):
    from dataset.split import split
    from dataset.stats import build_report, main
    ds = _dataset_with_labels(tmp_path)
    _night_two_line(ds)
    split(ds, val=0.25, test=0.25, seed=3)
    report = build_report(ds)
    assert "# Thống kê dataset biển số" in report and "Test set so với SRS 6.2.2" in report
    assert "| 40–80 px |" in report or "| 20–40 px |" in report or "| < 20 px |" in report
    assert main(["--root", str(ds.root)]) == 0
    assert (ds.reports / "stats.md").read_text(encoding="utf-8") == report
    assert "Số xe khác nhau" in capsys.readouterr().out


# ───────────────────────── eval_detector ─────────────────────────

def test_eval_detector_evaluate_report_and_cli(tmp_path, fake_yolo_module, capsys):
    from dataset.eval_detector import evaluate, main, report
    ds = _dataset_with_labels(tmp_path)
    plates = ds.load_plates()
    plates[3]["notes"] = "det=0.88"                 # khung do model gán, chưa duyệt → không dùng để chấm
    plates[3]["verified"] = "0"
    ds.save_plates(plates)
    groups = evaluate(ds, FakePlateDetector(), conf=0.25, sample=2, split=None)
    assert groups["Tất cả"]["images"] == 2 and groups["Tất cả"]["tp"] == 2
    text = report(groups, tmp_path / "best.pt", 0.25)
    assert text.splitlines()[0].startswith("# Đánh giá model phát hiện biển: `best.pt`")
    assert "| Tất cả | 2 | 2 | 100.0% |" in text
    # Ảnh hỏng → bỏ qua
    ds.image_path(ds.load_images()[0]).write_bytes(b"")
    assert evaluate(ds, FakePlateDetector(), 0.25, None, None)["Tất cả"]["images"] == 2
    assert main(["--root", str(ds.root), "--model", str(tmp_path / "best.pt"), "--split", "train"]) == 0
    assert (ds.reports / "detector_best.md").is_file()
    assert "Đánh giá model" in capsys.readouterr().out


# ───────────────────────── crop / dedupe / export ─────────────────────────

def test_crop_cli_skips_broken_images_and_empty_boxes(tmp_path, capsys):
    from dataset.crop import crop, main
    ds = _dataset_with_labels(tmp_path)
    (ds.root / "ocr").mkdir()                                  # thư mục cũ bị xoá và tạo lại
    rows = ds.load_images()
    ds.image_path(rows[0]).write_bytes(b"")                    # ảnh hỏng
    write_yolo(ds.label_path(rows[1]), [(0, 1.5, 1.5, .1, .1)])  # khung nằm ngoài ảnh → mảnh cắt rỗng
    plates = ds.load_plates()
    plates[2]["verified"] = "0"
    ds.save_plates(plates)
    assert crop(ds) == {"crops": 1, "skipped": 2}
    assert crop(ds, include_unverified=True)["crops"] == 2
    assert main(["--root", str(ds.root)]) == 0
    assert "ảnh biển số" in capsys.readouterr().out


def test_dedupe_cli_writes_dup_of_only_with_apply(tmp_path, capsys):
    from dataset.dedupe import main
    src = tmp_path / "src"
    base = make_image(src / "a.jpg", 1)
    noisy = base.copy()
    noisy[0, 0] = (noisy[0, 0] + 3) % 255                      # gần như trùng
    cv2.imwrite(str(src / "b.jpg"), noisy)
    make_image(src / "c.jpg", 99)
    from dataset.register import register
    ds = Dataset(tmp_path / "ds")
    register(src, "cam", "camera", "own", ds)
    assert main(["--root", str(ds.root)]) == 0
    assert "thêm --apply" in capsys.readouterr().out
    assert all(not r.get("dup_of") for r in ds.load_images())
    assert main(["--root", str(ds.root), "--apply"]) == 0
    assert "đã ghi dup_of" in capsys.readouterr().out
    assert sum(bool(r.get("dup_of")) for r in ds.load_images()) == 1


def test_export_requires_splits_and_can_exclude_sources(tmp_path, capsys):
    from dataset.crop import crop
    from dataset.export import export, main
    from dataset.split import split
    ds = _dataset_with_labels(tmp_path)
    with pytest.raises(ValueError, match="chia tập"):
        export(ds, tmp_path / "x.zip")
    split(ds, val=0.25, test=0.25, seed=3)
    crop(ds)
    with pytest.raises(ValueError):
        export(ds, tmp_path / "none.zip", exclude_sources={"cam"})
    assert main(["--root", str(ds.root), "--out", str(tmp_path / "out" / "v.zip"), "--no-ocr"]) == 0
    names = zipfile.ZipFile(tmp_path / "out" / "v.zip").namelist()
    assert not any("/ocr/" in n for n in names) and "vn-plates/README.txt" in names
    assert "ảnh OCR" in capsys.readouterr().out


# ───────────────────────── import_vnlp / import_yolo ─────────────────────────

def _vnlp_zip(tmp_path):
    archive = tmp_path / "vnlp.zip"
    with zipfile.ZipFile(archive, "w") as z:
        for i, (folder, name) in enumerate([("one_row", "1_1_1_36C26590_10_100_200_140"),
                                            ("one_row", "bad_name"),
                                            ("one_row", "1_2_1_51F88838_10_100_5_140"),        # x2 < x1 → bỏ
                                            ("two_rows", "1_3_0_36C14856_50_80_150_150"),
                                            ("two_rows", "1_4_0_30E48588_50_80_150_150")]):
            ok, buf = cv2.imencode(".jpg", make_image(tmp_path / f"v{i}.jpg", 70 + i))
            z.writestr(f"detection/{folder}/{name}.jpg", buf.tobytes())
        z.writestr("detection/two_rows/1_5_0_29A06131_1_1_9_9.jpg", b"not-a-jpeg")       # ảnh hỏng → bỏ
    return archive


def test_import_vnlp_cli_and_limits(tmp_path, capsys):
    from dataset.import_vnlp import import_vnlp, main
    archive = _vnlp_zip(tmp_path)
    ds = Dataset(tmp_path / "ds")
    stats = import_vnlp(archive, ds, {"one_row": 5, "two_rows": 1})
    assert stats["one_row"] == 1 and stats["two_rows"] == 1 and stats["bad_name"] >= 2
    assert main(["--zip", str(archive), "--root", str(tmp_path / "ds2"), "--one-row", "5", "--two-row", "5"]) == 0
    assert "Thêm" in capsys.readouterr().out


def test_read_class_names_supports_common_yaml_styles(tmp_path):
    from dataset.import_yolo import read_class_names
    assert read_class_names(tmp_path) == []
    (tmp_path / "data.yaml").write_text("names: ['plate', 'car']\n", encoding="utf-8")
    assert read_class_names(tmp_path) == ["plate", "car"]
    (tmp_path / "data.yaml").write_text("nc: 2\nnames:\n  0: 'car'\n  1: plate\ntrain: x\n", encoding="utf-8")
    assert read_class_names(tmp_path) == ["car", "plate"]
    (tmp_path / "data.yaml").write_text("nc: 1\n", encoding="utf-8")
    assert read_class_names(tmp_path) == []


def test_import_yolo_errors_duplicates_and_cli(tmp_path, capsys):
    from dataset.import_yolo import import_yolo, main
    src = tmp_path / "rf"
    (src).mkdir()
    (src / "data.yaml").write_text("names: ['car', 'truck']\n", encoding="utf-8")
    with pytest.raises(ValueError, match="plate-classes"):
        import_yolo(src, "rf", "CC BY 4.0", Dataset(tmp_path / "ds"))
    make_image(src / "train" / "images" / "a.jpeg", 1)
    write_yolo(src / "train" / "labels" / "a.txt", [(1, .5, .5, .2, .1)])
    make_image(src / "train" / "images" / "nolabel.jpg", 2)              # không có file nhãn
    (src / "train" / "images" / "broken.jpg").write_bytes(b"x")
    write_yolo(src / "train" / "labels" / "broken.txt", [(1, .5, .5, .2, .1)])
    ds = Dataset(tmp_path / "ds")
    stats = import_yolo(src, "rf", "CC BY 4.0", ds, plate_classes={1}, include=r"^(a|nolabel|broken)\.")
    assert stats["added"] == 1 and stats["no_label"] == 1 and stats["classes"] == {1: "truck"}
    assert ds.load_images()[0]["file"].endswith(".jpg")
    again = import_yolo(src, "rf", "CC BY 4.0", ds, plate_classes={1})
    assert again["duplicate"] == 1 and again["added"] == 0
    assert main(["--src", str(src), "--source", "rf2", "--license", "CC BY 4.0", "--plate-classes", "1",
                 "--root", str(tmp_path / "ds3")]) == 0
    assert "Lớp biển số" in capsys.readouterr().out


# ───────────────────────── labelstudio ─────────────────────────

def test_labelstudio_tasks_filters_and_cli(tmp_path, capsys):
    from dataset.labelstudio import build_tasks, main
    ds = _dataset_with_labels(tmp_path)
    assert build_tasks(ds) == []                                       # mọi biển đã duyệt
    assert build_tasks(ds, source="khac", only_unverified=False) == []
    images = ds.load_images()
    images[0]["lighting"] = "night"
    ds.save_images(images)
    tasks = build_tasks(ds, only_unverified=False)
    first = tasks[0]["predictions"][0]["result"]
    assert any(r["from_name"] == "lighting" for r in first) and any(r["from_name"] == "layout" for r in first)
    assert main(["config"]) == 0 and "<View>" in capsys.readouterr().out
    out = tmp_path / "t.json"
    assert main(["tasks", "--root", str(ds.root), "--all", "--out", str(out)]) == 0
    assert len(json.loads(out.read_text(encoding="utf-8"))) == 4
    assert main(["tasks", "--root", str(ds.root)]) == 0                # mặc định → labelstudio/tasks.json
    assert (ds.root / "labelstudio" / "tasks.json").is_file()


def test_labelstudio_import_handles_urls_bad_text_and_cancelled(tmp_path, capsys):
    from dataset.labelstudio import _image_id_of, main
    ds = _dataset_with_labels(tmp_path)
    rows = ds.load_images()
    assert _image_id_of({"data": {"image": f"/data/local-files/?d=images/cam/{rows[1]['image_id']}.jpg"}}) == rows[1]["image_id"]
    box = {"x": 40, "y": 45, "width": 20, "height": 10, "rotation": 0}
    export = [
        {"data": {"image_id": rows[0]["image_id"]}, "annotations": [{"result": [
            {"id": "r1", "from_name": "plate", "type": "rectanglelabels", "value": {**box, "rectanglelabels": ["license_plate"]}},
            {"id": "r1", "from_name": "plate_text", "type": "textarea", "value": {"text": ["51I 888 38"]}},   # chữ I sai
            {"id": "r1", "from_name": "layout", "type": "choices", "value": {"choices": ["1line"]}},
            {"id": "light", "from_name": "lighting", "type": "choices", "value": {"choices": ["night"]}}]}]},
        {"data": {"image_id": rows[1]["image_id"]}, "annotations": [{"was_cancelled": True, "result": []}]},
        {"data": {"image_id": "khong_co"}, "annotations": [{"result": []}]},
    ]
    f = tmp_path / "export.json"
    f.write_text(json.dumps(export, ensure_ascii=False), encoding="utf-8")
    assert main(["import", str(f), "--root", str(ds.root)]) == 1            # có chữ sai mẫu → mã thoát 1
    out = capsys.readouterr().out
    assert "bỏ qua 2 task" in out and "chữ không đúng mẫu biển VN" in out
    assert ds.load_images()[0]["lighting"] == "night"
    plate = [p for p in ds.load_plates() if p["image_id"] == rows[0]["image_id"]][0]
    assert plate["verified"] == "0" and plate["layout"] == "1line"
    export[0]["annotations"][0]["result"][1]["value"]["text"] = ["51F 888 38"]
    f.write_text(json.dumps(export[:1], ensure_ascii=False), encoding="utf-8")
    assert main(["import", str(f), "--root", str(ds.root)]) == 0


# ───────────────────────── register / split / validate ─────────────────────────

def test_register_rejects_bad_arguments_and_unreadable_files(tmp_path, capsys):
    from dataset.register import main, register
    src = tmp_path / "src"
    make_image(src / "51F_88838_in.jpg", 1)
    (src / "broken.jpg").write_bytes(b"not-an-image")
    ds = Dataset(tmp_path / "ds")
    with pytest.raises(ValueError, match="source"):
        register(src, "Bad Source", "camera", "own", ds)
    with pytest.raises(ValueError, match="capture"):
        register(src, "ok", "drone", "own", ds)
    stats = register(src, "ok", "camera", "own", ds, plate_from_filename=True)
    assert stats["added"] == 1 and stats["unreadable"] == 1 and ds.load_images()[0]["plate_hint"] == "51F-888.38"
    hints = tmp_path / "hints.csv"
    hints.write_text("file,expected_plate\nx.jpg,30E48588\n", encoding="utf-8")
    make_image(tmp_path / "src2" / "x.jpg", 5)
    assert main(["--src", str(tmp_path / "src2"), "--source", "ok", "--root", str(ds.root), "--hints", str(hints),
                 "--known-plates", "30E-485.88"]) == 0
    assert "biển số gợi ý" in capsys.readouterr().out
    assert [r["image_id"] for r in ds.load_images()] == ["ok_00001", "ok_00002"]


def test_split_groups_by_hint_and_duplicates_and_cli(tmp_path, capsys):
    from dataset.split import assign_groups, main
    from dataset.common import plates_by_image
    ds = _dataset_with_labels(tmp_path)
    images = ds.load_images()
    images[2]["plate_hint"] = "51F-888.38"                  # cùng xe với ảnh 0/1 theo gợi ý
    images[3]["dup_of"] = images[2]["image_id"]             # ảnh gần trùng → cùng nhóm
    ds.save_images(images)
    groups = assign_groups(images, plates_by_image(ds.load_plates()))
    assert len(set(groups.values())) == 1
    assert main(["--root", str(ds.root), "--val", "0.2", "--test", "0.2"]) == 0
    out = capsys.readouterr().out
    assert "test:" in out and "SRS 6.2.2 cần" in out           # test set quá nhỏ → cảnh báo


def test_validate_reports_every_kind_of_problem(tmp_path, capsys):
    from dataset.validate import main, validate
    ds = _dataset_with_labels(tmp_path)
    images = ds.load_images()
    images[0].update(capture="drone", lighting="dusk", split="dev", plate_hint="XYZ")
    images[1]["width"] = "999"                                  # khác kích thước ảnh thật
    images.append({**images[2], "image_id": "cam_00099", "file": "images/cam/missing.jpg"})
    ds.save_images(images)
    ds.image_path(images[3]).write_bytes(b"")                   # ảnh hỏng
    write_yolo(ds.label_path(images[2]), [(1, .5, .5, .3, .1), (0, 1.5, .5, .3, .1), (0, .02, .5, .3, .1), (0, .5, .5, .3, .01)])
    with ds.label_path(images[2]).open("a", encoding="utf-8") as f:
        f.write("0 abc\n")
    plates = ds.load_plates()
    plates[0].update(layout="3line", color="pink", verified="0", plate_text="51f88838")
    plates[1]["plate_text"] = ""
    plates.append({"image_id": "orphan", "box_index": 0, "plate_text": "", "layout": "", "color": "",
                   "readable": "", "verified": "0", "notes": ""})
    ds.save_plates(plates)
    errors, warns = validate(ds)
    text = "\n".join(errors + warns)
    for needle in ("không thuộc", "split='dev'", "khác ảnh thật", "thiếu file ảnh", "file ảnh hỏng", "orphan",
                   "lớp 1", "toạ độ ngoài 0..1", "tràn ra ngoài ảnh", "quá nhỏ", "sai định dạng", "layout='3line'",
                   "color='pink'", "nên ghi đúng định dạng", "chưa có chữ", "verified=0", "plate_hint 'XYZ'"):
        assert needle in text, needle
    no_label = ds.load_images()
    ds.label_path(no_label[1]).unlink()
    assert any("chưa có nhãn" in w for w in validate(ds, check_pixels=False)[1])
    assert main(["--root", str(ds.root), "--fast"]) == 1
    assert "lỗi" in capsys.readouterr().out and (ds.reports / "validation.txt").is_file()


def test_validate_cli_returns_zero_for_a_clean_dataset(tmp_path):
    from dataset.validate import main
    ds = _dataset_with_labels(tmp_path)
    assert main(["--root", str(ds.root)]) == 0


# ───────────────────────── prelabel ─────────────────────────

def test_prelabel_boxes_and_text_from_hint_or_ocr(tmp_path, monkeypatch, fake_yolo_module):
    import dataset.prelabel as prelabel
    ds = _dataset_with_labels(tmp_path)
    rows = ds.load_images()
    for row in rows:
        ds.label_path(row).unlink()
    rows[0]["plate_hint"] = "30E-485.88"
    ds.save_images(rows)
    ds.image_path(rows[3]).write_bytes(b"")                     # ảnh hỏng → bỏ qua
    monkeypatch.setattr(prelabel, "_ocr_reader", lambda device: FakeOcr())
    stats = prelabel.prelabel(ds, tmp_path / "plate.pt", "cpu", conf=0.5, use_ocr=True)
    assert stats == {"images": 3, "boxes": 3, "no_plate": 0, "text_from_hint": 1, "text_from_ocr": 2}
    plates = ds.load_plates()
    hinted = [p for p in plates if p["image_id"] == rows[0]["image_id"]][0]
    assert hinted["plate_text"] == "30E-485.88" and "text=hint" in hinted["notes"] and hinted["verified"] == "0"
    # Đã có nhãn → không làm lại, trừ khi overwrite; lọc theo source
    assert prelabel.prelabel(ds, tmp_path / "plate.pt", "cpu", 0.5, False)["images"] == 0
    assert prelabel.prelabel(ds, tmp_path / "plate.pt", "cpu", 0.5, False, source="khac", overwrite=True)["images"] == 0
    assert read_yolo(ds.label_path(rows[1]))[0][0] == 0


def test_prelabel_suggest_returns_nothing_when_text_is_unreadable():
    import dataset.prelabel as prelabel

    class Garbage:
        def read(self, image):
            return [TextSegment("??", 0.2)]

    assert prelabel._suggest(Garbage(), np.zeros((40, 120, 3), np.uint8), (0, 0, 120, 40)) == ("", "")


def test_prelabel_fill_text_skips_other_sources_missing_boxes_and_broken_images(tmp_path, monkeypatch):
    import dataset.prelabel as prelabel
    ds = _dataset_with_labels(tmp_path)
    plates = ds.load_plates()
    for p in plates:
        p.update(plate_text="", verified="0")
    plates.append({**plates[0], "box_index": 5})               # box_index ngoài số khung trong file nhãn
    ds.save_plates(plates)
    ds.image_path(ds.load_images()[3]).write_bytes(b"")
    monkeypatch.setattr(prelabel, "_ocr_reader", lambda device: FakeOcr())
    assert prelabel.fill_text(ds, "cpu", source="khac") == {"boxes": 0, "filled": 0}
    assert prelabel.fill_text(ds, "cpu") == {"boxes": 3, "filled": 3}


def test_prelabel_cli_both_modes(tmp_path, monkeypatch, fake_yolo_module, capsys):
    import dataset.prelabel as prelabel
    monkeypatch.setattr(prelabel, "_ocr_reader", lambda device: FakeOcr())
    ds = _dataset_with_labels(tmp_path)
    assert prelabel.main(["--root", str(ds.root), "--fill-text"]) == 0
    assert "Đọc gợi ý" in capsys.readouterr().out
    assert prelabel.main(["--root", str(ds.root), "--overwrite", "--ocr", "--model", str(tmp_path / "m.pt")]) == 0
    assert "khung" in capsys.readouterr().out


def test_prelabel_ocr_reader_uses_easyocr(monkeypatch):
    import dataset.prelabel as prelabel
    made = {}
    monkeypatch.setitem(sys.modules, "app.infrastructure.ocr.easyocr_reader",
                        types.SimpleNamespace(EasyOcrReader=lambda use_gpu: made.setdefault("gpu", use_gpu)))
    prelabel._ocr_reader("cuda")
    assert made == {"gpu": True}


def test_unreadable_plates_are_never_cropped(tmp_path):
    from dataset.crop import crop
    ds = _dataset_with_labels(tmp_path)
    plates = ds.load_plates()
    for p in plates:
        p["plate_text"] = UNREADABLE
    ds.save_plates(plates)
    assert crop(ds)["crops"] == 0
