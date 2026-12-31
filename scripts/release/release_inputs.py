#!/usr/bin/env python3
"""Authored dependencies -> exact cold Core restore -> network-denied acceptance.

This is release orchestration, not another Core cache/qualification writer. Only
RestoreSunderContracts creates cache evidence. No selection or baseline command is
used, and every command is fenced by the original source-input byte inventory.
"""

import atexit
import os
from pathlib import Path, PurePosixPath
import re
import shutil
import socket
import subprocess
import sys
import tempfile

from agent_release import (BUILD_SDK, BUILD_SDK_LOCK, Invalid, archive_metadata, authoring_origin, canonical, closed,
                           decode, digest, file_sha, inventory, load, locks, positive,
                           locked_build_sdk, package_imports, project_sdk, regular, require, safe_relative, sha, source_file, version)

from ci_platforms import RIDS
import read_retry
MANIFEST = "cold-inputs.json"
MAX_MANIFEST = 262144
BROWSER_PROJECT = "eng/ci/browser/Presentation.csproj"
BROWSER_LOCK = "eng/ci/browser/packages.release.lock.json"


def python_version():
    require(sys.version_info >= (3, 9), "Agent release automation requires Python 3.9 or newer")


def directory(path):
    path = Path(path).absolute()
    require(not path.is_symlink(), "Release input directory cannot be a link")
    # Resolve trusted OS aliases such as macOS /var before checking owned descendants.
    path = path.parent.resolve() / path.name
    require(path.is_dir(), "Release input directory is missing")
    return path


def locator(value, maximum=268435456):
    closed(value, "repository releaseId assetId name size sha256")
    require(value["repository"] in ("Younics/sunder-core", "Younics/sunder-agent-package"), "Unreviewed input repository")
    positive(value["releaseId"])
    positive(value["assetId"])
    require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,159}", value["name"]), "Unsafe durable asset name")
    require(positive(value["size"]) <= maximum, "Durable input exceeds its byte bound")
    digest(value["sha256"])
    return value


def gh_json(route):
    data = read_retry.command(["gh", "api", "-H", "Accept: application/vnd.github+json", route], "GitHub input metadata")
    return decode(data)


def download(selected, output, maximum=268435456):
    selected = locator(selected, maximum)
    repository = selected["repository"]
    release = gh_json(f"repos/{repository}/releases/{selected['releaseId']}")
    require(release["id"] == selected["releaseId"], "Durable input release was replaced")
    matches = [a for a in release["assets"] if a["id"] == selected["assetId"] or a["name"] == selected["name"]]
    require(len(matches) == 1, "Durable input asset is missing, renamed, or ambiguous")
    asset = matches[0]
    route = f"repos/{repository}/releases/assets/{selected['assetId']}"
    require(asset["id"] == selected["assetId"] and asset["name"] == selected["name"]
            and asset["size"] == selected["size"] and asset["digest"] == "sha256:" + selected["sha256"]
            and asset["state"] == "uploaded" and asset["url"] == "https://api.github.com/" + route,
            "Durable input metadata differs from the reviewed locator")
    require(not output.exists() and not output.is_symlink(), "Input destination already exists")
    try:
        read_retry.verified_download(lambda: [
            "gh", "api", "--allow-escape-sequences", "-H", "Accept: application/octet-stream", route,
        ], output, selected["size"], selected["sha256"], "Pinned release input")
    except ValueError as error:
        raise Invalid(str(error)) from error


def package_scope(source, packages=None):
    known = {row["packageId"] for row in inventory(source)["packages"]}
    if packages is None:
        return sorted(known)
    require(type(packages) is list and packages and all(type(item) is str for item in packages)
            and len(packages) == len(set(packages)) and set(packages) <= known, "Invalid dependency package scope")
    return sorted(packages)


def lock_documents(source, packages=None):
    selected = set(package_scope(source, packages))
    documents = [(p, load(source_file(source, str(PurePosixPath(p["projectPath"]).parent / "sunder-contracts.lock.json"))))
                 for p in inventory(source)["packages"] if p["packageId"] in selected]
    for _, lock in documents:
        package_imports(lock)
    return documents


def catalog_requirements(lock):
    values = list(lock["platformImports"].values())
    for selected in lock["packageArtifacts"].values():
        values += [dict(record, contractId=key) for key, record in selected["contracts"].items() if record["authorityKind"] == "platform"]
    return values


def candidate_entries(documents):
    entries = {}
    for _, lock in documents:
        for package_id, artifact in lock["packageArtifacts"].items():
            key = (package_id, artifact["selectedPackageVersion"])
            entries.setdefault(key, []).append(artifact)
    for key, artifacts in entries.items():
        require(len({(item["selectedPackageContentIdentity"], item["publicInventorySha256"]) for item in artifacts}) == 1,
                "Conflicting exact dependency selections for " + "@".join(key))
    return entries


def lock_candidate_paths(lock, candidates):
    return [str(candidates[package_id, artifact["selectedPackageVersion"]])
            for package_id, artifact in sorted(lock["packageArtifacts"].items())]


def validate_manifest(source, value, source_sha, core_sha=None, packages=None):
    schema = value.get("schemaVersion")
    require(type(schema) is int and schema in (1, 2, 3, 4), "Unknown cold-input manifest schema")
    closed(value, "schemaVersion artifactSourceCommit lockSetSha256 candidates platformCatalog"
           + (" core" if schema < 4 else "") + (" packageIds" if schema >= 3 else ""))
    declared = package_scope(source, value.get("packageIds"))
    require(value.get("packageIds", declared) == declared and set(package_scope(source, packages)) <= set(declared),
            "Dependency manifest does not cover the requested package scope")
    require(value["artifactSourceCommit"] == digest(source_sha, 40)
            and value["lockSetSha256"] == locks(source), "Cold inputs do not bind the exact source/production locks")
    if schema < 4:
        version_field = "sdkVersion" if schema == 1 else "buildToolVersion"
        closed(value["core"], "artifactSourceCommit " + version_field)
        require(value["core"]["artifactSourceCommit"] == digest(core_sha, 40), "Historical Core source differs")
        version(value["core"][version_field])
    else:
        require(core_sha is None, "Public-feed inputs do not select a Core checkout")
    require(type(value["candidates"]) is list and len(value["candidates"]) <= 128, "Invalid candidate inventory")
    documents = lock_documents(source, declared)
    entries = candidate_entries(documents)
    selected = {(package_id, version, items[0]["selectedPackageContentIdentity"], items[0]["publicInventorySha256"])
                for (package_id, version), items in entries.items()}
    platforms = set()
    for _, lock in documents:
        for item in lock["packageArtifacts"].values():
            if "registryOrigin" in item:
                authoring_origin(item["registryOrigin"])
        for item in catalog_requirements(lock):
            if "registryOrigin" in item:
                authoring_origin(item["registryOrigin"])
            platforms.add((item["authorityId"], item["selectedAuthorityRelease"], item["selectedAuthorityContentIdentity"]))
    actual = []
    for item in value["candidates"]:
        closed(item, "packageId version packageContentIdentity publicInventorySha256 asset")
        require(re.fullmatch(r"[a-z0-9]+(?:[.-][a-z0-9]+)*", item["packageId"]), "Invalid candidate package ID")
        version(item["version"])
        digest(item["packageContentIdentity"])
        digest(item["publicInventorySha256"])
        input_asset(item["asset"], value["schemaVersion"])
        require((value["schemaVersion"] != 1 or item["asset"]["repository"] == "Younics/sunder-agent-package")
                and item["asset"]["name"].endswith(".sunderpkg"), "Candidate must be an Agent archive")
        actual.append(tuple(item[k] for k in ("packageId", "version", "packageContentIdentity", "publicInventorySha256")))
    require(actual == sorted(selected), "Missing/extra/duplicate or differently selected cold candidates")
    if schema < 4:
        require(len({key[0] for key in actual}) == len(actual), "Historical family profile requires one exact candidate per package ID")
    catalog = value["platformCatalog"]
    closed(catalog, "authorityId releaseVersion catalogSha256 asset")
    require(catalog["authorityId"] == "sunder.core" and platforms == {(catalog["authorityId"], catalog["releaseVersion"], catalog["catalogSha256"])},
            "Cold catalog must cover every direct and inventory-only platform constraint")
    digest(catalog["catalogSha256"])
    version(catalog["releaseVersion"])
    input_asset(catalog["asset"], value["schemaVersion"], 67108864)
    require((value["schemaVersion"] != 1 or catalog["asset"]["repository"] == "Younics/sunder-core") and catalog["asset"]["sha256"] == catalog["catalogSha256"],
            "Core catalog asset/content identity differs")
    names = [i["asset"]["name"] for i in [*value["candidates"], catalog]]
    require(len(names) == len({n.casefold() for n in names}) and MANIFEST not in names, "Cold input filename collision")
    return value


def input_asset(value, schema, maximum=268435456):
    if schema == 1:
        return locator(value, maximum)
    closed(value, "name size sha256")
    require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9._+-]{0,159}", value["name"]), "Unsafe dependency filename")
    require(positive(value["size"]) <= maximum, "Dependency exceeds its byte bound")
    digest(value["sha256"])
    return value


def verify_asset_bytes(directory, asset, label):
    # Names and bounds have already been checked by input_asset. Reject a wrong
    # length without hashing a potentially oversized download.
    path = regular(directory / asset["name"])
    size = path.stat().st_size
    message = f"{label} bytes changed for {path.name}: "
    require(size == asset["size"], message + f"expected {asset['size']} bytes, got {size}")
    actual = file_sha(path)
    require(actual == asset["sha256"], message + f"expected SHA-256 {asset['sha256']}, got {actual} ({size} bytes)")


def verify(source, bundle, approved_sha, source_sha, core_sha=None, packages=None):
    bundle = directory(bundle)
    document = load(bundle / MANIFEST, expected_sha256=digest(approved_sha))
    value = validate_manifest(source, document, source_sha, core_sha, packages)
    expected = {MANIFEST, *[i["asset"]["name"] for i in [*value["candidates"], value["platformCatalog"]]]}
    require({p.name for p in bundle.iterdir()} == expected, "Cold bundle has missing/extra members")
    for item in [*value["candidates"], value["platformCatalog"]]:
        verify_asset_bytes(bundle, item["asset"], "Cold input")
    verify_selected_files(source, [bundle / item["asset"]["name"] for item in value["candidates"]],
                          bundle / value["platformCatalog"]["asset"]["name"], value.get("packageIds"))
    return value


def verify_candidate_file(source, path, packages=None):
    """Admit one exact dependency before any downstream build may consume it."""
    path = regular(path).resolve()
    require(path.stat().st_size <= 268435456, "Candidate exceeds the archive bound")
    manifest, public, public_sha = archive_metadata(path)
    key = (manifest["id"], manifest["version"], public["packageContentIdentity"], public_sha)
    selections = candidate_entries(lock_documents(source, packages))
    entries = selections.get(key[:2], [])
    require(entries and all((item["selectedPackageContentIdentity"], item["publicInventorySha256"]) == key[2:] for item in entries),
             "Candidates do not match every exact committed package selection: " + manifest["id"]
             + "; expected (version, content identity, public inventory)=" + canonical(sorted(
                 (selection[1], item[0]["selectedPackageContentIdentity"], item[0]["publicInventorySha256"])
                 for selection, item in selections.items() if selection[0] == manifest["id"])).decode()
             + "; actual=" + canonical(key[1:]).decode())
    expected = {c["contractId"]: {
        **{k: c[k] for k in ("artifactSource", "authorityKind", "authorityId", "selectedAuthorityRelease", "selectedAuthorityContentIdentity")},
        "resolvedContractVersion": c["contractVersion"], "descriptorBytes": c["descriptorBytes"],
        "descriptorSha256": c["descriptorSha256"], "abiSha256": c["abiSha256"], "etag": '"' + c["descriptorSha256"] + '"'
    } for c in public["contracts"]}
    require(len(expected) == public["publicContractCount"] and all(item["publicContractCount"] == len(expected)
            and canonical(item["contracts"]) == canonical(expected) for item in entries), "Candidate does not reproduce the complete committed lock entry")
    return key, path


def verify_selected_files(source, candidates, catalog_path, packages=None):
    """Shared local/CI/release admission against complete committed lock selections.

    This validates bytes, not production approval. Release callers additionally
    bind their source, lock set and durable asset coordinates in validate_manifest.
    """
    documents = lock_documents(source, packages)
    expected = candidate_entries(documents)
    paths = {}
    for path in candidates:
        key, path = verify_candidate_file(source, path, packages)
        require(key[:2] not in paths, "Duplicate selected candidate")
        paths[key[:2]] = path
    require(paths.keys() == expected.keys(), "Candidates do not match every exact committed package selection")
    catalog_path = regular(catalog_path).resolve()
    catalog = load(catalog_path)
    require(catalog["schemaVersion"] == 1 and catalog["authorityKind"] == "platform" and catalog["authorityId"] == "sunder.core"
            and catalog["contractCount"] == len(catalog["contracts"]), "Catalog release/inventory differs")
    expected_catalogs = {(item["authorityId"], item["selectedAuthorityRelease"], item["selectedAuthorityContentIdentity"])
                         for _, lock in documents for item in catalog_requirements(lock)}
    require(expected_catalogs == {(catalog["authorityId"], catalog["releaseVersion"], file_sha(catalog_path))},
            "Catalog bytes do not match all committed platform selections")
    catalog_records = {c["contractId"]: c for c in catalog["contracts"]}
    require(len(catalog_records) == len(catalog["contracts"]), "Duplicate catalog contract")
    for _, lock in documents:
        for item in catalog_requirements(lock):
            contract = catalog_records[item["contractId"]]
            require(all(contract[k] == item[k] for k in ("descriptorBytes", "descriptorSha256", "abiSha256"))
                    and contract["contractVersion"] == item["resolvedContractVersion"]
                    and sha(contract["canonicalDescriptor"].encode()) == item["descriptorSha256"], "Catalog does not reproduce the exact locked RPC tuple")
    return paths


def read_prepared(source, destination, packages=None):
    value = load(destination / "ci-inputs.json")
    closed(value, "schemaVersion sourceCommit lockSetSha256 packageIds candidates platformCatalog")
    scope = package_scope(source, value["packageIds"])
    require(value["schemaVersion"] == 4 and value["sourceCommit"] == subprocess.check_output(
        ["git", "-C", str(source), "rev-parse", "HEAD"], text=True).strip() and value["lockSetSha256"] == locks(source)
        and value["packageIds"] == scope and set(package_scope(source, packages)) <= set(scope),
        "Prepared dependency scope/source differs")
    for asset in [*value["candidates"], value["platformCatalog"]]:
        input_asset(asset, value["schemaVersion"])
        verify_asset_bytes(destination, asset, "Prepared dependency")
    verify_selected_files(source, [destination / row["name"] for row in value["candidates"]],
                          destination / value["platformCatalog"]["name"], scope)
    return value


def fetch(source, destination, source_sha, core_sha=None, selected=None, *, packages=None, prepared=False):
    if selected is None:
        # Dependencies and hashes are discovered/generated, not operator approvals.
        import dependency_inputs
        source, destination = Path(source).resolve(), Path(destination).resolve()
        require(core_sha is None, "Use the declared public dependencies, not a Core checkout")
        if not prepared:
            dependency_inputs.resolve(source, destination, packages=packages)
        resolved = read_prepared(source, destination, packages)
        require(resolved["packageIds"] == package_scope(source, packages) and resolved["sourceCommit"] == source_sha,
                "Prepared dependency scope or source differs")
        candidates = []
        for asset in resolved["candidates"]:
            manifest, public, public_sha = archive_metadata(destination / asset["name"])
            candidates.append(dict(packageId=manifest["id"], version=manifest["version"], packageContentIdentity=public["packageContentIdentity"],
                publicInventorySha256=public_sha, asset=asset))
        catalog = load(destination / resolved["platformCatalog"]["name"])
        value = dict(schemaVersion=4, artifactSourceCommit=source_sha, lockSetSha256=locks(source),
            packageIds=resolved["packageIds"], candidates=sorted(candidates, key=lambda item: (item["packageId"], item["version"])),
            platformCatalog=dict(authorityId=catalog["authorityId"], releaseVersion=catalog["releaseVersion"],
                catalogSha256=resolved["platformCatalog"]["sha256"], asset=resolved["platformCatalog"]))
        (destination / "ci-inputs.json").unlink()  # Replace our transient CI index, not a source file.
        (destination / MANIFEST).write_bytes(canonical(value) + b"\n")
        verify(source, destination, file_sha(destination / MANIFEST), source_sha, core_sha, packages)
        print("Resolved authored dependencies and generated the input inventory automatically.")
        return value
    selected = locator(selected, MAX_MANIFEST)
    destination = Path(destination).absolute()
    require(not destination.exists() and not destination.is_symlink(), "Cold input destination must be new")
    destination.mkdir()
    download(selected, destination / MANIFEST, MAX_MANIFEST)
    value = validate_manifest(source, load(destination / MANIFEST, expected_sha256=selected["sha256"]), source_sha, core_sha, packages)
    for item in [*value["candidates"], value["platformCatalog"]]:
        download(item["asset"], destination / item["asset"]["name"], 67108864 if item is value["platformCatalog"] else 268435456)
    verify(source, destination, selected["sha256"], source_sha, core_sha, packages)
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            stream.write("locator=" + canonical(selected).decode() + "\n")
    print("Verified reviewed numeric assets, selected candidates/catalog, source and exact locks.")


def source_snapshot(source):
    names = {"packages.json"}
    names.update(name for name in ("Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
                                  "NuGet.Config", "global.json", BUILD_SDK_LOCK, BROWSER_PROJECT, BROWSER_LOCK)
                 if (Path(source) / name).exists())
    for package in inventory(source)["packages"]:
        names.add(package["projectPath"])
        parent = PurePosixPath(package["projectPath"]).parent
        names.update(str(parent / name) for name in ("sunder-contracts.lock.json", "sunder-contracts.owned.json", "packages.release.lock.json"))
    result = {}
    for name in sorted(names):
        path = source_file(source, name, optional=name.endswith("/sunder-contracts.owned.json"))
        # Missing private-only baselines are inputs too: adding one must trip the
        # same cold-source fence as editing/removing a retained public baseline.
        result[name if path else "baseline-absent:" + name] = file_sha(path) if path else sha(b"")
    return result


def clean_source(source, source_sha):
    require(subprocess.check_output(["git", "-C", str(source), "rev-parse", "HEAD"], text=True).strip() == source_sha,
            "Cold source checkout is not the approved artifact source")
    require(subprocess.run(["git", "-C", str(source), "diff", "--quiet", "HEAD", "--", "packages.json", "src",
                            "Directory.Build.props", "Directory.Build.targets", "Directory.Packages.props",
                            "NuGet.Config", "global.json", BUILD_SDK_LOCK, BROWSER_PROJECT, BROWSER_LOCK], check=False).returncode == 0,
            "Cold source/lock/baseline checkout has local changes")


def properties():
    return ["-p:Configuration=Release", "-p:ContinuousIntegrationBuild=true",
            "-p:UseSharedCompilation=false", "-p:NuGetAudit=false", "-p:RestoreLockedMode=true"]


def run(command, env, cwd, capture=False):
    return subprocess.run(command, cwd=cwd, env=env, stdout=subprocess.PIPE if capture else None,
                          stderr=subprocess.STDOUT if capture else None, text=True, check=False)


def offline_prefix():
    # An externally installed adapter is required where the OS launcher cannot
    # deny the complete process tree. It is reviewed independently of asset data.
    if os.environ.get("SUNDER_AGENT_OFFLINE_RUNNER"):
        require(Path(os.environ["SUNDER_AGENT_OFFLINE_RUNNER"]).is_absolute(), "Offline runner path must be absolute")
        path = regular(os.environ["SUNDER_AGENT_OFFLINE_RUNNER"]).resolve()
        require(file_sha(path) == digest(os.environ.get("SUNDER_AGENT_OFFLINE_RUNNER_SHA256", "")), "Offline runner digest differs")
        require(os.access(path, os.X_OK), "Offline runner is not executable")
        root = Path(tempfile.mkdtemp(prefix="sunder-offline-runner-")).resolve()
        snapshot = root / path.name
        shutil.copyfile(path, snapshot)
        require(file_sha(snapshot) == os.environ["SUNDER_AGENT_OFFLINE_RUNNER_SHA256"], "Offline runner changed during snapshot")
        snapshot.chmod(0o555)
        root.chmod(0o555)
        def cleanup():
            root.chmod(0o755)
            snapshot.chmod(0o755)
            shutil.rmtree(root)
        atexit.register(cleanup)
        return [str(snapshot), "--"]
    if sys.platform == "darwin":
        require(Path("/usr/bin/sandbox-exec").is_file(), "macOS network-denial launcher is unavailable")
        return ["/usr/bin/sandbox-exec", "-p", "(version 1)(allow default)(deny network*)", "--"]
    if sys.platform == "linux":
        require(shutil.which("unshare"), "Linux network namespaces are unavailable; provision a reviewed offline runner")
        # Build locks use the OS account's home. Mapping a non-root runner
        # to uid 0 would point the SDK at an inaccessible root directory.
        return ["unshare", "--user", "--map-current-user", "--net", "--"]
    raise Invalid("Provision SUNDER_AGENT_OFFLINE_RUNNER and its reviewed SHA-256 for process-tree network denial on this OS")


def without_credentials():
    return {k: v for k, v in os.environ.items() if k not in ("GH_TOKEN", "GITHUB_TOKEN", "SUNDER_REGISTRY_CLI_TOKEN",
        "SUNDER_REGISTRY_API_KEY", "SUNDER_REGISTRY_PUBLISH_TOKEN", "SUNDER_REGISTRY_NATIVE_READ_TOKEN", "SUNDER_AGENT_NATIVE_REGISTRY_TOKEN")}


def isolated_env(home, cache):
    env = without_credentials()
    # CI chooses dependencies through NuGet.Config and the committed graph.
    excluded = {"inputs_sha", "inputs_sha256", "restoresources", "restoreadditionalprojectsources", "restorefallbackfolders",
                "restoreadditionalprojectfallbackfolders", "restoreconfigfile"}
    env = {key: value for key, value in env.items() if key.lower() not in excluded
           and not key.lower().startswith(("sunderpackagebuildtask", "sunder_native_task_"))}
    env.update(SUNDER_HOME=str(home), SUNDER_CONTRACT_CACHE=str(cache), SunderContractCacheRoot=str(cache),
               MSBUILDDISABLENODEREUSE="1", DOTNET_CLI_USE_MSBUILD_SERVER="0", DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true",
               DOTNET_SKIP_FIRST_TIME_EXPERIENCE="1", DOTNET_CLI_TELEMETRY_OPTOUT="1", PYTHONDONTWRITEBYTECODE="1")
    return env


def build_sdk_files(package):
    """Keep the entire installed tool surface, including file membership, immutable."""
    package = directory(package)
    result = {}
    for name in ("Sdk", "buildTransitive", "tasks", "analyzers"):
        for path in directory(package / name).rglob("*"):
            require(not path.is_symlink(), "Linked Build SDK input")
            if not path.is_dir():
                result[path.relative_to(package).as_posix()] = file_sha(path)
    require({"Sdk/Sdk.props", "Sdk/Sdk.targets", "buildTransitive/Sunder.Package.Build.targets",
             "tasks/net11.0/Sunder.Package.Build.dll"} <= result.keys(), "Incomplete Build SDK")
    return result


def sdk_project(source, package_ids):
    return next((row["projectPath"] for row in inventory(source)["packages"]
                 if (package_ids is None or row["packageId"] in package_ids) and project_sdk(source, row["projectPath"])), None)


def qualify_build_sdk(source, package_ids, work, env, common):
    project = sdk_project(source, package_ids)
    if project is None:
        return None  # Historical PackageReference builds and dependency-free test roots.
    pin, content = locked_build_sdk(source)
    version(pin)
    query = "-getProperty:NuGetPackageRoot,_SunderPackageBuildSdkDirectory,_SunderPackageBuildSdkTargetsDirectory,SunderPackageBuildTaskAssembly"
    probe = run(["dotnet", "msbuild", project, "-nologo", query, *common], env, source, True)
    require(probe.returncode == 0, "Could not locate the resolved Build SDK")
    props = decode(probe.stdout.encode())["Properties"]
    require(Path(props["NuGetPackageRoot"]).is_absolute(), "Missing restored NuGet package root for Build SDK")
    packages = directory(props["NuGetPackageRoot"])
    relative = Path(BUILD_SDK.lower()) / pin.lower()
    package = directory(packages / relative)
    require(package == packages / relative and
            all(Path(props[key]).resolve(strict=True) == package / path for key, path in (
                ("_SunderPackageBuildSdkDirectory", "Sdk"),
                ("_SunderPackageBuildSdkTargetsDirectory", "buildTransitive"),
                ("SunderPackageBuildTaskAssembly", "tasks/net11.0/Sunder.Package.Build.dll"))),
            "Resolved SDK imports/tasks differ from the locked Build SDK")
    # Have NuGet authenticate the cached nupkg in an empty cache. Repository
    # signing can change the raw package digest. Never trust installed metadata
    # alone, or restore a native project/leaf during composition.
    with tempfile.TemporaryDirectory(dir=work) as scratch:
        root = Path(scratch)
        verify = root / "Verify.csproj"
        verify.write_text('<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net11.0</TargetFramework>'
                          f'</PropertyGroup><ItemGroup><PackageReference Include="{BUILD_SDK}" Version="[{pin}]" '
                          'ExcludeAssets="all" /></ItemGroup></Project>', encoding="utf-8")
        entry = dict(type="Direct", requested=f"[{pin}, {pin}]", resolved=pin, contentHash=content)
        (root / "packages.lock.json").write_bytes(canonical(dict(version=1, dependencies={"net11.0": {BUILD_SDK: entry}})))
        clean = {key: value for key, value in env.items() if not key.lower().startswith(("restore", "nuget_"))}
        command = ["dotnet", "restore", str(verify), "--locked-mode", "--source", str(package),
                   "--packages", str(root / "packages"), "-p:NuGetAudit=false", "-p:ImportDirectoryBuildProps=false",
                   "-p:ImportDirectoryBuildTargets=false", "-p:ImportDirectoryPackagesProps=false"]
        require(run(command, clean, source).returncode == 0, "NuGet rejected the locked Build SDK")
        expected = build_sdk_files(root / "packages" / relative)
    record = dict(packages=str(packages), files=expected)
    bind_build_sdk(source, record, env, package_ids)
    return record


def bind_build_sdk(source, record, env, package_ids=None):
    if record is None:
        require(sdk_project(source, package_ids) is None, "Missing Build SDK qualification")
        return
    closed(record, "packages files")
    pin, _ = locked_build_sdk(source)
    packages = directory(record["packages"])
    package = packages / BUILD_SDK.lower() / pin.lower()
    require(directory(package) == package and build_sdk_files(package) == record["files"], "Build SDK files changed")
    env["NUGET_PACKAGES"] = str(packages)


def verify_network_denial(prefix, env, source):
    # This uses only an in-process loopback listener, never a live remote service.
    with socket.socket() as listener:
        listener.bind(("127.0.0.1", 0))
        listener.listen(1)
        command = [*prefix, sys.executable, "-B", str(Path(__file__).resolve()), "probe-network", str(listener.getsockname()[1])]
        answer = run(command, env, source, capture=True)
        require(answer.returncode == 0 and answer.stdout.strip() == "sunder-network-denied-v1", "Offline launcher did not execute a network-denied child; no fallback is permitted")


def prepare(source, bundle, work, source_sha, approved_sha, solution=False):
    source, bundle = directory(source), directory(bundle)
    clean_source(source, source_sha)
    value = verify(source, bundle, approved_sha, source_sha)
    before = source_snapshot(source)
    work = Path(work).absolute()
    require(not work.exists() and not work.is_symlink() and source not in work.parents, "Cold work/home must be new and outside reviewed source")
    work.mkdir()
    home = work / "sunder-home"
    home.mkdir()
    cache = home / "contracts/v1/sha256"
    env = isolated_env(home, cache)
    common = properties()
    rows = inventory(source)["packages"]
    prefix = offline_prefix()
    verify_network_denial(prefix, env, source)
    try:
        # Never narrow Restore with -r: retain all six declared RID graphs.
        restore_projects = [source / "Sunder.AgentPackage.slnx"] if solution else [source / p["projectPath"] for p in rows]
        for project in restore_projects:
            args = ["dotnet", "restore", str(project), "--configfile", str(source / "NuGet.Config"),
                    "--locked-mode", "-p:SunderRestoreContracts=false", *common]
            require(run(args, env, source).returncode == 0, "Explicit dependency restore failed")
        sdk = qualify_build_sdk(source, None, work, env, common)
        if sdk is not None:
            # The generated presentation has its own WebAssembly restore graph.
            # Warm the qualified package root before denying network to the build.
            project = source_file(source, BROWSER_PROJECT)
            source_file(source, BROWSER_LOCK)
            require(run(["dotnet", "restore", str(project), "--configfile", str(source / "NuGet.Config"),
                         "--locked-mode", *common], env, source).returncode == 0, "Browser dependency restore failed")
        for package in rows:
            evaluated = run(["dotnet", "msbuild", str(source / package["projectPath"]), *common,
                             "-getProperty:Configuration,Version,ContinuousIntegrationBuild,RuntimeIdentifiers,SunderPackageRuntimeIdentifiers,ProjectAssetsFile"], env, source, True)
            require(evaluated.returncode == 0, "Could not verify restored project context")
            props = decode(evaluated.stdout.encode())["Properties"]
            require(props["Configuration"] == "Release" and props["Version"] == package["version"]
                    and props["ContinuousIntegrationBuild"].lower() == "true"
                    and set(props["RuntimeIdentifiers"].split(";")) == set(RIDS)
                    and (not props["SunderPackageRuntimeIdentifiers"] or set(props["SunderPackageRuntimeIdentifiers"].split(";")) == set(RIDS)),
                    "Restore context differs from producer's full declared RID graph")
            assets = load(props["ProjectAssetsFile"])
            require({key.rsplit("/", 1)[1] for key in assets["targets"] if "/" in key} == set(RIDS), "Restored assets omit/add a declared RID")
        common += ["-p:SunderContractCacheRoot=" + str(cache)]
        catalog_path = str(bundle / value["platformCatalog"]["asset"]["name"])
        candidates = {(i["packageId"], i["version"]): bundle / i["asset"]["name"] for i in value["candidates"]}
        documents = lock_documents(source)
        probe = next((p for p, lock in documents if lock["packageArtifacts"] and catalog_requirements(lock)), None)
        require(probe is not None, "Initial Agent release needs a package/catalog cold-cache probe")
        # Supplying only the catalog explicitly forces Core's offline branch. No
        # Registry-origin override or selection mutation is involved, even for pinned locks.
        cold = run([*prefix, "dotnet", "msbuild", str(source / probe["projectPath"]), "-t:RestoreSunderContracts", *common,
                    "-p:SunderPlatformCatalogPath=" + catalog_path], env, source, True)
        (work / "cold-missing.log").write_text(cold.stdout, encoding="utf-8")
        require(cold.returncode != 0 and "contract-cache.entry-missing" in cold.stdout and not cache.exists(),
                "Cold pre-hydration did not fail with Core's missing-cache diagnostic without publishing evidence")
        for package, lock in documents:
            args = [*prefix, "dotnet", "msbuild", str(source / package["projectPath"]), "-t:RestoreSunderContracts", *common]
            selected = lock_candidate_paths(lock, candidates)
            require(all(not any(c in path for c in "%;\r\n") for path in [catalog_path, *selected]), "Cold input path is ambiguous to MSBuild")
            if selected:
                args.append("-p:SunderPackageCandidatePath=" + "%3B".join(selected))
            if catalog_requirements(lock):
                args.append("-p:SunderPlatformCatalogPath=" + catalog_path)
            if selected or catalog_requirements(lock):
                require(run(args, env, source).returncode == 0, "Exact cold hydration failed; no online retry is permitted")
            require(source_snapshot(source) == before, "Hydration changed reviewed source/lock/baseline bytes")
        verify(source, bundle, approved_sha, source_sha)
        bind_build_sdk(source, sdk, env)
        state = {"schemaVersion": 3, "buildSdk": sdk, "source": str(source), "bundle": str(bundle), "manifestSha256": approved_sha,
                 "sourceSha": source_sha, "home": str(home), "cache": str(cache),
                 "properties": common, "sourceInputs": before}
        (work / "cold-state.json").write_bytes(canonical(state) + b"\n")
        print(str(work / "cold-state.json"))
    finally:
        require(source_snapshot(source) == before, "Release preparation changed reviewed source/lock/baseline bytes")
        clean_source(source, source_sha)


def execute(state_path, command):
    state = load(state_path)
    closed(state, "schemaVersion buildSdk source bundle manifestSha256 sourceSha home cache properties sourceInputs")
    require(state["schemaVersion"] == 3 and source_snapshot(state["source"]) == state["sourceInputs"], "Cold build source/locks changed")
    clean_source(state["source"], state["sourceSha"])
    verify(state["source"], state["bundle"], state["manifestSha256"], state["sourceSha"])
    require(Path(state["cache"]).is_dir(), "Cold hydration evidence is missing")
    env = isolated_env(state["home"], state["cache"])
    bind_build_sdk(state["source"], state["buildSdk"], env)
    # Fan-in invokes the frozen native helper, which launches its own MSBuild
    # processes. Supply the identical evaluated properties there as environment
    # properties too, rather than editing its qualified Pack implementation.
    for prop in state["properties"]:
        key, value = prop[3:].split("=", 1)
        env[key] = value
    prefix = offline_prefix()
    verify_network_denial(prefix, env, state["source"])
    if command[0] == "dotnet":
        require(command[1] in ("build", "msbuild", "test"), "Offline command is not an approved build/check operation")
        if command[1] in ("build", "test"):
            require("--no-restore" in command, "Offline build/test must use the explicitly restored dependency graph")
        command += state["properties"]
    try:
        # The SDK publishes generated Browser projects with their own restore.
        # NuGet may probe lower transitive versions before resolving the cached
        # graph. Keep those probes local even on a machine with no HTTP cache.
        with tempfile.TemporaryDirectory(dir=state["home"]) as empty:
            require(not any(c in empty for c in "%;\r\n"), "Ambiguous offline NuGet source path")
            env["RestoreSources"] = empty
            return run([*prefix, *command], env, state["source"]).returncode
    finally:
        bind_build_sdk(state["source"], state["buildSdk"], env)
        require(source_snapshot(state["source"]) == state["sourceInputs"], "Offline command changed reviewed lock/baseline bytes")
        verify(state["source"], state["bundle"], state["manifestSha256"], state["sourceSha"])
        clean_source(state["source"], state["sourceSha"])


def main():
    python_version()
    command, *args = sys.argv[1:]
    if command == "check-python":
        print("Python 3.9+ release prerequisite satisfied")
    elif command == "check-offline":
        verify_network_denial(offline_prefix(), isolated_env(args[0], str(Path(args[0]) / "contracts/v1/sha256")), Path.cwd())
        print("Network-denied child process verified")
    elif command == "fetch":
        packages = None
        prepared = "--prepared" in args
        if prepared: args.remove("--prepared")
        if "--packages" in args:
            index = args.index("--packages")
            packages = decode(args[index + 1].encode())
            del args[index:index + 2]
        fetch(*args, packages=packages, prepared=prepared)
    elif command == "verify":
        verify(*args)
    elif command == "prepare":
        solution = args[-1:] == ["--solution"]
        prepare(*(args[:-1] if solution else args), solution=solution)
    elif command == "exec":
        require(len(args) >= 3 and args[1] == "--", "Expected state -- command")
        sys.exit(execute(args[0], args[2:]))
    elif command == "probe-network":
        try:
            with socket.create_connection(("127.0.0.1", int(args[0])), timeout=2):
                raise Invalid("Network is available inside the offline child")
        except OSError:
            print("sunder-network-denied-v1")
    else:
        raise Invalid("Unknown cold release-input command")


if __name__ == "__main__":
    try:
        main()
    except (ValueError, KeyError, TypeError, OSError, subprocess.CalledProcessError) as error:
        sys.exit("Agent cold inputs rejected: " + str(error))
