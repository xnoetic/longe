#!/usr/bin/env python3
"""Assembles and inside-out signs Longe.app without --deep (R-71 / docs/desktop-app-plan.md §5).

Strict rules enforced:
- Code directories (MacOS, Helpers, Frameworks) contain Mach-O files only.
- Managed assemblies and data live strictly under Resources/.
- Mach-O discovery inspects magic bytes (catches libe_sqlite3.dylib and extensionless binaries).
- Signs inside-out: Frameworks -> Resources/runtime Mach-Os -> Helpers/longe-host (minimal allow-jit)
  -> MacOS/Longe (zero entitlements) -> outer Longe.app.
- Never creates/revokes certificates and never uploads anything (D-21).
"""
from __future__ import annotations

import argparse
import hashlib
import json
from pathlib import Path
import plistlib
import shutil
import struct
import subprocess
import sys
import tempfile


MACHO_MAGICS = {
    b"\xfe\xed\xfa\xce",  # MH_MAGIC
    b"\xce\xfa\xed\xfe",  # MH_CIGAM
    b"\xfe\xed\xfa\xcf",  # MH_MAGIC_64
    b"\xcf\xfa\xed\xfe",  # MH_CIGAM_64
    b"\xca\xfe\xba\xbe",  # FAT_MAGIC (note: checked alongside Mach-O arch count)
    b"\xbe\xba\xfe\xca",  # FAT_CIGAM
}

CODE_DIRS = ("MacOS", "Helpers", "Frameworks")


def is_macho(path: Path) -> bool:
    if path.is_symlink() or not path.is_file():
        return False
    try:
        with path.open("rb") as f:
            head = f.read(8)
    except OSError:
        return False
    if len(head) < 4:
        return False
    magic = head[:4]
    if magic not in MACHO_MAGICS:
        return False
    # Disambiguate Java class files (also 0xCAFEBABE): FAT Mach-O has nfat_arch <= 32.
    if magic == b"\xca\xfe\xba\xbe" and len(head) >= 8:
        nfat_arch = struct.unpack(">I", head[4:8])[0]
        return 1 <= nfat_arch <= 32
    return True


def parse_semver_tuple(raw: str) -> tuple[int, ...]:
    parts = []
    for chunk in raw.strip().split("."):
        digits = "".join(ch for ch in chunk if ch.isdigit())
        parts.append(int(digits) if digits else 0)
    return tuple(parts)


def verify_info_plist(plist_path: Path) -> dict:
    with plist_path.open("rb") as f:
        info = plistlib.load(f)
    if info.get("CFBundleIdentifier") != "ai.longe.desktop":
        raise ValueError(f"Unexpected CFBundleIdentifier: {info.get('CFBundleIdentifier')}")
    min_sparkle = str(info.get("SUSparkleMinimumVersion", "0.0.0"))
    if parse_semver_tuple(min_sparkle) < (2, 9, 6):
        raise ValueError(f"Sparkle version must be >= 2.9.6, got {min_sparkle}")
    for key in ("SUVerifyUpdateBeforeExtraction", "SURequireSignedFeed", "SUEnableAutomaticChecks", "SUAutomaticallyUpdate"):
        if info.get(key) is not True:
            raise ValueError(f"Info.plist key {key} must be true")
    if info.get("SUEnableSystemProfiling") is not False:
        raise ValueError("Info.plist key SUEnableSystemProfiling must be false")
    return info


def verify_code_dirs_macho_only(app_dir: Path) -> None:
    contents = app_dir / "Contents"
    for name in CODE_DIRS:
        d = contents / name
        if not d.exists():
            continue
        for item in sorted(d.rglob("*")):
            if item.is_dir() or item.is_symlink():
                continue
            # Inside .framework Bundles, metadata plists are expected; top-level code files must be Mach-O.
            rel_parts = item.relative_to(d).parts
            if any(p.endswith(".framework") for p in rel_parts) and (
                "Resources" in rel_parts or item.name == "Info.plist"
            ):
                continue
            if not is_macho(item):
                raise ValueError(f"Non-Mach-O file forbidden inside Contents/{name}: {item}")


def retarget_apphost(launcher: Path, relative_dll: str, original: str = "Longe.Host.dll") -> bool:
    """Point the SDK apphost at the managed entry outside Helpers/.

    The SDK embeds the path, relative to the executable, in a zero-padded 1024-byte slot.
    Returns False for a launcher that is not such an apphost.
    """
    data = launcher.read_bytes()
    old, new = original.encode() + b"\0", relative_dll.encode() + b"\0"
    slots = []
    at = data.find(old)
    while at >= 0:
        if data[at:at + 1024] == old.ljust(1024, b"\0"):
            slots.append(at)
        at = data.find(old, at + 1)
    if not slots:
        return False
    if len(slots) > 1 or len(new) > 1024:
        raise ValueError(f"Ambiguous apphost path slot in {launcher}")
    launcher.write_bytes(data[:slots[0]] + new.ljust(1024, b"\0") + data[slots[0] + 1024:])
    return True


def codesign_item(target: Path, identity: str, entitlements: Path | None, hardened: bool, identifier: str | None = None) -> None:
    cmd = ["codesign", "--force", "--sign", identity]
    if identifier:
        cmd += ["--identifier", identifier]
    if hardened:
        cmd += ["--options", "runtime"]
        if identity != "-":
            cmd.append("--timestamp")
    if entitlements is not None:
        cmd += ["--entitlements", str(entitlements)]
    cmd.append(str(target))
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        raise RuntimeError(f"codesign failed for {target}: {proc.stderr or proc.stdout}")


def assemble(
    out_app: Path,
    shell_bin: Path,
    shell_dylib: Path | None,
    host_launcher: Path,
    runtime_dir: Path,
    info_plist: Path,
    host_entitlements: Path,
    shell_entitlements: Path,
    identity: str = "-",
    web_dir: Path | None = None,
) -> dict:
    if out_app.exists():
        shutil.rmtree(out_app)
    contents = out_app / "Contents"
    macos = contents / "MacOS"
    helpers = contents / "Helpers"
    frameworks = contents / "Frameworks"
    resources = contents / "Resources"
    rt_dest = resources / "runtime"
    for d in (macos, helpers, frameworks, rt_dest):
        d.mkdir(parents=True, exist_ok=True)

    shutil.copy2(info_plist, contents / "Info.plist")
    verify_info_plist(contents / "Info.plist")

    shell_dest = macos / "Longe"
    shutil.copy2(shell_bin, shell_dest)
    shell_dest.chmod(0o755)
    # Point shell binary rpath at Frameworks/ when libLongeShellCore.dylib is bundled.
    if shell_dylib is not None and shell_dylib.exists():
        dylib_dest = frameworks / shell_dylib.name
        shutil.copy2(shell_dylib, dylib_dest)
        dylib_dest.chmod(0o755)
        subprocess.run(
            ["install_name_tool", "-add_rpath", "@executable_path/../Frameworks", str(shell_dest)],
            capture_output=True,
        )

    host_dest = helpers / "longe-host"
    shutil.copy2(host_launcher, host_dest)
    host_dest.chmod(0o755)
    retargeted = retarget_apphost(host_dest, "../Resources/runtime/Longe.Host.dll")

    # Copy managed runtime, native dylibs (incl. libe_sqlite3.dylib), and optional web assets into Resources/.
    shutil.copytree(runtime_dir, rt_dest, dirs_exist_ok=True, symlinks=True)
    if web_dir is not None and web_dir.exists():
        shutil.copytree(web_dir, resources / "web", dirs_exist_ok=True, symlinks=True)

    verify_code_dirs_macho_only(out_app)

    # Inside-out Mach-O signing (NO --deep).
    signed_order: list[str] = []
    # 1. Frameworks Mach-Os (zero entitlements).
    for item in sorted(frameworks.rglob("*")):
        if is_macho(item):
            codesign_item(item, identity, entitlements=None, hardened=True)
            signed_order.append(str(item.relative_to(out_app)))
    # 2. Resources/runtime Mach-Os incl. libe_sqlite3.dylib (zero entitlements).
    for item in sorted(rt_dest.rglob("*")):
        if is_macho(item):
            codesign_item(item, identity, entitlements=None, hardened=True)
            signed_order.append(str(item.relative_to(out_app)))
    # 3. Helpers/longe-host (minimal allow-jit, fixed identifier for keychain continuity).
    # Ad-hoc code has no Team ID, so library validation would refuse libhostfxr and every other
    # bundled dylib. Local drills lift only that check; the released entitlements stay as they are.
    ad_hoc = identity == "-"
    with tempfile.TemporaryDirectory() as td:
        entitlements = host_entitlements
        if ad_hoc:
            with host_entitlements.open("rb") as f:
                merged = plistlib.load(f)
            merged["com.apple.security.cs.disable-library-validation"] = True
            entitlements = Path(td) / "host-adhoc.entitlements"
            entitlements.write_bytes(plistlib.dumps(merged))
        codesign_item(host_dest, identity, entitlements=entitlements, hardened=True, identifier="ai.longe.desktop.host")
    signed_order.append(str(host_dest.relative_to(out_app)))
    # 4. MacOS/Longe (zero entitlements).
    with shell_entitlements.open("rb") as f:
        shell_ent_data = plistlib.load(f)
    if shell_ent_data:
        raise ValueError("Shell entitlements must remain empty (zero JIT entitlements)")
    # Same limit for the shell, which must keep zero entitlements: no hardened runtime when ad-hoc.
    codesign_item(shell_dest, identity, entitlements=None, hardened=not ad_hoc, identifier="ai.longe.desktop")
    signed_order.append(str(shell_dest.relative_to(out_app)))
    # 5. Outer Longe.app bundle.
    codesign_item(out_app, identity, entitlements=None, hardened=not ad_hoc, identifier="ai.longe.desktop")
    signed_order.append(".")

    verify = subprocess.run(["codesign", "--verify", "--deep", "--strict", str(out_app)], capture_output=True, text=True)
    if verify.returncode != 0:
        raise RuntimeError(f"codesign --verify failed: {verify.stderr or verify.stdout}")

    digest = hashlib.sha256(shell_dest.read_bytes()).hexdigest()
    return {
        "bundle": str(out_app),
        "identity": identity,
        "adHoc": identity == "-",
        "hostRetargeted": retargeted,
        "signedCount": len(signed_order),
        "signedOrder": signed_order,
        "shellSha256": digest,
        "hostIdentifier": "ai.longe.desktop.host",
    }


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Assemble and inside-out sign Longe.app (no --deep, no upload)")
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--shell-bin", required=True, type=Path)
    parser.add_argument("--shell-dylib", type=Path, default=None)
    parser.add_argument("--host-launcher", required=True, type=Path)
    parser.add_argument("--runtime-dir", required=True, type=Path)
    parser.add_argument("--info-plist", type=Path, default=Path("desktop/macos/Sources/LongeShell/Info.plist"))
    parser.add_argument("--host-entitlements", type=Path, default=Path("deploy/macos/longe-host.entitlements"))
    parser.add_argument("--shell-entitlements", type=Path, default=Path("desktop/macos/Sources/LongeShell/LongeShell.entitlements"))
    parser.add_argument("--web-dir", type=Path, default=None)
    parser.add_argument("--identity", default="-", help="Signing identity; default '-' (ad-hoc)")
    args = parser.parse_args(argv)
    report = assemble(
        out_app=args.out,
        shell_bin=args.shell_bin,
        shell_dylib=args.shell_dylib,
        host_launcher=args.host_launcher,
        runtime_dir=args.runtime_dir,
        info_plist=args.info_plist,
        host_entitlements=args.host_entitlements,
        shell_entitlements=args.shell_entitlements,
        identity=args.identity,
        web_dir=args.web_dir,
    )
    print(json.dumps(report, indent=2, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
