#!/usr/bin/env python3
"""Read-only integration with retained real archives and the existing Core inspector.

Usage: python3 -B real-release-metadata.fixture.py <agent-root> <core-cli.dll>
       python3 -B real-release-metadata.fixture.py --local-handoff <agent-root> <handoff.json>
No project build or source/lock mutation is performed. Temporary hardlinks and
inspection outputs are confined to a new temporary directory.
The local-handoff mode reads retained Core inspections/qualifications only. It
does not launch .NET, contact a Registry, or claim native/release qualification.
"""

import os
from pathlib import Path
import subprocess
import sys
import tempfile
import zipfile

sys.path[:0] = [str(Path(__file__).resolve().parents[2] / "release"), str(Path(__file__).resolve().parents[1])]
import agent_release as release
import current_source_inputs
import native_release_inputs as native


def main(source, cli):
    source, cli = Path(source).resolve(), release.regular(cli).resolve()
    family = release.inventory(source)
    before = release.locks(source)
    with tempfile.TemporaryDirectory(prefix="agent-real-metadata-") as temporary:
        output = Path(temporary).resolve()
        for package in family["packages"]:
            project = Path(package["projectPath"])
            archive = source / project.parent / "bin/Debug/net11.0" / f"{project.stem}.{package['version']}.sunderpkg"
            release.regular(archive)
            expected_name = f"{package['packageId']}.{package['version']}.sunderpkg"
            os.link(archive, output / expected_name)
        plan = release.family_plan(source, output, "https://hub.sunderapp.io/")
        release.require(plan["order"][0] == "younics.ai.agent", "Real family owner/order differs")
        inspected = []
        for package_id in ("younics.ai.agent", "younics.ai.agent.provider.anthropic", "younics.ai.agent.tools.shell"):
            package_version = next(package["version"] for package in family["packages"] if package["packageId"] == package_id)
            archive = output / f"{package_id}.{package_version}.sunderpkg"
            inspection = output / (package_id + "-api")
            subprocess.run(["dotnet", str(cli), "dev", "package", "validate", str(archive), "--api-output", str(inspection)], check=True)
            receipt = release.load(inspection / "inspection.json")
            manifest, public, inventory_sha = release.archive_metadata(archive)
            release.require(receipt["archiveSha256"] == release.file_sha(archive)
                            and receipt["inventory"] == public and receipt["publicInventorySha256"] == inventory_sha,
                            "Release metadata differs from the actual Core Format inspection")
            runtime = [t for t in manifest["targets"] if t["role"] == "runtime"]
            app = [t for t in manifest["targets"] if t["role"] == "app" and t["rid"] != native.BROWSER_RID]
            inspected.append({"packageId": package_id, "publicContractCount": public["publicContractCount"],
                              "packageContentIdentity": public["packageContentIdentity"], "publicInventorySha256": inventory_sha,
                              "workerFiles": [t["entryPoint"] for t in runtime], "appFiles": [t["entryPoint"] for t in app],
                              "browserFiles": [t["entryPoint"] for t in manifest["targets"] if t["rid"] == native.BROWSER_RID],
                              "sdkVersions": sorted({t["sdkVersion"] for t in runtime})})
        release.require(release.locks(source) == before, "Read-only metadata inspection changed a lock")
        print(release.encoded({"familyArchives": len(family["packages"]), "coreInspections": inspected, "lockSetUnchanged": before}).decode())


def local_handoff(source, handoff_path):
    source, handoff_path = Path(source).resolve(), release.regular(handoff_path).resolve()
    handoff = release.load(handoff_path)
    release.require(handoff["agentRoot"] == str(source) and handoff["scope"] == "local-unpublished-current-RID",
                    "Expected an explicit current local unpublished handoff")
    validation_path = release.regular(handoff["validation"])
    validation = release.load(validation_path)
    release.require(validation["nativeReleaseQualification"] is False and validation["registryOrPublicationMutation"] is False,
                    "Local handoff cannot substitute for release or publication authority")
    inventory_path = source / "compatibility/agent-current-inventory.json"
    expected, family = release.load(inventory_path), release.inventory(source)
    release.require(release.file_sha(inventory_path) == validation["inventorySha256"]
                    and release.file_sha(source / "packages.json") == validation["packageInventorySha256"], "Current inventory changed after handoff")
    reviewed = {row["key"]: row for row in expected["packages"]}
    rows = {row["packageId"]: row for row in validation["packages"]}
    release.require(len(rows) == len(validation["packages"]) == len(reviewed) == 16
                    and set(rows) == {row["packageId"] for row in family["packages"]}, "Handoff must contain the exact current 16-package family")
    archives = Path(handoff["archiveRoot"])
    release.require({path.name for path in archives.glob("*.sunderpkg")} == {
        row["packageId"] + "." + row["version"] + ".sunderpkg" for row in family["packages"]}, "Unexpected local archive inventory")
    before = release.locks(source)
    pinned = {path: release.file_sha(path) for path in (handoff_path, validation_path, inventory_path, source / "packages.json")}

    def pin(path, expected):
        release.require(path not in pinned or pinned[path] == expected, "Conflicting qualified input hashes across local family")
        pinned[path] = expected

    evidence = {}
    for package in family["packages"]:
        package_id = package["packageId"]
        row, identity = rows[package_id], reviewed[package["key"]]
        release.require(identity["packageId"] == package_id and identity["projectPath"] == package["projectPath"], "Current package coordinates differ")
        archive = archives / f"{package_id}.{package['version']}.sunderpkg"
        pin(archive, row["archiveSha256"])
        release.require(release.file_sha(archive) == pinned[archive], "Local archive changed after Core inspection")
        manifest, public, public_sha = release.archive_metadata(archive)
        inspection = release.load(validation_path.parent / "inspections" / package["key"] / "inspection.json")
        release.require(inspection["archiveSha256"] == pinned[archive] and inspection["inventory"] == public
                        and inspection["publicInventorySha256"] == public_sha == row["publicInventorySha256"]
                        and public["packageContentIdentity"] == row["packageContentIdentity"]
                        and public["publicContractCount"] == row["publicContractCount"], "Retained Core inspection differs")
        qualification_path = validation_path.parent / "final" / package["key"] / "role-inputs.v1.json"
        pin(qualification_path, row["roleInputsSha256"])
        release.require(release.file_sha(qualification_path) == pinned[qualification_path], "Qualified source-use evidence changed after handoff")
        qualification = release.load(qualification_path)
        current_source_inputs.verify_sources(source, identity, package["version"], qualification,
                                             handoff["configuration"], handoff["rid"], pin)
        evidence[package_id] = release.source_role_use_evidence(qualification)
        with zipfile.ZipFile(archive) as packed:
            release.require(current_source_inputs.verify_archive(packed, qualification) == manifest, "Archive manifest changed")
        release.require(manifest["name"] == package["releaseTitle"], "Local manifest display name differs")
    release.require(all(release.file_sha(path) == expected for path, expected in pinned.items()), "Local source/evidence bytes differ from qualification")
    verified = release.verify_family(source, archives, registry=None, source_role_uses=evidence)
    release.require(release.locks(source) == before and all(release.file_sha(path) == expected for path, expected in pinned.items()),
                    "Read-only verification inputs changed")
    print(release.encoded(dict(scope="local-unpublished-current-RID", rid=handoff["rid"], familyArchives=len(verified["artifacts"]),
                              coreInspections=len(rows), lockSetUnchanged=before, order=verified["order"],
                              sourceRoleUses={key: value["roleUses"] for key, value in evidence.items() if value["roleUses"]},
                               fullSourceTreeRequalification=True, nativeReleaseQualification=False, registryOrPublicationMutation=False)).decode())


if __name__ == "__main__":
    if sys.argv[1:2] == ["--local-handoff"]:
        local_handoff(*sys.argv[2:])
    else:
        main(*sys.argv[1:])
