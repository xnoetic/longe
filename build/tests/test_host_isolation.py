"""Regression tests for build/check-host-isolation.py (#111: host/ never reaches runtime/reuse/)."""
from __future__ import annotations

import importlib.util
from pathlib import Path
import sys
import tempfile
import unittest

ROOT = Path(__file__).resolve().parents[2]
SPEC = importlib.util.spec_from_file_location("check_host_isolation", ROOT / "build/check-host-isolation.py")
MOD = importlib.util.module_from_spec(SPEC)
assert SPEC and SPEC.loader
sys.modules[SPEC.name] = MOD
SPEC.loader.exec_module(MOD)


def project(path: Path, *references: str) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    items = "".join(f'<ProjectReference Include="{ref}" />' for ref in references)
    path.write_text(f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{items}</ItemGroup></Project>\n')


class HostIsolationTests(unittest.TestCase):
    def tree(self) -> Path:
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        project(root / "runtime/reuse/src/Old/Old.csproj")
        project(root / "runtime/lib/Lib/Lib.csproj")
        return root

    def test_repository_passes(self):
        result = MOD.check()
        self.assertTrue(result["pass"], result)
        self.assertTrue(result["hostProjects"])

    def test_direct_reference_fails(self):
        root = self.tree()
        project(root / "host/App/App.csproj", "../../runtime/reuse/src/Old/Old.csproj")
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["to"], "runtime/reuse/src/Old/Old.csproj")

    def test_transitive_reference_with_backslashes_fails(self):
        root = self.tree()
        project(root / "host/App/App.csproj", "..\\..\\runtime\\lib\\Lib\\Lib.csproj")
        project(root / "runtime/lib/Lib/Lib.csproj", "..\\..\\reuse\\src\\Old\\Old.csproj")
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["from"], "runtime/lib/Lib/Lib.csproj")

    def test_directory_build_props_is_followed(self):
        root = self.tree()
        project(root / "host/App/App.csproj")
        (root / "host/Directory.Build.props").write_text(
            '<Project><Import Project="$(MSBuildThisFileDirectory)../runtime/reuse/Directory.Build.props" /></Project>\n')
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["kind"], "Import")

    def test_unexpanded_property_fails_closed(self):
        root = self.tree()
        project(root / "host/App/App.csproj", "$(SomewhereElse)/Old.csproj")
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(len(result["unresolved"]), 1)

    def test_generated_build_output_is_ignored(self):
        root = self.tree()
        project(root / "host/App/App.csproj")
        generated = root / "host/App/obj/App.csproj.nuget.g.targets"
        generated.parent.mkdir(parents=True)
        generated.write_text('<Project><Import Project="$(NuGetPackageRoot)x/1.0.0/build/x.targets" /></Project>\n')
        project(root / "host/App/bin/Debug/Copy.csproj", "../../../../runtime/reuse/src/Old/Old.csproj")
        result = MOD.check(root)
        self.assertTrue(result["pass"], result)
        self.assertEqual(result["hostProjects"], ["host/App/App.csproj"])

    def test_clean_tree_passes(self):
        root = self.tree()
        project(root / "host/App/App.csproj", "../../runtime/lib/Lib/Lib.csproj")
        result = MOD.check(root)
        self.assertTrue(result["pass"], result)
        self.assertEqual(result["filesVisited"], 2)


if __name__ == "__main__":
    unittest.main()
