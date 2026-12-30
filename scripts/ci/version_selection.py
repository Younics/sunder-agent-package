#!/usr/bin/env python3
"""Plan validation from Git changes or explicit package IDs, without SDK evaluation."""
import argparse
from collections import defaultdict
import json
import os
from pathlib import Path, PurePosixPath
import posixpath
import subprocess
import sys
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release"))
import agent_release as r

ROOT = Path(__file__).resolve().parents[2]
AGENT = "younics.ai.agent"
SHELL = "younics.ai.agent.tools.shell"
SUBAGENTS = "younics.ai.agent.subagents"
INTEGRATION_ROOT = "tests/Sunder.Package.Agent.Integration.Tests/"
INTEGRATION_PROJECT = INTEGRATION_ROOT + "Sunder.Package.Agent.Integration.Tests.csproj"
INTEGRATION_CASES = {
    AGENT: "Sunder.Package.Agent.Tests.AgentCanonicalSourceMigrationTests.CompleteWorkerSource_UsesCanonicalStartupAndGeneratedProvidersWithRealPersistence",
    SHELL: "Sunder.Package.Agent.Tests.AgentSourceArtifactMigrationTests.ShellGeneratedRoles_ExerciseSelectedExecutionContract",
    SUBAGENTS: "Sunder.Package.Agent.Tests.SubagentsManagementSourceMigrationTests.ManagementSource_PreservesContractPersistenceReplayAndContentRetirementThroughGeneratedService",
    "app-views": "Sunder.Package.Agent.Tests.AgentSourceArtifactMigrationTests.GeneratedAppViewFixture_ExercisesSourceRoles",
}
PRIVATE_AGENT_FILES = {
    "src/Sunder.Package.Agent/Runtime/AgentRuntimeContracts.cs",
    "src/Sunder.Package.Agent/Storage/AgentLocalStore.SessionInputs.cs",
}
REVIEWED_CONTRACTS = {
    "compatibility/agent-current-inventory.json": {"contracts"},
    "compatibility/agent-current-contracts.json": {"contracts", "inventorySha256"},
}
TRANSCRIPT_SOURCES = "src/Sunder.Package.Agent.Shared/"
VALIDATION_FILES = {
    ".github/workflows/sunder-package-smoke.yml",
    ".github/workflows/sunder-validation-retry.yml",
    "scripts/ci/agent_ci.py",
    "scripts/ci/retry_validation.py",
    "scripts/ci/test_lanes.py",
    "scripts/ci/version_selection.py",
    "scripts/ci/workflow_summary.py",
}


def package_ids(source, value):
    rows = r.inventory(source)["packages"]
    known = {row["packageId"] for row in rows}
    r.require(type(value) is list and all(type(item) is str for item in value)
              and len(value) == len(set(value)) and set(value) <= known, "Invalid CI package selection")
    return sorted(value)


def ensure_commit(source, commit):
    r.digest(commit, 40)
    if subprocess.run(["git", "cat-file", "-e", commit + "^{commit}"], cwd=source,
                      stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode:
        subprocess.run(["git", "fetch", "--no-tags", "--depth=1", "origin", commit], cwd=source, check=True)


def changed_paths(source, base):
    # A missing event base is an error, never a reason to silently select all or skip tests.
    ensure_commit(source, base)
    # A rename affects both ends, including a deletion from an owning package.
    raw = subprocess.check_output(["git", "diff", "--no-renames", "--name-only", "-z", base, "HEAD", "--"], cwd=source)
    return [os.fsdecode(path) for path in raw.split(b"\0") if path]


def documentation_only(path):
    return path in ("README.md", "CHANGELOG.md") or (path.startswith("docs/") and path.endswith(".md"))


def preflight_only(path):
    file = PurePosixPath(path)
    return path in VALIDATION_FILES or (
        str(file.parent) in ("scripts/test", "scripts/test/release")
        and (file.match("test_*.py") or file.match("*.fixture.py") or file.match("*.fixture.sh"))
    )


def base_file(source, base, path):
    result = subprocess.run(["git", "show", f"{base}:{path}"], cwd=source, capture_output=True)
    return result.stdout if result.returncode == 0 else None


def reviewed_changes(source, base, path):
    previous = base_file(source, base, path)
    current = r.source_file(source, path, optional=True)
    if previous is None or current is None:
        return None
    before, after = r.decode(previous), r.load(current)
    if set(before) != set(after) or any(before[key] != after[key] for key in set(before) - REVIEWED_CONTRACTS[path]):
        return None
    if "inventorySha256" in after:
        r.require(after["inventorySha256"] == r.file_sha(r.source_file(source, r.REVIEWED_INVENTORY)),
                  "Reviewed contract records refer to another inventory")
    old = {row["contractId"]: row for row in before["contracts"]}
    new = {row["contractId"]: row for row in after["contracts"]}
    if len(old) != len(before["contracts"]) or len(new) != len(after["contracts"]):
        raise ValueError("Duplicate reviewed contract identity")
    return [row for key in sorted(old.keys() | new.keys()) if old.get(key) != new.get(key)
            for row in (old.get(key), new.get(key)) if row is not None]


def version_only_project_change(source, base, path, after):
    previous = base_file(source, base, path)
    if previous is None:
        return False
    before = ET.fromstring(previous)
    old_version = before.find("./PropertyGroup/Version")
    new_version = after.find("./PropertyGroup/Version")
    if old_version is None or new_version is None:
        return False
    old_version.text = new_version.text
    return ET.tostring(before) == ET.tostring(after)


def transcript_packages(source, authored, known, path):
    if not path.startswith(TRANSCRIPT_SOURCES):
        return set()
    props = ET.parse(r.source_file(source, TRANSCRIPT_SOURCES + "Sunder.Package.Agent.Shared.props"))
    for group in props.findall("ItemGroup"):
        if group.get("Condition") != "'$(SunderAgentSharedTranscript)' == 'true'":
            continue
        includes = {item.attrib["Include"].replace("$(MSBuildThisFileDirectory)", TRANSCRIPT_SOURCES).replace("\\", "/")
                    for item in group if item.tag in ("Compile", "AvaloniaResource")}
        # The shared transcript glob covers direct children only. Match the
        # changed path even for deletions, without expanding the working tree.
        if path in includes or (TRANSCRIPT_SOURCES + "PackageViews/Transcript*.cs" in includes
                                and str(PurePosixPath(path).parent) == TRANSCRIPT_SOURCES + "PackageViews"
                                and PurePosixPath(path).match("Transcript*.cs")):
            return {owner for project, owner in known.items()
                    if authored[project].findtext("./PropertyGroup/SunderAgentSharedTranscript") == "true"}
    return set()


def project_owners(source, known):
    solution = ET.parse(r.source_file(source, "Sunder.AgentPackage.slnx"))
    authored = {path: ET.parse(r.source_file(source, path)).getroot() for path in known}
    owners = dict(known)
    for node in solution.iter("Project"):
        path = node.attrib["Path"]
        if not path.startswith("tests/"):
            continue
        tree = ET.parse(r.source_file(source, path))
        owner = tree.findall("./PropertyGroup/SunderTestOwner")
        if len(owner) == 1 and owner[0].text in known.values():
            owners[path] = owner[0].text
            authored[path] = tree
    roots = defaultdict(set)
    for project, owner in owners.items():
        roots[str(PurePosixPath(project).parent)].add(owner)
    return owners, authored, roots


def consumer_graph(source, known, owners, authored, changed_public, reasons):
    consumers = {package_id: set() for package_id in known.values()}
    for project, package_id in known.items():
        lock_path = str(PurePosixPath(project).with_name("sunder-contracts.lock.json"))
        lock = r.load(r.source_file(source, lock_path))
        for dependency in lock["packageArtifacts"]:
            if dependency in consumers:
                consumers[dependency].add(package_id)
        imported = {(item["packageId"], item["contractId"]) for item in lock.get("providerImports", {}).values()}
        imported.update((owner, contract) for owner, entry in lock.get("packageImports", {}).items()
                        for contract in entry.get("selectedContracts", entry["requiredContracts"]))
        if imported & changed_public:
            reasons[package_id].add("imports a changed public contract")
    for project, tree in authored.items():
        for reference in tree.findall("./ItemGroup/ProjectReference") + tree.findall("./ItemGroup/SunderPackageReference"):
            path = posixpath.normpath(posixpath.join(posixpath.dirname(project),
                reference.get("Include", "").replace("\\", "/")))
            if path in known:
                consumers[known[path]].add(owners[project])
    return consumers


def versioned_scope(source, base):
    """Apply the main push threshold before expanding tests for a PR or merge group."""
    import agent_selection
    ensure_commit(source, base)
    increased = agent_selection.increased_versions(source, r.inventory(source)["packages"], base)
    if not increased:
        return {}, set(), False
    reasons, cases, checks = changed_scope(source, base)
    r.require(checks and all(row["packageId"] in reasons for row in increased),
              "Validation scope omitted an increased package")
    return reasons, cases, checks


def changed_scope(source, base):
    paths = [path for path in changed_paths(source, base) if not documentation_only(path)]
    if not paths:
        return {}, set(), False
    known = {row["projectPath"]: row["packageId"] for row in r.inventory(source)["packages"]}
    owners, authored, roots = project_owners(source, known)
    public_sources = defaultdict(set)
    for contract in r.load(r.source_file(source, r.REVIEWED_INVENTORY)).get("contracts", []):
        if contract["exposure"] == "public":
            public_sources[contract["source"]].add((contract["packageId"], contract["contractId"]))
    reasons, cases, expand, public = defaultdict(set), set(), set(), set()
    for path in paths:
        if preflight_only(path):
            continue
        if path == "packages.json":
            previous = base_file(source, base, path)
            if previous is not None:
                before = r.decode(previous)
                after = r.load(r.source_file(source, path))
                if {**before, "releaseVersion": after["releaseVersion"]} == after:
                    reasons[AGENT].add("family version metadata")
                    continue
        if path in REVIEWED_CONTRACTS:
            changes = reviewed_changes(source, base, path)
            if changes is not None:
                for row in changes:
                    owner = row["packageId"]
                    if owner not in known.values() or row["exposure"] not in ("package", "public"):
                        raise ValueError("Unknown reviewed contract owner or exposure")
                    reasons[owner].add("reviewed contract change")
                    if row["exposure"] == "public":
                        public.add((owner, row["contractId"]))
                continue
        if path == "tests/Sunder.Package.Agent.Tests/Fixtures/GeneratedAppViewProbe.cs.txt" or path == (
                INTEGRATION_ROOT + "AgentSourceArtifactMigrationTests.ViewFixture.cs"):
            cases.update(("app-views", SHELL))
            continue
        if path.startswith(INTEGRATION_ROOT + "AgentSourceArtifactMigrationTests.Shell") and path.endswith(".cs"):
            cases.add(SHELL)
            continue
        transcript = transcript_packages(source, authored, known, path)
        if transcript:
            for owner in transcript:
                reasons[owner].add("compiles the shared transcript sources")
            continue
        candidates = [ids for folder, ids in roots.items() if path.startswith(folder + "/")]
        if len(candidates) == 1 and len(candidates[0]) == 1:
            owner, = candidates[0]
            is_test = path.startswith("tests/")
            reasons[owner].add("owned tests changed" if is_test else "package source or metadata changed")
            # Project/test build inputs still follow the complete reference graph.
            # An unchanged public surface or historical artifact pin does not make
            # every client a test owner of a private presentation or storage change.
            owner_only = owner == AGENT and (path.startswith("src/Sunder.Package.Agent/PackageViews/") or path in PRIVATE_AGENT_FILES)
            version_only = path in known and version_only_project_change(source, base, path, authored[path])
            public.update(public_sources.get(path, ()))
            if not (is_test or owner_only or version_only or path in public_sources):
                expand.add(owner)
            continue
        return {owner: {f"shared or unclassified change: {path}"} for owner in known.values()}, set(), True

    consumers = consumer_graph(source, known, owners, authored, public, reasons) if expand or public else {}
    pending = list(expand)
    while pending:
        changed = pending.pop()
        dependents = consumers[changed] - expand
        for owner in dependents:
            reasons[owner].add("depends on " + changed)
        expand.update(dependents)
        pending.extend(dependents)
    cases.update(reasons.keys() & INTEGRATION_CASES.keys())
    return reasons, cases, True


def projects(inventory, selected):
    """Component ownership is exact; family checks run once in their shared lane."""
    if selected is None:
        return inventory["projects"]
    return [row for row in inventory["projects"] if row["owner"] in selected]


def scope_inventory(inventory, selected, mode, platform):
    return {**inventory, "projects": projects(inventory, selected)}


def write_outputs(selected, reasons, cases, checks, *, matrix=False):
    full = len(selected) == len(r.FAMILY_PACKAGE_IDS)
    integration = [] if full else sorted(INTEGRATION_CASES[key] for key in cases)
    value = dict(packages=selected, selected_count=len(selected), full=full, checks=checks, integration=integration)
    if matrix:
        import ci_platforms
        variables = json.loads(os.environ.get("RUNNER_VARIABLES", "{}"))
        platforms = ci_platforms.matrices(variables)
        rows = ci_platforms.validation_targets(selected, full, variables)
        if integration:
            rows["include"].extend(dict(platform, label="affected integration", lane="integration", package="")
                                   for platform in platforms["behavior"]["include"])
        value["behavior_jobs"] = len(rows["include"])
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            for key, item in value.items():
                stream.write(f"{key}=" + json.dumps(item, separators=(",", ":")) + "\n")
            if matrix:
                stream.write("behavior=" + r.canonical(rows).decode() + "\n")
                stream.write("native=" + r.canonical(platforms["native"]).decode() + "\n")
    if os.environ.get("GITHUB_STEP_SUMMARY"):
        notes = [f"- `{owner}`: " + "; ".join(sorted(reasons[owner])).replace("\n", " ") for owner in selected]
        notes.extend(f"- Integration: `{case}`" for case in integration)
        if full:
            notes.append("- Full family integration")
        if checks:
            notes.append("- Repository preflight checks")
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
            stream.write("## Validation scope\n\n" + ("\n".join(notes) if notes else "No checks selected.") + "\n")
            if matrix:
                stream.write(f"\n{value['behavior_jobs']} native behavior jobs.\n")
    print(json.dumps(value))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--source", type=Path, default=ROOT)
    choice = parser.add_mutually_exclusive_group(required=True)
    choice.add_argument("--changed-since", metavar="BASE_SHA")
    choice.add_argument("--increased-since", metavar="BASE_SHA", help="Select affected checks only after a version increase")
    choice.add_argument("--all", action="store_true")
    choice.add_argument("--packages", help="JSON package IDs from the release planner")
    choice.add_argument("--manual", help="Comma-separated package IDs, or all")
    parser.add_argument("--verify-versions", action="store_true", help="Evaluate selected versions after SDK setup")
    parser.add_argument("--matrix", action="store_true", help="Write Actions targets with the selection")
    args = parser.parse_args()
    if args.increased_since is not None:
        reasons, cases, checks = versioned_scope(args.source, args.increased_since)
        selected = sorted(reasons)
    elif args.changed_since is not None:
        reasons, cases, checks = changed_scope(args.source, args.changed_since)
        selected = sorted(reasons)
    else:
        if args.all or args.manual == "all":
            selected = [row["packageId"] for row in r.inventory(args.source)["packages"]]
        elif args.manual is not None:
            selected = [value.strip() for value in args.manual.split(",")]
        else:
            selected = json.loads(args.packages)
        selected = package_ids(args.source, selected)
        reasons = {owner: {"explicit selection"} for owner in selected}
        cases = set(selected) & INTEGRATION_CASES.keys()
        checks = bool(selected)
    if args.verify_versions:
        import agent_selection
        agent_selection.evaluated_packages(args.source, selected)
    write_outputs(selected, reasons, cases, checks, matrix=args.matrix)


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        raise SystemExit("CI version selection rejected: " + str(error))
