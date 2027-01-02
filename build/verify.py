"""One local XP gate. Keep independent evidence when a lane fails. No release or deployment."""
from __future__ import annotations

from hashlib import sha256
import json
import os
import re
import shutil
from pathlib import Path
import subprocess
import sys
import time
from xml.etree import ElementTree as ET

from cordis_storage import directory_exclusions
from local_run import check_context, local_context
import workbench_evidence
import worker_evidence

ROOT = Path(__file__).resolve().parents[1]
OUT = ROOT / "artifacts/verification"
CONTEXT = local_context()
print("Local verification:", CONTEXT, flush=True)
os.chdir(ROOT)
OUT.mkdir(parents=True, exist_ok=True)
steps = {}
started_ns = time.time_ns()


def run(args, cwd=ROOT, env=None, timeout=900):
    print("+", " ".join(map(str, args)), flush=True)
    subprocess.run(args, cwd=cwd, env=env, timeout=timeout, check=True)


def output(name):
    path = OUT / name
    if not path.is_file() or path.stat().st_mtime_ns < started_ns or path.stat().st_size == 0:
        raise ValueError(f"Missing, empty or stale report: {name}")
    return path


def check_trx(name, minimum):
    file = output(name)
    nodes = ET.parse(file).getroot()
    results = nodes.findall(".//{*}UnitTestResult")
    counts = nodes.find(".//{*}Counters")
    if (counts is None or len(results) < minimum or int(counts.attrib["passed"]) != len(results)
            or int(counts.attrib["total"]) != len(results)
            or any(r.attrib["outcome"] != "Passed" for r in results)):
        raise ValueError(f"{name}: failed, skipped, empty or incomplete")
    return len(results)


def step(name, fn, *, requires=None):
    print(f"\n== {name}", flush=True)
    if requires and not steps[requires]["ok"]:
        steps[name] = {"ok": False, "blockedBy": requires}
        return
    start = time.monotonic()
    try:
        evidence = fn()
        steps[name] = {"ok": True, "evidence": evidence}
    except (OSError, subprocess.SubprocessError, ValueError, KeyError, ET.ParseError) as exc:
        print(f"{name}: {exc}", flush=True)
        steps[name] = {"ok": False, "error": type(exc).__name__}
    steps[name]["seconds"] = round(time.monotonic() - start, 2)


def build():
    run(["dotnet","build","host/Longe.slnx","--nologo","-c","Debug","-m:1"])
    # S-38, R-35. Only the browser checks start it. It never ships and is not in the solution.
    run(["dotnet","build","tests/Longe.WiringFixture","--nologo","-c","Debug","-m:1"])
    # F-12, A-80 to A-90. The background program of a test application. It never ships either.
    run(["dotnet","build","tests/Longe.AppWorker.Sample","--nologo","-c","Debug","-m:1"])
    dll = ROOT / "host/Longe.Host/bin/Debug/net10.0/Longe.Host.dll"
    if not dll.is_file() or not (dll.parent / "Cordis.dll").is_file():
        raise ValueError("Host or runtime missing")
    if any((dll.parent / "packages").glob("*.json")):
        raise ValueError("Unexpected package bundled in the Host output")
    return {"hostSha256": sha256(dll.read_bytes()).hexdigest(), "candidate": workbench_evidence.candidate()}


def unit():
    node = shutil.which("node")
    if not node:
        raise ValueError("No Node.js for A-12")
    run(["dotnet","test","tests/Longe.Host.Tests","--nologo","--logger","trx;LogFileName=host.trx",
         "--results-directory",str(OUT)], env=dict(os.environ, LONGE_NODE=str(Path(node).resolve())))
    passed = check_trx("host.trx", 122)
    records = ET.parse(output("host.trx")).findall(".//{*}UnitTestResult")
    names = [row.attrib["testName"] for row in records]
    if "Longe.Host.Tests.CenterScenarios.CA17_LostSessionReply_ReplaysOnlySanitizedReceipts" not in names:
        raise ValueError("Missing CA-17 lost Host session reply")
    if sum(name.startswith("Longe.Host.Tests.ProjectPickerTests.") for name in names) < 12:
        raise ValueError("Missing desktop chooser contract cases")
    views = {name for name in names if name.startswith("Longe.Host.Tests.ViewWindowTests.")}
    if len(views) < 5:
        raise ValueError("Missing S-10 detached window lifecycle cases")
    binding = {name for name in names if name.startswith("Longe.Host.Tests.InjectedServiceTests.")}
    if sum(".D27_RetiredIdentityCanOnlyExportItsOwnHistory" in name for name in names) != 3:
        raise ValueError("Missing D-27 archive or preinstall choices")
    if len(binding) < 5:
        raise ValueError("Missing A-33 injected service identity cases")
    # D-33 / S-45 to S-49. Real pseudo-terminals and a real zsh, so a missing shell cannot pass quietly.
    for suite, least in (("TerminalTests", 8), ("SuggestionTests", 6)):
        if sum(name.startswith("Longe.Host.Tests." + suite + ".") for name in names) < least:
            raise ValueError("Missing terminal cases: " + suite)
    # A-33. Same-input event modes and the three-level dependency chain, pinned case by case.
    cross_end = {name for name in names if name.startswith("Longe.Host.Tests.CrossEndEventTests.")}
    nested = {name for name in names if name.startswith("Longe.Host.Tests.NestedDependencyTests.")}
    if len(cross_end) < 5 or len(nested) < 7:
        raise ValueError("Missing A-33 cross-end event or nested dependency cases")
    # #111 condition 3, D-51. The package-ID and version cases moved in before the reuse packages batch was deleted.
    ported = {"packageIds": sum(".CenterScenarios.R11_R16_PackageIdsFollowTheHostRule(" in name for name in names),
              "versions": sum(name.startswith("Longe.Host.Tests.VersionRuleTests.") for name in names)}
    if ported["packageIds"] < 26 or ported["versions"] < 23:
        raise ValueError(f"Missing the package-ID or version cases taken from the reuse batch: {ported}")
    # Host R-29 to R-36. The model's whole sequences on real installations, and one held call per way it can end.
    wired = {"sequences": sum(".CenterScenarios.FormalSequencesHoldOnRealInstallations(" in name for name in names),
             "ended": sum(".CenterScenarios.A76_ACallThatOutlivesItsWiringIsNotDelivered(" in name for name in names)}
    if wired != {"sequences": 49, "ended": 12}:
        raise ValueError(f"Missing wiring sequences or in-flight cases: {wired}")
    # Host F-12, R-37 to R-43. Every acceptance case of A-80 to A-90 on a real process. The meeting code itself runs
    # in legacy-reuse.
    programs = [int(found[1]) for name in names if (found := re.search(r"\.CenterScenarios\.A(8\d|90)_", name))]
    if set(programs) != set(range(80, 91)) or len(programs) < 24:
        raise ValueError(f"Missing background program cases: {sorted(set(range(80, 91)) - set(programs))}, {len(programs)}")
    # Host F-13, R-44 and R-45. What came with Longe, on real installations: A-91 to A-94.
    bundled = [int(found[1]) for name in names if (found := re.search(r"\.CenterScenarios\.A(9[1-4])_", name))]
    if set(bundled) != set(range(91, 95)) or len(bundled) < 23:
        raise ValueError(f"Missing bundled application cases: {sorted(set(range(91, 95)) - set(bundled))}, {len(bundled)}")
    if sum(".RearviewTests.R5" in row.attrib["testName"] for row in records) < 9:
        raise ValueError("Missing Rearview receipt, storage or freeze tests")
    required = {"A91_ThisBuildBringsTheWorkbenchAndAWorkingSkillLibrary",
                "D27_PreviousMainIsRetiredButTheCurrentWorkbenchIsLive",
                "S21_CatalogueSignatureBindsTheExactPackage",
                "S21_OtherApplicationDoesNotInheritTheWorkbenchSkills",
                "T16_UpgradeAndReinstallKeepWorkButNeverCarryAuthorityAcrossLeases",
                "T16_SameNameWithDifferentPublisherCannotOpenOrExportAnOldSession",
                "T19_OnlyDeclaredChannelsCanReachTheExactOperationSet",
                "T01_T06_T19_ServicesRequireTheirLiveChannelAndDeclaredVersion",
                "T01_IncludedAuthorityDoesNotChangeProfileTrustOrStartAnApp",
                "T19_EnvelopeDoesNotWidenV1OrAcceptUnknownOrDuplicateServices",
                "A33_HandoffCancelsTheOldConsumerOnly",
                "A33_HandoffSharesEventInputsWithDsh",
                "A33_HandoffReloadsTheTrustedFileAndRestoresAfterFailure",
                "R33_Usage_route_enforces_ui_client_lease_size_limit_and_revocation",
                "A64_OnlyTheOwnersWindowConfirmsAndOnlyItsOwnPagesReachTheSocket",
                "A149_A150_A151_A152_A153_ReplaceableModuleLifecycleAndNotifications",
                "A154_TerminalTakeoverIsHardRefusedBeforeConfirmation",
                "A155_EmbeddedModuleViewsEnforceTripleLivenessAndPerAppQuota"}
    actual = {row.attrib["testName"].split(".")[-1] for row in records
              if row.attrib["testName"].startswith("Longe.Host.Tests.CenterScenarios.")}
    if required - actual:
        raise ValueError("Missing Host runtime cases: " + ", ".join(sorted(required - actual)))
    if sum(name.startswith("Longe.Host.Tests.RouteContractTests.") for name in names) < 2:
        raise ValueError("Missing ROUTES.md EndpointDataSource contract gate")
    if sum(name.startswith("Longe.Host.Tests.JsonContractTests.") for name in names) < 9:
        raise ValueError("Missing generated JSON compatibility cases")
    if sum(name.startswith("Longe.Host.Tests.AppNetworkTests.") for name in names) < 11:
        raise ValueError("Missing M15 #330 application network egress cases")
    if sum(name.startswith("Longe.Host.Tests.AppAccountTests.") for name in names) < 11:
        raise ValueError("Missing M15 #331 remote account slot cases")
    if sum(name.startswith("Longe.Host.Tests.ShiyeManuscriptTests.") for name in names) < 2:
        raise ValueError("Missing M15 #339 Part 1 Shiye manuscript container & provenance cases")
    if sum(name.startswith("Longe.Host.Tests.NoteCaptureTests.A5") for name in names) < 2:
        raise ValueError("Missing M15 #337 highlights auto-capture & separate lane cases")
    if sum(name.startswith("Longe.Host.Tests.GitHubDeviceFlowAndNetworkTests.") for name in names) < 2:
        raise ValueError("Missing M19 #437/#438 GitHub Device Flow & read-only GraphQL cases")
    if sum(name.startswith("Longe.Host.Tests.GitHubAppAndActionsTests.") for name in names) < 2:
        raise ValueError("Missing M19 #439/#440 GitHub worker cache & closed action channel cases")
    if sum(name.startswith("Longe.Host.Tests.GitHubEcosystemTests.") for name in names) < 3:
        raise ValueError("Missing M19 #441 GitHub calendar dual-source & workbench watermark cases")
    return {"passed": passed, "injectionCases": len(binding), "crossEndCases": len(cross_end),
            "nestedCases": len(nested), "viewCases": len(views), "handoff": sorted(required),
            "takenFromReuse": ported, "wired": wired, "backgroundPrograms": len(programs), "bundled": len(bundled)}


def workbench():
    run(["dotnet", "run", "--project", "build/PrepareBundledApp"])
    run(["dotnet", "test", "tests/Longe.Agent.Tests", "--nologo", "--logger",
         "trx;LogFileName=workbench.trx", "--results-directory", str(OUT)])
    passed = check_trx("workbench.trx", 490)
    records = ET.parse(output("workbench.trx")).findall(".//{*}UnitTestResult")
    names = {r.attrib["testName"] for r in records}
    for marker in ("CA21_CA22_CA23_", "CA24_", "CA25_CA26_", "CA26_", "CA27_CA28_CA29_"):
        if not any(".CollaborationPr3Tests." + marker in name for name in names):
            raise ValueError("Missing round control: " + marker)
    for marker in ("CA15_", "CA16_", "CA17_", "CA18_CA19_", "CA20_"):
        if not any(".CollaborationPr2Tests." + marker in name for name in names):
            raise ValueError("Missing collaboration replay: " + marker)
    for case in ("CA5_DisjointCommitsActuallyOverlap", "CA6_KillOnlyCheckpointedExecutorThenTransferAndFenceLateWrite",
                 "CA4_ReplyLost_StaysUnknown_And_ReconcilesOnlyByOriginalProof"):
        if not any(name.endswith(".CollaborationPr1Tests." + case) for name in names):
            raise ValueError("Missing collaboration boundary: " + case)
    for marker in ("CA38_", "CA39_", "CA40_", "CA41_CA43_", "CA42_"):
        if not any(".LeadCoordinatorTests." + marker in name for name in names):
            raise ValueError("Missing Lead coordinator case: " + marker)
    for marker in ("CA44_", "CA45_", "CA46_CA47_", "CA48_", "CA49_"):
        if not any(".LegionSquadTests." + marker in name for name in names):
            raise ValueError("Missing Legion squad case: " + marker)
    if sum(".ClassicTests.D28_" in name for name in names) < 8:
        raise ValueError("Missing D-28 session or trajectory cases")
    for case in ("Issue224_SidecarRevokeForkErasedAndExcludedKindsZeroResurrection",
                 "Issue224_AHandoffDoesNotSendUnselectedTasksOrCacheRowsWithinTheSequenceRange",
                 "Issue224_IncognitoNeverWritesAnActiveWorkCache",
                 "Issue227_ProviderHubFallsBackOn400And422AndSseFirstEventWithoutCooldown"):
        if not any(name.endswith(".M2RobustnessTests." + case) for name in names):
            raise ValueError("Missing M2 authority boundary: " + case)
    for suite in ("DecisionTests", "SurrogateSafeClipTests", "RetentionTests", "DocumentTests",
                  "AgentDeskTests", "JournalTests", "GoContractTests", "LinuxSecretServiceTests",
                  "OrderingTests", "ContextTests", "CrashTests", "DeadlineTests", "ClassicTests",
                  "NavigationTests", "SkillTests", "AttemptTests", "LiupeiTests", "LiupeiHarnessTests",
                  "HarnessProtocolTests", "DialogueTests", "ProjectToolsTests", "ProjectBrowserTests",
                  "AttachmentTests", "ShellCompletionTests", "UsageProviderTests", "UsageRuntimeTests",
                  "UsageLinkTests", "RequisiteVarietyProbesTests", "DesktopMemoryTests", "DesktopMemoryQueryPlanTests",
                  "WorkbenchModuleResetTests"):
        if not any(("." + suite + ".") in name for name in names):
            raise ValueError(f"Missing workbench suite: {suite}")
    counts = {}
    for method, expected in (("OrderingTests.RegressionOrder", 240), ("CrashTests.T07_", 11),
                             ("ContextTests.T11_OneHundredTurns", 3), ("ContextTests.T11_Repeated", 1),
                             ("AgentDeskTests.T02_T13_AnUnverifiedClaim", 2),
                             ("GoContractTests.T14_G3_AllEighteenJobs", 1)):
        counts[method] = sum(("." + method) in name for name in names)
        if counts[method] != expected:
            raise ValueError(f"Incomplete {method} coverage: {counts[method]} != {expected}")
    paired = {f'Longe.Agent.Tests.PairedTests.SharedScenario(key: "A{i:02d}")' for i in range(1, 15)}
    order = {f'Longe.Agent.Tests.OrderingTests.RegressionOrder(scenario: "T{scenario:02d}", seed: {seed}, first: {first})'
             for scenario in (3, 4, 6, 7, 9, 10) for seed in range(1, 21) for first in (True, False)}
    if not (paired | order) <= names:
        raise ValueError("Missing shared inputs or ordering seeds")
    counts["shared"] = len(paired)
    rows = [line.partition("G2-METRICS ")[2]
            for record in records for line in (record.findtext(".//{*}StdOut") or "").splitlines()
            if line.startswith("G2-METRICS ")]
    if len(rows) != 1:
        raise ValueError("Missing or duplicate G2 wire measurements")
    hops = json.loads(rows[0])
    if len(hops) != 11 or any(x["request"] != i or x["reserve"] != (512 if i <= 2 else 1024) or
                              not 0 < x["bytes"] < x["bound"] <= (2048 if i <= 2 else 4096) or
                              not 0 < sum(x[k] for k in ("system", "schema", "material", "history", "summary")) <= x["bytes"]
                              for i, x in enumerate(hops, 1)):
        raise ValueError("Out of bounds or incomplete G2 wire measurements")
    return {"passed": passed, "skipped": 0, "coverage": counts,
            "loopback": {"liveRequests": 0, "exchanges": len(hops),
                         "maxEstimatedInput": max(x["bound"] for x in hops)}}


def check_host_replay(rows, cases):
    # Preserve the 459 existing Host cases and require each bundled companion decision.
    beside = {(home, state, trusted) for home in ("prepare", "open", "management")
              for state in ("fresh", "active", "disabled", "removed", "repair", "unreadable")
              for trusted in (False, True)}
    choices = [v for v in rows if v["op"] == "beside"]
    if (len(rows) != 459 + len(beside) or len(choices) != len(beside) or
            {(v["home"], v["state"], v["trusted"]) for v in choices} != beside):
        raise ValueError("Incomplete Longe vector coverage")
    prefix = "Formal.Replay.Tests.HostFormalVectorTests.MatchesLean"
    expected = {f'{prefix}(op: "{v["op"]}", name: "{v["name"]}")' for v in rows}
    runs = [r.attrib["testName"] for r in cases if r.attrib["testName"].startswith(prefix + "(")]
    if len(expected) != len(rows) or len(runs) != len(rows) or set(runs) != expected:
        raise ValueError("Expected one real replay per distinct Host vector")


def formal():
    env = dict(os.environ, LONGE_FORMAL_REPORT=str(OUT / "model.trx"))
    env.pop("FORMAL_VECTORS_DIR", None)
    env.pop("FORMAL_GATE_REPLAY_TESTS", None)
    run(["bash","formal/gate/formal-gate.sh"], env=env)
    vectors = (ROOT / "formal/vectors/host-vectors.json").read_bytes()
    host_rows = json.loads(vectors)["vectors"]
    count = len(host_rows)
    cases = ET.parse(output("model.trx")).findall(".//{*}UnitTestResult")
    check_host_replay(host_rows, cases)
    workbench = (ROOT / "formal/vectors/workbench-vectors.json").read_bytes()
    inputs = json.loads(workbench)["vectors"]
    runs = [r.attrib["testName"] for r in cases if "WorkbenchFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    # S-12 / D-136 adds 18 receipt and 16 destination-set combinations; D-149 adds 8 chatScope combinations.
    if len(inputs) != 742 or len(runs) != len(inputs) or len(set(runs)) != len(inputs):
        raise ValueError("Incomplete or duplicate workbench replay")
    harness = (ROOT / "formal/vectors/harness-vectors.json").read_bytes()
    driver = json.loads(harness)["vectors"]
    replays = [r.attrib["testName"] for r in cases if "HarnessFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(driver) != 288 or len(replays) != len(driver) or len(set(replays)) != len(driver):
        raise ValueError("Incomplete or duplicate harness replay")
    views_bytes = (ROOT / "formal/vectors/views-vectors.json").read_bytes()
    views_inputs = json.loads(views_bytes)["vectors"]
    views_replays = [r.attrib["testName"] for r in cases if "ViewsFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(views_inputs) != 132 or len(views_replays) != len(views_inputs) or len(set(views_replays)) != len(views_inputs):
        raise ValueError("Incomplete or duplicate views replay")
    protocol = (ROOT / "formal/vectors/harness-protocol-vectors.json").read_bytes()
    protocol_inputs = json.loads(protocol)["vectors"]
    protocol_runs = [r.attrib["testName"] for r in cases if "HarnessProtocolFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    # #64 adds 68 deterministic contract and open-ledger cases to the 604 prior ones.
    if len(protocol_inputs) != 672 or len(protocol_runs) != len(protocol_inputs) or len(set(protocol_runs)) != len(protocol_inputs):
        raise ValueError("Incomplete or duplicate harness protocol replay")
    liupei = (ROOT / "formal/vectors/liupei-vectors.json").read_bytes()
    liupei_cases = json.loads(liupei)["vectors"]
    liupei_replays = [r.attrib["testName"] for r in cases if "LiupeiFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(liupei_cases) != 460 or len(liupei_replays) != len(liupei_cases) or len(set(liupei_replays)) != len(liupei_cases):
        raise ValueError("Incomplete or duplicate liupei replay")
    storage = (ROOT / "formal/vectors/storage-vectors.json").read_bytes()
    storage_inputs = json.loads(storage)["vectors"]
    storage_runs = [r.attrib["testName"] for r in cases if "StorageFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(storage_inputs) != 462 or len(storage_runs) != len(storage_inputs) or len(set(storage_runs)) != len(storage_inputs):
        raise ValueError("Incomplete or duplicate storage replay")
    # D-47 batch 1A. The reins, gates, covenant, promotion, reserve, badge and 察传察今 decisions.
    reins = (ROOT / "formal/vectors/liupei-reins-vectors.json").read_bytes()
    reins_cases = json.loads(reins)["vectors"]
    reins_replays = [r.attrib["testName"] for r in cases if "LiupeiReinsFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(reins_cases) != 1422 or len(reins_replays) != len(reins_cases) or len(set(reins_replays)) != len(reins_cases):
        raise ValueError("Incomplete or duplicate liupei reins replay")
    m4 = {}
    # Host F-12 (D-99), M15 #330 (R-77..R-81), M15 #331 (R-82..R-86, D-118, D-119), and M15 #340 (R-95..R-97).
    for file, cls, expected in (("admission-vectors.json", "AdmissionFormalVectorTests", 587),
                                ("app-network-vectors.json", "AppNetworkFormalVectorTests", 101),
                                ("app-accounts-vectors.json", "AppAccountsFormalVectorTests", 57),
                                ("external-publish-vectors.json", "ExternalPublishFormalVectorTests", 65),
                                ("memory-selection-vectors.json", "MemorySelectionFormalVectorTests", 40),
                                ("dependencies-vectors.json", "DependenciesFormalVectorTests", 309),
                                ("local-package-vectors.json", "LocalPackageFormalVectorTests", 10),
                                ("local-agent-vectors.json", "LocalAgentFormalVectorTests", 376),
                                ("memory-delivery-vectors.json", "MemoryDeliveryFormalVectorTests", 64),
                                ("wiring-vectors.json", "WiringFormalVectorTests", 285),
                                ("references-vectors.json", "ReferencesFormalVectorTests", 374),
                                ("library-skill-vectors.json", "LibrarySkillFormalVectorTests", 48),
                                ("app-worker-vectors.json", "AppWorkerFormalVectorTests", 1209),
                                ("remote-access-vectors.json", "RemoteAccessFormalVectorTests", 333),
                                ("remote-daemon-vectors.json", "RemoteDaemonFormalVectorTests", 333),
                                ("github-app-vectors.json", "GitHubAppFormalVectorTests", 103),
                                ("surface-copy-vectors.json", "SurfaceCopyTests", 32),
                                ("surface-app-vectors.json", "SurfaceAppTests", 104),
                                ("generated-ui-vectors.json", "GeneratedUiTests", 32),
                                ("workbench-modules-vectors.json", "WorkbenchModulesFormalVectorTests", 208),
                                ("liupei-gate-vectors.json", "LiupeiGateFormalVectorTests", 2836)):
        raw = (ROOT / "formal/vectors" / file).read_bytes()
        rows = json.loads(raw)["vectors"]
        # Use TRX testId for uniqueness because xUnit truncates display names longer than 50 chars.
        runs = [r.attrib["testId"] for r in cases if f"{cls}.MatchesLean" in r.attrib["testName"]]
        if len(rows) != expected or len(runs) != len(rows) or len(set(runs)) != len(rows):
            raise ValueError(f"Incomplete or duplicate replay of {file}")
        m4[file] = {"vectors": len(rows), "sha256": sha256(raw).hexdigest(),
                    "rejections": sum(isinstance(v["expected"], str) and v["expected"].split(":")[0].isupper()
                                      and v["expected"] != "OK" for v in rows)}
    m4_total = sum(x["vectors"] for x in m4.values())
    # D-89 (#180). TurnCheck & ColdReview decision cores.
    turn_check = (ROOT / "formal/vectors/turn-check-vectors.json").read_bytes()
    turn_check_cases = json.loads(turn_check)["vectors"]
    turn_check_runs = [r.attrib["testName"] for r in cases if "TurnCheckFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(turn_check_cases) != 950 or len(turn_check_runs) != len(turn_check_cases) or len(set(turn_check_runs)) != len(turn_check_cases):
        raise ValueError("Incomplete or duplicate turn-check replay")
    cold_review = (ROOT / "formal/vectors/cold-review-vectors.json").read_bytes()
    cold_review_cases = json.loads(cold_review)["vectors"]
    cold_review_runs = [r.attrib["testName"] for r in cases if "ColdReviewFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(cold_review_cases) != 308 or len(cold_review_runs) != len(cold_review_cases) or len(set(cold_review_runs)) != len(cold_review_cases):
        raise ValueError("Incomplete or duplicate cold-review replay")
    # R-54 and R-67. The original 1,240 grant cases plus 1,352 bundled-read cases (D-130).
    resource_grant = (ROOT / "formal/vectors/resource-grant-vectors.json").read_bytes()
    resource_grant_cases = json.loads(resource_grant)["vectors"]
    resource_grant_runs = [r.attrib["testName"] for r in cases if "ResourceGrantFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(resource_grant_cases) != 2592 or len(resource_grant_runs) != len(resource_grant_cases) or len(set(resource_grant_runs)) != len(resource_grant_cases):
        raise ValueError("Incomplete or duplicate resource-grant replay")
    # D-104 (#242). M13 Team Host isolation, materialization, revocation, zero reverse-RPC, invites & CAS.
    team_host = (ROOT / "formal/vectors/team-host-vectors.json").read_bytes()
    team_host_cases = json.loads(team_host)["vectors"]
    team_host_runs = [r.attrib["testName"] for r in cases if ".TeamHostFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(team_host_cases) != 412 or len(team_host_runs) != len(team_host_cases) or len(set(team_host_runs)) != len(team_host_cases):
        raise ValueError("Incomplete or duplicate team-host replay")
    # D-88, D-90 (#184). Longe Worker isolation, config, taint and lifecycle decision cores.
    worker_vectors = {}
    for file, cls, expected in (("worker-isolation-vectors.json", "WorkerIsolationFormalVectorTests", 292),
                                ("worker-config-vectors.json", "WorkerConfigFormalVectorTests", 300),
                                ("worker-taint-vectors.json", "WorkerTaintFormalVectorTests", 221),
                                ("worker-lifecycle-vectors.json", "WorkerLifecycleFormalVectorTests", 201)):
        raw = (ROOT / "formal/vectors" / file).read_bytes()
        rows = json.loads(raw)["vectors"]
        # Use TRX testId for uniqueness because xUnit truncates display names longer than 50 chars.
        runs = [r.attrib["testId"] for r in cases if f"{cls}.MatchesLean" in r.attrib["testName"]]
        if len(rows) != expected or len(runs) != len(rows) or len(set(runs)) != len(rows):
            raise ValueError(f"Incomplete or duplicate replay of {file}")
        worker_vectors[file] = {"vectors": len(rows), "sha256": sha256(raw).hexdigest()}
    worker_total = sum(x["vectors"] for x in worker_vectors.values())
    # R-22, R-3 (#306–308). Check every launch decision and every background admission.
    command_bytes = (ROOT / "formal/vectors/command-vectors.json").read_bytes()
    command_cases = json.loads(command_bytes)["vectors"]
    command_runs = [r.attrib["testName"] for r in cases if "CommandFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(command_cases) != 128 or len(command_runs) != 128 or len(set(command_runs)) != 128:
        raise ValueError("Incomplete or duplicate command replay")
    # D-106 / F-14 (#261). Session groups & custom tags formal decision core.
    org_bytes = (ROOT / "formal/vectors/session-organization-vectors.json").read_bytes()
    org_cases = json.loads(org_bytes)["vectors"]
    org_runs = [r.attrib["testName"] for r in cases if "SessionOrganizationFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(org_cases) != 140 or len(org_runs) != len(org_cases) or len(set(org_runs)) != len(org_cases):
        raise ValueError("Incomplete or duplicate session-organization replay")
    # S-11, S-12 / R-10. 64 validity combinations, four fixed and eight dynamic budgets, 16 clock projections.
    meter_bytes = (ROOT / "formal/vectors/context-meter-vectors.json").read_bytes()
    meter_cases = json.loads(meter_bytes)["vectors"]
    meter_runs = [r.attrib["testName"] for r in cases if "ContextMeterFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(meter_cases) != 92 or len(meter_runs) != len(meter_cases) or len(set(meter_runs)) != len(meter_cases):
        raise ValueError("Incomplete or duplicate context-meter replay")
    # #228 / #334 / #339 / R-56 / R-87 / R-88 / A-102 / A-142 / A-144: shared C#/JS reference parser + Lean parse/owner replay,
    # fragment sanitizer whitelist parity, local fake Dengxia server unit checks, and Shiye manuscript provenance JS replay.
    run(["node", "--test", "--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "references-js.xml"),
         "tests/references.test.mjs", "tests/fragment-sanitizer.test.mjs", "tests/dengxia-mock.test.mjs",
         "tests/shiye-provenance.test.mjs"])
    run(["python3", "-B", "build/check-results.py", "references-js.xml"])
    ref_js = len(list(ET.parse(output("references-js.xml")).iter("testcase")))
    if ref_js < 139:
        raise ValueError("Missing JS reference parser / fragment sanitizer / dengxia-mock / shiye-provenance parity tests")
    # M15 #339 Part 1 / Shiye R-17..R-18 / A-50..A-52. Manuscript provenance monotonicity & same-volume card merge formal replay.
    ms_prov = (ROOT / "formal/vectors/manuscript-provenance-vectors.json").read_bytes()
    ms_prov_cases = json.loads(ms_prov)["vectors"]
    ms_prov_runs = [r.attrib["testName"] for r in cases if "ManuscriptProvenanceFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(ms_prov_cases) != 128 or len(ms_prov_runs) != len(ms_prov_cases) or len(set(ms_prov_runs)) != len(ms_prov_cases):
        raise ValueError("Incomplete or duplicate manuscript-provenance replay")
    # M15 #339 Part 2 / Host R-94 / Shiye R-21..R-22 / Workbench R-65. Manuscript typeset consent, file-based relay & publish separation formal replay.
    ms_typeset = (ROOT / "formal/vectors/manuscript-typeset-vectors.json").read_bytes()
    ms_typeset_cases = json.loads(ms_typeset)["vectors"]
    ms_typeset_runs = [r.attrib["testName"] for r in cases if "ManuscriptTypesetFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(ms_typeset_cases) != 328 or len(ms_typeset_runs) != len(ms_typeset_cases) or len(set(ms_typeset_runs)) != len(ms_typeset_cases):
        raise ValueError("Incomplete or duplicate manuscript-typeset replay")
    rearview = (ROOT / "formal/vectors/rearview-vectors.json").read_bytes()
    rearview_cases = json.loads(rearview)["vectors"]
    rearview_runs = [r.attrib["testName"] for r in cases if "RearviewFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(rearview_cases) != 54 or len(rearview_runs) != len(rearview_cases) or len(set(rearview_runs)) != len(rearview_cases):
        raise ValueError("Incomplete or duplicate rearview replay")
    # D-105 (#71, #67). M9 collaboration work-item ownership, cross-role budget and executable charter gate.
    collab_vectors = {}
    for file, cls, expected in (("work-ownership-vectors.json", "WorkOwnershipFormalVectorTests", 112),
                                ("charter-gate-vectors.json", "CharterGateFormalVectorTests", 243),
                                ("lead-legion-vectors.json", "LeadLegionFormalVectorTests", 391)):
        raw = (ROOT / "formal/vectors" / file).read_bytes()
        rows = json.loads(raw)["vectors"]
        # Use TRX testId for uniqueness because xUnit truncates display names longer than 50 chars.
        runs = [r.attrib["testId"] for r in cases if f"{cls}.MatchesLean" in r.attrib["testName"]]
        if len(rows) != expected or len(runs) != len(rows) or len(set(runs)) != len(rows):
            raise ValueError(f"Incomplete or duplicate replay of {file}")
        collab_vectors[file] = {"vectors": len(rows), "sha256": sha256(raw).hexdigest()}
    collab_total = sum(x["vectors"] for x in collab_vectors.values())
    # S-13 / R-5. The replay enumerates all 64 permission rows in one test.
    web_bytes = (ROOT / "formal/vectors/web-permission-vectors.json").read_bytes()
    web_rows = json.loads(web_bytes)["vectors"]
    web_runs = [r for r in cases if r.attrib["testName"].endswith("WebPermissionFormalVectorTests.ExhaustivePermissionMatrixMatchesLean")]
    if len(web_rows) != 64 or len(web_runs) != 1:
        raise ValueError("Missing web permission replay")
    # D-102, D-107 (#209, #210). Unified memory policy formal replay.
    memory_policy = (ROOT / "formal/vectors/memory-policy-vectors.json").read_bytes()
    memory_policy_cases = json.loads(memory_policy)["vectors"]
    memory_policy_runs = [r.attrib["testName"] for r in cases if "MemoryPolicyFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(memory_policy_cases) != 1111 or len(memory_policy_runs) != len(memory_policy_cases) or len(set(memory_policy_runs)) != len(memory_policy_cases):
        raise ValueError("Incomplete or duplicate memory-policy replay")
    # Collaboration CR-24..CR-28 (#234). TaskBoard four-column single-writer formal replay.
    taskboard = (ROOT / "formal/vectors/taskboard-vectors.json").read_bytes()
    taskboard_cases = json.loads(taskboard)["vectors"]
    taskboard_runs = [r.attrib["testName"] for r in cases if "TaskBoardFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    if len(taskboard_cases) != 99 or len(taskboard_runs) != len(taskboard_cases) or len(set(taskboard_runs)) != len(taskboard_cases):
        raise ValueError("Incomplete or duplicate taskboard replay")
    # M17 (#399). AG-UI 1.0 admission, read-only tool scope, run lifecycle, interview resume & external handoff replay.
    ag_ui = (ROOT / "formal/vectors/ag-ui-protocol-vectors.json").read_bytes()
    ag_ui_cases = json.loads(ag_ui)["vectors"]
    ag_ui_runs = [r.attrib["testId"] for r in cases if "AgUiProtocolFormalVectorTests.MatchesLean" in r.attrib["testName"]]
    ag_ui_domain = [r for r in cases if r.attrib["testName"].endswith("AgUiProtocolFormalVectorTests.ExhaustiveDomainHasExactSizeAndAllOpsReplayed")]
    if len(ag_ui_cases) != 329 or len(ag_ui_runs) != len(ag_ui_cases) or len(set(ag_ui_runs)) != len(ag_ui_cases) or len(ag_ui_domain) != 1:
        raise ValueError("Incomplete or duplicate ag-ui-protocol replay")
    return {"passed":check_trx("model.trx", count + len(inputs) + len(driver) + len(views_inputs) + len(protocol_inputs) + len(liupei_cases)
                               + len(storage_inputs) + len(reins_cases) + m4_total + len(turn_check_cases) + len(cold_review_cases)
                               + len(team_host_cases) + len(resource_grant_cases) + worker_total + collab_total + len(command_cases) + len(memory_policy_cases) + len(rearview_cases) + len(org_cases) + len(ms_prov_cases) + len(ms_typeset_cases) + len(meter_cases) + len(taskboard_cases) + len(ag_ui_cases) + 3),
            "agUiProtocolVectors":len(ag_ui_cases), "agUiProtocolSha256":sha256(ag_ui).hexdigest(),
            "collaboration":collab_vectors,
            "taskboardVectors":len(taskboard_cases), "taskboardSha256":sha256(taskboard).hexdigest(),
            "manuscriptProvenanceVectors":len(ms_prov_cases), "manuscriptProvenanceSha256":sha256(ms_prov).hexdigest(),
            "manuscriptTypesetVectors":len(ms_typeset_cases), "manuscriptTypesetSha256":sha256(ms_typeset).hexdigest(),
            "resourceGrantVectors":len(resource_grant_cases), "resourceGrantSha256":sha256(resource_grant).hexdigest(),
            "referencesJsParity": ref_js,
            "webPermissionVectors":len(web_rows), "webPermissionSha256":sha256(web_bytes).hexdigest(),
            "worker":worker_vectors,
            "memoryPolicyVectors":len(memory_policy_cases), "memoryPolicySha256":sha256(memory_policy).hexdigest(),
            "rearviewVectors":len(rearview_cases), "rearviewSha256":sha256(rearview).hexdigest(),
            "commandVectors":len(command_cases), "commandSha256":sha256(command_bytes).hexdigest(),
            "sessionOrganizationVectors":len(org_cases),
            "contextMeterVectors":len(meter_cases), "contextMeterSha256":sha256(meter_bytes).hexdigest(),
            "sessionOrganizationSha256":sha256(org_bytes).hexdigest(),
            "hostVectors":count,
            "storageVectors":len(storage_inputs), "storageSha256":sha256(storage).hexdigest(),
            "sha256":sha256(vectors).hexdigest(), "workbenchVectors":len(inputs),
            "workbenchSha256":sha256(workbench).hexdigest(),
            "workbenchDenials":sum(v["expected"] == "denied" for v in inputs),
            "harnessVectors":len(driver), "harnessSha256":sha256(harness).hexdigest(),
            "harnessDenials":sum(v["expected"] == "denied" for v in driver),
            "viewsVectors":len(views_inputs), "viewsSha256":sha256(views_bytes).hexdigest(),
            "harnessProtocolVectors":len(protocol_inputs),
            "harnessProtocolSha256":sha256(protocol).hexdigest(),
            "harnessProtocolDenials":sum(v["expected"] in ("deny", "denied") for v in protocol_inputs),
            "liupeiVectors":len(liupei_cases), "liupeiSha256":sha256(liupei).hexdigest(),
            "liupeiReinsVectors":len(reins_cases), "liupeiReinsSha256":sha256(reins).hexdigest(),
            "turnCheckVectors":len(turn_check_cases), "turnCheckSha256":sha256(turn_check).hexdigest(),
            "coldReviewVectors":len(cold_review_cases), "coldReviewSha256":sha256(cold_review).hexdigest(),
            "teamHostVectors":len(team_host_cases), "teamHostSha256":sha256(team_host).hexdigest(),
            "m4":m4}


def worker():
    # M10/M11 Longe Worker (D-88, D-90, D-102). Portable core, server runtime and the embedded workbench (A-1..A-20, M11 A-2..A-12).
    run(["dotnet", "test", "tests/Longe.Agent.Core.Tests", "--nologo", "--logger",
         "trx;LogFileName=agent-core.trx", "--results-directory", str(OUT)])
    core = check_trx("agent-core.trx", 73)
    core_names = {r.attrib["testName"] for r in ET.parse(output("agent-core.trx")).findall(".//{*}UnitTestResult")}
    if sum(".CredentialPhishingScreenerTests." in name for name in core_names) < 35:
        raise ValueError("Missing R-14 screening cases")
    for case in ("ActiveWorkCompactorTests.R10_DerivedInputsCannotCreateSelectedSourceFacts",
                 "ProviderDefenseTests.CacheErrorsCannotBeSynthesizedByEchoedInputOrPartialGeneration",
                 "ProviderDefenseTests.TurnToolGateReturnsNewCopyAndStripsDisallowedAndDiscoveryTools"):
        if not any(name.endswith("." + case) for name in core_names):
            raise ValueError("Missing M2 defense: " + case)
    run(["dotnet", "test", "tests/Longe.Worker.Tests", "--nologo", "--logger",
         "trx;LogFileName=worker.trx", "--results-directory", str(OUT)])
    server = check_trx("worker.trx", 371)
    names = {r.attrib["testName"] for r in ET.parse(output("worker.trx")).findall(".//{*}UnitTestResult")}
    for marker in ("A17_PersonalMcpGovernance", "PersonalMcpProxyAndSizeCapTests", "LiupeiExecutorTests", "UnifiedMemoryUpgradeTests", "SqliteQueryPlanTests"):
        if not any(marker in name for name in names):
            raise ValueError(f"Missing worker case: {marker}")
    worker_evidence.check_robustness(names)
    for probe in ("AgUiDualClientInteropTests.IndependentDotNetClient_ContractCompare_Resume_DisconnectRecovery_Unauthorized_WriteDeny_Stop",
                  "AgUiDisableDrillTests.DisableEntry_BlocksNewAgUiWith503_PreservesPriorReceiptsAndLegacyEntry_AndReEnableZeroAutoReplay"):
        if not any(name.endswith("." + probe) for name in names):
            raise ValueError("Missing M17 Worker case: " + probe)
    for marker, expected in (("ProfilePolicyGrading_", 1), ("OutboundSecretShape_", 1),
                             ("SseSlidingWindow_", 1), ("TightenDuringModelCall_", 2),
                             ("ToolOutputPhishing_", 2), ("PersonalMcpRawChinesePhishing_", 1),
                             ("LegacySqliteProfileSchema_", 1), ("ProfileTightensAtWrite_", 9), ("CompactionDoesNotRevive", 3)):
        if sum(".PhishingDefenseIntegrationTests.A22_" + marker in name for name in names) != expected:
            raise ValueError("Missing Worker A-22 coverage for " + marker)
    if sum(".RoutineHardeningTests.A22_RoutineDoesNotBypassDefense(" in name for name in names) != 11:
        raise ValueError("Missing Worker A-22 scheduled routine checks")
    if sum(".ConfirmationCardRaceTests.A22_ConfirmedWriteScreensReplyWithoutChangingOutcome(" in name for name in names) != 10:
        raise ValueError("Missing Worker A-22 confirmation outcome checks")
    if sum(".ToolResponseScreeningTests.InvalidUtf16DoesNotHideAdjacentFields(" in name for name in names) != 4:
        raise ValueError("Missing Worker A-22 structured response checks")
    # #236. Keep the optional large-store probe buildable against production APIs on every host.
    run(["dotnet", "build", "tools/perf/Longe.PerfHarness", "--nologo", "-m:1"])
    # S-14 / A-18, A-19, A-20 & M11 Worker memory UI. Runs on the node_modules the browser lane installed.
    run(["node", "--test", "--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "worker-embed.xml"), "tests/browser/worker-embed.test.mjs"])
    run(["python3", "-B", "build/check-results.py", "worker-embed.xml"])
    embed = len(list(ET.parse(output("worker-embed.xml")).iter("testcase")))
    embed_names = {r.get("name", "") for r in ET.parse(output("worker-embed.xml")).iter("testcase")}
    worker_evidence.check_embed(embed_names)
    denied = {"A-22 / " + reason + "后撤回凭据确认，隔离未发草稿" for reason in ("重连被拒", "快照被拒")}
    denied.add("A-22 / 确认发送不替代服务端回执，错配后重试并在撤权时隔离草稿")
    if embed < 26 or not denied.issubset(embed_names) or not any(
            name.startswith("A-22 / phishing defense banners") for name in embed_names):
        raise ValueError("Missing worker embed browser check")
    run(["node", "--test", "--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "worker-memory-m11.xml"), "tests/browser/worker-memory-m11.test.mjs"])
    run(["python3", "-B", "build/check-results.py", "worker-memory-m11.xml"])
    worker_mem_ui = len(list(ET.parse(output("worker-memory-m11.xml")).iter("testcase")))
    if worker_mem_ui < 1:
        raise ValueError("Missing worker M11 memory UI browser check")
    # M17 / A-26. Each browser file must actually produce a passing JUnit case. Separate
    # these loopback Worker restarts from the desktop workbench suite (M17 #404).
    agui_files = ("ag-ui-dual-clients.test.mjs", "ag-ui-baici.test.mjs", "ag-ui-e2e-and-disable.test.mjs")
    run(["node", "--test", "--test-concurrency=1", "--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "worker-ag-ui.xml"),
         *("tests/browser/" + name for name in agui_files)])
    run(["python3", "-B", "build/check-results.py", "worker-ag-ui.xml"])
    agui_cases = list(ET.parse(output("worker-ag-ui.xml")).iter("testcase"))
    agui_counts = {name: sum(Path(c.get("file", "")).name == name for c in agui_cases) for name in agui_files}
    if not all(agui_counts.values()):
        raise ValueError(f"Missing M17 browser cases: {agui_counts}")
    return {"agentCore": core, "worker": server, "embedBrowser": embed, "workerMemoryBrowser": worker_mem_ui,
            "agUiBrowser": agui_counts,
            "postgres": "not run by this gate, see build/test-worker-postgres.py for isolated HTTP and store verification",
            "optionalVectors": "loopback embedding server only, no live external embedding cloud"}


def python_suite(path, name):
    run(["python3","-B","build/check-python.py",path,"test_*.py",str(OUT/name)])
    run(["python3","-B","build/check-results.py",name])
    return json.loads(output(name).read_bytes())


def browser():
    # R-16. Exercise the shared JS directly and require every Lean case by name.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "thread-ledger.xml"),"tests/workbench/thread-state-ledger.test.mjs"])
    run(["python3","-B","build/check-results.py","thread-ledger.xml"])
    ledger_rows = list(ET.parse(output("thread-ledger.xml")).iter("testcase"))
    ledger_vectors = json.loads((ROOT/"formal/vectors/thread-ledger-vectors.json").read_bytes())["vectors"]
    expected = {"R-16 replay " + v["op"] + "/" + v["name"] for v in ledger_vectors}
    if len(expected) != 13 or not expected.issubset({r.get("name") for r in ledger_rows}):
        raise ValueError("Incomplete thread ledger replay")
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "loopback.xml"),"tests/browser/loopback.test.mjs"])
    run(["python3","-B","build/check-results.py","loopback.xml"])
    if len(list(ET.parse(output("loopback.xml")).iter("testcase"))) < 3:
        raise ValueError("Missing strict loopback tests")
    run(["npm","ci","--prefer-offline","--ignore-scripts","--no-audit","--no-fund"],
        cwd=ROOT/"tests/browser")
    run(["python3", "-B", "tests/browser/production_entry.py"])
    run(["python3", "-B", "tests/browser/production_layout.py"])
    # #146: run entry, connection and domain-split workbench suites (70+ cases) with bounded
    # file-level concurrency (default 3 on >=8 cores, 2 on >=4 cores, else 1) and record elapsed time.
    cpu_count = os.cpu_count() or 1
    default_concurrency = 3 if cpu_count >= 8 else (2 if cpu_count >= 4 else 1)
    raw_conc = os.environ.get("LONGE_BROWSER_CONCURRENCY")
    main_suite_concurrency = max(1, int(raw_conc)) if raw_conc else default_concurrency
    workbench_files = [f"tests/browser/{name}" for name, _ in workbench_evidence.WORKBENCH_TEST_FILES]
    main_suite_start = time.monotonic()
    try:
        run(["node","--test",f"--test-concurrency={main_suite_concurrency}","--test-reporter=junit",
             "--test-reporter-destination=" + str(OUT / "browser.xml"),"tests/browser/entry.test.mjs",
             "tests/browser/connection.test.mjs",*workbench_files],
            # D-59. Parallel profiles must not inherit one fixed port from the developer shell.
            # Most tests have their own deadlines. The suite-wide hang guard also has to accommodate
            # 77 tests taking over 30 minutes when other local verifications are running.
            env=dict(os.environ, LONGE_DEV_PORT="0"), timeout=3600)
    except subprocess.CalledProcessError:
        # Tests use synthetic data and never include credentials. Do not print opaque session URLs.
        log = output("browser.xml").read_text()
        print(re.sub(r"[a-fA-F0-9]{48,}", "[redacted]", log)[:5500], flush=True)
        raise
    main_suite_seconds = round(time.monotonic() - main_suite_start, 2)
    run(["python3","-B","build/check-results.py","entry.json","recovery.json","consumer.json","prepared.json","layout.json","local-pack.json","browser.xml",
         "workbench.json","workbench-cycles.json","workbench-stream.json","workbench-void.json",
         "workbench-competition.json","workbench-revocation.json","workbench-classic.json"])
    # S-6 / A-32, A-34. The help detail checks start their own Host. Run them alone, after the
    # larger suites, on the Host built above. Without the flag their launcher would rebuild it.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "help-detail.xml"),"tests/browser/help-detail.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","help-detail.xml"])
    help_detail = len(list(ET.parse(output("help-detail.xml")).iter("testcase")))
    if help_detail < 2:
        raise ValueError("Missing help detail checks")
    # S-27 (#41), S-28 (#46). Pure meeting-room core + strict mutant check, and real E2E flow.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "m3-lesson-core.xml"),"tests/m3/lesson-core.test.mjs"])
    run(["python3","-B","build/check-results.py","m3-lesson-core.xml"])
    m3_lesson_core = len(list(ET.parse(output("m3-lesson-core.xml")).iter("testcase")))
    if m3_lesson_core < 3:
        raise ValueError("Missing M3 lesson-core unit checks")
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "m3-lesson-transfer.xml"),
         "tests/browser/m3-lesson-transfer.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","m3-lesson-transfer.xml"])
    m3_e2e = len(list(ET.parse(output("m3-lesson-transfer.xml")).iter("testcase")))
    if m3_e2e < 1:
        raise ValueError("Missing M3 lesson/transfer browser check")
    # S-10 / R-15. Real separate OS windows verified via CDP windowId on the prebuilt Host.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "windows.xml"),"tests/browser/windows.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","windows.xml","windows.json"])
    window_cases = [case.get("name", "") for case in ET.parse(output("windows.xml")).iter("testcase")]
    if sum(name.startswith("S-10 /") for name in window_cases) < 4:
        raise ValueError("Missing S-10 detached window checks")
    for prefix in ("S-31 / #50", "S-31 / lost write", "S-11 S-32 / #51", "S-11 / normal window close"):
        if not any(name.startswith(prefix) for name in window_cases):
            raise ValueError(f"Missing window acceptance: {prefix}")
    # S-28 to S-39 / R-29 to R-36. Two applications calling each other in real pages, and every decision the
    # owner takes about it, on the prebuilt Host. S-38 runs the same Host with a plan supplied from outside.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "wiring.xml"),"tests/browser/wiring.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","wiring.xml"])
    if len(list(ET.parse(output("wiring.xml")).iter("testcase"))) < 9:
        raise ValueError("Missing wiring checks between real pages")
    # S-40 to S-45 / R-37 to R-43. An application with a background program, as its owner meets it. This one also has
    # to fail on purpose, so the same Host gets it from outside.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "appworker.xml"),"tests/browser/appworker.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","appworker.xml"])
    if len(list(ET.parse(output("appworker.xml")).iter("testcase"))) < 2:
        raise ValueError("Missing background program checks in real pages")
    # S-46, S-47 / R-44. The real workbench, and a second application that came with the same Longe.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "bundled.xml"),"tests/browser/bundled.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","bundled.xml"])
    if len(list(ET.parse(output("bundled.xml")).iter("testcase"))) < 2:
        raise ValueError("Missing bundled application checks in real pages")
    # semantics/skills F-1, F-2. The signed skill library that comes with this build, in the product's own Host. The
    # home folder it looks into is a throwaway one.
    run(["node","--test","--test-concurrency=1","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "skills.xml"),"tests/browser/skills.test.mjs",
         "tests/browser/skills-creator.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","skills.xml"])
    skill_cases = [case.attrib.get("name", "") for case in ET.parse(output("skills.xml")).iter("testcase")]
    if len(skill_cases) < 11 or any(not any(case.startswith(scenario) for case in skill_cases)
                                    for scenario in ("S-7, A-25", "S-8 A-29 A-30", "S-8 A-29 /", "S-9 A-32")):
        raise ValueError("Missing skill library checks in real pages")
    # semantics/whiteboard F-1 to F-3 (D-128). The signed whiteboard in the product's own Host: long boards, two windows
    # and a save that fails. Then its page without a Host, so that single calls can be held back, and what it shows of
    # Office files and web pages. One browser at a time.
    run(["node","--test","--test-concurrency=1","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "whiteboard.xml"),"tests/browser/whiteboard.test.mjs",
         "tests/browser/whiteboard-page.test.mjs","tests/browser/whiteboard-files.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","whiteboard.xml"])
    if len(list(ET.parse(output("whiteboard.xml")).iter("testcase"))) < 33:
        raise ValueError("Missing whiteboard checks in real pages")
    for image in ("whiteboard-light", "whiteboard-dark"):
        output(image + ".png")
    # D-130 / Host R-98 / Workbench R-67. Agent 权限 flow-ribbon UI & Whiteboard local-only lock.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "agent-access.xml"),"tests/browser/agent-access.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","agent-access.xml"])
    if len(list(ET.parse(output("agent-access.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing D-130 Agent 权限 browser check")
    for image in ("agent-access-light", "agent-access-dark"):
        output(image + ".png")
    # semantics/host F-28 (D-140, R-111, S-117..S-118). 3-open prompt, read-only exclusion,
    # mechanical packaging with stripped buttons, install confirmation and restart persistence.
    run(["node","--test","--test-concurrency=1","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "surface-to-app.xml"),"tests/browser/surface-to-app.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","surface-to-app.xml"])
    if len(list(ET.parse(output("surface-to-app.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing surface-to-app checks in real pages")
    # Host S-49 to S-53 / R-46 to R-50 and workbench S-85 to S-88 / R-50 to R-53 (D-101). The desk on the prebuilt
    # Host. The local Agent programs are stand-ins, so no account is used and nothing leaves this computer.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "desk.xml"),"tests/browser/desk.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","desk.xml"])
    if len(list(ET.parse(output("desk.xml")).iter("testcase"))) < 5:
        raise ValueError("Missing desk and local Agent checks")
    # Calendar A-1 to A-9 (D-121, D-129). The almanac on its own, then the whole application on the prebuilt Host.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "calendar.xml"),
         "tests/calendar-almanac.test.mjs","tests/browser/calendar.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","calendar.xml"])
    if len(list(ET.parse(output("calendar.xml")).iter("testcase"))) < 9:
        raise ValueError("Missing calendar checks")
    for image in ("calendar-2027-newyear-light", "calendar-2027-spring-dark"):
        output(image + ".png")
    # Ledger A-1 to A-8 (D-143). Pure model invariants, then the signed bundled Ledger app in the prebuilt Host.
    run(["node","--test","--test-concurrency=1","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "ledger.xml"),
         "tests/ledger-model.test.mjs","tests/browser/ledger.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","ledger.xml"])
    if len(list(ET.parse(output("ledger.xml")).iter("testcase"))) < 6:
        raise ValueError("Missing ledger checks")
    for image in ("ledger-light", "ledger-dark"):
        output(image + ".png")
    # A-15 / D-104. Distinct ledgers and two real loopback hosts, including the no-model path.
    for result, script, minimum in (("team-ledger.xml","tests/team-ledger.test.mjs",6),
                                    ("team.xml","tests/browser/team.test.mjs",2)):
        run(["node","--test","--test-reporter=junit","--test-reporter-destination=" + str(OUT / result),script],
            env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
        run(["python3","-B","build/check-results.py",result])
        if len(list(ET.parse(output(result)).iter("testcase"))) < minimum:
            raise ValueError("Missing local/team isolation checks")
    for image in ("team-dual-light", "team-dual-dark", "team-public-390", "team-private-390", "team-no-model"):
        output(image + ".png")
    # S-13 / #310. Real desktop search settings and both approval scopes, with no live external requests.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "web-search.xml"),"tests/browser/web-search.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","web-search.xml"])
    for image in ("web-search-light", "web-search-dark", "web-review-once", "web-review-session"):
        output(image + ".png")
    # M11 / D-102 (#215). Desktop unified memory dialog, dual-track notices, consolidation & archive restore.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "memory-desktop.xml"),"tests/browser/memory-desktop.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","memory-desktop.xml"])
    if len(list(ET.parse(output("memory-desktop.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M11 desktop memory browser check")
    # M6 #136, D-105. Shiye Notes pure-page app, same-name isolation, cross-window revoke and lifecycle.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "shiye.xml"),"tests/browser/shiye.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","shiye.xml"])
    if len(list(ET.parse(output("shiye.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing Shiye Notes browser check")
    # M6 #229, D-105. Shiye longe://note/<bookId>/<noteId> @note:, PROVIDER_STOPPED and live collapse.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "shiye-pointers.xml"),"tests/browser/shiye-pointers.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","shiye-pointers.xml"])
    if len(list(ET.parse(output("shiye-pointers.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing Shiye pointer references browser check")
    # M15 #333, M15-8, M15-9. Workbench one-click note capture into Shiye, sourceKey grouping, rewire/reinstall, incognito & rebind.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "note-capture.xml"),"tests/browser/note-capture.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","note-capture.xml"])
    if len(list(ET.parse(output("note-capture.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M15 note capture browser check")
    # M15 #339 Part 1, Shiye F-10 / S-23..S-25 / R-16..R-18. Manuscript container, notebook deep copy, provenance evolution, single-card merge & zero-network E2E.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "manuscript.xml"),"tests/browser/manuscript.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","manuscript.xml"])
    if len(list(ET.parse(output("manuscript.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M15 #339 Part 1 Shiye manuscript browser check")
    # M15 #339 Part 2, Host R-94, Shiye S-26 / R-21..R-22, Workbench S-98 / R-65, Skills S-6 / R-8. Manuscript typeset, sanitized preview, bundled 灯下排版 skill & auto re-typeset E2E.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "manuscript-typeset.xml"),"tests/browser/manuscript-typeset.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","manuscript-typeset.xml"])
    if len(list(ET.parse(output("manuscript-typeset.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M15 #339 Part 2 manuscript typeset browser check")
    # M15 #340, Host R-95..R-97, Shiye S-30..S-32 / R-23..R-24, Workbench S-99 / R-66. External publish to Dengxia: login, preflight, trusted confirm, edit-while-open, receipt, idempotency, network drop recovery & Agent refusal E2E.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "manuscript-publish.xml"),"tests/browser/manuscript-publish.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","manuscript-publish.xml"])
    if len(list(ET.parse(output("manuscript-publish.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M15 #340 manuscript publish browser check")
    # D-106 / F-14 / S-91..S-94 (#261). Session groups, custom tags, preferred target, top bar, @ cross-quoting,
    # pending intent, detached window, two-window STALE and broken catalog degradation on the prebuilt Host.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "session-groups.xml"),"tests/browser/session-groups.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","session-groups.xml"])
    if len(list(ET.parse(output("session-groups.xml")).iter("testcase"))) < 4:
        raise ValueError("Missing D-106 session groups browser checks")
    # Collaboration CR-24..CR-29 (#234). TaskBoard four-column E2E browser check.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "taskboard.xml"),"tests/browser/taskboard.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","taskboard.xml"])
    if len(list(ET.parse(output("taskboard.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing #234 TaskBoard browser check")
    # M9 07/09 (#232, #233). Lead coordinator & Legion standing squads E2E checks on the prebuilt Host.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "lead-legion.xml"),"tests/browser/lead-legion.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","lead-legion.xml"])
    if len(list(ET.parse(output("lead-legion.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M9 Lead/Legion browser checks")
    # Host S-70 to S-72 / R-73 to R-76 (D-104, #247). Personal remote access UI in light/dark themes.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "remote-access.xml"),"tests/browser/remote-access.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","remote-access.xml"])
    if len(list(ET.parse(output("remote-access.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing remote access UI checks")
    # Host F-29 / R-105..R-110, Workbench R-73..R-76 (M18, #429, #430). Direct remote workbench against a real Host.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "remote-daemon.xml"),"tests/browser/remote-daemon-browser.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","remote-daemon.xml"])
    if len(list(ET.parse(output("remote-daemon.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing direct remote workbench checks")
    # Host F-18 / S-73..S-75 / R-77..R-81 (M15 #330). App network allowlist, window.Longe.request, preview/detail/reconfirm.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "app-network.xml"),"tests/browser/app-network.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","app-network.xml"])
    if len(list(ET.parse(output("app-network.xml")).iter("testcase"))) < 2:
        raise ValueError("Missing app network or multi-window address checks")
    # Host F-19 / S-76..S-81 / R-82..R-86 (M15 #331, D-118, D-119). Remote account slots, Kestrel loopback login, trusted 账户 page.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "app-accounts.xml"),"tests/browser/app-accounts.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","app-accounts.xml"])
    if len(list(ET.parse(output("app-accounts.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M15 #331 app-accounts browser checks")
    # Host F-20 / S-82..S-84 / R-56 / R-87..R-89 (M15 #334) & #336 Part 2 (S-22, host/S-54, workbench/S-89, A-47):
    # Fragment sanitizer DOMParser, Dengxia minimal reader, full install precheck, local mock service,
    # pointer registry & owner binding, capacity refusal, offline UI, and longe.resource.read@1 search + ranged read E2E.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "dengxia-app.xml"),
         "tests/browser/fragment-sanitizer.test.mjs","tests/browser/dengxia-app.test.mjs","tests/browser/dengxia-read-search.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","dengxia-app.xml"])
    if len(list(ET.parse(output("dengxia-app.xml")).iter("testcase"))) < 3:
        raise ValueError("Missing M15 #334/#336 fragment sanitizer, dengxia-app & dengxia-read-search browser checks")
    # Shiye F-11 / S-27..S-29 / R-19..R-20 / A-55..A-62 (M15 #337):
    # Dengxia highlights & notes auto-capture into Shiye dedicated highlights lane, personal commentary isolation,
    # revoke & backfill confirmation, offline queue replay, and 200-item queue ceiling.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "highlights-capture.xml"),
         "tests/browser/highlights-capture.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","highlights-capture.xml"])
    if len(list(ET.parse(output("highlights-capture.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M15 #337 highlights-capture browser checks")
    # M15 #341: Unified idempotent `./lg data seed` + continuous 甲乙丙丁 full-chain real Chromium E2E & packet audit.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "m15-e2e-linkage.xml"),
         "tests/browser/m15-e2e-linkage.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","m15-e2e-linkage.xml"])
    if len(list(ET.parse(output("m15-e2e-linkage.xml")).iter("testcase"))) < 2:
        raise ValueError("Missing M15 #341 full-chain E2E linkage browser checks")
    # M5 #135, D-71, R-90..R-93, A-149..A-155. Replaceable workbench modules and terminal hard refusal.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "workbench-modules.xml"),"tests/browser/m5-workbench-modules.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","workbench-modules.xml"])
    if len(list(ET.parse(output("workbench-modules.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing M5 replaceable workbench modules browser check")
    # D-127, R-103, S-108, A-187..A-191. App temporary drafts, modal-free close, conflict banner and failure-only prompt.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "app-drafts.xml"),"tests/browser/app-drafts.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","app-drafts.xml"])
    if len(list(ET.parse(output("app-drafts.xml")).iter("testcase"))) < 1:
        raise ValueError("Missing D-127 app-drafts browser check")
    # M19 #435..#443 (D-144, Host R-112..R-116, GitHub S-1..S-8, Calendar S-11, Workbench S-120..S-122).
    # 12 malicious payload classes, dual-theme x 3-width zero horizontal overflow, and deterministic loopback fake GitHub E2E.
    run(["node","--test","--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "github.xml"),"tests/browser/github.test.mjs"],
        env=dict(os.environ, LONGE_DEV_PREBUILT="1"))
    run(["python3","-B","build/check-results.py","github.xml"])
    if len(list(ET.parse(output("github.xml")).iter("testcase"))) < 3:
        raise ValueError("Missing M19 GitHub malicious payload, visual layout, or loopback E2E browser checks")
    for image in ("github-light-1440", "github-dark-1440", "github-light-390"):
        output(image + ".png")

    for name in ("agent-skill-blank","agent-skill-narrow","agent-skill-recovered",
                 "session-groups-1024-light","session-groups-1024-dark","session-groups-702-light","session-groups-702-dark",
                 "taskboard-1024-light","taskboard-1024-dark","taskboard-702-light","taskboard-702-dark","taskboard-390-light",
                 "lead-legion-lead-light-1024","lead-legion-lead-dark-1024","lead-legion-legion-light-1024","lead-legion-legion-dark-390",
                 "agent-surface-target","agent-surface-board","agent-surface-kept","agent-surface-keep",
                 "agent-generated-loan-1024","agent-generated-loan-390","agent-generated-choice","agent-generated-text-only",
                 "agent-liupei-agent-1024","agent-liupei-agent-702",
                 "agent-season-day","agent-season-preview",
                 "agent-rightbar-empty","agent-terminal-start","agent-terminal-sticky","agent-terminal-1360","agent-terminal-702","agent-terminal-suggestion",
                 "agent-terminal-assist","agent-terminal-consent","agent-terminal-model","agent-terminal-model-702","agent-terminal-restarted",
                 "agent-classic-blank","agent-classic-projects","agent-classic-tree","agent-classic-dark",
                 "agent-classic-two-turns","agent-classic-tool","agent-classic-trajectory","agent-classic-request",
                 "agent-classic-search","agent-classic-inspect-390","agent-classic-details","agent-classic-replay-chat",
                 "agent-classic-replay-call","agent-home-1440","agent-apps-menu","agent-projects-1024","agent-preferences",
                 "agent-home-390","agent-projects-390","agent-start-1024","agent-review-702","agent-declined-702","agent-mobile-390",
                 "agent-library-choice","agent-published-1024","agent-reading-702","workspace-library-1440","workspace-pages-820",
                 "workspace-management-1440","workspace-pair-1440","workspace-layout-1440",
                 "workspace-reversed-1440","workspace-focus-1440","workspace-pair-1120",
                 "workspace-pair-390","workspace-drawer-390","empty-1120","empty-390","management-1120","management-390","removed-1120",
                 "disabled-1120","disabled-390","removed-390",
                 "preview-1120","runtime-1120","application-390","recovery-1120","recovery-390","diagnostics-1120",
                 "reconcile-1120","reconcile-390","connection-1120","connection-390","reopen-390",
                 "retry-start-390","desktop-entry-390","expired-390","workbench-disconnected-1120",
                 "void-offer-1120","void-offer-390","void-detail-1120","void-detail-390",
                 "consumer-running-1120","consumer-running-390","consumer-stopped-1120","consumer-stopped-390",
                 "window-detached-tutorial","window-detached-session","window-detached-session-dark",
                 "window-detached-review","window-detached-tools","window-detached-revoked","window-detached-local-pack",
                 # D-101. The desk open, folded and at the narrowest width, taking apart, and handing over.
                 "desk-open-1440","desk-line-1440","desk-line-light-320","desk-line-dark-320","desk-apart-1440","desk-apart-390",
                 "desk-shelf-ready","desk-codex-answer","desk-handoff","desk-steward","desk-hint",
                 # M6 #136. Shiye Notes pure-page UI and trusted single-book grant dialog, light and dark.
                 "shiye-app-light","shiye-app-dark","shiye-grant-light","shiye-grant-dark",
                 # M6 #229. Shiye @note: picker, PROVIDER_STOPPED prompt and isolated listing, light and dark.
                 "shiye-pointers-light","shiye-pointers-dark",
                 # M3 #41, #46. Offline lesson and single-document project transfer.
                 "m3-lesson-1120","m3-lesson-390","m3-transfer-1120","m3-transfer-dark-390",
                 # M15 #333. Workbench one-click note capture, trusted rewire/incognito modals, and Shiye rebind UI, light and dark.
                 "note-capture-workbench-light","note-capture-workbench-dark","note-capture-shiye-rebind-light",
                 "note-capture-rewire-modal-light","note-capture-incognito-modal-light",
                 # M15 #337. Dengxia highlights wiring confirm modal & Shiye highlights lane (light and dark).
                 "highlights-wiring-confirm-light","highlights-shiye-light","highlights-shiye-dark",
                 # M15 #339 Part 1. Shiye manuscript container & paragraph provenance editor, light and dark.
                 "manuscript-editor-light","manuscript-editor-dark",
                 # M5 #135. Replaceable workbench models module view (zero-secret fixture), light and dark at 1120 and 390.
                 *(f"m5-models-replaced{tone}-{width}" for tone in ("","-dark") for width in (1120,390)),
                 # D-131, S-19..S-24. Local packing, dependencies and refusals, light and dark.
                 "local-pack-cancel-1120","local-pack-empty-390","local-pack-preview-1120","local-pack-refused-1120",
                 "local-pack-dependencies-1120","local-pack-dependencies-390","local-pack-depended-1120","local-pack-disabled-1120",
                 "local-pack-repair-1120","local-pack-repair-390","local-pack-repair-detail-1120","local-pack-repair-stop-1120",
                 "local-pack-repair-dark-1120","local-pack-repair-stop-dark-1120","local-pack-unmet-dark-1120",
                 "local-pack-settings-1120","local-pack-settings-dark-1120","local-pack-out-of-range-1120","local-pack-data-version-390",
                 # A-49. The normal settings title remains legible at either width.
                 "local-pack-settings-title-1120","local-pack-settings-title-390",
                 "wiring-tasks-1120","wiring-tasks-390","wiring-tasks-window",
                 "agent-usage-empty",
                 # M4, S-28 to S-38. What the owner reads and decides about wiring, at both widths, light and dark.
                 *(f"wiring-{name}{tone}-{width}" for name in ("confirm","list","settings","takeover","retry","own",
                   "upgraded","widened","reconfirm","losing","rekeyed","rekeyed-confirm","default")
                   for tone in ("","-dark") for width in (1120,390)),
                 *(f"wiring-{name}{tone}-390" for name in ("change","takeover-changed") for tone in ("","-dark")),
                 # F-12, S-40 to S-45. What the owner reads about a background program.
                 *(f"appworker-{name}{tone}-{width}" for name in ("preview","detail","held","problem","refused")
                   for tone in ("","-dark") for width in (1120,390)),
                 *(f"appworker-{name}{tone}-390" for name in ("export","retried") for tone in ("","-dark")),
                 # F-13, S-47. The list behind 「随附应用」 when more than one can be taken.
                 *(f"bundled-list{tone}-{width}" for tone in ("","-dark") for width in (1120,390)),
                 # semantics/skills S-1, S-3. What the owner reads before a skill comes in or changes.
                 *(f"skills-{name}{tone}-{width}" for name in ("discover","library","compare")
                   for tone in ("","-dark") for width in (1120,390))):
        output(name + ".png")
    if sys.platform == "darwin":
        for name in ("agent-usage-rail","agent-usage-overview","agent-usage-hover","agent-usage-detail","agent-usage-scroll","agent-usage-dark",
                     "agent-usage-menu","agent-usage-routes","agent-usage-edit","agent-usage-edit-702",
                     "agent-usage-702","agent-usage-390"):
            output(name + ".png")
    evidence = json.loads(output("entry.json").read_bytes())
    evidence["threadLedger"] = {"cases": len(ledger_rows), "replayed": len(expected)}
    evidence["mainSuiteSeconds"] = main_suite_seconds
    evidence["mainSuiteConcurrency"] = main_suite_concurrency
    evidence["mainSuiteFiles"] = ["entry.test.mjs", "connection.test.mjs", *(name for name, _ in workbench_evidence.WORKBENCH_TEST_FILES)]
    evidence["helpDetail"] = help_detail
    evidence["m3LessonCore"] = m3_lesson_core
    evidence["m3LessonTransfer"] = m3_e2e
    windows = json.loads(output("windows.json").read_bytes())
    window_checks = {"independentBoundsVerified": True, "tutorialReattached": True, "sameSessionTasks": 1,
                     "closeViewPreservedTask": True, "explicitStopTerminated": True, "crossWorkspaceLeaks": 0,
                     "popupRefusalPreservedDraft": True, "revokedOnDisable": True,
                     "revokedOnUninstallReinstall": True, "lateAttachBlocked": True, "peerAppSaved": True,
                     "shellStorageHasDraft": False, "repeatCycles": 8, "activeViewsAfterClose": 0,
                     "pendingViewsAfterClose": 0, "externalRequests": 0}
    if (type(windows.get("distinctOsWindows")) is not int or windows["distinctOsWindows"] < 3 or
            any(windows.get(k) != val for k, val in window_checks.items())):
        raise ValueError("Incomplete S-10 detached OS window evidence")
    evidence["windows"] = windows
    evidence["workbench"] = json.loads(output("workbench.json").read_bytes())
    classic = json.loads(output("workbench-classic.json").read_bytes())
    if (type(classic.get("requests")) is not int or classic["requests"] < 2 or
            any(classic.get(key) != value for key, value in
                {"turns":2,"receipts":1,"externalRequests":0,"observedAfterRestart":True,
                 "inheritedTurns":1,"inheritedGrants":0}.items())):
        raise ValueError("Missing classic trajectory, receipt or fork evidence")
    evidence["workbench"]["classic"] = classic
    cycles = json.loads(output("workbench-cycles.json").read_bytes())
    stream = json.loads(output("workbench-stream.json").read_bytes())
    void = json.loads(output("workbench-void.json").read_bytes())
    competition = json.loads(output("workbench-competition.json").read_bytes())
    revocation = json.loads(output("workbench-revocation.json").read_bytes())
    if (any(competition.get(k) != v for k,v in
            {"windows":2, "lateRejected":2, "conflicts":1, "published":1, "receipts":1,
             "preservedFormat":True, "unrelatedChanges":0, "externalRequests":0}.items()) or
            any(revocation.get(k) != v for k,v in
                {"decisions":1, "code":"DENIED", "writes":0, "receipts":0, "externalRequests":0,
                 "authorityRestored":False}.items())):
        raise ValueError("Incomplete competing decisions or revocation evidence")
    evidence["workbench"]["competition"] = competition
    evidence["workbench"]["revocation"] = revocation
    growth = stream.get("logBytes", [])
    if (len(growth) != 3 or not all(type(n) is int for n in growth) or
            not 0 < growth[0] < growth[1] < growth[2] or
            not all(type(stream.get(k)) is int and stream[k] > 0 for k in ("stopMs", "firstFrameMs")) or
            any(stream.get(key) != value for key, value in
                {"stops":1, "answers":1, "receipts":0, "externalRequests":0,
                 "retainedDraft":True, "retainedScroll":True}.items()) or
            any(void.get(key) != value for key, value in
                {"submits":2, "lookups":2, "voids":1, "accepted":1,
                 "externalRequests":0, "retainedDraft":True}.items())):
        raise ValueError("Incomplete long-stream or admission evidence")
    evidence["workbench"]["stream"] = stream
    evidence["workbench"]["void"] = void
    if (cycles.get("opens") != 30 or len(cycles.get("samples", [])) != 30 or
            cycles.get("externalRequests") != 0 or cycles.get("activeFramesAfterClose") != 0 or
            any(evidence["workbench"].get(key) != value for key, value in
                {"published":1, "declined":1, "handoff":True, "exported":True,
                 "restarted":True, "externalRequests":0}.items())):
        raise ValueError("Incomplete workbench and lifecycle evidence")
    cases = list(ET.parse(output("browser.xml")).iter("testcase"))
    for name, expected_count in (("entry.test.mjs",9), ("connection.test.mjs",3), *workbench_evidence.WORKBENCH_TEST_FILES):
        actual_count = sum(case.get("file","") == name or case.get("file","").endswith("/" + name) for case in cases)
        if actual_count < expected_count:
            raise ValueError(f"Missing browser suite: {name} ({actual_count} < {expected_count})")
    workbench_cases = [case for case in cases if workbench_evidence.is_workbench_case(case)]
    if len(workbench_cases) < sum(expected for _, expected in workbench_evidence.WORKBENCH_TEST_FILES):
        raise ValueError("Missing split workbench browser cases")
    if not any(Path(c.get("file", "")).name == "workbench-external-ag-ui.test.mjs" and
               c.get("name", "").startswith("M17 #404") for c in workbench_cases):
        raise ValueError("Missing M17 external handoff browser case")
    if not any(c.get("name", "").startswith("S-2 / A-5 A-6 A-7 A-9 A-10 A-20 /") for c in workbench_cases):
        raise ValueError("Missing real skill choice, write approval and live wiring revocation")
    if sum(case.get("file","").endswith("entry.test.mjs") and case.get("name","").startswith("A-108 /")
           for case in cases) != 1:
        raise ValueError("Missing initial desktop appearance evidence")
    for prefix, count in (("#226 /", 1), ("S-26 / #225 ", 1), ("D-27 /", 2), ("D-28 /", 2), ("D-29 /", 2), ("D-33 /", 1), ("S-44 S-38 /", 1), ("D-35 S-37 /", 1), ("S-40 S-41 S-43 /", 1), ("S-40 /", 1), ("S-37 /", 1), ("S-45 S-46 S-49 /", 1), ("S-47 S-48 S-49 /", 1), ("S-50 S-51 /", 1), ("S-51 S-52 S-53 /", 1), ("S-54 S-55 S-56 S-57 /", 1), ("S-58 S-59 S-60 S-61 S-62 /", 1), ("S-63 S-64 S-65 /", 1), ("S-66 S-72 S-76 /", 1), ("S-20 S-21 /", 1), ("S-21 /", 1)):
        if sum(case.get("name","").startswith(prefix) for case in workbench_cases) < count:
            raise ValueError("Missing workbench entry evidence for " + prefix)
    evidence["mainSuiteTests"] = len(cases)
    # D-115. Verify both owner decisions and the resulting command scopes, without mixing milestones.
    for prefix in ("S-9 / timed out command", "S-41 / command environment"):
        if sum(case.get("name", "").startswith(prefix) for case in workbench_cases) != 1:
            raise ValueError("Missing or duplicate command replay: " + prefix)
    for image in ("scope", "once", "pause", "background", "environment"):
        output(f"agent-command-{image}.png")
    evidence["additionalBrowserScenarios"] = {}
    _, evidence["m3BrowserScenarios"] = workbench_evidence.browser_scopes(
        (case.attrib["name"] for case in workbench_cases),
        additional=evidence["additionalBrowserScenarios"])
    evidence["workbench"]["cycles"] = cycles["opens"]
    evidence["workbench"]["afterClose"] = {k: cycles[k] for k in ("documents", "listeners", "nodes", "heap")}
    timings = sorted(cycles["openMs"])
    if len(timings) != 29 or any(type(n) is not int or n < 0 for n in timings):
        raise ValueError("Incomplete reopen timings")
    evidence["workbench"]["reopenMs"] = {"median": timings[14], "p95": timings[27]}
    evidence["recovery"] = json.loads(output("recovery.json").read_bytes())
    evidence["consumer"] = json.loads(output("consumer.json").read_bytes())
    consumer = {"generations":[1,2],"stops":1,"staleWrite":"DENIED","peerSaved":True,
                "listenerRemoved":True,"originalPreserved":True,"freshSaved":True,"externalRequests":0,
                "editsAfterSave":2,"uninstallStopped":True,
                "committedBeforeStop":{"writes":1,"revisionDelta":1,
                                        "oldInputPreserved":True,"oldPageAsksToCheck":True}}
    prepared = json.loads(output("prepared.json").read_bytes())
    evidence["prepared"] = prepared
    layout = json.loads(output("layout.json").read_bytes())
    evidence["layout"] = layout
    workspace_checks = {"opens":8,"overflowPages":5,"externalRequests":0,"retainedDrafts":2,"independentStop":True,
                        "resizable":True,"keyboard":True,"sameEdge":True,"panelEdges":True,"stacked":True,
                        "preferencesOnly":True,"focusRestored":True,"minimumWidth":320}
    if any(layout.get(k) != val for k,val in workspace_checks.items()):
        raise ValueError("Incomplete workspace evidence")
    expected = {"hostSha256": steps["host-build"]["evidence"]["hostSha256"],
                "platform":sys.platform,"appVersion":"1.0.0","launchers":["应用管理","Longe"],"preinstalled":True,
                "noProject":True,"emptyAfterCancel":True,"installReceipts":1,"externalRequests":0,
                "preservedDisabled":True,"restoredAfterEnable":True,"physicalCheck":False,"nativeOpener":False}
    if (any(prepared.get(key) != val for key,val in expected.items())
            or [s["stage"] for s in prepared["stages"]] != ["start","empty","disabled","between","finished"]):
        raise ValueError("Incomplete prebuilt entry evidence")
    strict = os.environ.get("LONGE_CHECK_LOOPBACK_ONLY") == "1"
    if prepared["loopbackOnlyRequired"] is not strict:
        raise ValueError("Wrong isolation mode")
    for sample in prepared["stages"]:
        seen = sample["loopbackOnly"]
        if sample["observation"] == "interfaces" and type(seen) is bool:
            if strict and not seen:
                raise ValueError("External interface in strict mode")
        elif strict or sample["observation"] != "loopback-bind-only" or seen is not None:
            raise ValueError("Insufficient or invalid network evidence")
    # A-38 adds a third application, installed once after its first install was voided.
    require = {"applications": 3, "keyboardCancel": True, "upgradeCalls": 1,
               "stateReadRecovery": True, "independentReconciliation": True, "restoredRequests": 2, "peerDisableCalls": 1,
               "directOwnerExport": True, "declaredAndAvailable": True, "peerEnabledBeforeFirstReply": True,
               "openDetailUpdated": True, "voidCalls": 3, "lateOriginalsAfterVoid": 4,
               "acceptedFirstReturnedReceipt": True, "voidedFirstInstall": True,
               "externalRequests": 0, "managementAppLoads": 0, "upgradeStopped": True, "observedGenerations": [8, 9, 10]}
    rescue = {"scriptFailureBeforeReady": True, "preservedDraft": True, "oldSessionRetained": True, "allowExport": True,
              "readOnly": True, "externalRequests": 0, "refused": "NOT_READY"}
    if (any(evidence.get(k) != val for k,val in require.items())
            or any(evidence["recovery"].get(k) != val for k,val in rescue.items())
            or any(evidence["consumer"].get(k) != val for k,val in consumer.items())
            or len(cases) < 70):
        raise ValueError("Incomplete user-entry evidence")
    print("Entry evidence:",json.dumps(evidence,ensure_ascii=False),flush=True)
    return evidence


def typography():
    run(["python3", "-B", "build/check-typography.py", "--report", str(OUT / "typography.json")])
    run(["python3", "-B", "build/check-results.py", "typography.json"])
    return json.loads(output("typography.json").read_bytes())


def workspace():
    run(["bash","build/check-workspace.sh"])
    names = ["lg.xml","longe-cli.xml","docs.json","docs-tests.xml","docs-browser.xml","board.json"]
    for name in names:
        output(name)
    run(["python3","-B","build/check-results.py",*names])
    return {name:sha256(output(name).read_bytes()).hexdigest() for name in names}


def cordis():
    run(["bash","build/verify-cordis.sh"], timeout=1800)
    evidence = json.loads(output("cordis.json").read_bytes())
    check_context(evidence, CONTEXT)
    dotnet = evidence["dotnet"]
    excluded = directory_exclusions()
    if (evidence["pass"] is not True
            or len(dotnet["projects"]) != 8 or dotnet["passed"] != sum(dotnet["projects"].values())
            or dotnet["directorySkips"] != sorted(excluded) or dotnet["passed"] + len(excluded) < 1207
            or len(dotnet["windowsOnly"]) != 6 or evidence["dsh"] < 27
            or len(evidence["vendorSpecs"]) != 14 or sum(evidence["vendorSpecs"].values()) < 93
            or evidence["consoleBrowser"] < 1 or evidence["consoleRecovery"]["dependencyRestored"] is not True):
        raise ValueError("Incomplete Cordis evidence")
    return evidence


def dsh_harness():
    # The preceding Cordis lane installed the pinned Vitest runner. Do not use npx or a global tool.
    report = "dsh-harness.xml"
    run(["node", "runtime/cordis/web/node_modules/vitest/vitest.mjs", "run",
         "--config", "tests/workbench/dsh/vitest.config.mjs", "--reporter=default", "--reporter=junit",
         "--outputFile.junit=" + str(OUT / report)])
    run(["python3", "-B", "build/check-results.py", report])
    suites = ET.parse(output(report)).findall("testsuite")
    counts = {s.attrib["name"]: len(s.findall("testcase")) for s in suites}
    if len(suites) != 2 or counts != {"comparison.spec.ts": 9,
                                     "packages/util/output-retention/tests/output-retention.spec.ts": 40}:
        raise ValueError("Missing or unexpected DSH reference cases")
    result = {"reference": 40, "shared": 9, "scope": "output retention only",
              "fullSourceComparison": "not requested"}
    if os.environ.get("LONGE_VERIFY_DSH_SOURCES") == "1":
        run(["python3", "-B", "tests/workbench/reference/run.py"])
        source = output("dsh-source.xml")
        run(["python3", "-B", "build/check-results.py", source.name])
        result["fullSourceComparison"] = {"original": 679, "shared": 14, "skipped": 0,
                                          "sha256": sha256(source.read_bytes()).hexdigest()}
    return result


def legacy_reuse():
    # D-10, D-33. Batches moved from longe-legacy with their original tests. Not wired into the product.
    run(["bash","build/verify-reuse.sh"], timeout=3600)
    evidence = json.loads(output("reuse.json").read_bytes())
    check_context(evidence, CONTEXT)
    isolation = evidence.get("hostIsolation") or {}
    if evidence["pass"] is not True or evidence["wired"] is not False or not evidence["batches"]:
        raise ValueError("Incomplete legacy reuse evidence")
    if isolation.get("pass") is not True or isolation.get("references") or not isolation.get("hostProjects"):
        raise ValueError("A project outside runtime/reuse reaches it")
    return {"sources": evidence["sources"], "passed": evidence["passed"],
            "hostIsolation": {key: isolation[key] for key in ("hostProjects", "filesVisited", "references")},
            "batches": {name: {project: row["passed"] for project, row in batch["tests"].items()}
                        for name, batch in evidence["batches"].items()}}


def reuse_models():
    # D-10. Legacy Lean models reused with their code, checked on the legacy pin. Not wired into the product.
    run(["bash","build/reuse-model.sh"])
    evidence = json.loads(output("reuse-lean.json").read_bytes())
    check_context(evidence, CONTEXT)
    manifest = json.loads((ROOT / "runtime/reuse/upstream.json").read_bytes())["lean"]["modules"]
    if (evidence["compiled"] is not True or evidence["standardAxiomsOnly"] is not True
            or evidence["wired"] is not False or evidence["modules"] != len(manifest)
            or evidence["namedTheorems"] != sum(row["theorems"] for row in manifest.values())):
        raise ValueError("Incomplete reused model audit")
    return {key: evidence[key] for key in ("compiler", "modules", "namedTheorems", "batches", "anchors")}


def cordis_models():
    run(["bash","build/cordis-model.sh"])
    evidence = json.loads(output("cordis-lean.json").read_bytes())
    check_context(evidence, CONTEXT)
    if (evidence["compiled"] is not True
            or evidence["modules"] != 17 or evidence["namedTheorems"] != 473
            or evidence["standardAxiomsOnly"] is not True):
        raise ValueError("Incomplete Cordis model audit")
    return evidence


def relay_e2e():
    # M13 (#244, D-104). Cross-language .NET <-> WebCrypto relayE2E/v1 vectors, negative tests and loopback zero-plaintext tunnel.
    run(["dotnet", "test", "tests/Longe.Relay.Tests", "--nologo", "--logger",
         "trx;LogFileName=relay.trx", "--results-directory", str(OUT)])
    dotnet_passed = check_trx("relay.trx", 9)
    run(["node", "--test", "--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "relay-webcrypto.xml"), "tests/relay/relay-e2e.test.mjs"])
    run(["python3", "-B", "build/check-results.py", "relay-webcrypto.xml"])
    webcrypto_passed = len(list(ET.parse(output("relay-webcrypto.xml")).iter("testcase")))
    if webcrypto_passed < 9:
        raise ValueError("Missing WebCrypto relayE2E cases")
    run(["node", "--test", "--test-reporter=junit",
         "--test-reporter-destination=" + str(OUT / "relay-browser.xml"), "tests/browser/relay.test.mjs"])
    run(["python3", "-B", "build/check-results.py", "relay-browser.xml"])
    chromium = len(list(ET.parse(output("relay-browser.xml")).iter("testcase")))
    if chromium < 1:
        raise ValueError("Missing Chromium relay integration")
    vectors = (ROOT / "tests/relay/relay-e2e-vectors.json").read_bytes()
    return {"dotnet": dotnet_passed, "webcrypto": webcrypto_passed, "chromium": chromium,
            "vectorsSha256": sha256(vectors).hexdigest(),
            "loopbackOnly": True}

def nativeaot_parity():
    import platform
    machine = platform.machine().lower()
    arch = "arm64" if machine in ("arm64", "aarch64") else "x64"
    os_prefix = "osx" if sys.platform == "darwin" else "linux"
    rid = f"{os_prefix}-{arch}"
    import tempfile
    run(["python3", "-B", "tools/aot/test_route_parity.py", "-v"])
    # A rerun must not consume a stale native library or an old parity report.
    # Both publish folders and the probe target are new, even in a reused checkout.
    with tempfile.TemporaryDirectory(prefix="host-parity-", dir=OUT) as raw:
        folder = Path(raw)
        aot_dir = folder / "aot"
        jit_dir = folder / "jit"
        report_path = folder / "route-parity.json"
        options = ["host/Longe.Host/Longe.Host.csproj", "-c", "Release", "--nologo", "-m:1",
                   "-p:TreatWarningsAsErrors=true", "-p:PublishReadyToRun=false"]
        run(["dotnet", "publish", *options, "-r", rid, "--self-contained", "true", "-p:LongePublishAot=true", "-warnaserror", "-o", str(aot_dir)], timeout=900)
        run(["dotnet", "build", *options, "-o", str(jit_dir)], timeout=300)
        if sys.platform == "darwin":
            import apple_link_map
            symbols = apple_link_map.verify(ROOT, aot_dir, rid)
        # R-22, #307/#308. Both packaged hosts must carry a real, working supervisor.
        # The helper reports a local temporary directory. Do not include that path in the evidence.
        supervisors = {}
        for mode, directory in (("jit", jit_dir), ("aot", aot_dir)):
            supervisors[mode] = workbench_evidence.command_supervisor(directory)
            subprocess.run([str(directory / "longe-command"), "--probe"], cwd="/", env={},
                           stdout=subprocess.DEVNULL, check=True, timeout=10)
        library = "libe_sqlite3.dylib" if sys.platform == "darwin" else "libe_sqlite3.so"
        if not (aot_dir / library).is_file() or (aot_dir / library).is_symlink():
            raise ValueError(f"Missing M11 SQLite asset {library}")
        run(["python3", "-B", "tools/aot/run-route-parity.py",
             "--jit-dll", str(jit_dir / "Longe.Host.dll"), "--aot-bin", str(aot_dir / "Longe.Host"),
             "--runs", "3", "--report", str(report_path)], timeout=300)
        report_path.replace(OUT / "route-parity.json")
        # Exercise both sides of the resource bridge on the same builds as the transport probes.
        # A successful denial sample for /api/authority cannot detect a broken positive reply.
        browser_cases = {}
        for mode in ("jit", "aot"):
            name = f"shiye-{mode}.xml"
            run(["node", "--test", "--test-concurrency=1", "--test-reporter=junit",
                 "--test-reporter-destination=" + str(OUT / name),
                 "tests/browser/shiye.test.mjs", "tests/browser/shiye-pointers.test.mjs"],
                env=dict(os.environ, LONGE_TEST_PARITY_TREE=folder.name, LONGE_TEST_PARITY_MODE=mode),
                timeout=410)
            run(["python3", "-B", "build/check-results.py", name])
            cases = [case.get("name", "") for case in ET.parse(output(name)).iter("testcase")]
            if len(cases) != 2 or any(not case.endswith(f" [{mode}]") for case in cases) or \
                    any(not any(case.startswith(issue) for case in cases) for issue in ("M6 #136 ", "M6 #229 ")):
                raise ValueError(f"Incomplete resource grant coverage on {mode}")
            browser_cases[mode] = len(cases)
    evidence = json.loads(output("route-parity.json").read_bytes())
    inventory = (ROOT / "contracts/ROUTES.md").read_text(encoding="utf-8")
    live = re.findall(r"^\| `[A-Z]+` \| `/[^`]*` \| [^|]+ \| `covered` \|$", inventory, re.M)
    if (evidence.get("pass") is not True or evidence.get("diffCount") != 0 or
            not live or evidence.get("routesChecked") != len(live) or
            evidence.get("checksExecuted", 0) != evidence["routesChecked"] + 5 or
            any(len(evidence.get("metrics", {}).get(key, {}).get("productionHandoffMs", [])) != 3
                for key in ("jit", "aot"))):
        raise ValueError("Incomplete or failing JIT vs NativeAOT route parity")
    if sys.platform == "darwin":
        evidence["localLinkMap"] = symbols
    evidence["commandSupervisorSha256"] = supervisors
    evidence["resourceBrowserCases"] = browser_cases
    return evidence


def frozen_evidence():
    built = steps["host-build"].get("evidence", {}).get("candidate")
    if built != workbench_evidence.candidate():
        raise ValueError("Changed binaries or catalogue after Host build")
    report = workbench_evidence.reports(output, os.environ.get("LONGE_VERIFY_DSH_SOURCES") == "1")
    return {**report, "tools": workbench_evidence.tools(),
            "provider": "loopback only", "realProviderRequests": 0, "physicalAcceptance": "not run"}


step("typography", typography)
step("workbench-sources",lambda: python_suite("build/tests","workbench-sources.json"))
step("m3-sources",lambda: python_suite("tests/m3","m3-sources.json"))
step("host-build",build)
step("host-tests",unit)
step("workbench-tests",workbench)
step("formal-tools",lambda: python_suite("formal/tests","formal-tools.json"))
step("lean-and-replay",formal)
step("local-acceptance",lambda: python_suite("tests/host","acceptance.json"),requires="host-build")
step("browser",browser,requires="host-build")
step("relay-e2e",relay_e2e)
step("worker",worker,requires="browser")
step("workspace",workspace)
step("cordis-runtime",cordis)
step("dsh-output-retention",dsh_harness)
step("cordis-lean",cordis_models)
step("legacy-reuse",legacy_reuse)
step("reuse-lean",reuse_models)
step("nativeaot-parity",nativeaot_parity,requires="host-build")
step("m2-evidence", frozen_evidence, requires="browser")

unchanged = local_context() == CONTEXT
if not unchanged:
    print("Checkout changed during verification", file=sys.stderr)
result = {
    "pass": unchanged and all(s["ok"] for s in steps.values()),
    **CONTEXT,
    "scope": "M1 Host, M2 Workbench, M3 semantic design entry, M10 Longe Worker and M11 Unified Memory offline development checks, plus unwired legacy reuse batches",
    "outsideScope": ["native desktop shell", "third-party apps", "production packaging", "deployment",
                     "wiring after a real signing key change (D-15)", "default wirings shipped with the product",
                     "physical offline test", "live model acceptance", "Windows-specific behavior", "full DSH equivalence",
                     "Longe Worker on a live PostgreSQL database",
                     "optional semantic vector enhancement against live external embedding clouds",
                     "a real Codex, Claude Code or pi program with an account",
                     "secret-custody outbound proxy for third-party workbench module replacements (D-71 point 5)",
                     "opening terminal replacement (workbench R-23 / open question 31)",
                     "cross-app model invocation interface (M8 writing app / D-71 point 4)",
                     "#241 signed .app Sparkle upgrade keychain regression (awaiting #241 merge)",
                     "osx-x64 NativeAOT runtime execution (requires an Intel Mac, D-20)"],
    "steps": steps,
}
result["outsideScope"].extend(directory_exclusions().values())
if sys.platform != "darwin":
    result["outsideScope"].append("macOS app bundle signing order and entitlements (requires macOS)")
if steps["cordis-runtime"]["ok"]:
    storage = steps["cordis-runtime"]["evidence"]["dotnet"]["storage"]
    if storage["procfd"] == "unmapped-proc-refused":
        result["outsideScope"].append("successful fallback via root-owned procfs")
    if storage["socket"] == "socket-inode":
        result["outsideScope"].append("live Unix socket bind")
if steps["browser"]["ok"]:
    samples = steps["browser"]["evidence"]["prepared"]["stages"]
    if any(s["loopbackOnly"] is None for s in samples):
        result["outsideScope"].append("network interface enumeration")
(OUT/"result.json").write_text(json.dumps(result,indent=2,ensure_ascii=False)+"\n")
for name, info in steps.items():
    print(f"{name}: {'pass' if info['ok'] else 'FAIL'} {info.get('seconds',0)}s")
print("Local Host and Workbench verification:", "PASS" if result["pass"] else "FAILED")
sys.exit(0 if result["pass"] else 1)
