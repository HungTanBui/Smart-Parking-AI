"""make_notebook.py: notebook sinh ra khớp bản đã commit, chạy được, và khớp đúng chỗ Cloudflare Worker thay mã khởi động.

Không ghi đè file thật: Path.write_text được chặn lại để đọc nội dung.
"""
import ast
import json
import pathlib
import re
import runpy

import pytest

KAGGLE = pathlib.Path(__file__).resolve().parents[1]
SCRIPT = KAGGLE / "make_notebook.py"
MODELFILE = KAGGLE.parents[2] / "models" / "Modelfile"


@pytest.fixture(scope="module")
def generated():
    written = {}
    original = pathlib.Path.write_text

    def capture(self, text, *args, **kwargs):
        if self.parent == KAGGLE:
            written[self.name] = text
            return len(text)
        return original(self, text, *args, **kwargs)

    pathlib.Path.write_text = capture
    try:
        runpy.run_path(str(SCRIPT), run_name="__main__")
    finally:
        pathlib.Path.write_text = original
    return written


def _code(nb):
    return [c["source"] for c in nb["cells"] if c["cell_type"] == "code"]


def test_generated_files_match_the_committed_ones(generated):
    assert set(generated) == {"smartparking-llm-server.ipynb", "kernel-metadata.json"}
    for name, text in generated.items():
        assert text == (KAGGLE / name).read_text(encoding="utf-8"), f"{name} is stale – run make_notebook.py and commit"


def test_every_code_cell_is_valid_python(generated):
    nb = json.loads(generated["smartparking-llm-server.ipynb"])
    assert nb["nbformat"] == 4 and len(nb["cells"]) == 10
    for source in _code(nb):
        ast.parse(source)


def test_the_worker_can_find_and_replace_the_bootstrap_line(generated):
    nb = json.loads(generated["smartparking-llm-server.ipynb"])
    # same rule as withBootstrap() in deploy/llm-cloud/worker/src/index.js
    cells = [s for s in _code(nb) if re.search(r"^BOOTSTRAP = ", s, re.M)]
    assert len(cells) == 1
    assert re.search(r'^BOOTSTRAP = "__BOOTSTRAP__"$', cells[0], re.M)


def test_modelfile_is_embedded_without_comments_and_with_the_downloaded_weights(generated):
    nb = json.loads(generated["smartparking-llm-server.ipynb"])
    config = next(s for s in _code(nb) if "MODELFILE = " in s)
    modelfile = ast.literal_eval(config.split("MODELFILE = ", 1)[1].strip())
    assert modelfile.startswith("FROM /tmp/model/smartparking.gguf") or "\nFROM /tmp/model/smartparking.gguf" in modelfile
    assert not any(line.startswith("#") for line in modelfile.splitlines())
    original = [l for l in MODELFILE.read_text(encoding="utf-8").splitlines() if l and not l.startswith(("#", "FROM "))]
    assert all(line in modelfile for line in original)


def test_kernel_metadata_asks_for_a_private_gpu_notebook(generated):
    meta = json.loads(generated["kernel-metadata.json"])
    assert meta["code_file"] == "smartparking-llm-server.ipynb"
    assert (meta["is_private"], meta["enable_gpu"], meta["enable_internet"], meta["machine_shape"]) == (True, True, True, "NvidiaTeslaT4")
