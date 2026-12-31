"""Regression tests for build/check-host-isolation.py (#111, #121: nothing outside runtime/reuse/ reaches it)."""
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


def project(path: Path, *references: str, items: str = "") -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    refs = "".join(f'<ProjectReference Include="{ref}" />' for ref in references)
    path.write_text(f'<Project Sdk="Microsoft.NET.Sdk"><ItemGroup>{refs}{items}</ItemGroup></Project>\n')


class HostIsolationTests(unittest.TestCase):
    def tree(self) -> Path:
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        root = Path(folder.name)
        project(root / "runtime/reuse/src/Old/Old.csproj")
        (root / "runtime/reuse/src/Old/Shared.cs").write_text("class Shared {}\n")
        project(root / "runtime/lib/Lib/Lib.csproj")
        return root

    def test_repository_passes(self):
        result = MOD.check()
        self.assertTrue(result["pass"], result)
        self.assertTrue(result["hostProjects"])
        self.assertIn("build/PrepareBundledApp/PrepareBundledApp.csproj", result["projects"])

    def test_direct_reference_fails(self):
        root = self.tree()
        project(root / "host/App/App.csproj", "../../runtime/reuse/src/Old/Old.csproj")
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["to"], "runtime/reuse/src/Old/Old.csproj")

    def test_command_helper_cannot_include_or_link_the_quarantined_copy(self):
        root = self.tree()
        project(root / "host/App/App.csproj")
        native = root / "runtime/workbench/Longe.Agent/native"
        native.mkdir(parents=True)
        launcher, header = native / "longe-command.c", native / "command-sandbox.h"
        launcher.write_text('#include <sys/stat.h>\n#include "command-sandbox.h"\n')
        self.assertFalse(MOD.check(root)["pass"])
        header.write_text("// approved local backend\n")
        self.assertTrue(MOD.check(root)["pass"])
        header.write_text('#include "../../../reuse/src/Old/Shared.cs"\n')
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["kind"], "native include")
        header.write_text("#include INDIRECT_BACKEND\n")
        self.assertFalse(MOD.check(root)["pass"])
        header.unlink()
        header.symlink_to(root / "runtime/reuse/src/Old/Shared.cs")
        self.assertFalse(MOD.check(root)["pass"])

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

    # #121: linked sources, other items and assembly references are paths into runtime/reuse/ too.

    def test_linked_source_fails_and_names_file_and_path(self):
        root = self.tree()
        project(root / "host/App/App.csproj",
                items='<Compile Include="..\\..\\runtime\\reuse\\src\\Old\\Shared.cs" Link="Shared.cs" />')
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"], [{
            "from": "host/App/App.csproj", "kind": "Compile",
            "reference": "..\\..\\runtime\\reuse\\src\\Old\\Shared.cs", "to": "runtime/reuse/src/Old/Shared.cs"}])

    def test_hint_path_fails(self):
        root = self.tree()
        project(root / "host/App/App.csproj", items=(
            '<Reference Include="Old"><HintPath>..\\..\\runtime\\reuse\\src\\Old\\bin\\Debug\\net10.0\\Old.dll'
            '</HintPath></Reference>'))
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["kind"], "Reference HintPath")
        self.assertEqual(result["references"][0]["to"], "runtime/reuse/src/Old/bin/Debug/net10.0/Old.dll")

    def test_other_item_kinds_fail(self):
        for kind in ("Content", "None", "EmbeddedResource", "Analyzer", "AdditionalFiles"):
            with self.subTest(kind=kind):
                root = self.tree()
                project(root / "host/App/App.csproj",
                        items=f'<{kind} Include="../../runtime/reuse/src/Old/Shared.cs" />')
                result = MOD.check(root)
                self.assertFalse(result["pass"])
                self.assertEqual(result["references"][0]["kind"], kind)

    def test_project_outside_host_fails(self):
        root = self.tree()
        project(root / "host/App/App.csproj")
        project(root / "build/PrepareBundledApp/PrepareBundledApp.csproj", "../../runtime/reuse/src/Old/Old.csproj")
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual(result["references"][0]["from"], "build/PrepareBundledApp/PrepareBundledApp.csproj")

    def test_solution_entries_fail(self):
        for name, text in (
                ("All.slnx", '<Solution><Project Path="runtime/reuse/src/Old/Old.csproj" /></Solution>\n'),
                ("All.sln", 'Project("{FAE04EC0-301F-11D3-BF4B-00C04F79EFBC}") = "Old", '
                            '"runtime\\reuse\\src\\Old\\Old.csproj", "{8E1F0D6C-0000-4000-8000-000000000001}"\n'
                            'EndProject\n')):
            with self.subTest(name=name):
                root = self.tree()
                project(root / "host/App/App.csproj")
                (root / name).write_text(text)
                result = MOD.check(root)
                self.assertFalse(result["pass"])
                self.assertEqual((result["references"][0]["from"], result["references"][0]["kind"]), (name, "Solution"))

    def test_wildcards_fail_when_they_can_match_under_reuse(self):
        for pattern, passes in (("../../runtime/reuse/src/**/*.cs", False), ("../../runtime/**/*.cs", False),
                                ("../../runtime/re*/src/Old/*.cs", False), ("../../runtime/lib/**/*.json", True),
                                ("../../runtime/*.cs", True)):
            with self.subTest(pattern=pattern):
                root = self.tree()
                project(root / "host/App/App.csproj", items=f'<Compile Include="{pattern}" />')
                self.assertEqual(MOD.check(root)["pass"], passes)

    def test_properties_expand_or_stay_unknown_without_false_positives(self):
        for include, passes in (("$(MSBuildProjectDirectory)/../../runtime/reuse/src/Old/Shared.cs", False),
                                ("../../runtime/reuse/$(Configuration)/Old.dll", False),
                                ("@(GeneratedFiles)", True), ("$(OutDir)Old.dll", True),
                                ("$(SolutionDir)../reuse/Old.dll", True), ("Gen/%(Filename).cs", True)):
            with self.subTest(include=include):
                root = self.tree()
                project(root / "host/App/App.csproj", items=f'<None Include="{include}" />')
                result = MOD.check(root)
                self.assertEqual(result["pass"], passes, result)
                self.assertEqual(result["unresolved"], [])

    def test_conditions_and_commands_are_read(self):
        root = self.tree()
        (root / "host/App/App.csproj").parent.mkdir(parents=True)
        (root / "host/App/App.csproj").write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><Target Name="Copy" AfterTargets="Build">'
            '<Exec Command="cp ../../runtime/reuse/src/Old/Shared.cs $(OutDir)" '
            'Condition="Exists(\'../../runtime/reuse/src/Old/Shared.cs\')" /></Target></Project>\n')
        result = MOD.check(root)
        self.assertFalse(result["pass"])
        self.assertEqual({row["kind"] for row in result["references"]}, {"Exec Command", "Exec Condition"})

    def test_dependencies_hidden_folders_and_other_checkouts_are_not_sources(self):
        root = self.tree()
        project(root / "host/App/App.csproj")
        for folder in ("web/node_modules/pkg", "host/.cache", "vendor/other"):
            up = "../" * len(Path(folder).parts)
            project(root / folder / "Copy.csproj", f"{up}runtime/reuse/src/Old/Old.csproj")
        (root / "vendor/other/.git").write_text("gitdir: elsewhere\n")
        result = MOD.check(root)
        self.assertTrue(result["pass"], result)
        self.assertEqual(result["projects"], ["host/App/App.csproj", "runtime/lib/Lib/Lib.csproj"])


if __name__ == "__main__":
    unittest.main()
