"""#281. Offline unit tests for build/review-alma.py ledger checks and drift detection."""
from __future__ import annotations

import importlib.util
import json
from pathlib import Path
import shutil
import subprocess
import sys
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
SCRIPT = ROOT / "build/review-alma.py"

SPEC = importlib.util.spec_from_file_location("review_alma", SCRIPT)
assert SPEC and SPEC.loader
REVIEW_ALMA = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(REVIEW_ALMA)


class AlmaReviewTests(unittest.TestCase):
    def test_current_repo_ledger_check_passes(self):
        proc = subprocess.run(
            [sys.executable, "-B", str(SCRIPT), "--check"],
            cwd=ROOT,
            capture_output=True,
            text=True,
        )
        self.assertEqual(proc.returncode, 0, proc.stderr)
        self.assertIn("Alma ledger ok:", proc.stdout)
        self.assertIn("THIRD-PARTY-NOTICES.md verified", proc.stdout)

        errors, summary = REVIEW_ALMA.check_ledger(ROOT)
        self.assertEqual(errors, [])
        self.assertEqual(summary["files"], 61)
        self.assertEqual(summary["watchedDirectories"], 13)

    def test_check_detects_mismatched_blob_missing_notice_and_unattributed_port(self):
        with TemporaryDirectory() as tmp:
            temp_root = Path(tmp)
            (temp_root / "docs").mkdir(parents=True)
            (temp_root / "tests/alma").mkdir(parents=True)
            shutil.copy2(ROOT / "docs/alma-reference.md", temp_root / "docs/alma-reference.md")
            shutil.copy2(ROOT / "tests/alma/baselines.json", temp_root / "tests/alma/baselines.json")
            shutil.copy2(ROOT / "THIRD-PARTY-NOTICES.md", temp_root / "THIRD-PARTY-NOTICES.md")
            baseline_file = temp_root / "tests/alma/baselines.json"
            data = json.loads(baseline_file.read_text(encoding="utf-8"))
            for row in data["files"]:
                for target in row.get("portedTargets", []):
                    self.assertTrue(REVIEW_ALMA.is_safe_rel_path(target))
                    (temp_root / target).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(ROOT / target, temp_root / target)
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertEqual(errors, [])

            # Include registered ports so only the deliberately damaged fixture fails.
            manifest = json.loads((ROOT / "tests/alma/baselines.json").read_text(encoding="utf-8"))
            for entry in manifest["files"]:
                for target in entry["portedTargets"]:
                    (temp_root / target).parent.mkdir(parents=True, exist_ok=True)
                    shutil.copy2(ROOT / target, temp_root / target)

            # 1) Tampered blob SHA in docs/alma-reference.md must fail
            doc = temp_root / "docs/alma-reference.md"
            original_doc = doc.read_text(encoding="utf-8")
            doc.write_text(
                original_doc.replace(
                    "16dbc61b554d07f47efaf015c034f3d7aa1d8c57",
                    "0000000000000000000000000000000000000000",
                    1,
                ),
                encoding="utf-8",
            )
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertTrue(any("blob 摘要不一致" in e for e in errors), errors)
            doc.write_text(original_doc, encoding="utf-8")

            # A status that differs between the page and the manifest must fail
            doc.write_text(original_doc.replace("实现中（PR #293", "待开工（PR #293", 1), encoding="utf-8")
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertTrue(any("状态不一致" in e for e in errors), errors)
            doc.write_text(original_doc, encoding="utf-8")

            # 2) Missing THIRD-PARTY-NOTICES.md must fail
            (temp_root / "THIRD-PARTY-NOTICES.md").unlink()
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertTrue(any("THIRD-PARTY-NOTICES.md" in e for e in errors), errors)
            shutil.copy2(ROOT / "THIRD-PARTY-NOTICES.md", temp_root / "THIRD-PARTY-NOTICES.md")

            # 3) Ported target missing MIT header must fail
            ported_file = temp_root / "tests/alma/ported_sample.txt"
            ported_file.write_text("// no attribution here\n", encoding="utf-8")
            for row in data["files"]:
                if row["path"] == "electron/refusedParamsFallback.ts":
                    row["portedTargets"] = ["tests/alma/ported_sample.txt"]
                    break
            baseline_file.write_text(json.dumps(data, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertTrue(any("缺少上游永久链接" in e for e in errors), errors)
            self.assertTrue(any("缺少 MIT 许可声明" in e for e in errors), errors)

            # A bare upstream path without the pinned permalink is not attribution
            ported_file.write_text("// electron/refusedParamsFallback.ts (MIT)\n", encoding="utf-8")
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertTrue(any("缺少上游永久链接" in e for e in errors), errors)

            # Adding proper permalink + MIT header makes it pass
            ported_file.write_text(
                "// Ported from https://github.com/yetone/alma/blob/5e3ffa4251efebffe32a1e52a1af7836df50fbcd/electron/refusedParamsFallback.ts (MIT)\n",
                encoding="utf-8",
            )
            errors, _ = REVIEW_ALMA.check_ledger(temp_root)
            self.assertEqual(errors, [])

    def test_compare_tree_reports_real_e5e84ba58_to_5e3ffa42_drift_and_additions(self):
        # Construct an offline baseline representing the real e5e84ba58 pin (before 5e3ffa42 additions),
        # using the verified initialPinBlob values recorded in tests/alma/baselines.json.
        current = json.loads((ROOT / "tests/alma/baselines.json").read_text(encoding="utf-8"))
        initial_sha = current["initialPin"]["sha"]
        target_sha = current["reviewBaseline"]["sha"]

        old_files = []
        for row in current["files"]:
            if row["initialPinBlob"] is None:
                continue
            old_files.append(
                {
                    **row,
                    "sha": initial_sha,
                    "blob": row["initialPinBlob"],
                }
            )
        # Add one synthetic tracked file to also prove deletion detection
        old_files.append(
            {
                "path": "electron/removed-legacy-guard.ts",
                "sha": initial_sha,
                "blob": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "initialPinBlob": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                "license": "MIT",
                "borrowing": "只借思路",
                "issues": [281],
                "status": "待开工",
                "portedTargets": [],
            }
        )
        old_manifest = {
            **current,
            "reviewBaseline": {"sha": initial_sha, "date": "2026-12-25"},
            "files": old_files,
        }

        # Target tree mirrors the real 5e3ffa42 blobs for all current files (including newly added
        # refusedParamsFallback.ts and postmortem/569-a-gateway-refused-what-alma-added.md),
        # plus one pre-existing untracked file in electron/ to verify --base-tree filters noise.
        base_tree = {
            "sha": initial_sha,
            "truncated": False,
            "tree": [
                {"path": "LICENSE", "type": "blob", "sha": current["licenseBlob"]},
                *[
                    {"path": row["path"], "type": "blob", "sha": row["blob"]}
                    for row in old_files
                ],
                {"path": "electron/preexisting-unrelated.ts", "type": "blob", "sha": "cccccccccccccccccccccccccccccccccccccccc"},
            ],
        }
        target_tree = {
            "sha": target_sha,
            "truncated": False,
            "tree": [
                {"path": "LICENSE", "type": "blob", "sha": current["licenseBlob"]},
                *[
                    {"path": row["path"], "type": "blob", "sha": row["blob"]}
                    for row in current["files"]
                ],
                {"path": "electron/preexisting-unrelated.ts", "type": "blob", "sha": "cccccccccccccccccccccccccccccccccccccccc"},
                # Unwatched directory addition should be ignored
                {"path": "ios-native/UnwatchedView.swift", "type": "blob", "sha": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"},
            ],
        }

        with TemporaryDirectory() as tmp:
            old_baseline_path = Path(tmp) / "old-baselines.json"
            base_tree_path = Path(tmp) / "tree-e5e84ba58.json"
            tree_path = Path(tmp) / "tree-5e3ffa42.json"
            old_baseline_path.write_text(json.dumps(old_manifest, ensure_ascii=False, indent=2), encoding="utf-8")
            base_tree_path.write_text(json.dumps(base_tree, ensure_ascii=False, indent=2), encoding="utf-8")
            tree_path.write_text(json.dumps(target_tree, ensure_ascii=False, indent=2), encoding="utf-8")

            proc = subprocess.run(
                [
                    sys.executable,
                    "-B",
                    str(SCRIPT),
                    "--baseline",
                    str(old_baseline_path),
                    "--base-tree",
                    str(base_tree_path),
                    "--compare-tree",
                    str(tree_path),
                    "--json",
                ],
                cwd=ROOT,
                capture_output=True,
                text=True,
            )
            self.assertEqual(proc.returncode, 0, proc.stderr)
            report = json.loads(proc.stdout)

        changed_paths = {row["path"] for row in report["changed"]}
        self.assertEqual(
            changed_paths,
            {
                "docs/lead.md",
                "electron/turn-skill-gate.ts",
                "server-go/internal/support/defense.go",
                "server-go/internal/turns/dsml.go",
                "server-go/internal/turns/runner.go",
            },
        )
        deleted_paths = {row["path"] for row in report["deleted"]}
        self.assertEqual(deleted_paths, {"electron/removed-legacy-guard.ts"})

        added_paths = {row["path"] for row in report["addedInWatchedDirs"]}
        self.assertIn("electron/refusedParamsFallback.ts", added_paths)
        self.assertIn("electron/refusedParamsFallback.test.ts", added_paths)
        self.assertIn("postmortem/569-a-gateway-refused-what-alma-added.md", added_paths)
        self.assertIn("postmortem/588-image-sent-while-replying-never-reaches-the-model.md", added_paths)
        self.assertNotIn("electron/preexisting-unrelated.ts", added_paths)
        self.assertNotIn("ios-native/UnwatchedView.swift", added_paths)

        same_topic_paths = {row["path"] for row in report["sameTopicAdded"]}
        self.assertIn("electron/refusedParamsFallback.ts", same_topic_paths)

    def test_compare_tree_rejects_truncated_tree(self):
        manifest = json.loads((ROOT / "tests/alma/baselines.json").read_text(encoding="utf-8"))
        with self.assertRaises(ValueError):
            REVIEW_ALMA.compare_tree(manifest, {"sha": "abc", "truncated": True, "tree": []})


if __name__ == "__main__":
    unittest.main()
