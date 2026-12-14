"""W02. Verify the frozen sources without contacting upstream or reading an old checkout."""
from hashlib import sha1
import json
from pathlib import Path
import re
import unittest

ROOT = Path(__file__).resolve().parents[2]
LOCK = ROOT / "tests/workbench/baselines.json"
DATA = json.loads(LOCK.read_bytes())


def oid(path):
    data = (ROOT / path).read_bytes()
    return sha1(b"blob " + str(len(data)).encode() + b"\0" + data).hexdigest()


class ReferenceLock(unittest.TestCase):
    def test_matrix_and_dependency_review_are_complete(self):
        self.assertEqual(DATA["version"], 1)
        self.assertEqual(DATA["legacy"], "7d9f6a6c78c72ac2d0db4843995c2861809e18a4")
        self.assertEqual(DATA["dsh"], "bb6cdc38265d7e445b9ae6e18ff025cc918a9b87")
        self.assertNotEqual(DATA["legacyBehavior"], DATA["dsh"])
        self.assertEqual([len(DATA[k]) for k in ("roots", "existing", "indirect", "projects",
                         "webPackages", "localStorage", "legacyFiles", "dshFiles")],
                         [18, 3, 23, 44, 68, 30, 94, 54])
        self.assertEqual(set(DATA["projects"]),
                         set(DATA["roots"]) | set(DATA["existing"]) | set(DATA["indirect"]))
        for project, item in DATA["projects"].items():
            if project not in DATA["roots"]:
                self.assertTrue(item["referencedBy"])
            self.assertTrue(set(item["referencedBy"]).issubset(DATA["projects"]))
            self.assertRegex(item["tree"], r"^[0-9a-f]{40}$")
            self.assertRegex(item["project"], r"^[0-9a-f]{40}$")
        for key in ("legacyFiles", "dshFiles", "webPackages"):
            for path, file in DATA[key].items():
                self.assertNotIn("..", Path(path).parts)
                self.assertFalse(Path(path).is_absolute())
                self.assertRegex(file, r"^[0-9a-f]{40}$")

        cases = DATA["comparisons"]
        self.assertEqual([row["id"] for row in cases], [f"A{i:02d}" for i in range(1, 15)])
        self.assertEqual([row["owner"] for row in cases], [22,25,25,24,25,26,26,27,25,21,25,27,21,20])
        for row in cases:
            self.assertGreaterEqual(len(row["sources"]), 2)
            self.assertTrue(any("/tests/" in name for name in row["sources"]))
            for name in row["sources"]:
                self.assertIn(name.split("#")[0], DATA["dshFiles"])
            self.assertTrue(re.search(r"T[01][0-9]", row["expected"]))

    def test_all_comparisons_have_their_original_suites_and_paired_oracles(self):
        reference = ROOT / "tests/workbench/reference"
        inputs = json.loads((reference.parent / "paired.json").read_bytes())
        suites = json.loads((reference / "counts.longe.json").read_bytes())
        self.assertEqual(list(inputs), [row["id"] for row in DATA["comparisons"]])
        self.assertEqual(set(suites), {path.split("#")[0] for row in DATA["comparisons"]
                                      for path in row["sources"] if "/tests/" in path})
        self.assertEqual((len(suites), sum(suites.values())), (25, 644))
        for row in inputs.values():
            self.assertTrue(row["input"])
            self.assertTrue(row["facts"])
        packages = json.loads((reference / "package-lock.json").read_bytes())["packages"]
        self.assertEqual(packages[""]["dependencies"], json.loads((reference / "package.json").read_bytes())["dependencies"])
        for path, package in packages.items():
            if path:
                self.assertTrue(package["resolved"].startswith("https://registry.npmjs.org/"))
                self.assertTrue(package["integrity"].startswith("sha512-"))

    def test_legacy_unchanged_and_storage_not_forked(self):
        mappings = {
            "LICENSE": "runtime/workbench/Longe.Agent/Legacy/LICENSE",
            "src/Longe.Core.Contracts/SurrogateSafeClip.cs": "runtime/workbench/Longe.Agent/Legacy/SurrogateSafeClip.cs",
            "tests/Longe.Core.Session.Tests/SurrogateSafeClipTests.cs":
                "tests/Longe.Agent.Tests/Legacy/SurrogateSafeClipTests.cs",
        }
        for src, dest in mappings.items():
            self.assertEqual(oid(dest), DATA["legacyFiles"][src], src)
        for name, digest in DATA["localStorage"].items():
            self.assertEqual(oid("runtime/cordis/" + name), digest, name)

    def test_dsh_unchanged_and_test_only(self):
        for name in ("LICENSE", "packages/util/output-retention/src/index.ts",
                     "packages/util/output-retention/tests/output-retention.spec.ts"):
            self.assertEqual(oid("tests/workbench/dsh/" + name), DATA["dshFiles"][name])
        self.assertNotIn("tests/workbench", (ROOT / "runtime/workbench/Longe.Agent/Longe.Agent.csproj").read_text())
