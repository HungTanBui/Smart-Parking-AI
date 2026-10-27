"""Test của script LLM (eval / finetune): chạy được không cần service, không gọi mạng."""
import sys
from pathlib import Path

LLM = Path(__file__).resolve().parents[1]
for folder in ("eval", "finetune"):
    sys.path.insert(0, str(LLM / folder))
