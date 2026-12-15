#!/usr/bin/env python3
"""M3 #39: recompute the source and licence inventory in tests/m3/sources.json.

Without arguments the script only checks what is in this repository: the bundled skill drafts
must match their recorded digests. With --legacy and --xp it also reads the pinned commits of
the old repository and of XP from local clones (git objects only, no network) and compares the
blob ids. --write refreshes the file after a reviewed change. Nothing here downloads content or
decides a licence: unclear items stay excluded until the owner rules (workbench question 8).
"""
from __future__ import annotations

import argparse
import hashlib
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1]
INVENTORY = ROOT / "tests/m3/sources.json"
LEGACY_COMMIT = "7d9f6a6c78c72ac2d0db4843995c2861809e18a4"
XP_COMMIT = "ffe1fca4172f0940d347b7b47f0cb6856b7ffd04"

# Files the reuse table in docs/m3-reference.md talks about. Paths are fixed so the review can be
# repeated; add a path here before citing it.
LEGACY_FILES = [
    "LICENSE",
    "src/Longe.Skill/Longe.Skill.csproj",
    *(f"src/Longe.Skill/{name}.cs" for name in (
        "LocalSkillConfig", "LocalSkillProvider", "ScopedSkillRuntimeCatalog", "SkillCatalogView",
        "SkillContent", "SkillDiscoveryDiagnostic", "SkillDocument", "SkillHistory", "SkillModel",
        "SkillPlugin", "SkillProjections", "SkillRegistry", "SkillTurnResources")),
    *(f"tests/Longe.Skill.Tests/{name}.cs" for name in (
        "ScopedSkillRuntimeCatalogTests", "SkillAuthorityTests", "SkillContentTests",
        "SkillResumeRecoveryTests", "SkillSourceRevisionTests", "LocalSkillBoundaryTests")),
    "web/packages/client/ui-layout/package.json",
    "web/packages/client/ui-layout/src/client/index.ts",
    "web/packages/client/ui-layout/src/client/window-views.ts",
    "web/packages/client/ui-layout/tests/window-hosting.client.spec.ts",
    "web/packages/client/ui-dockkit/package.json",
    "web/packages/client/ui-dockkit/src/engine/controller.ts",
    "web/packages/client/ui-dockkit/tests/controller.client.spec.ts",
    "src/Longe.Session.Projection.Runtime/SessionProjectionCachePlugin.cs",
    "src/Longe.Session.Projection.Runtime/SessionProjectionCache.cs",
    "tests/Longe.Session.Projection.Tests/Issue128CacheDisposalTests.cs",
]

# What the published XP site is built from at the pinned commit (site.config.json collections,
# methodPages and public assets). Readable online, but the repository carries no licence file.
XP_PUBLISHED = [
    "docs-site/site.config.json",
    "docs-site/method-publish.json",
    "docs-site/content/process/index.md",
    "docs-site/content/process/method-stages.md",
    "docs-site/content/process/change-flow.md",
    "docs-site/content/method/index.md",
    "docs-site/content/method/overview.md",
    "docs-site/content/method/development-discipline.md",
    "docs-site/content/method/semantic-package.md",
    "docs-site/diagrams/specs/process/method-stages.json",
    "docs-site/diagrams/specs/process/change-steps.json",
    "docs-site/public/assets/diagrams/process-method-stages.svg",
    "docs-site/public/assets/diagrams/process-change-steps.svg",
    "docs-site/src/pages/Home.tsx",
]

# Never packaged, whatever the licence ruling: engineering material, unpublished method notes and
# anything naming another project. Patterns are matched against repository paths.
XP_EXCLUDED = [
    {"pattern": "method/delivery.md", "reason": "发布配置删去了这一页的入口，内容涉及许可与发行"},
    {"pattern": "method/ownership.md", "reason": "未列入 methodPages，未发布"},
    {"pattern": "method/project-baseline.md", "reason": "未列入 methodPages，未发布"},
    {"pattern": "method/references/**", "reason": "未发布，含其他项目的评审材料"},
    {"pattern": "samples/**", "reason": "工程样例与运行记录，不是教程"},
    {"pattern": "skills/**", "reason": "工程技能，不是教程，按 D-10 另行审查"},
    {"pattern": "delivery/**", "reason": "交付工程资料"},
    {"pattern": "resources/**", "reason": "工程资源，随 XP 源码维护"},
    {"pattern": "docs-site/dist/**", "reason": "构建产物，以源文件为准"},
]

SKILLS = sorted((ROOT / ".agents/skills").glob("longe-*/SKILL.md"))


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def blobs(repo: Path, commit: str, paths: list[str]) -> list[dict]:
    rows = []
    for path in paths:
        out = subprocess.run(["git", "-C", str(repo), "rev-parse", f"{commit}:{path}"],
                             capture_output=True, text=True)
        if out.returncode != 0:
            raise SystemExit(f"missing at {commit[:8]}: {path}")
        rows.append({"path": path, "blob": out.stdout.strip()})
    return rows


def skills() -> list[dict]:
    return [{"path": str(p.relative_to(ROOT)), "sha256": sha256(p)} for p in SKILLS]


def build(legacy: Path, xp: Path) -> dict:
    return {
        "version": 1,
        "legacy": {"repository": "xnoetic/longe-legacy", "commit": LEGACY_COMMIT, "license": "MIT",
                   "files": blobs(legacy, LEGACY_COMMIT, LEGACY_FILES)},
        "xp": {"repository": "xnoetic/xnoetic-platform", "commit": XP_COMMIT,
               "site": "https://docs.xnoetic.com/xnoetic-platform/",
               "license": None, "redistribution": "unclear",
               "packable": [],
               "published": blobs(xp, XP_COMMIT, XP_PUBLISHED),
               "excluded": XP_EXCLUDED},
        "skills": skills(),
    }


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--legacy", type=Path)
    parser.add_argument("--xp", type=Path)
    parser.add_argument("--write", action="store_true")
    args = parser.parse_args()
    recorded = json.loads(INVENTORY.read_text(encoding="utf-8"))
    if recorded["skills"] != skills():
        print("bundled skill drafts changed; review and refresh tests/m3/sources.json", file=sys.stderr)
        if not args.write:
            return 1
    if not (args.legacy and args.xp):
        if args.write:
            parser.error("--write needs --legacy and --xp")
        print(f"ok: {len(recorded['skills'])} skills match; source blobs not rechecked (no --legacy/--xp)")
        return 0
    fresh = build(args.legacy, args.xp)
    if args.write:
        INVENTORY.write_text(json.dumps(fresh, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
        print("written", INVENTORY.relative_to(ROOT))
        return 0
    if fresh != recorded:
        print("inventory differs from the pinned commits; review the diff with --write", file=sys.stderr)
        return 1
    print(f"ok: {len(fresh['legacy']['files'])} legacy files, {len(fresh['xp']['published'])} XP files")
    return 0


if __name__ == "__main__":
    sys.exit(main())
