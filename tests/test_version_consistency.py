"""M4: 版本号必须一致(pyproject / Python 包 / errors.json / WPF csproj)。

单一真源 = pyproject.toml 的 version。其余 3 处必须与它一致,避免再出现
「csproj 已 bump 到 1.0.0 而 Python 侧还停在 0.6.5.6」这种半途版本。
"""
import json
import re
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]


def _expected_version() -> str:
    """pyproject.toml 的 [project] version — 全仓库版本号的单一真源。"""
    text = (ROOT / "pyproject.toml").read_text(encoding="utf-8")
    m = re.search(r'^version\s*=\s*"([^"]+)"', text, re.MULTILINE)
    assert m is not None, "pyproject.toml 里找不到 [project] version"
    return m.group(1)


def test_python_version():
    sys.path.insert(0, str(ROOT / "src"))
    import comfy_mgr
    assert comfy_mgr.__version__ == _expected_version()


def test_errors_json_version():
    data = json.loads((ROOT / "shared" / "errors.json").read_text(
        encoding="utf-8"))
    assert data["_version"] == _expected_version()


def test_csproj_version():
    csproj = (ROOT / "src-wpf" / "ComfyUI.Manager" /
              "ComfyUI.Manager.csproj").read_text(encoding="utf-8")
    m = re.search(r"<Version>([^<]+)</Version>", csproj)
    assert m is not None, "ComfyUI.Manager.csproj 里找不到 <Version>"
    assert m.group(1) == _expected_version()
