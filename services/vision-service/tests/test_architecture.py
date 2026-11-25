"""Dependency Rule: domain ← application ← infrastructure / api. Quét import bằng AST (không cần chạy code)."""
import ast
from pathlib import Path

import pytest

APP = Path(__file__).resolve().parents[1] / "app"

HEAVY = {"cv2", "numpy", "torch", "ultralytics", "easyocr", "onnxruntime"}
WEB = {"fastapi", "starlette", "pydantic", "uvicorn", "flask"}


def imports_of(layer: str) -> dict[str, set[str]]:
    found = {}
    for file in (APP / layer).rglob("*.py"):
        names = set()
        for node in ast.walk(ast.parse(file.read_text(encoding="utf-8"))):
            if isinstance(node, ast.Import):
                names |= {a.name for a in node.names}
            elif isinstance(node, ast.ImportFrom) and node.module:
                names.add(node.module)
        found[file.name] = names
    return found


def violations(layer: str, forbidden_roots: set[str], forbidden_prefixes: tuple[str, ...] = ()) -> list[str]:
    return [f"{f}: {m}" for f, mods in imports_of(layer).items() for m in mods
            if m.split(".")[0] in forbidden_roots or m.startswith(forbidden_prefixes)]


def test_domain_uses_only_standard_library():
    assert not violations("domain", HEAVY | WEB, ("app.application", "app.infrastructure", "app.api", "app.core"))


def test_application_has_no_ml_web_or_infrastructure_imports():
    assert not violations("application", HEAVY | WEB, ("app.infrastructure", "app.api", "app.core"))


@pytest.mark.parametrize("layer", ["infrastructure"])
def test_infrastructure_does_not_know_the_web_layer(layer):
    assert not violations(layer, WEB, ("app.api",))
