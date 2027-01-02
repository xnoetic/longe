"""Opt-in D-20 Worker tests against a new Unix-only PostgreSQL cluster. No external database or container."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import xml.etree.ElementTree as ET

from worker_evidence import RACE_CASES, check_robustness

ROOT = Path(__file__).resolve().parents[1]
DEFAULT = ["PostgresWorkflowTests", "M10RobustnessTests", "ProfileAndAccountAuthorityTests",
           "PersonalMemoryClientIsolationTests", "PersonalMemoryProvenanceTests", "AccountLifecycleTests",
           "CrossClientSessionReadSwitchTests", "MemoryInjectionAndColdReviewTests",
           "MemoryLifetimeTests", "MemoryEmbeddingQueueTests", "MemorySelectionTests",
           # R-15..18. Exercise the same admission, completion and interview transactions on PostgreSQL.
           "AgUiTransactionTests", "AgUiEntryAdmissionTests", "AgUiInterviewResumeTests",
           "AgUiDualClientInteropTests", "AgUiBaiciDeliveryTests"]
parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--quick", action="store_true", help="Run the database and A-21 probes only")
args = parser.parse_args()
if os.name != "posix" or os.geteuid() == 0:
    raise SystemExit("Use a non-root account with local PostgreSQL tools")
os.umask(0o077)
env = {k: v for k, v in os.environ.items() if not k.startswith(("PG", "NPGSQL", "LONGE_"))}
env.update({"LANG": "C", "LC_ALL": "C", "DOTNET_CLI_TELEMETRY_OPTOUT": "1", "DOTNET_NOLOGO": "1"})
pg_config = shutil.which("pg_config")
if not pg_config:
    raise SystemExit("pg_config not found")
tools = Path(subprocess.check_output([pg_config, "--bindir"], text=True, env=env).strip())


def run(*cmd, **kwargs):
    subprocess.run([str(a) for a in cmd], check=True, cwd=ROOT, env=env, **kwargs)


def check(directory):
    suites = DEFAULT[:2] if args.quick else DEFAULT
    selector = "|".join("FullyQualifiedName~." + name + "." for name in suites)
    selector += "".join("|FullyQualifiedName~." + case for case in RACE_CASES)
    report = directory / "postgres.trx"
    run("dotnet", "test", "tests/Longe.Worker.Tests", "-p:LongePostgresTests=true", "-m:1",
        "--nologo", "--filter", selector, "--logger", "trx;LogFileName=postgres.trx", "--results-directory", directory)
    records = ET.parse(report).findall(".//{*}UnitTestResult")
    names = {r.attrib["testName"] for r in records}
    if not records or any(r.get("outcome") != "Passed" for r in records):
        raise SystemExit("PostgreSQL tests missing or incomplete")
    check_robustness(names)
    if not any(n.endswith(".PostgresWorkflowTests.A21_RealHttpEntriesIndependentReadsCasAndOffboarding") for n in names):
        raise SystemExit("Missing PostgreSQL HTTP, CAS or offboarding evidence")
    for suite in suites:
        if not any("." + suite + "." in name for name in names):
            raise SystemExit("Missing PostgreSQL suite " + suite)
    print(json.dumps({"provider": "PostgreSQL", "transport": "private-unix",
                      "passed": len(records), "suites": suites, "races": RACE_CASES, "production": False,
                      "revision": subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip(),
                      "dirty": bool(subprocess.check_output(["git", "status", "--porcelain"], cwd=ROOT))}))


def main():
    run(tools / "postgres", "--version")
    with tempfile.TemporaryDirectory(prefix="longe-pg-", dir="/tmp") as path:
        directory = Path(path)
        data = directory / "data"
        env["LONGE_TEST_PG_SOCKET"] = path
        (directory / "synthetic-only").touch()
        run(tools / "initdb", "-D", data, "-U", "longe_bootstrap", "--no-sync", "--encoding=UTF8",
            "--locale=C", "--auth-local=trust", "--auth-host=reject", stdout=subprocess.DEVNULL)
        config = data / "postgresql.conf"
        with config.open("a", encoding="utf-8") as out:
            out.write(f"\nlisten_addresses = ''\nunix_socket_directories = '{path}'\nport = 5432\n")
        try:
            run(tools / "pg_ctl", "-D", data, "-l", directory / "server.log", "-w", "start")
            common = ["-h", path, "-p", "5432", "-U", "longe_bootstrap"]
            run(tools / "createuser", *common, "--no-superuser", "--no-createrole", "--no-createdb", "longe_case")
            run(tools / "createdb", *common, "-O", "longe_case", "longe_cases")
            check(directory)
        finally:
            if (data / "postmaster.pid").exists():
                run(tools / "pg_ctl", "-D", data, "-m", "fast", "-w", "stop")


if __name__ == "__main__":
    main()
