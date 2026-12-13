"""#8, #13. Keep upstream hashes distinct from the host's intentional adapters."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "runtime/cordis"
REVIEWED = {
    # Strip friend access for projects outside the runtime.
    "src/Cordis/Cordis.csproj": "992fa2ce1b32ac18978ebadec959882a21ddb466076b039409454f5510788b76",
    # The worker directory is long. Preserve the full random suffix on the Unix socket fixture.
    "tests/Longe.LocalStorage.Tests/RegularFileReaderTests.cs":
        "42d70b1a790cced883828bf8ab9a135868ffc5c916fd2076a5783ead96036e7b",
    # Use the DSH dispatch rules with the existing local service/lifecycle types.
    "web/vendor/cordis/src/events.ts": "e053c0566f9b3474c225cd35220471e5fbe5690e60370b1b5e5e275d1c26dfb0",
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
    if digest("parity/dsh.json") != "289426695e8f21b4d9aa0c4221536c2a2ffcca19b6b82203b76a16c90a72b82b":
        raise ValueError("Unexpected DSH inventory.")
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
