#!/usr/bin/env python3
"""Read-only version selection. Tags alone are never publication evidence."""
import argparse
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from urllib.parse import quote
import xml.etree.ElementTree as ET

sys.dont_write_bytecode = True
import agent_cohort as cohort
import agent_release as r
import release_inputs as inputs

REPOSITORY = "Younics/sunder-agent-package"
PLAN = "release-plan.json"
OWNER = "younics.ai.agent"


def evaluated_packages(source, package_ids=None):
    rows = r.inventory(source)["packages"]
    if package_ids is not None:
        r.require(set(package_ids) <= {row["packageId"] for row in rows}, "Unknown version validation selection")
        rows = [row for row in rows if row["packageId"] in package_ids]
    env = inputs.without_credentials()
    for row in rows:
        project = r.source_file(source, row["projectPath"])
        result = subprocess.check_output(["dotnet", "msbuild", str(project), "-p:Configuration=Release",
            "-p:ContinuousIntegrationBuild=true",
            "-getProperty:Version,PackageVersion,InformationalVersion,SunderAgentVersion"], cwd=source, env=env)
        props = r.decode(result)["Properties"]
        r.require(not props["SunderAgentVersion"] and all(props[key] == row["version"] for key in
            ("Version", "PackageVersion", "InformationalVersion")), "Evaluated Release version differs from authored Version: " + row["packageId"])
    return rows


def releases(repository=REPOSITORY):
    # A draft inserted at the front can push the last row on one page onto the
    # next. Discard that scan, including its first page which missed the draft.
    for page_size in (100, 99, 98):
        result = _release_pages(repository, page_size)
        if result is not None:
            return result
    raise r.Invalid("GitHub release pages repeatedly overlapped; no complete inventory")


def _release_pages(repository, page_size):
    result, identifiers, tags = [], {}, set()
    for page in range(1, 101):
        values = inputs.gh_json(f"repos/{repository}/releases?per_page={page_size}&page={page}")
        r.require(type(values) is list and len(values) <= page_size, "Invalid GitHub release page")
        for value in values:
            identifier = r.positive(value["id"])
            tag = value["tag_name"]
            r.require(isinstance(tag, str) and tag and type(value["draft"]) is bool, "Invalid GitHub release")
            if identifier in identifiers:
                previous_page, previous_tag = identifiers[identifier]
                r.require(previous_page != page and previous_tag == tag, "Duplicate/ambiguous GitHub release")
                return None
            r.require(tag not in tags, "Duplicate/ambiguous GitHub release")
            identifiers[identifier] = (page, tag)
            tags.add(tag)
            result.append(value)
        if len(values) < page_size:
            return result
    raise r.Invalid("Release pagination limit exceeded")


def archive_locator(release, row):
    name = f"{row['packageId']}.{row['version']}.sunderpkg"
    return asset_locator(release, name)


def asset_locator(release, name):
    matches = [asset for asset in release["assets"] if asset["name"] == name]
    r.require(len(matches) == 1, "Published release has no exact canonical archive: " + name)
    asset = matches[0]
    r.require(asset["state"] == "uploaded" and type(asset.get("digest")) is str
              and asset["digest"].startswith("sha256:"), "Published archive has no immutable digest")
    return inputs.locator(dict(repository=REPOSITORY, releaseId=release["id"], assetId=asset["id"],
        name=name, size=asset["size"], sha256=asset["digest"][7:]))


def registry_version(registry, row):
    route = "/api/v1/packages/" + quote(row["packageId"], safe="") + "/versions/" + quote(row["version"], safe="")
    status, data, failed = cohort.read(registry, route)
    r.require(not failed and status in (200, 404), "Registry version reconciliation failed: " + row["packageId"])
    if status == 404:
        return None
    value = r.decode(data)
    r.require(value["packageId"] == row["packageId"] and value["version"] == row["version"]
              and not value.get("isSecurityBlocked", False), "Registry version is blocked or has another identity")
    return value


def validate(plan, source, source_sha=None):
    r.require(type(plan) is dict and type(plan.get("schemaVersion")) is int
              and plan["schemaVersion"] in (1, 2, 3) and plan.get("repository") == REPOSITORY,
              "Unknown release selection")
    r.closed(plan, "schemaVersion repository artifactSourceCommit lockSetSha256 registryOrigin packages"
             + (" ownerPrincipalId" if plan["schemaVersion"] == 1 else " releasePackage" if plan["schemaVersion"] == 3 else "")
             + (" cutoverPlan" if plan["schemaVersion"] == 3 and "cutoverPlan" in plan else ""))
    if plan["schemaVersion"] == 1:
        # Historical plans retain their original identity assertion byte-for-byte.
        r.digest(plan["ownerPrincipalId"], 32)
        r.require(plan["ownerPrincipalId"] != "0" * 32, "Missing historical release owner")
    r.digest(plan["artifactSourceCommit"], 40)
    r.require(plan["lockSetSha256"] == r.locks(source)
              and (source_sha is None or plan["artifactSourceCommit"] == source_sha), "Release selection source/locks differ")
    r.origin(plan["registryOrigin"])
    expected = sorted(r.inventory(source)["packages"], key=lambda row: row["packageId"])
    rows = plan["packages"]
    if plan["schemaVersion"] == 3:
        subject = plan["releasePackage"]
        target = next((row for row in expected if row["packageId"] == subject), None)
        r.require(target is not None, "Unknown independent release subject")
        dependencies = locked_dependencies(source, target)
        expected = [row for row in expected if row["packageId"] == subject or row["packageId"] in dependencies]
        r.require(type(rows) is list and [row["packageId"] for row in selected(plan)] == [subject],
                  "A package release can write only its own version")
        for row in rows:
            if row["packageId"] != subject:
                r.require(dependencies.get(row["packageId"]) == row["version"], "Dependency is not the locked version")
        if plan.get("cutoverPlan") is not None:  # Read historical evidence; it grants no test exemptions.
            initial = validate(plan["cutoverPlan"], source)
            r.require(initial["schemaVersion"] == 2 and initial["registryOrigin"] == plan["registryOrigin"],
                      "Invalid historical release selection")
    r.require(type(rows) is list and len(rows) == len(expected), "Release selection differs from the required package set")
    for row, authored in zip(rows, expected):
        r.closed(row, "key packageId projectPath version tag selected retainedArchive retainedEvidence")
        r.require(all(row[key] == authored[key] for key in ("key", "packageId", "projectPath"))
                  and row["tag"] == row["key"] + "/v" + row["version"] and type(row["selected"]) is bool,
                  "Release selection differs from authored package versions")
        r.require(not row["selected"] or row["version"] == authored["version"], "Selected release version differs from the project")
        if row["retainedArchive"] is not None:
            locator = inputs.locator(row["retainedArchive"])
            r.require(not row["selected"] and locator["repository"] == REPOSITORY
                      and locator["name"] == archive_name(row), "Invalid retained package selection")
            evidence = inputs.locator(row["retainedEvidence"])
            r.require(evidence["repository"] == REPOSITORY and evidence["name"] == "native-test-evidence.json"
                      and evidence["releaseId"] == locator["releaseId"], "Retained package needs its exact native evidence")
        else:
            r.require(row["selected"] and row["retainedEvidence"] is None, "Unchanged packages require retained inputs")
    return plan


def load(path, source, source_sha=None):
    return validate(r.load(path), source, source_sha)


def archive_name(row):
    return f"{row['packageId']}.{row['version']}.sunderpkg"


def selected(plan):
    return [row for row in plan["packages"] if row["selected"]]


def run_destination():
    return dict(repository=REPOSITORY, runId=r.positive(int(os.environ["GITHUB_RUN_ID"])),
                source=r.digest(os.environ["GITHUB_SHA"], 40), registryOrigin=r.origin(os.environ["REGISTRY_API_URL"]))


def increased_versions(source, rows, before):
    """Limit an automatic release to the package versions raised by this push."""
    r.digest(before, 40)
    r.require(before != "0" * 40, "Automatic releases require an existing main baseline")

    def previous(path):
        r.safe_relative(path)
        return subprocess.check_output(["git", "show", f"{before}:{path}"], cwd=source)

    inventory = r.decode(previous("packages.json"))["packages"]
    paths = {row["packageId"]: row["projectPath"] for row in inventory}
    r.require(len(paths) == len(inventory), "Duplicate package ID in main baseline")
    eligible = []
    for row in rows:
        path = paths.get(row["packageId"])
        if path is None or r.version(row["version"]) > r.version(r.project_version(ET.fromstring(previous(path)))):
            eligible.append(row)
    return eligible


def release_scope(rows, remote):
    destination = run_destination()
    drafts = {item["tag_name"]: item for item in remote if item["draft"]}
    packages = {}
    for row in rows:
        draft = drafts.get(row["key"] + "/v" + row["version"])
        try:
            if not draft and not new_version(row, remote):
                continue
        except ValueError:
            # The owning lane will report malformed release history without blocking siblings.
            pass
        producer = draft.get("target_commitish") if draft else destination["source"]
        if not isinstance(producer, str) or not re.fullmatch(r"[0-9a-f]{40}", producer):
            producer = None  # The owning lane cannot publish a draft without an exact source.
        packages[row["packageId"]] = dict(version=row["version"], source=producer)
    return dict(destination, packages=packages)


def approved_scope(source):
    reviewed = os.environ.get("SUNDER_AGENT_APPROVED_PLAN")
    r.require(reviewed, "Missing this run's approved release plan")
    scope = r.decode(reviewed.encode())
    r.closed(scope, "repository runId source registryOrigin packages")
    r.require(all(scope[key] == value for key, value in run_destination().items()), "Approved run, source or Hub differs")
    versions = {row["packageId"]: row["version"] for row in r.inventory(source)["packages"]}
    r.require(type(scope["packages"]) is dict and scope["packages"], "Empty release approval")
    for package, entry in scope["packages"].items():
        r.closed(entry, "version source")
        r.require(package in versions and versions[package] == entry["version"], "Approved package or version differs")
    return scope


def authorize_package(source, plan, subject=None):
    scope = approved_scope(source)
    rows = selected(plan)
    subject = os.environ["PACKAGE"] if subject is None else subject
    r.require(plan["schemaVersion"] == 3 and plan.get("releasePackage") == subject and plan["registryOrigin"] == scope["registryOrigin"]
               and len(rows) == 1 and rows[0]["packageId"] == subject
               and scope["packages"].get(subject) == dict(version=rows[0]["version"], source=plan["artifactSourceCommit"]),
               "Package, version or producer is outside the approved release plan")


def announced_package(source, subject, scope, remote):
    """A rerun can omit a sibling that already completed its approved release."""
    from agent_publication import GitHubRelease, WORKFLOW, remote_tag
    from native_runtime_evidence import INSTALLED

    row, = (row for row in r.inventory(source)["packages"] if row["packageId"] == subject)
    approved = scope["packages"][subject]
    tag = row["key"] + "/v" + approved["version"]
    matches = [release for release in remote if release["tag_name"] == tag and not release["draft"]]
    if not matches:
        return False
    release, = matches
    store = GitHubRelease(REPOSITORY, tag)
    release = store.get(release["id"])
    r.require(not release["draft"] and release["target_commitish"] == approved["source"],
              "Published package is outside the approved producer")
    remote_tag(store, approved["source"])
    with tempfile.TemporaryDirectory() as temporary:
        directory = Path(temporary)
        for name in (PLAN, INSTALLED, "release-provenance.json", r.PUBLICATIONS):
            inputs.download(asset_locator(release, name), directory / name, maximum=8 * 1024**2)
        plan = r.load(directory / PLAN)
        authorize_package(source, plan, subject)
        plan_sha = r.file_sha(directory / PLAN)
        provenance = r.load(directory / "release-provenance.json")
        invocation = provenance["invocation"]
        r.require(invocation["repository"] == REPOSITORY and invocation["workflowPath"] == WORKFLOW
                  and invocation["workflowRef"] == f"{REPOSITORY}/{WORKFLOW}@refs/heads/main"
                  and invocation["releaseId"] == release["id"] and provenance["planSha256"] == plan_sha
                  and provenance["artifactSourceCommit"] == approved["source"]
                  and provenance["publication"]["registryOrigin"] == scope["registryOrigin"],
                  "Published provenance differs from the approved release")
        records = provenance["artifacts"]
        record, = (record for record in records if record["packageId"] == subject)
        archive = archive_locator(release, dict(packageId=subject, version=approved["version"]))
        r.require(record["version"] == approved["version"] and all(
            record[key] == archive[locator_key] for key, locator_key in (("sha256", "sha256"), ("size", "size"), ("path", "name"))),
            "Published archive differs from the original tested bytes")
        installed = r.load(directory / INSTALLED)
        r.require(installed["planSha256"] == plan_sha and installed["artifactSourceCommit"] == approved["source"]
                  and installed["registryOrigin"] == scope["registryOrigin"]
                  and sorted(run["rid"] for run in installed["nativeRuns"]) == sorted(inputs.RIDS)
                  and installed["archives"] == [dict(packageId=item["packageId"], archive=item["path"],
                      size=item["size"], sha256=item["sha256"]) for item in sorted(records, key=lambda item: item["packageId"])],
                  "Published installed acceptance differs from the approved release")
        for bundle in installed["bundles"]:
            locator = asset_locator(release, bundle["path"])
            r.require((locator["size"], locator["sha256"]) == (bundle["size"], bundle["sha256"]),
                      "Published installed receipt bytes differ")
        r.require({item["path"] for item in installed["bundles"]} == {
            f"native-installed-{rid}{suffix}" for rid in inputs.RIDS for suffix in (".json", ".tar.gz")
        } and len(installed["bundles"]) == 2 * len(inputs.RIDS), "Published installed receipt set is incomplete")
        observed = registry_version(scope["registryOrigin"], record)
        receipt = r.read_publications(directory, records, required=True)[subject]
        r.require(observed and observed["isYanked"] is False and observed["publication"] == receipt
                  and all(observed["canonicalArtifact"][key] == archive[key] for key in ("size", "sha256")),
                  "Hub does not match the completed published release")
    print(f"Already announced and verified {subject}@{approved['version']}.")
    return True


def locked_dependencies(source, row):
    lock = r.load(r.source_file(source, str(Path(row["projectPath"]).with_name("sunder-contracts.lock.json").as_posix())))
    dependencies = {key: item["selectedPackageVersion"] for key, item in lock["packageArtifacts"].items()}
    r.require(set(dependencies) == (set() if row["packageId"] == OWNER else {OWNER}),
              "Package release dependency graph changed; review the publication ordering")
    return dependencies


def new_version(row, remote):
    prefix = row["key"] + "/v"
    authored = r.version(row["version"])
    versions = []
    for release in remote:
        if not release["tag_name"].startswith(prefix):
            continue
        version = r.version(release["tag_name"][len(prefix):])
        r.require(release["prerelease"] is (not version[1]), "Published channel differs from SemVer")
        if not release["draft"] and version[0][0] == authored[0][0]:
            versions.append(version)
    return not versions or authored > max(versions)


def package_plan(source, source_sha, registry, subject, remote, *, context=None):
    """Select just this package. A sibling's draft or Registry status is irrelevant."""
    registry = r.origin(registry)
    rows = {row["packageId"]: row for row in r.inventory(source)["packages"]}
    r.require(subject in rows, "Unknown package release")
    row = rows[subject]
    tag = row["key"] + "/v" + row["version"]
    existing = next((release for release in remote if release["tag_name"] == tag), None)
    if existing and existing["draft"]:
        import agent_staged_source as staged
        producer = r.digest(existing["target_commitish"], 40)
        if producer == source_sha and any(a["name"] == PLAN for a in existing["assets"]):
            with tempfile.TemporaryDirectory() as tmp:
                path = Path(tmp) / PLAN
                inputs.download(asset_locator(existing, PLAN), path)
                value = load(path, source, producer)
            r.require(value.get("releasePackage") == subject and value["registryOrigin"] == registry,
                      "Draft belongs to another publication")
            if staged.primary(value) <= {a["name"] for a in existing["assets"]}:
                return value, True
        r.require(context is not None, "Recover this draft from its protected qualification")
        value = staged.original_draft(source, source_sha, existing, subject, context)
        r.require(value["registryOrigin"] == registry, "Original qualification selected another Hub")
        return value, True
    if not new_version(row, remote):
        return None, False
    r.require(registry_version(registry, row) is None,
              "Existing Registry version without its original release; reconcile, do not rebuild")
    # A tag with no draft can be the result of interrupted staging. Only the
    # original failed staging job still has authority over its inspected bytes.
    refs = inputs.gh_json(f"repos/{REPOSITORY}/git/matching-refs/tags/" + quote(tag, safe=""))
    r.require(isinstance(refs, list) and all(item["ref"] != "refs/tags/" + tag for item in refs),
              "Tag already exists; recover the original staged bytes")
    def entry(package, version, archived=None):
        identity = dict(package, version=version)
        return {key: identity[key] for key in ("key", "packageId", "projectPath", "version")} | dict(
            tag=package["key"] + "/v" + version, selected=archived is None,
            retainedArchive=archive_locator(archived, identity) if archived else None,
            retainedEvidence=asset_locator(archived, "native-test-evidence.json") if archived else None)
    result = [entry(row, row["version"])]
    for dep, version in locked_dependencies(source, row).items():
        owner = rows[dep]
        release = next((item for item in remote if item["tag_name"] == owner["key"] + "/v" + version and not item["draft"]), None)
        r.require(release is not None, f"{subject} requires the published {dep}@{version}")
        dependency = entry(owner, version, release)
        observed = registry_version(registry, dependency)
        r.require(observed and observed.get("isYanked") is False and
                  observed["canonicalArtifact"]["sha256"] == dependency["retainedArchive"]["sha256"],
                  "Locked dependency is not Listed with the exact GitHub archive bytes")
        result.append(dependency)
    value = dict(schemaVersion=3, repository=REPOSITORY, artifactSourceCommit=source_sha, lockSetSha256=r.locks(source),
                 registryOrigin=registry, releasePackage=subject, packages=sorted(result, key=lambda item: item["packageId"]))
    return validate(value, source, source_sha), False


def plan(source, source_sha, registry, published=None):
    r.digest(source_sha, 40)
    # Selection is deliberately toolchain-free. Evaluate only selected projects
    # later, in validation, before trusting their build output.
    rows = r.inventory(source)["packages"]
    for row in rows:
        r.source_file(source, row["projectPath"])
    published = releases() if published is None else published
    # A draft, or a partially announced batch, keeps its original selection and
    # immutable inputs across workflow reruns. Never turn it into a fresh build.
    retained, pending_drafts = [], []
    for row in rows:
        tag = row["key"] + "/v" + row["version"]
        for release in published:
            if release["tag_name"] != tag:
                continue
            if release["draft"]:
                r.require(release["target_commitish"] == source_sha, "Pending draft belongs to another source; resume that release first")
                pending_drafts.append(release)
            if release["target_commitish"] == source_sha:
                assets = [asset for asset in release["assets"] if asset["name"] == PLAN]
                r.require(len(assets) <= 1, "Ambiguous retained release plan")
                if assets:
                    asset = assets[0]
                    locator = inputs.locator(dict(repository=REPOSITORY, releaseId=release["id"], assetId=asset["id"],
                        name=PLAN, size=asset["size"], sha256=(asset.get("digest") or "")[7:]))
                    with tempfile.TemporaryDirectory() as temporary:
                        path = Path(temporary) / PLAN
                        inputs.download(locator, path)
                        retained.append(load(path, source, source_sha))
    r.require(retained or not pending_drafts,
              "Interrupted staging has no retained plan; rerun the original failed job with its tested artifact, never rebuild it")
    if retained:
        r.require(all(value == retained[0] for value in retained), "Pending package releases disagree on their batch selection")
        value = retained[0]
        r.require(value["registryOrigin"] == r.origin(registry), "Retained release destination changed")
        by_tag = {release["tag_name"]: release for release in published}
        pending = any(row["tag"] not in by_tag or by_tag[row["tag"]]["draft"] for row in selected(value))
        if not pending:
            for row in selected(value):
                current = registry_version(registry, row)
                if current is None or current.get("isYanked") is not False:
                    pending = True
        if pending:
            return value
    result = []
    for row in rows:
        matches = []
        prefix = row["key"] + "/v"
        for release in published:
            if not release["tag_name"].startswith(prefix):
                continue
            text = release["tag_name"][len(prefix):]
            r.version(text)  # malformed matching tags are errors, not silently skipped
            r.require(release.get("prerelease") is (not r.version(text)[1]), "GitHub prerelease flag differs from SemVer")
            if not release["draft"]:
                matches.append((r.version(text), text, release))
        # A maintained major can advance while a newer major coexists.
        major = r.version(row["version"])[0][0]
        matches = [item for item in matches if item[0][0][0] == major]
        latest = max(matches, default=None, key=lambda item: item[0])
        is_new = latest is None or r.version(row["version"]) > latest[0]
        exact = [release for _, text, release in matches if text == row["version"]]
        retained_row = row
        retained_release = exact[0] if exact else latest[2] if latest else None
        if not is_new and not exact:
            # Lower authored versions never become releases. Use published bytes
            # for the unchanged member of the integration-test family instead.
            retained_row = dict(row, version=latest[1])
        current = registry_version(registry, retained_row)
        if is_new:
            r.require(current is None or current.get("isYanked") is True,
                      "Registry version is already Listed without retained release evidence; reconcile before releasing")
        else:
            r.require(current is not None and current.get("isYanked") is False, "Published GitHub version is not Listed in Registry; reconcile before releasing")
            locator = archive_locator(retained_release, retained_row)
            r.require(current.get("canonicalArtifact", {}).get("sha256") == locator["sha256"], "GitHub and Registry archive bytes differ")
        result.append({key: retained_row[key] for key in ("key", "packageId", "projectPath", "version")} | dict(
            tag=prefix + retained_row["version"], selected=is_new, retainedArchive=None if is_new else locator,
            retainedEvidence=None if is_new else asset_locator(retained_release, "native-test-evidence.json")))
    return validate(dict(schemaVersion=2, repository=REPOSITORY, artifactSourceCommit=source_sha,
        lockSetSha256=r.locks(source), registryOrigin=r.origin(registry),
        packages=sorted(result, key=lambda row: row["packageId"])), source, source_sha)


def retain(plan, directory, *, archives=True):
    directory = Path(directory)
    directory.mkdir(parents=True, exist_ok=True)
    for row in plan["packages"]:
        locator = row["retainedArchive"]
        if locator is None:
            continue
        if archives:
            path = directory / locator["name"]
            if not path.exists():
                inputs.download(locator, path)
            r.require(r.file_sha(path) == locator["sha256"] and path.stat().st_size == locator["size"], "Retained archive changed")
            manifest, _, _ = r.archive_metadata(path)
            r.require((manifest["id"], manifest["version"]) == (row["packageId"], row["version"]), "Retained archive identity differs")
        evidence = row["retainedEvidence"]
        path = directory / evidence_name(evidence)
        if not path.exists():
            inputs.download(evidence, path)
    retained_role_uses(plan, directory)


def evidence_name(locator):
    return f"native-evidence-{locator['sha256']}.json"


def load_retained_evidence(locator, directory):
    from native_release_inputs import parse, read_bytes
    path = r.regular(Path(directory) / evidence_name(locator))
    size = locator["size"]
    r.require(path.stat().st_size == size and size <= 256 * 1024 * 1024, "Retained native evidence changed")
    data = read_bytes(path.resolve(), size)
    r.require(len(data) == size and r.sha(data) == locator["sha256"], "Retained native evidence changed")
    return parse(data, size, 24 * 1024 * 1024)


def retained_role_uses(plan, directory):
    """Carry prior source-backed consumer evidence, never infer grants from output."""
    from native_release_inputs import RIDS
    result, documents = {}, {}
    for row in plan["packages"]:
        if row["selected"]:
            continue
        locator = row["retainedEvidence"]
        if locator["sha256"] not in documents:
            documents[locator["sha256"]] = load_retained_evidence(locator, directory)
        evidence = documents[locator["sha256"]]
        archive = row["retainedArchive"]
        r.require(dict(path=archive["name"], size=archive["size"], sha256=archive["sha256"]) in evidence["finalArtifacts"],
                  "Retained native evidence belongs to other archive bytes")
        runs = evidence["nativeRuns"]
        r.require(len(runs) == len(RIDS) and {run["rid"] for run in runs} == set(RIDS), "Retained archive lacks six-RID evidence")
        values = []
        for run in runs:
            packages = [package for package in run["packages"] if package["packageId"] == row["packageId"]]
            if packages:
                r.require(len(packages) == 1, "Duplicate retained source-use package")
                values.append(packages[0]["sourceRoleUses"])
            else:
                values.append(evidence["retainedSourceRoleUses"][row["packageId"]])
        r.require(all(value == values[0] for value in values), "Retained source uses differ across native RIDs")
        result[row["packageId"]] = values[0]
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("action", choices=("dispatch", "package", "plan", "retain", "rows"))
    parser.add_argument("--package")
    parser.add_argument("--source", type=Path, default=Path(__file__).resolve().parents[2])
    parser.add_argument("--plan", type=Path)
    parser.add_argument("--directory", type=Path)
    parser.add_argument("--evidence-only", action="store_true", help="Archives already travel in the inspected family")
    args = parser.parse_args()
    if args.action != "dispatch" and args.plan is None:
        parser.error("--plan is required for " + args.action)
    source = args.source.resolve()
    if args.action == "dispatch":
        rows = r.inventory(source)["packages"]
        if os.environ.get("GITHUB_EVENT_NAME") == "push":
            rows = increased_versions(source, rows, r.load(Path(os.environ["GITHUB_EVENT_PATH"]))["before"])
        scope = release_scope(rows, releases() if rows else [])
        work = scope["packages"]
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write(f"owner={str(OWNER in work).lower()}\n")
            output.write("plan=" + r.canonical(scope).decode() + "\n")
            output.write("plan_sha=" + r.sha(r.canonical(scope)) + "\n")
            output.write("extensions=" + r.canonical(sorted(set(work) - {OWNER})).decode() + "\n")
        with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as summary:
            summary.write(f"## Release plan\n\nCommit `{scope['source']}` → `{scope['registryOrigin']}`\n\n")
            for package, entry in sorted(work.items()):
                summary.write(f"- `{package}@{entry['version']}`")
                if entry["source"] != scope["source"]:
                    summary.write(f" — draft source `{entry['source'] or 'unresolved; cannot publish'}`")
                summary.write("\n")
            if not work:
                summary.write("No new versions or pending drafts. No approval or publication needed.\n")
    elif args.action == "package":
        remote = releases()
        value, resume = package_plan(source, os.environ["GITHUB_SHA"], os.environ["REGISTRY_API_URL"], args.package, remote,
                                     context=args.plan.parent)
        if value is None:
            r.require(int(os.environ.get("GITHUB_RUN_ATTEMPT", "1")) > 1
                      and announced_package(source, args.package, approved_scope(source), remote),
                      "Package is already published; do not stage another release")
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                output.write("resume=complete\n")
            return
        producer = value["artifactSourceCommit"]
        authorize_package(source, value)
        args.plan.parent.mkdir(parents=True, exist_ok=True)
        with args.plan.open("xb") as stream: stream.write(r.canonical(value) + b"\n")
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write(f"plan_sha256={r.file_sha(args.plan)}\nresume={str(resume).lower()}\n")
            output.write(f"producer={producer}\n")
    elif args.action == "plan":
        remote = releases()
        value = plan(source, os.environ["GITHUB_SHA"], os.environ["REGISTRY_API_URL"], remote)
        r.require(not args.plan.exists(), "Release plan destination already exists")
        args.plan.parent.mkdir(parents=True, exist_ok=True)
        args.plan.write_bytes(r.canonical(value) + b"\n")
        count = len(selected(value))
        resume = any(release["tag_name"] in {row["tag"] for row in selected(value)}
            and release["target_commitish"] == value["artifactSourceCommit"]
            and any(asset["name"] == PLAN for asset in release["assets"]) for release in remote)
        if os.environ.get("GITHUB_OUTPUT"):
            plan_sha = r.file_sha(args.plan)
            with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
                package_ids = [row["packageId"] for row in selected(value)]
                output.write(f"selected_count={count}\nplan_sha256={plan_sha}\nresume={str(resume).lower()}\n"
                             + "packages=" + r.canonical(package_ids).decode() + "\n")
        print(f"Selected {count} version-bumped packages." if count else "No package version is newer; nothing to release.")
    else:
        value = load(args.plan, source)
        if args.action == "retain":
            r.require(args.directory is not None, "Retained archive directory required")
            retain(value, args.directory, archives=not args.evidence_only)
        else:
            print(r.encoded(selected(value)).decode())


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        raise SystemExit("Release selection rejected: " + str(error))
