#!/usr/bin/env python3
"""Sparkle 2 appcast generator with mechanical breaking-compatibility gate (D-103 §9 #2 / R-62).

Checks previous vs current `supportedContracts` and `experimentalInterfaces`.
Whenever a contract range narrows/changes incompatibly or an experimental interface is removed/changed,
the generated `<item>` MUST include `<sparkle:minimumAutoupdateVersion>` so Sparkle never silently
installs on quit and pushes installed apps into repair mode without user confirmation.

Also supports `--withdraw <build>` for bad-version rollback drills and optional Ed25519 signing
via `openssl pkeyutl` using an external key path (never committed, never uploads).
"""
from __future__ import annotations

import argparse
import base64
from email.utils import formatdate
import hashlib
import json
from pathlib import Path
import subprocess
import sys
import tempfile
import xml.etree.ElementTree as ET


SPARKLE_NS = "http://www.andymatuschak.org/xml-namespaces/sparkle"
LONGE_NS = "https://longe.ai/xml-namespaces/updates"
ET.register_namespace("sparkle", SPARKLE_NS)
ET.register_namespace("longe", LONGE_NS)


def detect_breaking_changes(previous: dict, current: dict) -> list[str]:
    """Returns mechanical reasons why this release cannot auto-install silently on quit."""
    reasons: list[str] = []
    prev_contracts = dict(previous.get("supportedContracts") or {})
    curr_contracts = dict(current.get("supportedContracts") or {})
    for iface, old_range in sorted(prev_contracts.items()):
        new_range = curr_contracts.get(iface)
        if new_range is None:
            reasons.append(f"contract_removed:{iface}")
        elif new_range != old_range:
            # Any contract range change risks pushing previously admitted apps into repair (R-14).
            reasons.append(f"contract_changed:{iface}:{old_range}->{new_range}")

    prev_exp = set(previous.get("experimentalInterfaces") or [])
    curr_exp = set(current.get("experimentalInterfaces") or [])
    for removed in sorted(prev_exp - curr_exp):
        reasons.append(f"experimental_removed:{removed}")

    return reasons


def sign_bytes_ed25519(data: bytes, private_key_pem: Path) -> str:
    with tempfile.TemporaryDirectory(prefix="longe-ed25519-") as td:
        msg_path = Path(td) / "msg.bin"
        sig_path = Path(td) / "sig.bin"
        msg_path.write_bytes(data)
        proc = subprocess.run(
            ["openssl", "pkeyutl", "-sign", "-inkey", str(private_key_pem), "-rawin", "-in", str(msg_path), "-out", str(sig_path)],
            capture_output=True,
            text=True,
        )
        if proc.returncode != 0:
            raise RuntimeError(f"openssl Ed25519 sign failed: {proc.stderr or proc.stdout}")
        return base64.b64encode(sig_path.read_bytes()).decode("ascii")


def verify_bytes_ed25519(data: bytes, signature_b64: str, public_key_pem: Path) -> bool:
    with tempfile.TemporaryDirectory(prefix="longe-ed25519-") as td:
        msg_path = Path(td) / "msg.bin"
        sig_path = Path(td) / "sig.bin"
        msg_path.write_bytes(data)
        sig_path.write_bytes(base64.b64decode(signature_b64))
        proc = subprocess.run(
            ["openssl", "pkeyutl", "-verify", "-pubin", "-inkey", str(public_key_pem), "-rawin", "-in", str(msg_path), "-sigfile", str(sig_path)],
            capture_output=True,
            text=True,
        )
        return proc.returncode == 0


def build_item(
    release: dict,
    archive_path: Path,
    download_url: str,
    breaking_reasons: list[str],
    private_key_pem: Path | None = None,
    phased_rollout_seconds: int = 86400,
) -> ET.Element:
    data = archive_path.read_bytes()
    sha256_hex = hashlib.sha256(data).hexdigest()
    version = str(release["version"])
    build = str(release["build"])

    item = ET.Element("item")
    ET.SubElement(item, "title").text = f"Longe {version}"
    ET.SubElement(item, "pubDate").text = release.get("pubDate") or formatdate(usegmt=True)
    ET.SubElement(item, f"{{{SPARKLE_NS}}}version").text = build
    ET.SubElement(item, f"{{{SPARKLE_NS}}}shortVersionString").text = version
    if phased_rollout_seconds > 0:
        ET.SubElement(item, f"{{{SPARKLE_NS}}}phasedRolloutInterval").text = str(phased_rollout_seconds)

    if breaking_reasons:
        # D-103 §9 #2: Force interactive confirmation before installing updates that can trigger app repair.
        ET.SubElement(item, f"{{{SPARKLE_NS}}}minimumAutoupdateVersion").text = version
        marker = ET.SubElement(item, f"{{{LONGE_NS}}}compatibilityNotice")
        marker.set("requiresConfirmation", "true")
        marker.text = ",".join(breaking_reasons)

    enclosure_attrs = {
        "url": download_url,
        "type": "application/octet-stream",
        "length": str(len(data)),
        f"{{{SPARKLE_NS}}}shortVersionString": version,
        f"{{{SPARKLE_NS}}}version": build,
        f"{{{LONGE_NS}}}sha256": sha256_hex,
    }
    if private_key_pem is not None:
        enclosure_attrs[f"{{{SPARKLE_NS}}}edSignature"] = sign_bytes_ed25519(data, private_key_pem)
    ET.SubElement(item, "enclosure", enclosure_attrs)
    return item


def write_feed(items: list[ET.Element], out_path: Path, channel_title: str = "Longe Updates") -> bytes:
    rss = ET.Element("rss", {"version": "2.0"})
    channel = ET.SubElement(rss, "channel")
    ET.SubElement(channel, "title").text = channel_title
    ET.SubElement(channel, "language").text = "zh-CN"
    for item in items:
        channel.append(item)
    xml_bytes = ET.tostring(rss, encoding="utf-8", xml_declaration=True)
    out_path.parent.mkdir(parents=True, exist_ok=True)
    out_path.write_bytes(xml_bytes)
    return xml_bytes


def withdraw_build(feed_path: Path, bad_build: str, out_path: Path | None = None) -> int:
    tree = ET.parse(feed_path)
    root = tree.getroot()
    channel = root.find("channel")
    if channel is None:
        raise ValueError("Invalid appcast: missing <channel>")
    removed = 0
    for item in list(channel.findall("item")):
        ver = item.find(f"{{{SPARKLE_NS}}}version")
        if ver is not None and ver.text == str(bad_build):
            channel.remove(item)
            removed += 1
    dest = out_path or feed_path
    dest.write_bytes(ET.tostring(root, encoding="utf-8", xml_declaration=True))
    return removed


def main(argv: list[str]) -> int:
    parser = argparse.ArgumentParser(description="Generate or withdraw entries in Sparkle 2 appcast.xml")
    sub = parser.add_subparsers(dest="cmd", required=True)

    gen = sub.add_parser("generate")
    gen.add_argument("--previous-contract", required=True, type=Path)
    gen.add_argument("--current-contract", required=True, type=Path)
    gen.add_argument("--archive", required=True, type=Path)
    gen.add_argument("--url", required=True)
    gen.add_argument("--out", required=True, type=Path)
    gen.add_argument("--existing-feed", type=Path, default=None)
    gen.add_argument("--ed25519-private-key", type=Path, default=None)
    gen.add_argument("--phased-rollout", type=int, default=86400)

    wd = sub.add_parser("withdraw")
    wd.add_argument("--feed", required=True, type=Path)
    wd.add_argument("--build", required=True)
    wd.add_argument("--out", type=Path, default=None)

    args = parser.parse_args(argv)
    if args.cmd == "withdraw":
        removed = withdraw_build(args.feed, args.build, args.out)
        print(json.dumps({"withdrawnBuild": args.build, "removed": removed}))
        return 0

    prev = json.loads(args.previous_contract.read_text(encoding="utf-8"))
    curr = json.loads(args.current_contract.read_text(encoding="utf-8"))
    reasons = detect_breaking_changes(prev, curr)
    items: list[ET.Element] = []
    if args.existing_feed and args.existing_feed.exists():
        old_channel = ET.parse(args.existing_feed).getroot().find("channel")
        if old_channel is not None:
            items.extend(old_channel.findall("item"))
    items.insert(0, build_item(
        release=curr,
        archive_path=args.archive,
        download_url=args.url,
        breaking_reasons=reasons,
        private_key_pem=args.ed25519_private_key,
        phased_rollout_seconds=args.phased_rollout,
    ))
    xml_bytes = write_feed(items, args.out)
    sig_path = None
    if args.ed25519_private_key is not None:
        sig_b64 = sign_bytes_ed25519(xml_bytes, args.ed25519_private_key)
        sig_path = args.out.with_suffix(args.out.suffix + ".ed25519")
        sig_path.write_text(sig_b64 + "\n", encoding="ascii")
    print(json.dumps({
        "feed": str(args.out),
        "signatureFile": str(sig_path) if sig_path else None,
        "breakingReasons": reasons,
        "minimumAutoupdateVersion": str(curr["version"]) if reasons else None,
    }, ensure_ascii=False))
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv[1:]))
