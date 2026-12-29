"""Check local documentation links and the XP board's source. No network."""
import json
import re
from pathlib import Path
from urllib.parse import unquote

root = Path(__file__).resolve().parents[1]
files = [*root.glob("docs/**/*.md"), *root.glob("semantics/**/*.md"),
         root / "README.md", root / "AGENTS.md", root / "THIRD-PARTY-NOTICES.md",
         root / "board/README.md", root / "docs-site/README.md",
         root / "delivery/README.md", root / "web/README.md", root / "runtime/cordis/README.md",
         root / "runtime/reuse/README.md",
         *root.glob("apps/*/README.md"), *root.glob("tools/*/README.md")]
links = 0
for file in files:
    src = file.read_text()
    if not src.startswith("# ") or src.count("```") % 2:
        raise SystemExit(f"Invalid heading or unclosed fence: {file}")
    prose = re.sub(r"```.*?```", "", src, flags=re.S)
    prose = re.sub(r"`[^`\n]+`", "", prose)
    for href in re.findall(r"\]\(([^)\s]+)\)", prose):
        if href.startswith(("https://", "#")):
            continue
        target = (file.parent / unquote(href.split("#")[0])).resolve()
        if not target.is_relative_to(root) or not target.exists():
            raise SystemExit(f"Missing local link: {file}: {href}")
        links += 1
for file in root.glob("semantics/**/*.json"):
    json.loads(file.read_bytes())
decisions = (root / "semantics/decisions.md").read_text()
if any(f"D-{i} " not in decisions for i in range(1, 12)):
    raise SystemExit("Missing XP decisions through D-11")
print(f"Project docs: {len(files)} files, {links} local links")
