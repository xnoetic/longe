"""Negative checks for the paired Host parity gate. No child process or account required."""
import runpy
import tempfile
import unittest
from pathlib import Path

CODE = runpy.run_path(str(Path(__file__).with_name("run-route-parity.py")))
HEADERS = {"cache-control": "no-store", "referrer-policy": "no-referrer",
           "x-content-type-options": "nosniff"}


class RouteParityTests(unittest.TestCase):
    def test_command_paths_only_allow_this_hosts_three_synthetic_directories(self):
        def sample(home):
            return {"shell": "/bin/bash", "inherited": ["/usr/bin", "/bin"], "problem": None,
                    "added": ["/opt/homebrew/bin", "/usr/local/bin",
                              *(str(home / name) for name in (".local/bin", ".bun/bin", ".cargo/bin"))]}

        def check(home, value):
            return CODE["normalize_local"]("/api/command-environment", value, home, 0, 0)

        jit, aot = Path("/jit-fixture"), Path("/aot-fixture")
        original = sample(jit)
        self.assertEqual(check(jit, original), check(aot, sample(aot)))
        self.assertEqual(original, sample(jit))
        added = original["added"]
        for bad in (sample(aot), {**original, "shell": "/bin/sh"}, {**original, "problem": "disabled"},
                    {**original, "added": added[:-1]}, {**original, "added": added + [added[-1]]},
                    {**original, "added": list(reversed(added))}, {**original, "added": added + ["/other"]},
                    {**original, "inherited": ["."]}, {**original, "extra": "unexpected"}):
            with self.subTest(bad=bad), self.assertRaises(RuntimeError):
                check(jit, bad)

    def test_cleanup_request_must_reach_the_stale_scan_guard(self):
        with self.assertRaises(RuntimeError):
            CODE["validate_route"]("POST", "/api/storage/clean", "Storage",
                                   {"headers": HEADERS, "status": 400, "json": {"code": "BAD_INPUT"}})

    def test_new_host_defaults_are_enforced_before_comparison(self):
        for method, path, data in (
                ("GET", "/api/team/status", {"connected": True}),
                ("POST", "/api/team/private", {"text": "unexpected"}),
                ("GET", "/api/remote", {"enabled": True}),
                ("POST", "/api/remote/enabled", {"enabled": True}),
                ("POST", "/api/references/resolve", {"status": "missing", "content": "retained"}),
                ("GET", "/api/storage/worktrees/preview", {"worktrees": [], "dryRun": False})):
            with self.subTest(path=path), self.assertRaises(RuntimeError):
                CODE["validate_route"](method, path, "Host & Apps", {"status": 200, "headers": HEADERS, "json": data})
        with self.assertRaises(RuntimeError):
            CODE["norm_json"]({"context": "not-a-team-generation"}, "/api/team/status")

    def test_empty_and_stale_group_writes_are_not_persistence(self):
        import json

        saved = {"revision": 1, "collapsedGroups": ["c" * 32]}
        empty = {"revision": 0, "collapsedGroups": []}
        reply = [(200, saved), (409, {"code": "STALE"}), (200, saved)]

        def run(rows):
            queue = iter(rows)
            def call(port, method, path, headers, data):
                status, body = next(queue)
                return status, {}, json.dumps(body).encode()
            return CODE["persisted_groups"](1, HEADERS, call)

        self.assertEqual([200, 409, 200], [v["status"] for v in run(reply)])
        for index, change in enumerate(((200, empty), (200, saved), (200, empty), (200, {**saved, "revision": True}))):
            case = reply.copy()
            case[min(index, 2)] = change
            with self.subTest(step=index), self.assertRaises(RuntimeError):
                run(case)

    def test_equal_errors_are_not_success(self):
        for path, code, group in (("/api/state", 500, "Host & Apps"), ("/apps", 404, "Static Asset"),
                                  ("/api/views/{viewId}", 404, "System Views"),
                                  ("/api/terminal/follow", 200, "Terminal NDJSON")):
            with self.subTest(path=path), self.assertRaises(RuntimeError):
                CODE["validate_route"]("GET", path, group, {"headers": HEADERS, "status": code})

    def test_each_mutating_or_parameterized_fixture_has_one_expected_status(self):
        statuses = CODE["EXPECTED_STATUS"]
        self.assertEqual(len(statuses), sum(map(len, CODE["POST_SAMPLES"].values())) +
                         len(CODE["MISSING_GET"]) + len(CODE["DENIED_GET"]) + len(CODE["STALE_GET"]))
        routes = CODE["parse_routes_md"](CODE["ROUTES_MD"])
        for method, path, category in routes:
            if (method, path) not in statuses:
                self.assertTrue(method == "GET" and "{" not in path)
                continue
            expected = statuses[method, path]
            # Even an identical structured error from both processes fails a positive fixture.
            for wrong in {200, 400, 403, 404, 409} - {expected}:
                with self.subTest(path=path, status=wrong), self.assertRaises(RuntimeError):
                    CODE["validate_route"](method, path, category,
                                           {"headers": HEADERS, "status": wrong, "json": {"code": "DENIED"}})

    def test_frame_or_verb_cannot_be_substituted_or_duplicated(self):
        table = CODE["ROUTES_MD"].read_text()
        with tempfile.TemporaryDirectory() as tmp:
            doc = Path(tmp) / "ROUTES.md"
            for item in ("| `client` | `worker` |", "| `server` | `call` |", "| `shell->host` | `EOF` |"):
                line = next(line for line in table.splitlines() if line.startswith(item))
                for replacement in ("", line + "\n" + line, line.replace(item, item[:-3] + "-other` |")):
                    doc.write_text(table.replace(line, replacement, 1))
                    with self.assertRaises(ValueError):
                        CODE["parse_routes_md"](doc)

    def test_duplicate_or_unparsed_rows_do_not_count(self):
        doc = CODE["ROUTES_MD"]
        rows = CODE["parse_routes_md"](doc)
        self.assertGreater(len(rows), 100)
        table = doc.read_text()
        live = [row for row in table.splitlines() if row.startswith("| " + chr(96) + "GET")]
        with tempfile.TemporaryDirectory() as tmp:
            mutated = Path(tmp) / "ROUTES.md"
            for bad in [live[0], "", live[1].replace("covered", "broken")]:
                mutated.write_text(table.replace(live[1], bad, 1))
                with self.assertRaises(ValueError):
                    CODE["parse_routes_md"](mutated)

    def test_truncated_inventory_and_bool_vs_number(self):
        base = {"route": True, "session": 2, "state": {}, "pipe": 0, "auth": 1, "binding": 400}
        self.assertEqual(["route"], CODE["compare"](base, {**base, "route": 1}, ["route"]))
        with self.assertRaises(RuntimeError):
            CODE["compare"]({}, {}, ["route"])

    def test_clock_variation_is_not_allowed_to_hide_a_wrong_grant(self):
        valid = dict(session="a" * 64, expiresInSeconds=28800, expiresAt="1970-01-01T08:00:00.1250000+00:00")
        contract = CODE["session_contract"](valid, 0, 1)
        other = dict(valid, session="b" * 64, expiresAt="1970-01-01T08:00:05.250000Z")
        self.assertEqual(contract, CODE["session_contract"](other, 5, 6))
        for patch in ({"session": False}, {"expiresInSeconds": 28800.0}, {"expiresInSeconds": 1800},
                      {"expiresAt": "1970-01-01T08:00:00"}, {"expiresAt": "1970-01-01T09:00:00Z"},
                      {"expiresAt": "1970-13-01T08:00:00Z"}, {"expiresAt": None}, {"token": "unexpected"}):
            with self.subTest(field=next(iter(patch))), self.assertRaises(RuntimeError):
                CODE["session_contract"]({**valid, **patch}, 0, 1)

    def test_terminal_home_and_public_freeze_are_bound_to_the_probe(self):
        check = CODE["normalize_local"]
        home = Path("/synthetic")
        terminal = {"home": str(home), "shells": []}
        self.assertEqual(check("/api/terminal", terminal, home, 0, 0)["shells"], [])
        with self.assertRaises(RuntimeError):
            check("/api/terminal", terminal, Path("/elsewhere"), 0, 0)
        def record(row, **changes):
            payload = {"text": row, "lines": row.count("\n"), "bytes": len(row.encode()), **changes}
            return check("/api/rearview/freeze", payload, home, 60, 65)
        line = "1970-01-01T00:01Z\t1234567890abcdef\thost_boot\t✓\n"
        self.assertEqual(record(line), record(line.replace("abcdef", "abcdea")))
        for row in (line.replace("01Z", "00Z"), line[:-1], line.replace("✓", "?"),
                    line + line, line.replace("host_boot", "unknown"), line.replace("abcdef", "x"),
                    line.replace("✓", "✓\tlocal"), line.replace("01Z", "01:32Z")):
            with self.subTest(row=row), self.assertRaises(RuntimeError):
                record(row)
        for fields in ({"bytes": len(line)}, {"lines": True}, {"private": "local"}):
            with self.subTest(fields=fields), self.assertRaises(RuntimeError):
                record(line, **fields)

    def test_keep_the_first_launch(self):
        result = CODE["summarize"]([1823, 88, 91])
        self.assertEqual((1823, [88, 91], 1823, 89.5),
                         (result["first"], result["repeat"], result["maximum"], result["repeatMedian"]))

    def test_do_not_mask_a_session_or_token_with_an_invalid_type(self):
        for name, route in (("ticket", "/api/ticket"), ("session", "/api/session")):
            with self.assertRaises(RuntimeError):
                CODE["norm_json"]({name: []}, route)
        self.assertEqual({"session": 1}, CODE["norm_json"]({"session": 1}, "/api/state"))


if __name__ == "__main__":
    unittest.main()
