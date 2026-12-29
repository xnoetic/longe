import runpy
import unittest
from pathlib import Path

correlate = runpy.run_path(str(Path(__file__).resolve().parents[1] / "apple_link_map.py"))["correlate"]
LOAD = "segname __TEXT vmaddr 0x1000 vmsize 0x800 fileoff 32 cmd LC_MAIN cmdsize 24 entryoff 48"
PUBLIC = "0000000000002800 D _DotNetRuntimeDebugHeader"
MAPPING = ["# Arch: arm64", "0x1010 0xC8 [ 45] _main", "0x1080 0x40 [  1] _Longe_Host_Longe_Host_LocalServer__Error",
           "0x2800 0x20 [ 50] _DotNetRuntimeDebugHeader"]


class AppleLinkMapTests(unittest.TestCase):
    def test_entry_point_and_image_specific_debug_header(self):
        correlate(MAPPING, "arm64", LOAD, PUBLIC)

    def test_stale_or_incomplete_map_is_rejected(self):
        for lines, arch, commands, symbols in [
                (MAPPING, "x86_64", LOAD, PUBLIC),
                (MAPPING, "arm64", LOAD.replace("48", "49"), PUBLIC),
                (MAPPING, "arm64", LOAD, PUBLIC.replace("2800", "2900")),
                (MAPPING[:-1], "arm64", LOAD, PUBLIC),
                (MAPPING[:2] + MAPPING[3:], "arm64", LOAD, PUBLIC),
                (["# Dead Stripped Symbols:"] + MAPPING, "arm64", LOAD, PUBLIC)]:
            with self.subTest(arch=arch, lines=lines), self.assertRaises(ValueError):
                correlate(lines, arch, commands, symbols)
