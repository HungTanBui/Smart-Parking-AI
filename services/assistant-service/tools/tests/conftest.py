"""Test của công cụ dựng dữ liệu (landmarks, mock data): không cần osmium, file PBF hay khoá SerpApi."""
import sys
import types
from pathlib import Path

TOOLS = Path(__file__).resolve().parents[1]
for folder in ("landmarks", "mockdata"):
    sys.path.insert(0, str(TOOLS / folder))


class _SimpleHandler:
    """Thay osmium.SimpleHandler: test gán FEED rồi apply_file phát từng node/way/area cho handler."""
    FEED: list = []

    def __init__(self):
        pass

    def apply_file(self, path, locations=False):
        for kind, obj in self.FEED:
            getattr(self, kind)(obj)


if "osmium" not in sys.modules:
    sys.modules["osmium"] = types.SimpleNamespace(SimpleHandler=_SimpleHandler)
