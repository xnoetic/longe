#!/usr/bin/env python3
"""W14: render two user-menu launchers. No install, trust or network side effects."""
import argparse
from pathlib import Path
import sys

ROOT = Path(__file__).resolve().parents[1]
TARGETS = (
    ("ai.longe.Development.desktop", "Longe", "Longe.command"),
    ("ai.longe.Management.desktop", "Longe 应用管理", "应用管理.command"),
)


def launchers(root, prebuilt=False):
    """The only executable paths come from this checkout, never from an app."""
    if not root.is_absolute() or ".." in root.parts:
        raise ValueError("需要绝对路径")
    files = {}
    for name, label, script in TARGETS:
        path = str(root / "desktop" / script)
        # A .desktop Exec line uses both key-file and field-code escaping.
        # Reject ambiguous roots, especially % placeholders, instead of interpolating.
        if any(c in '%"$\\' or ord(c) < 32 or ord(c) == 127 or ord(c) == 96 for c in path):
            raise ValueError("请在不含字段占位符或转义字符的目录生成桌面入口")
        prefix = "/usr/bin/env LONGE_DEV_PREBUILT=1 " if prebuilt else ""
        files[name] = "\n".join((
            "[Desktop Entry]", "Type=Application", f"Name={label}",
            f'Exec={prefix}"{path}"', "Terminal=false", "Categories=Development;", "",
        ))
    return files


def write_new(directory, files):
    # A fresh private directory also prevents overwriting a previous installation.
    directory.mkdir(mode=0o700)
    for name, text in files.items():
        with (directory / name).open("x", encoding="utf-8", newline="\n") as output:
            output.write(text)


def main():
    parser = argparse.ArgumentParser(description="预览两个 Linux 用户菜单入口。不会安装或启动它们。")
    parser.add_argument("--prebuilt", action="store_true", help="从本次已构建的开发版启动，适用于离线验收")
    parser.add_argument("--write", type=Path, metavar="NEW_DIRECTORY", help="只写入一个尚不存在的目录")
    args = parser.parse_args()
    try:
        files = launchers(ROOT, args.prebuilt)
        if args.write:
            if sys.platform != "linux":
                parser.error("只在目标 Linux 设备写入入口。其他平台仅预览。")
            if args.prebuilt and not (ROOT / "host/Longe.Host/bin/Debug/net10.0/Longe.Host.dll").is_file():
                parser.error("请先在当前提交构建开发版")
            for _, _, name in TARGETS:
                path = ROOT / "desktop" / name
                if path.is_symlink() or not path.is_file() or not path.stat().st_mode & 0o100:
                    parser.error(f"请检查启动器 {name} 的类型及可执行权限")
            write_new(args.write, files)
        for name, content in files.items():
            print(name, content, sep="\n")
    except (OSError, ValueError) as error:
        parser.error(str(error))


if __name__ == "__main__":
    main()
