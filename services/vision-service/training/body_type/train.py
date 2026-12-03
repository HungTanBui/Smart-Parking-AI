"""Train model phân loại kiểu thân xe ô tô (Sedan / SUV / Hatchback / ...) – Module 4 "Vehicle Classification".

YOLO COCO chỉ biết car / truck / bus / motorcycle. Kiểu thân xe lấy từ tên lớp của Stanford Cars (196 mẫu xe, tên có sẵn
kiểu thân: "Acura TL Sedan 2012", "BMW X5 SUV 2007", "Ford F-150 Regular Cab 2012"...) → gộp thành BODY_TYPES.
Camera cổng chỉ thấy đầu / đuôi xe: nhìn từ đó coupe ≈ sedan, wagon ≈ hatchback (bản 7 kiểu nhầm sedan VN thành coupe)
→ gộp Coupe/Convertible vào Sedan, Wagon vào Hatchback.
Dataset Stanford Cars (Krause et al., 2013) chỉ dùng cho nghiên cứu / học tập – không đưa ảnh vào repo.

Ảnh Stanford Cars chủ yếu là xe Mỹ chụp chéo; xe VN qua camera cổng (đầu / đuôi, nhiều hatchback, MPV) khác hẳn → trộn
thêm ảnh xe VN đã gán nhãn (thư mục <Kiểu>/*.jpg, cắt từ tập train của dataset theo data/dataset/body_types.csv),
mỗi ảnh VN được lấy nhiều hơn VN_BOOST lần so với ảnh Stanford cùng kiểu.

Chạy trên Kaggle GPU (kernel script, input: jutrera/stanford-car-dataset-by-classes-folder + dataset ảnh VN private):
    python -m training.body_type.train --data /kaggle/input --out /kaggle/working/output
Kết quả: vehicle_body_type.onnx (MobileNetV3-Large, đầu vào 1x3x224x224 RGB chuẩn hoá ImageNet, đầu ra xác suất) +
độ chính xác theo từng kiểu trên tập test của Stanford Cars.
"""
from __future__ import annotations

import argparse
import json
import re
import time
from collections import Counter
from pathlib import Path

BODY_TYPES = ("Sedan", "SUV", "Hatchback", "Pickup", "Van")
VN_BOOST = 8
_RULES = [  # thứ tự quan trọng: "Cargo Van Minivan" → Van, "SUT Crew Cab" → Pickup
    (r"\b(Cab|SuperCab|SUT)\b", "Pickup"),
    (r"\b(Van|Minivan)\b", "Van"),
    (r"\bSUV\b", "SUV"),
    (r"\b(Hatchback|Wagon)\b", "Hatchback"),
    (r"\b(Sedan|Coupe|Convertible)\b", "Sedan"),
]


def body_type(model_name: str) -> str | None:
    """Tên mẫu xe Stanford Cars → kiểu thân xe, None nếu tên không ghi kiểu (vd "FIAT 500 Abarth 2012")."""
    for pattern, kind in _RULES:
        if re.search(pattern, model_name):
            return kind
    return None


def collect(root: Path, split: str) -> list[tuple[Path, int]]:
    folders = [p for p in root.rglob(split) if p.is_dir() and any(c.is_dir() for c in p.iterdir())]
    if not folders:
        raise SystemExit(f"không thấy thư mục {split}/ trong {root}")
    items = []
    for cls in sorted(c for c in folders[0].iterdir() if c.is_dir()):
        kind = body_type(cls.name)
        if kind is not None:
            items += [(f, BODY_TYPES.index(kind)) for f in cls.iterdir() if f.suffix.lower() in {".jpg", ".jpeg", ".png"}]
    return items


def collect_vn(root: Path) -> list[tuple[Path, int]]:
    """Ảnh xe VN: thư mục tên đúng bằng kiểu thân (…/Sedan/*.jpg, …/SUV/*.jpg). Kaggle giải nén dataset có thể bỏ
    thư mục ngoài cùng nên tìm theo tên thư mục kiểu thân; thư mục của Stanford Cars là tên mẫu xe nên không trùng."""
    import zipfile
    roots = [root]
    for archive in root.rglob("*.zip"):              # hoặc chưa giải nén
        zipfile.ZipFile(archive).extractall(Path("extracted") / archive.stem)
        roots.append(Path("extracted"))
    items = []
    for kind in BODY_TYPES:
        for folder in (d for r in roots for d in r.rglob(kind) if d.is_dir()):
            items += [(f, BODY_TYPES.index(kind)) for f in folder.glob("*.jpg")]
    return items


def main(argv: list[str] | None = None) -> int:
    import torch
    from PIL import Image
    from torch import nn
    from torch.utils.data import DataLoader, Dataset, WeightedRandomSampler
    from torchvision import models, transforms

    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    ap.add_argument("--data", type=Path, default=Path("/kaggle/input"))
    ap.add_argument("--out", type=Path, default=Path("output"))
    ap.add_argument("--epochs", type=int, default=25)
    ap.add_argument("--batch", type=int, default=64)
    ap.add_argument("--lr", type=float, default=1e-3)
    args = ap.parse_args(argv)

    train_items, test_items = collect(args.data, "train"), collect(args.data, "test")
    vn_items = collect_vn(args.data)
    print("train", Counter(BODY_TYPES[k] for _, k in train_items))
    print("vn   ", Counter(BODY_TYPES[k] for _, k in vn_items))
    print("test ", Counter(BODY_TYPES[k] for _, k in test_items))
    mean, std = [0.485, 0.456, 0.406], [0.229, 0.224, 0.225]
    train_tf = transforms.Compose([
        transforms.RandomResizedCrop(224, scale=(0.35, 1.0), ratio=(0.75, 1.6)),   # cả ảnh chỉ thấy một phần xe
        transforms.RandomHorizontalFlip(),
        transforms.ColorJitter(0.4, 0.4, 0.4, 0.05),
        transforms.RandomGrayscale(0.1),
        transforms.ToTensor(), transforms.Normalize(mean, std)])
    test_tf = transforms.Compose([transforms.Resize((224, 224)), transforms.ToTensor(), transforms.Normalize(mean, std)])

    class Images(Dataset):
        def __init__(self, items, tf):
            self.items, self.tf = items, tf

        def __len__(self):
            return len(self.items)

        def __getitem__(self, i):
            path, label = self.items[i]
            return self.tf(Image.open(path).convert("RGB")), label

    counts = Counter(k for _, k in train_items)
    # Các kiểu ít mẫu (Van, Hatchback) được lấy nhiều hơn; ảnh xe VN lấy nhiều hơn VN_BOOST lần.
    weights = [1.0 / counts[k] for _, k in train_items] + [VN_BOOST / counts[k] for _, k in vn_items]
    train_items = train_items + vn_items
    train_dl = DataLoader(Images(train_items, train_tf), args.batch, num_workers=4,
                          sampler=WeightedRandomSampler(weights, len(weights)))
    test_dl = DataLoader(Images(test_items, test_tf), args.batch, num_workers=4)

    device = "cuda" if torch.cuda.is_available() else "cpu"
    model = models.mobilenet_v3_large(weights=models.MobileNet_V3_Large_Weights.IMAGENET1K_V2)
    model.classifier[3] = nn.Linear(model.classifier[3].in_features, len(BODY_TYPES))
    model.to(device)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    schedule = torch.optim.lr_scheduler.OneCycleLR(optimizer, args.lr, total_steps=args.epochs * len(train_dl))
    loss_fn = nn.CrossEntropyLoss(label_smoothing=0.1)

    def evaluate():
        model.eval()
        right, per = 0, Counter()
        with torch.no_grad():
            for x, y in test_dl:
                pred = model(x.to(device)).argmax(1).cpu()
                right += int((pred == y).sum())
                for p, t in zip(pred.tolist(), y.tolist()):
                    per[(t, p == t)] += 1
        acc = right / len(test_items)
        by_type = {BODY_TYPES[k]: round(per[(k, True)] / max(1, per[(k, True)] + per[(k, False)]), 3)
                   for k in range(len(BODY_TYPES))}
        return acc, by_type

    best, best_state = -1.0, None
    for epoch in range(1, args.epochs + 1):
        model.train()
        started, total = time.perf_counter(), 0.0
        for x, y in train_dl:
            loss = loss_fn(model(x.to(device)), y.to(device))
            optimizer.zero_grad()
            loss.backward()
            optimizer.step()
            schedule.step()
            total += loss.item() * len(y)
        acc, by_type = evaluate()
        mark = ""
        if acc > best:
            best, mark = acc, " ← tốt nhất"
            best_state = {k: v.detach().clone() for k, v in model.state_dict().items()}
        print(f"epoch {epoch:>2} · loss {total / len(train_items):.3f} · test {acc:.1%} · "
              f"{time.perf_counter() - started:.0f}s{mark}", flush=True)

    model.load_state_dict(best_state)
    acc, by_type = evaluate()
    print(f"test: {acc:.1%} · theo kiểu {by_type}")
    args.out.mkdir(parents=True, exist_ok=True)
    model.cpu().eval()
    onnx_path = args.out / "vehicle_body_type.onnx"
    torch.onnx.export(nn.Sequential(model, nn.Softmax(dim=1)), torch.zeros(1, 3, 224, 224), str(onnx_path),
                      input_names=["image"], output_names=["probs"], opset_version=17, dynamo=False,
                      dynamic_axes={"image": {0: "batch"}, "probs": {0: "batch"}})
    (args.out / "vehicle_body_type.json").write_text(json.dumps(
        {"labels": BODY_TYPES, "input": [224, 224], "mean": mean, "std": std, "test_accuracy": round(acc, 4),
         "test_accuracy_by_type": by_type, "train_counts": {BODY_TYPES[k]: v for k, v in counts.items()},
         "vn_train_counts": {BODY_TYPES[k]: v for k, v in Counter(k for _, k in vn_items).items()}},
        ensure_ascii=False, indent=1), encoding="utf-8")
    print(f"→ {onnx_path} ({onnx_path.stat().st_size / 1e6:.1f} MB)")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
