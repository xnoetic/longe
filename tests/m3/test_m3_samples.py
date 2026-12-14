"""M3 #39. Synthetic samples and the source inventory can be checked offline.

Expected results come from the written rule, never from program output. The marker scan is the
resource check named in #39: a synthetic unpublished marker anywhere in the samples or in the
packable list must make it fail.
"""
from __future__ import annotations

import copy
import fnmatch
import hashlib
import json
import re
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
SAMPLES = json.loads((ROOT / "tests/m3/samples.json").read_text(encoding="utf-8"))
SOURCES = json.loads((ROOT / "tests/m3/sources.json").read_text(encoding="utf-8"))


def minutes(clock: str) -> int:
    hours, mins = clock.split(":")
    return int(hours) * 60 + int(mins)


def grid(given: dict, strict: bool) -> dict[str, list[str]]:
    end = minutes(given["previousEnd"])
    out = {}
    for gap in given["gaps"]:
        earliest = end + gap
        out[str(gap)] = ["允许" if (minutes(t) > earliest if strict else minutes(t) >= earliest) else "拒绝"
                         for t in given["times"]]
    return out


def unpublished(value: object, marker: str) -> list[str]:
    """Return every string that carries the synthetic unpublished marker."""
    found = []
    pattern = re.compile(marker)

    def walk(node):
        if isinstance(node, dict):
            for key, item in node.items():
                walk(key)
                walk(item)
        elif isinstance(node, list):
            for item in node:
                walk(item)
        elif isinstance(node, str):
            if pattern.search(node):
                found.append(node)
    walk(value)
    return found


def tutorial_problems(files: dict[str, str]) -> dict[str, list[str]]:
    index = json.loads(files["tutorial/index.json"])
    ids = {c["id"] for c in index["chapters"]}
    missing = [f"tutorial/{c['file']}" for c in index["chapters"] if f"tutorial/{c['file']}" not in files]
    images, links = [], []
    for path, text in files.items():
        if not path.endswith(".md"):
            continue
        base = path.rsplit("/", 1)[0]
        for target in re.findall(r"!\[[^\]]*\]\(([^)]+)\)", text):
            if f"{base}/{target}" not in files:
                images.append(f"{base}/{target}")
        for target in re.findall(r"(?<!!)\[[^\]]*\]\((#[^)]+)\)", text):
            if target[1:] not in ids:
                links.append(target)
    return {"missingFiles": missing, "missingImages": images, "brokenLinks": links}


def sample(name: str) -> dict:
    return next(s for s in SAMPLES["samples"] if s["id"] == name)


class Samples(unittest.TestCase):
    def test_every_sample_names_source_seed_reset_and_expectation(self):
        ids = [s["id"] for s in SAMPLES["samples"]]
        self.assertEqual(len(ids), len(set(ids)))
        self.assertEqual(set(ids), {"meeting-grid", "same-name-workspaces", "v7-to-v8", "approval-orders",
                                    "skill-versions", "broken-tutorial"})
        for item in SAMPLES["samples"]:
            self.assertTrue(item["source"] and item["reset"])
            self.assertEqual(item["seed"], f"./lg data seed m3 {item['id']} --write")
            cases = item.get("cases", [])
            self.assertTrue("expect" in item or (cases and all("expect" in c and c["events"] for c in cases)))

    def test_meeting_grid_follows_the_rule_and_only_two_cells_flip(self):
        item = sample("meeting-grid")
        expected = {k: v for k, v in item["expect"].items() if k in ("0", "10")}
        self.assertEqual(grid(item["given"], strict=False), expected)
        times = item["given"]["times"]
        flipped = [t for n, t in enumerate(times) if expected["0"][n] != expected["10"][n]]
        self.assertEqual(flipped, item["expect"]["flipped"])
        self.assertEqual([t for t in times if t not in flipped], item["expect"]["unchanged"])

    def test_strict_comparison_mutant_is_caught_at_the_endpoints(self):
        item = sample("meeting-grid")
        good, bad = grid(item["given"], strict=False), grid(item["given"], strict=True)
        times = item["given"]["times"]
        differ = [[gap, times[n]] for gap in good for n in range(len(times)) if good[gap][n] != bad[gap][n]]
        self.assertEqual(differ, item["mutant"]["mustDifferAt"])

    def test_same_name_workspaces_do_not_share_text(self):
        item = sample("same-name-workspaces")
        files = item["given"]["files"]
        self.assertEqual({p.split("/", 1)[1] for p in files}, {"semantics/rules.md"})
        for key, root in (("sessionInP", "P/"), ("sessionInQ", "Q/")):
            rule = item["expect"][key]
            self.assertTrue(all(p.startswith(root) for p in rule["reads"]))
            self.assertNotIn(rule["mustNotContain"], "".join(files[p] for p in rule["reads"]))
        self.assertEqual(item["expect"]["crossWrites"], 0)

    def test_stale_preview_never_writes(self):
        item = sample("v7-to-v8")
        path = next(iter(item["given"]["files"]))
        self.assertNotEqual(item["given"]["files"][path], item["given"]["external"][path])
        self.assertEqual((item["expect"]["writes"], item["expect"]["resends"]), (0, 0))

    def test_approval_orders_count_writes_not_bytes(self):
        cases = {c["example"]: c["expect"] for c in sample("approval-orders")["cases"]}
        self.assertEqual(cases["approve-first"]["writes"], 1)
        self.assertEqual(cases["reject-first"]["writes"], 0)
        # Same final bytes as approve-first, so only the write count can tell a redo apart.
        self.assertEqual(cases["duplicate-write"]["file"], cases["approve-first"]["file"])
        self.assertTrue(all(c["resends"] == 0 for c in cases.values()))

    def test_old_skill_sample_points_at_the_bundled_draft(self):
        given = sample("skill-versions")["given"]
        path = ROOT / given["old"]["digestFrom"]
        self.assertIn(f'version: "{given["old"]["version"]}"', path.read_text(encoding="utf-8"))
        self.assertNotEqual(given["old"]["version"], given["new"]["version"])

    def test_broken_tutorial_problems_are_located_without_network(self):
        item = sample("broken-tutorial")
        problems = tutorial_problems(item["given"]["files"])
        for key in ("missingFiles", "missingImages", "brokenLinks"):
            self.assertEqual(problems[key], item["expect"][key])
        self.assertFalse(item["expect"]["accepted"])


class ResourceCheck(unittest.TestCase):
    def test_samples_and_packable_list_carry_no_unpublished_marker(self):
        self.assertEqual(unpublished(SAMPLES["samples"], SAMPLES["marker"]), [])
        self.assertEqual(unpublished(SOURCES["xp"]["packable"], SAMPLES["marker"]), [])

    def test_a_planted_marker_fails_the_check(self):
        planted = copy.deepcopy(SAMPLES["samples"])
        planted[1]["given"]["files"]["P/semantics/rules.md"] += "LONGE-UNPUBLISHED-0a1b2c3d\n"
        self.assertEqual(len(unpublished(planted, SAMPLES["marker"])), 1)


class Inventory(unittest.TestCase):
    def test_bundled_skill_digests_match(self):
        for row in SOURCES["skills"]:
            digest = hashlib.sha256((ROOT / row["path"]).read_bytes()).hexdigest()
            self.assertEqual(digest, row["sha256"], row["path"])
        self.assertEqual(len(SOURCES["skills"]), 3)

    def test_unclear_licence_packages_nothing(self):
        xp = SOURCES["xp"]
        self.assertIsNone(xp["license"])
        self.assertEqual(xp["redistribution"], "unclear")
        self.assertEqual(xp["packable"], [])

    def test_published_and_excluded_do_not_overlap(self):
        patterns = [row["pattern"] for row in SOURCES["xp"]["excluded"]]
        for row in SOURCES["xp"]["published"]:
            self.assertFalse(any(fnmatch.fnmatch(row["path"], p) for p in patterns), row["path"])
        self.assertIn("method/references/**", patterns)

    def test_sources_are_pinned(self):
        self.assertRegex(SOURCES["legacy"]["commit"], r"^[0-9a-f]{40}$")
        self.assertRegex(SOURCES["xp"]["commit"], r"^[0-9a-f]{40}$")
        for row in SOURCES["legacy"]["files"] + SOURCES["xp"]["published"]:
            self.assertRegex(row["blob"], r"^[0-9a-f]{40}$")


if __name__ == "__main__":
    unittest.main()
