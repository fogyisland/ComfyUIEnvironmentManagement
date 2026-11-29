"""把 .ts(Qt Linguist)→ .resx(WPF ResourceManager)的对接脚本。

历史背景:项目早期用 PySide6/QML 前端,翻译源是 `app/qml/i18n/comfyui_manager_*.ts`;
该前端已下线,`.ts` 源文件与 `app/qml/` 目录都不再存在。现在唯一的翻译源是
`src-wpf/ComfyUI.Manager/Resources/Strings.resx`(default) + `Strings.zh-CN.resx`(中文),
二者由人工/工具直接维护,构建时由 csproj 的 `<Resource Include="Resources\Strings*.resx">` 编入。

C# 侧的生成工具在 `src-wpf/Tools.Ts2Resx`(`.ts` → `.resx`),仅在需要从旧 .ts 迁移时使用。

之前本脚本调用 `pyside6-lupdate` / `pyside6-lrelease` 处理已经不存在的 `app/qml/`,
每次运行都必然失败。现在改成:检查 WPF 侧 resx 的 key 一致性(默认 vs zh-CN),
只做校验,不做生成 —— 真正的编辑在 resx 文件里完成。

用法:
    poetry run python scripts/update_translations.py           # 校验
    poetry run python scripts/update_translations.py --verbose  # 打印缺 key 明细
"""
from __future__ import annotations

import argparse
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

PROJECT_ROOT = Path(__file__).resolve().parent.parent
RESX_DIR = PROJECT_ROOT / "src-wpf" / "ComfyUI.Manager" / "Resources"
DEFAULT_RESX = RESX_DIR / "Strings.resx"
ZH_RESX = RESX_DIR / "Strings.zh-CN.resx"


def read_entries(path: Path) -> dict[str, str]:
    """返回 {key: value}。resx 结构是 <data name="Key"><value>…</value></data>。"""
    if not path.is_file():
        raise FileNotFoundError(f"找不到 resx:{path}")
    root = ET.parse(path).getroot()
    entries: dict[str, str] = {}
    for node in root.findall("data"):
        name = node.get("name")
        value_node = node.find("value")
        if not name:
            continue
        entries[name] = value_node.text if value_node is not None else ""
    return entries


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--verbose", action="store_true", help="打印全部缺失 key")
    args = parser.parse_args(argv)

    default_entries = read_entries(DEFAULT_RESX)
    zh_entries = read_entries(ZH_RESX)

    missing_in_zh = sorted(set(default_entries) - set(zh_entries))
    only_in_zh = sorted(set(zh_entries) - set(default_entries))
    empty_zh = sorted(k for k, v in zh_entries.items() if not v.strip())

    print(f"default : {len(default_entries)} keys  ({DEFAULT_RESX.name})")
    print(f"zh-CN   : {len(zh_entries)} keys  ({ZH_RESX.name})")
    print(f"missing in zh-CN : {len(missing_in_zh)}")
    print(f"only in zh-CN    : {len(only_in_zh)}")
    print(f"empty zh-CN value: {len(empty_zh)}")

    if args.verbose:
        for key in missing_in_zh:
            print(f"  [missing] {key}")
        for key in only_in_zh:
            print(f"  [orphan ] {key}")
        for key in empty_zh:
            print(f"  [empty  ] {key}")

    # 缺失 key 不算致命:ResourceManager 会 fallback 到 default 资源,界面仍有文字。
    # 只有 zh-CN 里出现 default 已删除的孤儿 key 才提示清理(同样不 fatal)。
    if only_in_zh:
        print("\n提示:zh-CN 里有 default 已不存在的 key,建议删除以避免误导翻译者。")
    return 0


if __name__ == "__main__":
    try:
        sys.exit(main(sys.argv[1:]))
    except (FileNotFoundError, ET.ParseError) as exc:
        print(f"[ERROR] {exc}", file=sys.stderr)
        sys.exit(1)
