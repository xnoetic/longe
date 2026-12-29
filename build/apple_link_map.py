"""Verify the local NativeAOT release link map against the actual unsigned-layout Mach-O."""
from __future__ import annotations

from hashlib import sha256
from pathlib import Path
import re
import subprocess


def correlate(lines, architecture: str, commands: str, externals: str) -> None:
    """Check two independently linked addresses, including LC_MAIN's file offset."""
    segment = re.search(r"segname __TEXT\s+vmaddr (0x\w+)\s+vmsize (0x\w+)\s+fileoff (\d+)", commands)
    entry = re.search(r"cmd LC_MAIN\s+cmdsize \d+\s+entryoff (\d+)", commands)
    runtime = re.search(r"(?m)^([a-fA-F0-9]+)\s+\w\s+_DotNetRuntimeDebugHeader$", externals)
    if not (segment and entry and runtime):
        raise ValueError("Missing executable layout or runtime debug header")
    start = int(segment[1], 16)
    limit = start + int(segment[2], 16)
    main = start + int(entry[1]) - int(segment[3])
    if not start <= main < limit:
        raise ValueError("Invalid LC_MAIN offset")
    expected = {"_main": main, "_DotNetRuntimeDebugHeader": int(runtime[1], 16)}
    seen_arch = seen_host = False
    for line in lines:
        if line.startswith("# Dead Stripped Symbols"):
            break
        if line.startswith("# Arch:"):
            if seen_arch or line.split(":", 1)[1].strip() != architecture:
                raise ValueError("Wrong architecture in NativeAOT link map")
            seen_arch = True
        if not line.startswith("0x"):
            continue
        if "_Longe_Host_Longe_Host_LocalServer__" in line:
            seen_host |= start <= int(line.split(None, 1)[0], 16) < limit
        if line.rstrip().endswith(("_main", "_DotNetRuntimeDebugHeader")):
            key = line.split()[-1]
            if key in expected and int(line.split(None, 1)[0], 16) != expected.pop(key):
                raise ValueError("Stale NativeAOT address map")
        if not expected and seen_arch and seen_host:
            return
    raise ValueError("Incomplete NativeAOT link map")


def verify(root: Path, directory: Path, rid: str) -> dict:
    arch = {"osx-arm64": "arm64", "osx-x64": "x86_64"}[rid]
    path = root / "host/Longe.Host/obj/Release/net10.0" / rid / "native/Longe.Host.linkmap"
    exe = directory / "Longe.Host"
    if any(not x.is_file() or x.is_symlink() for x in (path, exe)):
        raise ValueError("Missing Host executable or local symbol map")
    if any(p.suffix in {".linkmap", ".dSYM"} for p in directory.rglob("*")):
        raise ValueError("Private symbols copied to the release payload")

    def inspect(*args):
        return subprocess.run([*args, exe], check=True, capture_output=True, text=True, timeout=30).stdout

    commands = inspect("/usr/bin/otool", "-l")
    externals = inspect("/usr/bin/nm", "-gU")
    uuid = re.search(r"cmd LC_UUID\s+cmdsize \d+\s+uuid ([a-fA-F0-9-]{36})", commands)
    if not uuid:
        raise ValueError("Missing LC_UUID")
    with path.open(encoding="utf-8") as stream:
        correlate(stream, arch, commands, externals)

    def digest(entry):
        result = sha256()
        with entry.open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                result.update(block)
        return result.hexdigest()

    return {"arch": arch, "uuid": uuid[1], "binarySha256": digest(exe), "mapSha256": digest(path)}
