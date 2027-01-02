"""W12/W15. Identify one offline candidate. A hash or a test count cannot certify a live run."""
from __future__ import annotations

from base64 import b64decode
from collections import Counter
from hashlib import sha256
import json
import os
from pathlib import Path
import re
import subprocess
import sys
from xml.etree import ElementTree as ET

ROOT = Path(__file__).resolve().parents[1]


def digest(path):
    return sha256(path.read_bytes()).hexdigest()


def command_supervisor(folder):
    """R-22. The sealed candidate also depends on the executable that owns each command group."""
    helper = folder / "longe-command"
    if helper.is_symlink() or not helper.is_file() or not os.access(helper, os.X_OK):
        raise ValueError("Missing or non-executable command supervisor")
    return digest(helper)


def candidate():
    folder = ROOT / "host/Longe.Host/bin/Debug/net10.0"
    packages = ROOT / "apps/development-catalog.json"
    descriptor = json.loads(packages.read_bytes())
    manifest = json.loads(descriptor["bundle"]["manifest"])
    archive = b64decode(descriptor["bundle"]["archive"], validate=True)
    editor = digest(ROOT / "runtime/workbench/Longe.Agent/DocumentService.cs")
    if (not archive or manifest != json.loads((ROOT / "apps/workbench/longe-plugin.json").read_bytes())
            or editor.upper() != descriptor["editor"]):
        raise ValueError("Workbench signing fixture does not match the candidate")
    lock = json.loads((ROOT / "tests/workbench/baselines.json").read_bytes())
    return {
        "package": manifest["packageId"], "version": manifest["version"],
        "contract": manifest["contract"], "capabilities": manifest["capabilities"],
        "archiveSha256": sha256(archive).hexdigest(), "editorSha256": editor,
        "catalogueSha256": digest(packages),
        "publisherKeySha256": sha256(b64decode(descriptor["publicKey"], validate=True)).hexdigest(),
        "sources": {key: lock[key] for key in ("legacy", "dsh")},
        "commandSupervisorSha256": command_supervisor(folder),
        "components": {dll: digest(folder / dll) for dll in
                       ("Longe.Host.dll", "Longe.Core.dll", "Longe.Agent.dll", "Longe.Terminal.dll", "Cordis.dll", "Longe.LocalStorage.dll")},
    }


def tools():
    def version(command):
        return subprocess.check_output([command, "--version"], text=True, timeout=20).strip()

    return {"python": sys.version.split()[0], "lean": (ROOT / "formal/lean-toolchain").read_text().strip(),
            **{tool: version(tool) for tool in ("node", "npm", "dotnet")}}


WORKBENCH_TEST_FILES = (
    ("workbench-skills-liupei.test.mjs", 8),
    ("workbench-lifecycle.test.mjs", 5),
    ("workbench-flow.test.mjs", 6),
    ("workbench-generated-ui.test.mjs", 1),
    ("workbench-rail.test.mjs", 8),
    ("workbench-composer.test.mjs", 8),
    ("workbench-tools.test.mjs", 9),
    ("workbench-replay.test.mjs", 7),
    ("workbench-settings.test.mjs", 11),
    ("workbench-contracts.test.mjs", 9),
    ("workbench-external-ag-ui.test.mjs", 1),
)


def is_workbench_case(case):
    file = case.get("file", "")
    return any(file == name or file.endswith("/" + name) for name, _ in WORKBENCH_TEST_FILES)


# Only the workbench browser suite shares scenario names across milestones.
# Keep W15's exact offline set, including the prohibition on claiming physical T18.
# Host S-56 and workbench S-90 are unrelated to the older workbench S-56.
# Only the named scenarios belong to these suites. A typo, mixed milestone or
# future case must still fail until an owner for its evidence is registered.
ADDITIONAL_CASES = {
    "S-100 S-101 S-102 / generated answers, one correction, draft-only buttons and cold replay": "workbench/S-100..S-102",
    "S-2 / A-5 A-6 A-7 A-9 A-10 A-20 / library skills cross a live wiring without bringing permission": "skills/S-2",
    "S-56 / explicit public trail pointer uses the active signed workbench and leaves the draft intact": "host/S-56",
    "S-90 / retained branch, ignored files and per-session recovery after paused cleanup": "workbench/S-90",
}


def browser_scopes(names, *, additional=None):
    # M2 scenarios are S-1 to S-19. M3 starts at S-20 (semantic design S-20, S-21; 六辔 S-33 to S-35; 六辔 Agent S-58 to S-62;
    # token usage S-63 to S-65; 六辔 Agent plain-language tasks S-66 to S-76; 六辔 Agent v3/v4 gate S-77 to S-84).
    # S-36 to S-57 (未发送会话, 智能路由, D-33 tools, project tools, terminal, project files, attachments) joined after M2 closed.
    m2, m3 = [], Counter()
    entry = {"S-20", "S-21"}
    for name in names:
        if name in ADDITIONAL_CASES:
            if additional is not None:
                key = ADDITIONAL_CASES[name]
                additional[key] = additional.get(key, 0) + 1
            continue
        scenarios = set(re.findall(r'(?<!\w)S-\d+', name))
        later = {s for s in scenarios if int(s[2:]) >= 20}
        if not later:
            m2.append(name)
        elif later == scenarios and all(int(s[2:]) <= 84 for s in later):
            m3.update(scenarios)
        else:
            raise ValueError("Mixed or unknown semantic design scenarios: " + name)
    if not entry <= set(m3):
        raise ValueError("Missing S-20 or S-21 browser evidence")
    if additional is not None and additional != {key: 1 for key in ADDITIONAL_CASES.values()}:
        raise ValueError("Missing or repeated additional browser evidence")
    return m2, dict(sorted(m3.items()))


def labels(host, agent, browser):
    # Count a named test once per label. One test may exercise several scenarios.
    def count(names, pattern):
        tally = Counter()
        for name in names:
            tally.update({int(n) for n in re.findall(pattern, name)})
        return tally

    pattern = r'(?<![A-Za-z0-9])T(\d{2})(?!\d)'
    groups = {"host": count(host, pattern), "agent": count(agent, pattern),
              "browser": count(browser, r'(?<!\w)S-(\d{1,2})(?!\d)')}
    required = set(range(1, 20)) - {18}
    found = set().union(*groups.values())
    if found != required:
        raise ValueError("Incomplete T01–T19 offline evidence or physical claim in automated runs: "
                         f"missing {sorted(required - found)}, unexpected {sorted(found - required)}")
    if not {1, 2, 3, 4, 5, 6, 9, 10, 11, 12, 13, 14, 16, 17, 19} <= set(groups["browser"]):
        raise ValueError("Missing mandatory workbench entry scenario")
    return {f"T{i:02d}": {key: tally[i] for key, tally in groups.items()} for i in sorted(required)}


def reports(output, include_upstream):
    files = ["host.trx", "workbench.trx", "model.trx", "workbench-sources.json", "entry.json", "browser.xml",
             "loopback.xml", "help-detail.xml", "windows.xml", "windows.json",
             "workbench-classic.json", "workbench.json", "workbench-stream.json", "workbench-void.json",
             "workbench-competition.json", "workbench-revocation.json", "workbench-cycles.json",
             "dsh-harness.xml", "cordis.json", "cordis-lean.json"]
    if include_upstream:
        files.append("dsh-source.xml")

    def names(file):
        return [item.attrib["testName"] for item in ET.parse(output(file)).findall(".//{*}UnitTestResult")]

    browser = [x.attrib["name"] for x in ET.parse(output("browser.xml")).iter("testcase")
               if is_workbench_case(x)]
    m2, _ = browser_scopes(browser)
    return {"testsByScenario": labels(names("host.trx"), names("workbench.trx"), m2),
            "reportSha256": {name: digest(output(name)) for name in files}}


if __name__ == "__main__":
    print(json.dumps(candidate(), ensure_ascii=False, indent=2))
