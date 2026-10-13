"""Công cụ dataset (dataset/): chạy trên ảnh tổng hợp nhỏ trong thư mục tạm – không cần model, không cần mạng."""
import json
from collections import Counter

import cv2
import numpy as np

from dataset.common import Dataset, label_file_for, read_yolo, write_yolo
from dataset.crop import crop
from dataset.dedupe import dedupe
from dataset.import_yolo import import_yolo, read_class_names
from dataset.labelstudio import build_tasks, import_export
from dataset.plate_label import UNREADABLE, canonical_plate, snap_to_known
from dataset.register import guess_from_filename, read_hints, register
from dataset.split import split
from dataset.validate import validate


def make_image(path, seed, size=(240, 320)):
    rng = np.random.default_rng(seed)
    image = (rng.random((*size, 3)) * 255).astype(np.uint8)
    path.parent.mkdir(parents=True, exist_ok=True)
    cv2.imwrite(str(path), image)
    return image


def test_canonical_plate_formats_valid_labels():
    assert canonical_plate("51f 888 38") == "51F-888.38"
    assert canonical_plate("30V5759") == "30V-5759"
    assert canonical_plate("51LD-123.45") == "51LD-123.45"
    assert canonical_plate("80B-123.45") == "80B-123.45"        # xe cơ quan Trung ương (Cục CSGT cấp)
    assert canonical_plate(UNREADABLE) == UNREADABLE


def test_canonical_plate_tells_four_digit_motorbike_plates_from_cars():
    assert canonical_plate("90H50741") == "90H-507.41"                    # không có gợi ý → ô tô
    assert canonical_plate("90H50741", motorbike=True) == "90H5-0741"
    assert canonical_plate("90H5-0741") == "90H5-0741"                    # nhãn đã lưu trong plates.csv đọc lại y nguyên
    assert canonical_plate("29G157016", motorbike=True) == "29G1-570.16"


def test_canonical_plate_rejects_typos():
    assert canonical_plate("00A-123.45") is None                # mã tỉnh không tồn tại
    assert canonical_plate("29I-0613") is None                  # chữ I không dùng trên biển VN
    assert canonical_plate("51F-88") is None
    assert canonical_plate("") is None


def test_snapshot_filename_is_snapped_to_real_plate():
    known = ["27F-222.27", "30F-557.75", "30E-485.88"]
    assert guess_from_filename("27E_22227_in_20260529_195947.jpg") == "27E22227"
    assert snap_to_known("27E22227", known) == "27F-222.27"     # hệ thống cũ đọc nhầm F → E
    assert snap_to_known("99A12345", known) is None


def test_label_path_mirrors_image_path():
    assert label_file_for("images/src/src_00001.jpg") == "labels/src/src_00001.txt"


def test_register_copies_renames_and_skips_duplicates(tmp_path):
    src = tmp_path / "src"
    make_image(src / "27F_22227_in_1.jpg", 1)
    make_image(src / "30F_55775_in_2.jpg", 2)
    (src / "copy.jpg").write_bytes((src / "27F_22227_in_1.jpg").read_bytes())
    ds = Dataset(tmp_path / "ds")
    stats = register(src, "legacy", "screen", "internal", ds, plate_from_filename=True,
                     known_plates=["27F-222.27", "30F-557.75"])
    rows = ds.load_images()
    assert stats["added"] == 2 and stats["duplicate"] == 1
    assert [r["image_id"] for r in rows] == ["legacy_00001", "legacy_00002"]
    assert {r["plate_hint"] for r in rows} == {"27F-222.27", "30F-557.75"}
    assert all((ds.root / r["file"]).is_file() for r in rows)


def test_register_takes_plates_from_hints_csv(tmp_path):
    src = tmp_path / "src"
    make_image(src / "xe1.jpg", 4)
    hints = tmp_path / "hints.csv"
    hints.write_text("file,plate\nxe1.jpg,51g 999 99\n", encoding="utf-8")
    ds = Dataset(tmp_path / "ds")
    register(src, "phone", "phone", "own", ds, hints=read_hints(hints))
    assert ds.load_images()[0]["plate_hint"] == "51G-999.99"


def test_import_yolo_keeps_only_plate_class(tmp_path):
    src = tmp_path / "rf"
    src.mkdir()
    (src / "data.yaml").write_text("train: train/images\nnc: 2\nnames:\n- car\n- license-plate\n", encoding="utf-8")
    make_image(src / "train" / "images" / "a.jpg", 3)
    write_yolo(src / "train" / "labels" / "a.txt", [(0, .5, .5, .8, .8), (1, .5, .7, .2, .08)])
    assert read_class_names(src) == ["car", "license-plate"]
    ds = Dataset(tmp_path / "ds")
    stats = import_yolo(src, "rf_test", "CC BY 4.0", ds)
    assert stats["added"] == 1 and stats["boxes"] == 1 and stats["dropped_boxes"] == 1
    row = ds.load_images()[0]
    assert read_yolo(ds.label_path(row)) == [(0, .5, .7, .2, .08)]
    assert ds.load_plates()[0]["verified"] == "0"


def _dataset_with_labels(tmp_path):
    src = tmp_path / "src"
    for i in range(4):
        make_image(src / f"img{i}.jpg", 10 + i)
    ds = Dataset(tmp_path / "ds")
    register(src, "cam", "camera", "own", ds)
    plates = []
    texts = ["51F-888.38", "51F-888.38", "30E-485.88", "29A-061.31"]
    for row, text in zip(ds.load_images(), texts):
        write_yolo(ds.label_path(row), [(0, .5, .5, .3, .1)])
        plates.append({"image_id": row["image_id"], "box_index": 0, "plate_text": text, "layout": "1line",
                       "color": "white", "readable": "1", "verified": "1"})
    ds.save_plates(plates)
    return ds


def test_validate_flags_count_mismatch_and_bad_text(tmp_path):
    ds = _dataset_with_labels(tmp_path)
    assert validate(ds) == ([], [])
    plates = ds.load_plates()
    plates[0]["plate_text"] = "51I-888.38"
    ds.save_plates(plates + [{**plates[1], "box_index": 1}])
    errors, _ = validate(ds)
    assert any("không đúng mẫu biển" in e for e in errors)
    assert any("1 khung nhưng plates.csv có 2" in e for e in errors)


def test_labelstudio_round_trip(tmp_path):
    ds = _dataset_with_labels(tmp_path)
    tasks = build_tasks(ds, only_unverified=False)
    assert len(tasks) == 4 and all(t["predictions"] for t in tasks)
    export = []
    for t in tasks:
        result = [dict(r) for r in t["predictions"][0]["result"]]
        for r in result:
            if r["from_name"] == "plate_text":
                r["value"] = {**r["value"], "text": ["30e 48588"]}        # người sửa chữ, gõ chưa đúng định dạng
        export.append({"data": t["data"], "annotations": [{"result": result, "was_cancelled": False}]})
    export[0]["annotations"][0]["result"] = [r for r in export[0]["annotations"][0]["result"]
                                             if r["from_name"] != "plate_text"] + [
        {**export[0]["annotations"][0]["result"][0], "from_name": "plate_text", "type": "textarea",
         "value": {"text": ["không rõ"]}}]
    path = tmp_path / "export.json"
    path.write_text(json.dumps(export, ensure_ascii=False), encoding="utf-8")
    stats = import_export(path, ds)
    assert stats["images"] == 4 and stats["boxes"] == 4 and len(stats["bad_text"]) == 1
    plates = {p["image_id"]: p for p in ds.load_plates()}
    assert plates["cam_00002"]["plate_text"] == "30E-485.88" and plates["cam_00002"]["verified"] == "1"
    assert plates["cam_00001"]["verified"] == "0"


def test_dedupe_clusters_near_identical_frames(tmp_path):
    src = tmp_path / "src"
    base = make_image(src / "a.jpg", 7)
    cv2.imwrite(str(src / "b.jpg"), cv2.GaussianBlur(base, (3, 3), 0))
    make_image(src / "c.jpg", 99)
    ds = Dataset(tmp_path / "ds")
    register(src, "cam", "camera", "own", ds)
    found = dedupe(ds, threshold=10, apply=True)
    assert found == [["cam_00001", "cam_00002"]]
    assert {r["image_id"]: r["dup_of"] for r in ds.load_images()}["cam_00002"] == "cam_00001"


def test_split_keeps_same_vehicle_together_and_forces_test_sources(tmp_path):
    ds = _dataset_with_labels(tmp_path)
    extra = tmp_path / "extra"
    make_image(extra / "x.jpg", 50)
    register(extra, "phone", "phone", "own", ds)
    rows = ds.load_images()
    phone = next(r for r in rows if r["source"] == "phone")
    write_yolo(ds.label_path(phone), [(0, .5, .5, .3, .1)])
    ds.save_plates(ds.load_plates() + [{"image_id": phone["image_id"], "box_index": 0, "plate_text": "51F-888.38",
                                         "layout": "1line", "verified": "1"}])
    out = split(ds, val=0.25, seed=1, test_sources={"phone"})
    by_id = {r["image_id"]: r["split"] for r in ds.load_images()}
    # cam_00001, cam_00002 cùng biển 51F-888.38 với ảnh nguồn phone → cả 3 vào test.
    assert by_id["cam_00001"] == by_id["cam_00002"] == by_id[phone["image_id"]] == "test"
    assert sum(len(v) for v in out.values()) == 5
    assert (ds.root / "splits" / "data.yaml").is_file()


def test_split_shares_every_source_between_train_and_val(tmp_path):
    ds = Dataset(tmp_path / "ds")
    images, plates = [], []
    # Nguồn "gate": 1 xe chiếm 30 frame + 30 xe mỗi xe 1 frame; nguồn "web": 60 xe mỗi xe 1 ảnh.
    specs = ([("gate", "51F-888.38")] * 30 + [("gate", f"51F-{100 + i}.{10 + i}") for i in range(30)]
             + [("web", f"30A-{100 + i}.{10 + i}") for i in range(60)])
    for n, (source, text) in enumerate(specs):
        iid = f"{source}_{n:05d}"
        images.append({"image_id": iid, "file": f"images/{source}/{iid}.jpg", "source": source})
        plates.append({"image_id": iid, "box_index": 0, "plate_text": text, "verified": "1"})
    ds.save_images(images)
    ds.save_plates(plates)
    split(ds, val=0.2, test=0.0, seed=3)
    val = Counter(r["source"] for r in ds.load_images() if r["split"] == "val")
    assert val["gate"] >= 6 and val["web"] >= 6      # không để xe 30 frame kéo cả nguồn "gate" vào train
    assert len({r["split"] for r in ds.load_images() if r["source"] == "gate" and r["image_id"] < "gate_00030"}) == 1


def test_split_keep_existing_only_divides_new_vehicles(tmp_path):
    ds = Dataset(tmp_path / "ds")

    def add(source: str, texts: list[str]) -> None:
        images, plates = ds.load_images() if ds.images_csv.is_file() else [],             ds.load_plates() if ds.plates_csv.is_file() else []
        for n, text in enumerate(texts):
            iid = f"{source}_{n:05d}"
            images.append({"image_id": iid, "file": f"images/{source}/{iid}.jpg", "source": source})
            plates.append({"image_id": iid, "box_index": 0, "plate_text": text, "verified": "1"})
        ds.save_images(images)
        ds.save_plates(plates)

    add("car", [f"30A-{100 + i}.{10 + i}" for i in range(40)])
    split(ds, val=0.25, test=0.25, seed=3)
    before = {r["image_id"]: r["split"] for r in ds.load_images()}
    test_car = next(i for i, s in before.items() if s == "test")
    test_plate = next(p["plate_text"] for p in ds.load_plates() if p["image_id"] == test_car)
    add("moto", [f"29G1-{100 + i}.{10 + i}" for i in range(40)] + [test_plate])   # ảnh cuối: xe đã nằm trong test
    add("mototest", ["59X1-123.45"])
    split(ds, val=0.25, seed=99, test_sources={"mototest"}, keep_existing=True)
    after = {r["image_id"]: r["split"] for r in ds.load_images()}
    assert {i: after[i] for i in before} == before
    assert after["moto_00040"] == "test" and after["mototest_00000"] == "test"
    new = Counter(after[f"moto_{n:05d}"] for n in range(40))
    assert new["train"] == 30 and new["val"] == 10 and new["test"] == 0


def test_fill_text_suggests_plates_for_boxes_without_text(tmp_path, monkeypatch):
    import dataset.prelabel as prelabel
    from app.domain.plate import TextSegment

    class FakeReader:
        def read(self, plate_image):
            return [TextSegment("51F-888.38", 0.95)]

    ds = _dataset_with_labels(tmp_path)
    plates = ds.load_plates()
    plates[0].update(plate_text="", verified="0", layout="")
    ds.save_plates(plates)
    monkeypatch.setattr(prelabel, "_ocr_reader", lambda device: FakeReader())
    assert prelabel.fill_text(ds, "cpu") == {"boxes": 1, "filled": 1}
    first = ds.load_plates()[0]
    assert first["plate_text"] == "51F-888.38" and first["verified"] == "0" and first["layout"] == "1line"


def test_vnlp_names_are_parsed_and_motorbikes_imported_only_on_request(tmp_path):
    import zipfile

    from dataset.import_vnlp import import_vnlp, parse_name

    assert parse_name("1_4026_1_36C26590_147_320_497_364.jpg") == ("36C-265.90", (147, 320, 497, 364))
    assert parse_name("1_1_0_00A12345_1_1_9_9.jpg") is None          # mã tỉnh không hợp lệ
    archive = tmp_path / "vnlp.zip"
    with zipfile.ZipFile(archive, "w") as z:
        for i, (folder, name) in enumerate([("one_row", "1_1_1_36C26590_10_100_200_140"),
                                            ("one_row", "1_2_1_36C26590_12_101_201_141"),   # cùng biển → bỏ
                                            ("two_rows", "1_3_0_36C14856_50_80_150_150"),
                                            ("two_rows_label_xe_may", "1_4_0_29M139412_5_5_60_60")]):
            ok, buf = cv2.imencode(".jpg", make_image(tmp_path / f"v{i}.jpg", 60 + i))
            z.writestr(f"detection/{folder}/{name}.jpg", buf.tobytes())
    ds = Dataset(tmp_path / "ds")
    stats = import_vnlp(archive, ds, {"one_row": 5, "two_rows": 5})
    assert stats["one_row"] == 1 and stats["two_rows"] == 1 and stats["same_plate"] == 1
    assert sorted(p["layout"] for p in ds.load_plates()) == ["1line", "2line"]
    assert validate(ds)[0] == []
    # Đợt nhập thêm làm test set: source riêng, không lấy lại biển đã có trong dataset.
    again = import_vnlp(archive, ds, {"one_row": 5, "two_rows": 5}, source="vnlp_test")
    assert again["added"] == 0 and {r["source"] for r in ds.load_images()} == {"vnlp"}
    moto = import_vnlp(archive, ds, {"two_rows_label_xe_may": 5}, source="vnlp_moto")
    assert moto["added"] == 1
    plate = next(p for p in ds.load_plates() if p["image_id"].startswith("vnlp_moto"))
    assert plate["plate_text"] == "29M1-394.12" and plate["layout"] == "2line" and "motorbike" in plate["notes"]
    assert parse_name("4_690_0_34F12310_408_57_550_195.jpg", motorbike=True)[0] == "34F1-2310"


def test_detector_matching_counts_hits_misses_and_extras():
    from dataset.eval_detector import iou, match

    assert iou((0, 0, 10, 10), (0, 0, 10, 10)) == 1.0
    assert iou((0, 0, 10, 10), (20, 20, 30, 30)) == 0.0
    truth = [(0, 0, 10, 10), (50, 50, 60, 60)]
    preds = [(1, 1, 10, 10), (100, 100, 110, 110)]
    tp, fn, fp, ious = match(truth, preds)
    assert (tp, fn, fp) == (1, 1, 1) and ious[0] > 0.8


def test_export_packs_splits_and_ocr_into_one_zip(tmp_path):
    import zipfile

    from dataset.export import export

    ds = _dataset_with_labels(tmp_path)
    split(ds, val=0.25, test=0.25, seed=3)
    crop(ds)
    stats = export(ds, tmp_path / "out.zip")
    names = zipfile.ZipFile(tmp_path / "out.zip").namelist()
    assert stats["images"] == 4 and stats["ocr"] == 4
    assert "vn-plates/data.yaml" in names and "vn-plates/ocr/labels.csv" in names
    assert sum(n.startswith("vn-plates/labels/") for n in names) == 4


def test_crop_writes_ocr_samples_for_verified_plates(tmp_path):
    ds = _dataset_with_labels(tmp_path)
    plates = ds.load_plates()
    plates[3]["plate_text"] = UNREADABLE
    plates[2]["readable"] = "0"          # bị che một phần: có chữ nhưng ảnh cắt không đủ ký tự
    ds.save_plates(plates)
    stats = crop(ds)
    assert stats == {"crops": 2, "skipped": 2}
    lines = (ds.root / "ocr" / "labels.csv").read_text(encoding="utf-8").splitlines()
    assert lines[1].split(",")[1] == "51F88838"
