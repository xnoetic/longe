"""#8, #13. Keep upstream hashes distinct from the host's intentional adapters."""
from __future__ import annotations

import hashlib
import json
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "runtime/cordis"
REVIEWED = {
    # Omit unrelated friend assemblies. D-20 checks real file types, owners and platform exclusions.
    "src/Cordis/Cordis.csproj":
        "992fa2ce1b32ac18978ebadec959882a21ddb466076b039409454f5510788b76",
    "tests/Longe.LocalStorage.Tests/RegularFileReaderTests.cs":
        "b8db61bed4c436e65f509e5c15f54916eb7ed5a3269e1792f0855db6f4e0a492",
    "tests/Longe.LocalStorage.Tests/OwnerOnlyPathTests.cs":
        "4b16b26c2f9114fd2c9ec8e39b78a5c24e4e9266d8b27c4e42ab040cbc1036e2",
    # S-5 / A-33. Wait for the actual client publication after the registry snapshot.
    "tests/Cordis.Scripting.Tests/DynamicPackageRegistryTests.cs":
        "b589555c790f5d06900c7e382785f9a494373164d306ade284beb523c427ab49",
    # A-33. Hold declared service identities through asynchronous disposal and failed cleanup retries.
    "src/Cordis/Context.cs":
        "479df9d6bd374ba2bb5b367a6c47e01d33742bfee913191847384eb072728ed4",
    "src/Cordis/EffectScope.cs":
        "3f77e2120379d5e9fa7345a8837827e0e025151885ad8d938335f41e20703fa7",
    "src/Cordis/PluginHandle.cs":
        "e0c6b4305460e3dc62bdd881a91c8a964671e03a63bab604b730f88b457baa45",
    "src/Cordis/Registry.cs":
        "ff3023d457d53b69f3c9ad28a0c93aba338b0d31343b6cfee955eba2cd213d30",
    # S-5, A-33. Retain legacy log origin and adopt the pinned configuration and service lifecycles.
    "web/vendor/cordis/src/context.ts":
        "4649347d9235572aaf0df37573fe6942b9c6efb663e97745ce44b40771506851",
    "web/vendor/cordis/src/events.ts":
        "e3eaebacf26aeecae05715146b7e300a5d04a8973e107a5d2fcd67dd343be13d",
    "web/vendor/cordis/src/fiber.ts":
        "5f3d736c4f0644053557649357e4e993da6822fe5acfcd14d98b01c57acd690a",
    "web/vendor/cordis/src/logger.ts":
        "489ae3d303c75cc740741a3311792756c2c0ae1b5b1bbe4644685742d2fc7ea2",
    "web/vendor/cordis/src/reflect.ts":
        "91b23ff87b89a93ae6b9adf51da9b941cb979782782854ca234df112c3f3fa09",
    "web/vendor/cordis/src/registry.ts":
        "da1b281fb9e6393c92e9bec75441a5f844804eec68484c771dae98c614d795e2",
    "web/vendor/cordis/src/service.ts":
        "841f44f11f369f3fadd50b7cf69a30441bb8285f26b2f76c06efc1ce3fc88181",
    "web/vendor/cordis/src/utils.ts":
        "302b2cc00df92cb3b91cd29fc1f8627730d65f4bd0f5614505f01c4ad16767af",
    # Translate nested entries, reload and isolation onto the new lifecycle. Preserve overlay and literal fixes.
    "web/packages/boot/hmr/package.json":
        "2ca9aa3a77d4ed63a8d1c27430282afa5a0172e32a0536846fd25bc57f67906a",
    "web/packages/boot/hmr/tsconfig.json":
        "eeea3137a668db3b7bb884e72117c9bb745ab747351ea1e6fe2268775c4c98d0",
    "web/packages/boot/hmr/src/index.ts":
        "b23b3c4495a8e4509e5b2b285227b6f6e34dfafa9f0982ea7ca5c536d692bf09",
    "web/vendor/include/package.json":
        "657daa49cd62b733cae3bae2f1f48f161321e9ab657aad409c497ede84899981",
    "web/vendor/include/src/index.ts":
        "b8993f8ae403ed6cdffe2bb7cd8e2a7861b6d4a27aa4cb34443340d8bf211132",
    "web/vendor/loader/src/config/entry.ts":
        "077a528e7b332bb9273ee21802d0532e28246cd0e3c985da1d2adae364151241",
    "web/vendor/loader/src/config/group.ts":
        "86628eb33742e7383dea165204cf7b01f3dc045dd7b7b47a9f556ca42b46fbe7",
    "web/vendor/loader/src/config/isolate.ts":
        "17e520322e9e9e1ae4d1336119691c320ba4d593ffc9a9812e2a0b1beec84a30",
    "web/vendor/loader/src/config/tree.ts":
        "e58f99e89ab3fa80bb3288061190038b85b2b4fc2414e2239015930fd6200932",
    "web/vendor/loader/src/config/utils.ts":
        "ba784b03348807d46310d47ae50cb85b1d55a7e40d347c6d852582d467dd1aaf",
    "web/vendor/loader/src/index.ts":
        "8e45d82306a8020da51970b7636dac85a4e6fcbb944be525e9fc0669e6b62530",
    # Settle each timer waiter and drop calls after owner disposal.
    "web/vendor/timer/src/index.ts":
        "74ae52800527a3534170e8981cc723c788ca8bd7612f92a28ae7760ca9587a41",
    # #239 / M12 P4. Compile-time config adapter registry + NativeAOT zero-warning feature-switch gates.
    "src/Cordis.Loader/CompositionLoader.cs":
        "deecdc35f1dc92a024d035fca67af287a76048e80f70ce8cd32647b8057e3e57",
    "src/Cordis.Loader/ConfigBinder.cs":
        "e288b3743dc02dee6b59f149c6cc2d48de0c2d7b9763f0df2d3f4ac39ee8f508",
    "src/Cordis.Loader/ConfigSchemaCollector.cs":
        "c3e7574cde6b770a28ecd8017fafff86881991f5811398d766b152a5e9c46bea",
    "src/Cordis.Loader/ConfigTypeProjector.cs":
        "5a2fb846fc1c4660d9a663f232052096efa9c9188613ccc719412b4a9b54d06d",
    "src/Cordis.Loader/ConfigValidation.cs":
        "e0433801b919512c24c1e8862708abcf5a516ed228ab719a0c0eb8266682fd07",
    "src/Cordis.Loader/PluginCatalog.cs":
        "2bfe005fc5ca4290abee130e947e93f401df14886526303ed5a236423dfcfa43",
    "src/Cordis.Loader/PluginCatalogIntrospection.cs":
        "ef85ec938647bc27fb8c3bc3a96d859f1f1ad6e3f0112289778424280c3f1835",
    "src/Cordis.Loader/VolatileConfig.cs":
        "ae58aa28db78afddce8f13d8a017383ccbe30a8a479740fc2961185309122377",
    "src/Cordis/VolatileRef.cs":
        "2feac33fee6cd3deb5a84ed09f55b6e3232a0ec66220ab805a4e55c91fca64ff",
    "tests/Cordis.Loader.Tests/Cordis.Loader.Tests.csproj":
        "2836bae9ecf0b7ce08b103c1b6a4800b4af70119777da597f7d1464745434255",
}


def digest(name):
    file = ROOT / name
    if file.is_symlink() or not file.resolve().is_relative_to(ROOT) or not file.is_file():
        raise ValueError(f"Missing or unexpected path: {name}")
    return hashlib.sha256(file.read_bytes()).hexdigest()


def check():
    if digest("upstream.json") != "bb04a54636ae5ff150635c1fa0b49621fa4e2ee139589a28a4c0a90fd0993c43":
        raise ValueError("Review the upstream inventory change before accepting it.")
    pin = json.loads((ROOT / "upstream.json").read_bytes())
    if pin["repository"] != "xnoetic/longe-legacy" or pin["commit"] != "7d9f6a6c78c72ac2d0db4843995c2861809e18a4":
        raise ValueError("Unexpected legacy source.")
    entries = pin["files"]
    if len(entries) != 581:
        raise ValueError("Incomplete import.")
    actual = {name: digest(name) for name in entries}
    changes = {name: value for name, value in actual.items() if value != entries[name]}
    if changes != REVIEWED:
        raise ValueError(f"Unreviewed runtime difference: {sorted(changes.items() ^ REVIEWED.items())}")
    if digest("parity/dsh.json") != "5c958d239ca68575f3154319c5ffbe02f98e5856378fdb4afd12ea80eceb8e4f":
        raise ValueError("Unexpected DSH inventory.")
    spec = "web/tests/dsh/upstream.json"
    if digest(spec) != "a9da601962788fe771a57c73e036f43e21b734e340c4489873f7cd577f08b876":
        raise ValueError("Unexpected DSH specifications.")
    manifest = json.loads((ROOT / spec).read_bytes())
    if manifest["commit"] != "bb6cdc38265d7e445b9ae6e18ff025cc918a9b87" or len(manifest["files"]) != 14:
        raise ValueError("Incomplete DSH specifications.")
    for name, oid in manifest["files"].items():
        file = (ROOT / spec).parent / name
        if file.is_symlink() or not file.resolve().is_relative_to(ROOT):
            raise ValueError(f"Unexpected DSH path: {name}")
        data = file.read_bytes()
        if hashlib.sha1(f"blob {len(data)}\0".encode() + data).hexdigest() != oid:
            raise ValueError(f"Changed DSH reference: {name}")
    if digest("parity/port.json") != "013454091acee245957876c6bd5de95302dfd694620f06dfd46d9405e2d6b610":
        raise ValueError("Unexpected Cordis source reference.")
    port = json.loads((ROOT / "parity/port.json").read_bytes())
    if port["commit"] != manifest["commit"] or len(port["files"]) != 19:
        raise ValueError("Incomplete Cordis source reference.")
    for name, source in port["files"].items():
        target = "web/" + name
        if source["adaptation"] == "scope+legacy-origin" and target in REVIEWED:
            # The legacy origin extension has its own per-file SHA-256 and regression tests.
            continue
        digest(target)
        data = (ROOT / target).read_bytes().replace(b"@longe/", b"@deepseek-ai/")
        if hashlib.sha1(f"blob {len(data)}\0".encode() + data).hexdigest() != source["blob"]:
            raise ValueError(f"Changed port of DSH: {name}")
    # A new model must be imported by the build, not just kept in the source directory.
    model_dir = ROOT / "formal/lean"
    imports = (model_dir / "LongeFormal.lean").read_text().splitlines()
    expected = sorted("import LongeFormal.Cordis." + p.stem for p in
                      (model_dir / "LongeFormal/Cordis").glob("*.lean"))
    if len(expected) != 17 or sorted(imports) != expected:
        raise ValueError("Incomplete set of Cordis Lean models.")
    print(f"{len(entries)} legacy files, {len(entries)-len(changes)} unchanged, "
          f"{len(changes)} reviewed differences, {len(expected)} model roots.")


if __name__ == "__main__":
    check()
