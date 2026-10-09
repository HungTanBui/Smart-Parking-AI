"""Model đọc một dòng ký tự biển số: CNN trích đặc trưng theo cột + đầu Conv1D, huấn luyện bằng CTC. ~1 triệu tham số,
chạy CPU vài ms / ảnh. (Đã thử BiLSTM như CRNN gốc: học chậm hơn hẳn trên ~2.500 ảnh, không tốt hơn.)"""
from __future__ import annotations

import torch
from torch import nn

from app.infrastructure.ocr.plate_lines import ALPHABET


def _block(cin: int, cout: int) -> list[nn.Module]:
    return [nn.Conv2d(cin, cout, 3, padding=1, bias=False), nn.BatchNorm2d(cout), nn.ReLU(inplace=True)]


class Crnn(nn.Module):
    def __init__(self, classes: int = len(ALPHABET) + 1, width: int = 256):
        super().__init__()
        self.cnn = nn.Sequential(                                   # vào (B, 1, 48, 224)
            *_block(1, 32), nn.MaxPool2d(2),                        # 24 x 112
            *_block(32, 48), nn.MaxPool2d(2),                       # 12 x 56
            *_block(48, 96), *_block(96, 96), nn.MaxPool2d((2, 1)),      # 6 x 56
            *_block(96, 128), *_block(128, 128), nn.MaxPool2d((2, 1)),   # 3 x 56
            nn.Conv2d(128, 192, (3, 1), bias=False), nn.BatchNorm2d(192), nn.ReLU(inplace=True),  # 1 x 56
        )
        # Mỗi cột nhìn thêm ±6 cột lân cận (~1,5 ký tự) để phân biệt 0/D, 8/B... theo ngữ cảnh.
        self.head = nn.Sequential(
            nn.Conv1d(192, width, 5, padding=2, bias=False), nn.BatchNorm1d(width), nn.ReLU(inplace=True),
            nn.Dropout(0.2),
            nn.Conv1d(width, width, 5, padding=2, bias=False), nn.BatchNorm1d(width), nn.ReLU(inplace=True),
            nn.Dropout(0.2),
            nn.Conv1d(width, classes, 1),
        )

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        """→ logits (B, T=56, lớp)."""
        return self.head(self.cnn(x).squeeze(2)).permute(0, 2, 1)


class CrnnForExport(nn.Module):
    """Bản xuất ONNX: trả xác suất softmax để service chỉ việc giải mã."""

    def __init__(self, model: Crnn):
        super().__init__()
        self.model = model

    def forward(self, x: torch.Tensor) -> torch.Tensor:
        return self.model(x).softmax(-1)
