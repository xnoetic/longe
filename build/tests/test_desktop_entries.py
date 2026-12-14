"""W14. Validate desktop entry data only. A real launcher and window require the device."""
from configparser import ConfigParser
from pathlib import Path
import runpy
import shlex
from tempfile import TemporaryDirectory
import unittest

ROOT = Path(__file__).resolve().parents[2]
helpers = runpy.run_path(str(ROOT / "desktop/linux.py"))


class LinuxEntryTests(unittest.TestCase):
    def test_menu_entries_use_the_actual_launchers_and_keep_their_arguments(self):
        commands = set()
        for content in helpers["launchers"](ROOT).values():
            parser = ConfigParser(interpolation=None)
            parser.read_string(content)
            entry = parser["Desktop Entry"]
            self.assertEqual(entry["Type"], "Application")
            self.assertEqual(entry["Terminal"], "false")
            path, = shlex.split(entry["Exec"])
            self.assertTrue(Path(path).is_file())
            self.assertEqual(Path(path).parent, ROOT / "desktop")
            self.assertTrue(Path(path).stat().st_mode & 0o100)
            commands.add(Path(path).name)
        self.assertEqual(commands, {"应用管理.command", "Longe.command"})

    def test_offline_option_has_no_profile_or_user_data(self):
        for text in helpers["launchers"](Path("/opt/项目 A"), True).values():
            line, = [s for s in text.splitlines() if s.startswith("Exec=")]
            args = shlex.split(line.removeprefix("Exec="))
            self.assertEqual(args[:2], ["/usr/bin/env", "LONGE_DEV_PREBUILT=1"])
            self.assertEqual(len(args), 3)
            self.assertTrue(args[2].startswith("/opt/项目 A/desktop/"))

    def test_rejects_placeholders_and_exec_injection(self):
        for name in ["relative", "/bad%f", '/exec" next', "/bad\nExec=wrong", "/bad\\path",
                     "/$HOME", "/here/../there", "/exec" + chr(96)]:
            with self.subTest(name=name), self.assertRaises(ValueError):
                helpers["launchers"](Path(name))

    def test_no_installation_or_overwrite(self):
        with TemporaryDirectory() as temp:
            output = Path(temp) / "menu"
            files = helpers["launchers"](ROOT)
            helpers["write_new"](output, files)
            self.assertEqual({p.name: p.read_text() for p in output.iterdir()}, files)
            with self.assertRaises(FileExistsError):
                helpers["write_new"](output, helpers["launchers"](ROOT, True))
            self.assertEqual({p.name: p.read_text() for p in output.iterdir()}, files)
