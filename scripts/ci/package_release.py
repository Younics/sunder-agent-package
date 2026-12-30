#!/usr/bin/env python3
"""Local/Actions entry points for one package's build, inspection and native handoffs."""
import argparse
from pathlib import Path
import os
import shutil
import subprocess
import sys

import agent_ci as ci
import agent_release as release
import agent_selection as selection
import release_inputs as inputs
from version_selection import ensure_commit

ROOT = Path(__file__).resolve().parents[2]


def output(name, value):
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            stream.write(f"{name}={value}\n")


def prepare_retained_contract_records(plan, directory):
    """Inspect a retained dependency against the reviewed policy from its producer."""
    for row in plan["packages"]:
        if row["selected"]:
            continue
        locator = row["retainedEvidence"]
        evidence = selection.load_retained_evidence(locator, directory)
        archive = row["retainedArchive"]
        produced_version = evidence["packageVersions"].get(row["packageId"]) if "packageVersions" in evidence else evidence.get("version")
        inputs.require(dict(path=archive["name"], size=archive["size"], sha256=archive["sha256"]) in evidence["finalArtifacts"]
                       and produced_version == row["version"],
                       "Retained contract records require the original producer of the selected archive")
        producer = release.digest(evidence["agentCommit"], 40)
        ensure_commit(ROOT, producer)

        def reviewed_file(name):
            return subprocess.check_output(["git", "show", f"{producer}:compatibility/{name}"], cwd=ROOT)

        inventory = reviewed_file("agent-current-inventory.json")
        records = reviewed_file("agent-current-contracts.json")
        document = release.decode(records)
        inputs.require(document["schemaVersion"] == 1 and document["inventorySha256"] == release.sha(inventory),
                       "Retained producer's contract records do not match its reviewed inventory")
        for name, data in (("contract-inventory", inventory), ("contract-records", records)):
            path = directory / f"{name}-{locator['sha256']}.json"
            if path.exists():
                inputs.require(inputs.regular(path).read_bytes() == data, "Retained producer's contract review changed")
            else:
                with path.open("xb") as output:
                    output.write(data)


def prepare_live_shell_inputs(plan, directory):
    from native_runtime_evidence import live_shell_companions
    shell, = selection.selected(plan)
    companions = live_shell_companions(shell["packageId"], shell["version"])
    if not companions:
        return

    # All three companions may still be staged in this approved release wave.
    # Match both executors and the model fixture against their
    # GitHub canonical assets before the anonymous Hub journey uses them.
    approved = selection.approved_scope(ROOT)
    releases = {row["tag_name"]: row for row in selection.releases()}
    directory.mkdir()
    for package_id, (key, version) in companions.items():
        row = dict(packageId=package_id, version=version)
        companion = releases.get(f"{key}/v{version}")
        inputs.require(companion is not None, "Missing Live Shell acceptance archive: " + package_id)
        if companion["draft"]:
            inputs.require(approved["packages"].get(package_id) == dict(version=version, source=companion["target_commitish"]),
                           "Live Shell acceptance cannot consume an unapproved companion draft")
        asset = selection.archive_locator(companion, row)
        registry = selection.registry_version(plan["registryOrigin"], row)
        inputs.require(registry and registry.get("isYanked") is False and registry["canonicalArtifact"]["sha256"] == asset["sha256"],
                       "Live Shell acceptance companion is not Listed at its exact archive digest")
        inputs.download(asset, directory / asset["name"])


def main(args):
    context = args.context.resolve()
    plan_path = context / selection.PLAN
    commit = ci.head(ROOT)
    plan = release.load(plan_path, expected_sha256=release.digest(args.plan_sha256))
    if commit != plan["artifactSourceCommit"]:
        import agent_pipeline
        inputs.require(args.action in ("installed", "live-shell-inputs"), "Earlier drafts permit installed testing only; never build a tagged version")
        # Recovery verifies original qualification with the producer. Installed
        # acceptance below is a new observation made by this controller.
        agent_pipeline.source_guard(None, plan)
    else:
        selection.validate(plan, ROOT, commit)
    package = plan["releasePackage"]
    inputs.require(package == args.package, "Package selection belongs to another lane")
    packages = release.canonical([package]).decode()
    deps = context / "inputs"
    family = ROOT / "artifacts/release"
    os.environ.update(SUNDER_AGENT_RELEASE_PLAN_PATH=str(plan_path), SUNDER_AGENT_RETAINED_ARCHIVE_DIR=str(context / "retained"))
    rid = args.rid
    helper = [sys.executable, "-B", "scripts/ci/agent_ci.py"]
    native = [sys.executable, "-B", "scripts/release/native-family.py"]
    def run(command, **kwargs):
        subprocess.run(list(map(str, command)), cwd=kwargs.pop("cwd", ROOT), check=True, **kwargs)

    if args.action == "live-shell-inputs":
        from native_runtime_evidence import INSTALLED
        if not (family / INSTALLED).exists():
            prepare_live_shell_inputs(plan, context / "live-shell")
        return
    if args.action == "inputs":
        selection.evaluated_packages(ROOT, [package])
        scope = ci.test_dependency_scope(ROOT, [package])
        inputs.fetch(ROOT, deps, commit, packages=scope)
        output("inputs_sha256", inputs.file_sha(deps / inputs.MANIFEST))
        # Retained dependencies have an independently published archive and
        # qualification. Transfer them once; never ask a native job to publish.
        selection.retain(plan, context / "retained", archives=False)
        for row in plan["packages"]:
            if row["retainedArchive"]:
                locator = row["retainedArchive"]
                inputs.require(inputs.file_sha(deps / locator["name"]) == locator["sha256"], "Build and smoke dependencies differ")
        # Both archive inspection and the installed-size test use this shared context.
        prepare_retained_contract_records(plan, context / "retained")
        return
    if args.action in ("leaf", "compose"):
        inputs.require(inputs.file_sha(deps / inputs.MANIFEST) == args.inputs_sha256, "Locked input digest differs")
        # The child that parses the manifest must verify the same producer digest.
        preparation_env = dict(os.environ, INPUTS_SHA256=args.inputs_sha256)
    if args.action == "leaf":
        options = ["--packages", packages, "--rid", rid, "--inputs", deps, "--release-leaf", "artifacts/leaf"]
        run([*helper, "validate", *options], env=preparation_env)
        return
    if args.action == "compose":
        temporary = Path(os.environ["RUNNER_TEMP"]) / "compose"
        candidate = ROOT / "artifacts/candidate"
        run([*helper, "prepare", "--native", "--packages", packages, "--inputs", deps, "--work", temporary],
            env=preparation_env)
        run([*helper, "run", "--state", temporary / "ci-state.json", "--", *native, "compose-component",
             ROOT, "artifacts/leaves", candidate, package, commit])
        for row in plan["packages"]:
            if row["retainedArchive"]:
                name = row["retainedArchive"]["name"]
                # gather verifies the published locator again. The single verified
                # dependency copy in the context is also the runtime smoke input.
                os.link(deps / name, context / "retained" / name)
        run([*native, "gather", candidate, family, plan_path, commit, ROOT])
        run([*helper, "prepare-verifier"])
        env = dict(os.environ, SUNDER_REQUIRE_TEST_PREREQUISITES="1", SUNDER_AGENT_REPOSITORY_ROOT=str(ROOT),
                   SUNDER_AGENT_PACKAGE_ARCHIVE_DIR=str(family))
        run(["dotnet", "vstest", "artifacts/package-test-binaries/Sunder.Package.Agent.Archive.Tests.dll",
             "--TestCaseFilter:ReleasePhase!=InstalledProjection",
             "--Logger:trx", "--ResultsDirectory:artifacts/archive-results"], env=env)
        run([sys.executable, "-B", "scripts/test/generate-test-duration-report.py", "artifacts/archive-results", "--expected-skips", "0"])
        output("index_sha256", release.file_sha(family / "archive-set.json"))
    elif args.action == "development":
        run([*native, "verify-archive-set", family, args.index_sha256])
        metrics = ROOT / "artifacts/native-metrics" / rid
        import bash_runtime
        run(bash_runtime.command(ROOT / "scripts/release/run-native-runtime-smoke.sh", family, metrics, "development", package))
        run([*native, "record-final", rid, plan_path, commit, "artifacts/leaves", family, metrics, "artifacts/native", ROOT, args.index_sha256])
    elif args.action == "assemble":
        run([*native, "verify-archive-set", family, args.index_sha256])
        run([*native, "finalize", "artifacts/native", family, plan_path, commit, ROOT])
        shutil.copyfile(plan_path, family / selection.PLAN)
        import bash_runtime
        run(bash_runtime.audit_command(ROOT / "scripts/release/generate-package-output-audit.sh", family,
                                family / "native-test-evidence.json", ROOT, family / "package-output-audit.json"))
        release.verify_family(ROOT, family, plan["registryOrigin"])
        run(["dotnet", "vstest", "artifacts/package-test-binaries/Sunder.Package.Agent.Archive.Tests.dll",
             "--TestCaseFilter:ReleasePhase=InstalledProjection", "--Logger:trx",
             "--ResultsDirectory:artifacts/budget-results"], env=dict(os.environ, SUNDER_REQUIRE_TEST_PREREQUISITES="1",
                 SUNDER_AGENT_REPOSITORY_ROOT=str(ROOT), SUNDER_AGENT_PACKAGE_ARCHIVE_DIR=str(family),
                 SUNDER_AGENT_PACKAGE_OUTPUT_AUDIT_REQUIRED="1"))
        run([sys.executable, "-B", "scripts/test/generate-test-duration-report.py", "artifacts/budget-results", "--expected-skips", "0"])
    elif args.action == "installed":
        import native_runtime_evidence as evidence
        destination = ROOT / "artifacts/installed-native"
        destination.mkdir()
        if (family / evidence.INSTALLED).exists():
            # `recover` already authenticated these durable originals.
            for suffix in (".json", ".tar.gz"):
                name = f"native-installed-{rid}{suffix}"
                shutil.copyfile(family / name, destination / name)
        else:
            import bash_runtime
            metrics = ROOT / "artifacts/installed-metrics" / rid
            shell, = selection.selected(plan)
            env = dict(os.environ, SUNDER_AGENT_NATIVE_REGISTRY_ORIGIN=plan["registryOrigin"])
            if evidence.live_shell_companions(package, shell["version"]):
                env["SUNDER_AGENT_NATIVE_LIVE_SHELL_INPUTS"] = str(inputs.directory(context / "live-shell"))
            run(bash_runtime.command(ROOT / "scripts/release/run-native-runtime-smoke.sh", family, metrics, "published", package),
                env=env)
            evidence.export_installed(metrics, destination / f"native-installed-{rid}.tar.gz")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("inputs", "leaf", "compose", "development", "assemble", "live-shell-inputs", "installed"))
    parser.add_argument("--context", type=Path, default=Path(os.environ.get("RUNNER_TEMP", ".")) / "context")
    parser.add_argument("--plan-sha256", default=os.environ.get("PLAN_SHA"))
    parser.add_argument("--package", default=os.environ.get("PACKAGE"))
    parser.add_argument("--inputs-sha256", default=os.environ.get("INPUTS_SHA"))
    parser.add_argument("--index-sha256", default=os.environ.get("INDEX_SHA"))
    parser.add_argument("--rid", default=os.environ.get("RID"))
    main(parser.parse_args())
