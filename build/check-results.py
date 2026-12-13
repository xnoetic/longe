"""A success exit alone is not evidence. Check the test tools' actual reports."""
import json
import sys
from pathlib import Path
from xml.etree import ElementTree as ET

directory = Path(__file__).resolve().parents[1] / "artifacts" / "verification"
for name in sys.argv[1:]:
    file = directory / name
    if name.endswith(".xml"):
        root = ET.parse(file).getroot()
        cases = list(root.iter("testcase"))
        if not cases or any(any(node.tag in ("error", "failure", "skipped") for node in case) for case in cases):
            raise SystemExit(f"No tests, failures, or skips: {name}")
        print(f"{name}: {len(cases)} passed")
    elif name == "docs.json":
        report = json.loads(file.read_bytes())
        if not report["ok"] or len(report["steps"]) != 4 or not all(step["ok"] for step in report["steps"]):
            raise SystemExit("XP docs: failed or incomplete steps")
        print("docs.json: all four XP checks passed")
    else:
        report = json.loads(file.read_bytes())
        if report.get("pass") is not True or report["tests"] <= len(report.get("skips", [])) or report.get("failed"):
            raise SystemExit(f"Bad or empty result: {name}")
        print(f"{name}: {report['tests']} tests, {len(report.get('skips', []))} skipped")
