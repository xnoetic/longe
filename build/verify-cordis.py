"""Local runtime verification. No external account, customer data, or production service."""
from __future__ import annotations

import json
import os
from pathlib import Path
import subprocess
import sys
import time
from xml.etree import ElementTree as ET

from cordis_storage import check_directory_tests, directory_exclusions
from local_run import local_context

ROOT = Path(__file__).resolve().parents[1]
RUNTIME = ROOT / "runtime/cordis"
OUT = ROOT / "artifacts/verification"
CONTEXT = local_context()
os.chdir(ROOT)
OUT.mkdir(parents=True, exist_ok=True)
STARTED = time.time_ns()
PROJECTS = {
    "Cordis": 317, "Cordis.Loader": 197, "Cordis.Hmr": 71,
    "Cordis.PluginLoading": 18, "Cordis.Scripting": 128,
    "Cordis.Supervision": 70, "Cordis.Console": 108, "Longe.LocalStorage": 298,
}
# The six existing tests require real Windows console signals or Windows deny-delete sharing.
# A different skip (even if the count is unchanged) is a failure.
WINDOWS_ONLY = {
    "Longe.LocalStorage.Tests.OwnerOnlyPathTests.Delete_file_reports_an_external_hold_as_transient_contention_not_a_security_failure",
    "Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_callback_throw_does_not_skip_remaining_callbacks_or_cancellation",
    "Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_failing_token_callbacks_do_not_block_cancellation",
    "Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_dispose_waits_for_in_flight_dispatch_without_console_lock_inversion",
    "Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_second_signal_forces_exit_130",
    "Cordis.Supervision.Tests.HostShutdownSignalsTests.Windows_console_event_after_dispose_does_not_reach_the_disposed_instance",
}


def run(*args, cwd=ROOT):
    print("+", *args, flush=True)
    subprocess.run(args, cwd=cwd, check=True, timeout=480)


def report(file):
    if not file.is_file() or file.stat().st_mtime_ns < STARTED or not file.stat().st_size:
        raise ValueError(f"Missing or stale file: {file.name}")
    return file


def storage_coverage(results):
    """D-20. A fail-closed procfs check is different from a successful legacy fallback."""
    def observed(test, variants):
        title = "Longe.LocalStorage.Tests." + test
        matches = [r for r in results if r.get("testName") == title and r.get("outcome") == "Passed"]
        if len(matches) != 1:
            raise ValueError(f"Missing or ambiguous result: {title}")
        value = matches[0].findtext("./{*}Output/{*}StdOut", "").strip()
        if value not in variants:
            raise ValueError(f"Unexpected test coverage: {title}")
        return value

    socket = observed("RegularFileReaderTests.Unix_rejects_socket_as_non_regular",
                      {"bound-socket", "socket-inode"})
    if sys.platform == "darwin":
        return {"socket": socket, "procfd": "linux-only"}
    procfd = "OwnerOnlyPathTests.Linux_restrictive_creation_checks_procfd_authority_on_older_kernels"
    unmapped = all(Path(name).lstat().st_uid == 65534 for name in ("/proc", "/proc/self"))
    return {
        "socket": socket,
        "procfd": observed(procfd, {"unmapped-proc-refused" if unmapped else "trusted-proc-normalized"}),
    }


def dotnet_tests():
    run("dotnet","build","runtime/cordis/Longe.slnx","--nologo","-m:1")
    tests = RUNTIME / "tests"
    selected = {n.attrib['Path'] for n in ET.parse(RUNTIME / "Longe.slnx").iter('Project')
                if n.attrib['Path'].endswith('.Tests.csproj')}
    expected = {f"tests/{name}.Tests/{name}.Tests.csproj" for name in PROJECTS}
    # Its account, session and Agent references do not belong to the standalone Host.
    archived = {"tests/Longe.Extensions.Tests/Longe.Extensions.Tests.csproj"}
    discovered = {f.relative_to(RUNTIME).as_posix() for f in tests.rglob("*.Tests.csproj")}
    if selected != expected or discovered != expected | archived:
        raise ValueError(f"Unexpected project set: {selected ^ expected}, {discovered ^ (expected | archived)}")
    passed, skipped, storage = {}, set(), None
    excluded = directory_exclusions()
    for name, minimum in PROJECTS.items():
        filename = "runtime-" + name + ".trx"
        run("dotnet","test",str(tests / (name + ".Tests")),"--no-build","--nologo",
            "--logger","trx;LogFileName=" + filename,"--results-directory",str(OUT))
        root = ET.parse(report(OUT / filename))
        results = root.findall(".//{*}UnitTestResult")
        counter = root.find(".//{*}Counters")
        good = sum(r.attrib["outcome"] == "Passed" for r in results)
        if name == "Longe.LocalStorage":
            check_directory_tests(results)
            # Maintain the full project inventory. Only the exact non-native tests may skip.
            minimum -= len(excluded)
            storage = storage_coverage(results)
        if (counter is None or good < minimum or int(counter.attrib["passed"]) != good
                or int(counter.attrib["total"]) != len(results)):
            raise ValueError(f"Incomplete test report: {filename}")
        for r in results:
            if r.attrib["outcome"] == "Passed":
                continue
            title = r.attrib["testName"]
            if name == "Longe.LocalStorage" and title in excluded:
                continue  # Already checked for exactly one NotExecuted result.
            if r.attrib["outcome"] != "NotExecuted" or title not in WINDOWS_ONLY or title in skipped:
                raise ValueError(f"Unexpected outcome: {title} ({r.attrib['outcome']})")
            skipped.add(title)
        passed[name] = good
    if skipped != WINDOWS_ONLY:
        raise ValueError(f"Missing Windows test declarations: {sorted(WINDOWS_ONLY - skipped)}")
    if not storage:
        raise ValueError("Missing storage coverage")
    print("Local storage coverage:", storage, flush=True)
    return {"projects": passed, "passed": sum(passed.values()), "windowsOnly": sorted(skipped),
            "directorySkips": sorted(excluded), "storage": storage}


def browser_suite(script, cwd, filename, minimum):
    path = OUT / filename
    try:
        run("node", "--test", "--test-reporter=junit", "--test-reporter-destination=" + str(path),
            script, cwd=cwd)
    except subprocess.CalledProcessError:
        print(report(path).read_text()[-3200:])
        raise
    cases = list(ET.parse(report(path)).iter("testcase"))
    if len(cases) < minimum or any(any(c.tag in ("failure","error","skipped") for c in test) for test in cases):
        raise ValueError(f"Failed, missing or skipped JS cases in {filename}")
    return len(cases)


# S-5 / A-33. Expand each parameterized specification and require the legacy cases as well.
SPECS = {
    "cordis-access-error.spec.ts": 2, "cordis-config-access.spec.ts": 4,
    "cordis-core-emit.spec.ts": 4, "cordis-core-events-removal.spec.ts": 9,
    "cordis-core-lifecycle.spec.ts": 12, "cordis-core-rc12.spec.ts": 9,
    "cordis-timer.spec.ts": 7, "cordis-lifecycle-origin.client.spec.ts": 7,
    "cordis-entry-commit.spec.ts": 6, "cordis-entry-yaml.spec.ts": 6,
    "cordis-include-journal.spec.ts": 12, "cordis-loader-rc9.spec.ts": 9,
    "cordis-loader-resolve.spec.ts": 5, "cordis-vendor-hmr-include.spec.ts": 1,
}


def vendor_specs():
    path = OUT / "upstream-browser.xml"
    run("node", "./node_modules/vitest/vitest.mjs", "run", "--config", "vitest.config.mjs",
        "--reporter=default", "--reporter=junit", "--outputFile.junit=" + str(path), cwd=RUNTIME / "web")
    counts = {}
    for suite in ET.parse(report(path)).iter("testsuite"):
        name = Path(suite.attrib["name"]).name
        cases = suite.findall("testcase")
        if (name in counts or name not in SPECS or len(cases) < SPECS[name]
                or len({c.attrib["name"] for c in cases}) != len(cases)
                or any(c.tag in {"skipped", "failure", "error"} for c in suite.iter())):
            raise ValueError(f"Incomplete or repeated Cordis specification: {name}")
        counts[name] = len(cases)
    if counts.keys() != SPECS.keys():
        raise ValueError(f"Missing Cordis specifications: {sorted(SPECS.keys() - counts.keys())}")
    return counts


def verify():
    run("python3","-B","build/check-cordis.py")
    ci = ("npm","ci","--prefer-offline","--ignore-scripts","--no-audit","--no-fund")
    run(*ci, cwd=RUNTIME / "web")
    parity = browser_suite("scripts/behavior.test.mjs", RUNTIME / "web", "cordis-parity.xml", 27)
    parity_cases = {case.get("name") for case in ET.parse(OUT / "cordis-parity.xml").iter("testcase")}
    if not {"A-33 shared event inputs", "cross-end input per dispatch mode"} <= parity_cases:
        raise ValueError("Missing shared A-33 event inputs or cross-end dispatch modes")
    specs = vendor_specs()
    libraries = dotnet_tests()
    run(*ci, cwd=ROOT / "tests/browser")
    run("dotnet","build","tests/Cordis.BrowserFixture","--nologo","-m:1")
    console = browser_suite("tests/browser/console.test.mjs", ROOT, "cordis-console.xml", 1)
    report(OUT / "cordis-console.png")
    report(OUT / "cordis-restored.png")
    recovery = json.loads(report(OUT / "console-recovery.json").read_bytes())
    expected = {"pass": True, "confirmed": 4, "panels": 10, "duplicate": "rolledback",
                "receiptMatched": True, "incidentAfterReconnect": True, "dependencyRestored": True,
                "externalRequests": 0}
    if recovery["sessions"] < 3 or any(recovery.get(k) != value for k,value in expected.items()):
        raise ValueError("Console recovery evidence incomplete")
    return {"pass": True, **CONTEXT,
            "dotnet": libraries, "dsh": parity, "vendorSpecs": specs, "consoleBrowser": console,
            "consoleRecovery": recovery}


evidence = verify()
(OUT/"cordis.json").write_text(json.dumps(evidence,indent=2)+"\n")
print("Cordis gate:", evidence["dotnet"]["passed"], "passed,",
      len(evidence["dotnet"]["windowsOnly"]), "Windows-only tests excluded,",
      len(evidence["dotnet"]["directorySkips"]), "non-native directory tests excluded,",
      evidence["dsh"], "DSH reference cases,", sum(evidence["vendorSpecs"].values()),
      "upstream and legacy lifecycle cases, console browser passed.")
