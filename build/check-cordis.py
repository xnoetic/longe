"""#8, #13. Keep upstream hashes distinct from the host's intentional adapters."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "runtime/cordis"
REVIEWED = {
    # Omit unrelated friend assemblies and keep Unix socket paths within the Linux limit.
    "src/Cordis/Cordis.csproj":
        "992fa2ce1b32ac18978ebadec959882a21ddb466076b039409454f5510788b76",
    "tests/Longe.LocalStorage.Tests/RegularFileReaderTests.cs":
        "42d70b1a790cced883828bf8ab9a135868ffc5c916fd2076a5783ead96036e7b",
    # S-5, A-33. Retain legacy log origin and adopt the pinned configuration and service lifecycles.
    "web/vendor/cordis/src/context.ts":
        "4649347d9235572aaf0df37573fe6942b9c6efb663e97745ce44b40771506851",
    "web/vendor/cordis/src/events.ts":
        "e3eaebacf26aeecae05715146b7e300a5d04a8973e107a5d2fcd67dd343be13d",
    "web/vendor/cordis/src/fiber.ts":
        "5f3d736c4f0644053557649357e4e993da6822fe5acfcd14d98b01c57acd690a",
    "web/vendor/cordis/src/logger.ts":
        "489ae3d303c75cc740741a3311792756c2c0ae1b5b1bbe4644685742d2fc7ea2",
    "web/vendor/cordis/src/reflect.ts":
        "91b23ff87b89a93ae6b9adf51da9b941cb979782782854ca234df112c3f3fa09",
    "web/vendor/cordis/src/registry.ts":
        "da1b281fb9e6393c92e9bec75441a5f844804eec68484c771dae98c614d795e2",
    "web/vendor/cordis/src/service.ts":
        "841f44f11f369f3fadd50b7cf69a30441bb8285f26b2f76c06efc1ce3fc88181",
    "web/vendor/cordis/src/utils.ts":
        "302b2cc00df92cb3b91cd29fc1f8627730d65f4bd0f5614505f01c4ad16767af",
    # Translate nested entries, reload and isolation onto the new lifecycle. Preserve overlay and literal fixes.
    "web/packages/boot/hmr/src/index.ts":
        "ab2f530d5743b1a70810d250044db00c9c44222a5d2f1d49b3e592f619c98dbe",
    "web/vendor/include/src/index.ts":
        "5aa13bf4eda5c0eaa33367010b4078dc33aa2956388f20e8d0feed0f7208cab3",
    "web/vendor/loader/src/config/entry.ts":
        "115e8d051e22230941aa3dae19d41a90bf1efaf9603ef9ae551bf19e23c3d1d5",
    "web/vendor/loader/src/config/group.ts":
        "546747b51d8f25abb3746d47c3a1c185fabc49be1aea99341b15d1db5226d65b",
    "web/vendor/loader/src/config/isolate.ts":
        "17e520322e9e9e1ae4d1336119691c320ba4d593ffc9a9812e2a0b1beec84a30",
    "web/vendor/loader/src/config/utils.ts":
        "7d43cf8ef77f4897742d167c9cb7d21070eb58bb9c05167aeb34b00bfdcca585",
    "web/vendor/loader/src/index.ts":
        "6faad8f11209a2912c9feec31b75324e88fa11678ff17273136ea8406db4f03c",
    # Settle each timer waiter and drop calls after owner disposal.
    "web/vendor/timer/src/index.ts":
        "74ae52800527a3534170e8981cc723c788ca8bd7612f92a28ae7760ca9587a41",
}


def digest(name):
    file = ROOT / name
    if file.is_symlink() or not file.resolve().is_relative_to(ROOT) or not file.is_file():
        raise ValueError(f"Missing or unexpected path: {name}")
    return hashlib.sha256(file.read_bytes()).hexdigest()


def check():
    if digest("upstream.json") != "bb04a54636ae5ff150635c1fa0b49621fa4e2ee139589a28a4c0a90fd0993c43":
        raise ValueError("Review the upstream inventory change before accepting it.")
    pin = json.loads((ROOT / "upstream.json").read_bytes())
    if pin["repository"] != "xnoetic/longe-legacy" or pin["commit"] != "7d9f6a6c78c72ac2d0db4843995c2861809e18a4":
        raise ValueError("Unexpected legacy source.")
    entries = pin["files"]
    if len(entries) != 581:
        raise ValueError("Incomplete import.")
    actual = {name: digest(name) for name in entries}
    changes = {name: value for name, value in actual.items() if value != entries[name]}
    if changes != REVIEWED:
        raise ValueError(f"Unreviewed runtime difference: {sorted(changes.items() ^ REVIEWED.items())}")
    if digest("parity/dsh.json") != "5c958d239ca68575f3154319c5ffbe02f98e5856378fdb4afd12ea80eceb8e4f":
        raise ValueError("Unexpected DSH inventory.")
    spec = "web/tests/dsh/upstream.json"
    if digest(spec) != "34d25b1b7b0c9cf582bbe9d4c57a992990b28fb3d553aff5ad36014ca7ea2722":
        raise ValueError("Unexpected DSH specifications.")
    manifest = json.loads((ROOT / spec).read_bytes())
    if manifest["commit"] != "bb6cdc38265d7e445b9ae6e18ff025cc918a9b87" or len(manifest["files"]) != 8:
        raise ValueError("Incomplete DSH specifications.")
    for name, oid in manifest["files"].items():
        file = (ROOT / spec).parent / name
        if file.is_symlink() or not file.resolve().is_relative_to(ROOT):
            raise ValueError(f"Unexpected DSH path: {name}")
        data = file.read_bytes()
        if hashlib.sha1(f"blob {len(data)}\0".encode() + data).hexdigest() != oid:
            raise ValueError(f"Changed DSH reference: {name}")
    # A new model must be imported by the build, not just kept in the source directory.
    model_dir = ROOT / "formal/lean"
    imports = (model_dir / "LongeFormal.lean").read_text().splitlines()
    expected = sorted("import LongeFormal.Cordis." + p.stem for p in
                      (model_dir / "LongeFormal/Cordis").glob("*.lean"))
    if len(expected) != 17 or sorted(imports) != expected:
        raise ValueError("Incomplete set of Cordis Lean models.")
    print(f"{len(entries)} legacy files, {len(entries)-len(changes)} unchanged, "
          f"{len(changes)} reviewed differences, {len(expected)} model roots.")


if __name__ == "__main__":
    check()
