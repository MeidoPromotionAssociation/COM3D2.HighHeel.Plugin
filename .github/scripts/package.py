#!/usr/bin/env python3
# -*- coding: utf-8 -*-
# Function: 组装发布 zip / Assemble the release zip
"""组装发布 zip。

每个游戏版本一个包，解压到对应游戏的根目录即可，包内布局与插件运行时读取的路径一致：

    BepInEx/plugins/COM3D2.Highheel.Plugin.dll                  （2.x）
    BepInEx/plugins/COM3D25.Highheel.Plugin.dll                 （3.x）
    BepInEx/config/COM3D2.HighHeel/Configurations/hhmod_*.json  （conf/*.json）
    README.md

两个版本的 dll 名不同，压缩包也直接用各自的插件名，所以装错了也能一眼看出来。

`conf/` 下的所有 `*.json` 会原样打进 `BepInEx/config/COM3D2.HighHeel/Configurations/`，
与插件里 `Paths.ConfigPath / "COM3D2.HighHeel" / "Configurations"` 的读取路径一致，
玩家解压后自带的鞋子配置即可直接生效。

**只打包插件本体这一个 dll，不做目录通配。**
`bin/Release/<target>/<tfm>/` 里还会躺着 `Assembly-CSharp.dll`、`Assembly-CSharp-firstpass.dll`、
`UnityEngine.UI.dll`、`Newtonsoft.Json.dll` —— 这些是编译期引用被顺带复制进来的，
游戏目录里本来就有（而且版本更匹配），打进包里覆盖过去只会把游戏弄坏。

One archive per game version, each mirroring the layout the plugin expects after
extracting into that game's root. All `*.json` files under `conf/` are placed into
`BepInEx/config/COM3D2.HighHeel/Configurations/`, matching the path the plugin reads at runtime.
The two builds use different assembly names and each archive is named after its own plugin,
so a wrong download is obvious at a glance.
Only the plugin dll is packaged, deliberately not a directory glob: the build output also
contains the game assemblies and Newtonsoft.Json that got copied there as compile-time
references, and overwriting the game's own copies would break it.
"""

import argparse
import os
import sys
import zipfile

# 目标定义：bin/Release 下的子目录、插件 dll 名、zip 前缀
# 两个版本的 dll 名不同（COM3D2. / COM3D25. 前缀），压缩包也直接用各自的插件名
# Per target: build subdirectory, plugin dll name and zip prefix. The two builds use
# different assembly names, and each archive is named after its own plugin.
TARGETS = {
    "COM3D2": {
        "build_dir": "COM3D2/net35",
        "dll": "COM3D2.Highheel.Plugin.dll",
        "prefix": "COM3D2.Highheel.Plugin",
    },
    "COM3D25": {
        "build_dir": "COM3D25/net48",
        "dll": "COM3D25.Highheel.Plugin.dll",
        "prefix": "COM3D25.Highheel.Plugin",
    },
}

PLUGIN_DIR_IN_ZIP = "BepInEx/plugins"
# 鞋子配置在包内的路径，必须与 Plugin.cs 里的 ShoeConfigPath 一致：
# Paths.ConfigPath / PluginName / "Configurations" → BepInEx/config/COM3D2.HighHeel/Configurations
# Shoe configs in the archive, must match ShoeConfigPath in Plugin.cs
CONFIG_SRC_DIR = "conf"
CONFIG_DIR_IN_ZIP = "BepInEx/config/COM3D2.HighHeel/Configurations"

# 固定时间戳，保证同样的输入产出同样的 zip / Fixed timestamp so identical inputs give identical zips
FIXED_DATE_TIME = (2020, 1, 1, 0, 0, 0)


def add_dir(zf, name):
    info = zipfile.ZipInfo(name.rstrip("/") + "/", date_time=FIXED_DATE_TIME)
    info.external_attr = (0o40755 << 16) | 0x10
    info.compress_type = zipfile.ZIP_STORED
    zf.writestr(info, b"")


def add_file(zf, src, arcname):
    info = zipfile.ZipInfo(arcname, date_time=FIXED_DATE_TIME)
    info.external_attr = 0o100644 << 16
    info.compress_type = zipfile.ZIP_DEFLATED
    with open(src, "rb") as f:
        zf.writestr(info, f.read(), compresslevel=9)


def main():
    parser = argparse.ArgumentParser(description="Assemble the release zip")
    parser.add_argument("--target", required=True, choices=sorted(TARGETS),
                        help="COM3D2 (2.x) 或 COM3D25 (3.x) / which game the archive is for")
    parser.add_argument("--version", required=True, help="例如 1.0.9.2 / e.g. 1.0.9.2")
    parser.add_argument("--build-root", required=True,
                        help="dotnet build 的输出根目录（bin/Release）/ dotnet build output root")
    parser.add_argument("--repo-root", default=".", help="仓库根目录 / repository root")
    parser.add_argument("--output-dir", default="dist", help="zip 输出目录 / output directory")
    args = parser.parse_args()

    repo_root = os.path.abspath(args.repo_root)
    target = TARGETS[args.target]
    plugin_dll_name = target["dll"]
    build_dir = os.path.join(os.path.abspath(args.build_root), target["build_dir"])
    plugin_dll = os.path.join(build_dir, plugin_dll_name)
    readme = os.path.join(repo_root, "README.md")
    conf_dir = os.path.join(repo_root, CONFIG_SRC_DIR)

    if not os.path.isfile(plugin_dll):
        found = sorted(os.listdir(build_dir)) if os.path.isdir(build_dir) else []
        sys.exit(f"::error::{plugin_dll_name} not found in {build_dir}, got {found}")
    if not os.path.isfile(readme):
        sys.exit(f"::error::missing file: {readme}")
    if not os.path.isdir(conf_dir):
        sys.exit(f"::error::missing directory: {conf_dir}")
    conf_files = sorted(
        f for f in os.listdir(conf_dir)
        if f.lower().endswith(".json") and os.path.isfile(os.path.join(conf_dir, f)))
    if not conf_files:
        sys.exit(f"::error::no *.json found in {conf_dir}")

    os.makedirs(os.path.join(repo_root, args.output_dir), exist_ok=True)
    zip_path = os.path.join(
        repo_root, args.output_dir, f"{target['prefix']}-{args.version}.zip")

    # 包内所有目录都要显式写入，解压工具才会建出空目录结构
    # Every directory is written explicitly so extractors create the full tree
    dir_entries = [
        "BepInEx",
        "BepInEx/config",
        "BepInEx/config/COM3D2.HighHeel",
        CONFIG_DIR_IN_ZIP,
        PLUGIN_DIR_IN_ZIP,
    ]

    with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
        for d in dir_entries:
            add_dir(zf, d)
        add_file(zf, plugin_dll, f"{PLUGIN_DIR_IN_ZIP}/{plugin_dll_name}")
        for name in conf_files:
            add_file(zf, os.path.join(conf_dir, name), f"{CONFIG_DIR_IN_ZIP}/{name}")
        add_file(zf, readme, "README.md")

    # 自检：条目必须与预期完全一致，多一个少一个都算打包逻辑坏了
    # Sanity check: the entries must match the expected set exactly
    with zipfile.ZipFile(zip_path) as zf:
        names = zf.namelist()
    expected = {f"{d}/" for d in dir_entries}
    expected.add(f"{PLUGIN_DIR_IN_ZIP}/{plugin_dll_name}")
    expected.update(f"{CONFIG_DIR_IN_ZIP}/{name}" for name in conf_files)
    expected.add("README.md")
    unexpected = sorted(set(names) - expected)
    if unexpected:
        sys.exit(f"::error::unexpected entries in {zip_path}: {unexpected}")
    missing = sorted(expected - set(names))
    if missing:
        sys.exit(f"::error::missing entries in {zip_path}: {missing}")

    size = os.path.getsize(zip_path)
    print(f"built {zip_path} ({len(names)} entries, {size} bytes)")


if __name__ == "__main__":
    main()
