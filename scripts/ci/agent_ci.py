#!/usr/bin/env python3
"""Prepare authored dependencies automatically, then run normal .NET commands."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import time

import bash_runtime

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release"))
import release_inputs as inputs

# PortableRuntimeIdentifierGraph.json from the SDK in global.json, with LF endings.
PORTABLE_GRAPH_SHA256 = "f1f24fb4ae26aad9feade296e48f40649fca2263c46cb40e0a7866d2f6be0f87"


def configure_console():
    # Redirected Windows streams otherwise use the ANSI code page, even when
    # the .NET child and retained logs are UTF-8.
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="backslashreplace")


def console_write(text, stream=None):
    stream = sys.stdout if stream is None else stream
    encoding = getattr(stream, "encoding", None)
    if encoding:
        text = text.encode(encoding, errors="backslashreplace").decode(encoding)
    stream.write(text)
    stream.flush()


def describe_error(error):
    return f"{type(error).__name__}: {error}" + "".join("\n" + note for note in getattr(error, "__notes__", []))


def note_error(error, message):
    # Retain CLI diagnostics on Python versions without BaseException.add_note.
    error.__notes__ = [*getattr(error, "__notes__", []), message]


def head(root):
    return subprocess.check_output(["git", "-C", str(root), "rev-parse", "HEAD"], text=True).strip()


def new_directory(path):
    path = Path(path).absolute()
    inputs.require(not path.exists() and not path.is_symlink(), "CI output must be a new directory")
    path.mkdir(parents=True)
    return path.resolve()


def resolve(source, output, packages=None, *, allow_missing=False):
    import dependency_inputs
    return dependency_inputs.resolve(source, output, packages=packages, allow_missing=allow_missing)


def matrices():
    import ci_platforms
    value = ci_platforms.matrices(json.loads(os.environ.get("RUNNER_VARIABLES", "{}")))
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            stream.writelines(f"{key}={json.dumps(item, separators=(',', ':'))}\n" for key, item in value.items())
    print(json.dumps(value))


def selected_files(args, source, packages=None):
    if args.inputs:
        root = inputs.directory(args.inputs)
        approved = os.environ.get("INPUTS_SHA256")
        if approved is not None or (root / inputs.MANIFEST).exists():
            if approved is None:  # Locally generated cold bundle.
                approved = inputs.file_sha(root / inputs.MANIFEST)
            value = inputs.verify(source, root, approved, head(source), packages=packages)
            assets = [item["asset"] for item in value["candidates"]]
            catalog = value["platformCatalog"]["asset"]
        else:
            value = inputs.read_prepared(source, root, packages)
            assets, catalog = value["candidates"], value["platformCatalog"]
        candidates = scoped_candidates(source, [root / item["name"] for item in assets], packages)
        catalog_path = root / catalog["name"]
        hashes = {item["name"]: item["sha256"] for item in [*assets, catalog]}
        return candidates, catalog_path, {str(path): hashes[path.name] for path in [*candidates, catalog_path]}
    inputs.require(args.catalog, "Supply exact --candidate and --catalog files, or --inputs")
    return [inputs.regular(path).resolve() for path in args.candidate or []], inputs.regular(args.catalog).resolve(), {}


def scoped_candidates(source, candidates, packages):
    required = inputs.candidate_entries(inputs.lock_documents(source, packages))
    result = []
    for path in candidates:
        manifest, *_ = inputs.archive_metadata(path)
        if (manifest["id"], manifest["version"]) in required:
            result.append(path)
    return result


def stage_browser_probe(state_path, rid, destination):
    """Pair the tested current-RID Browser archive with its reviewed Agent dependency."""
    import native_release_inputs as native
    from native_runtime_evidence import BROWSER, OWNER
    state, _ = context(state_path)
    source = Path(state["source"])
    inputs.require(state["selectedPackages"] == [BROWSER] and rid in native.RIDS,
                   "Browser panel qualification requires a single native Browser job")
    (row, lock), = inputs.lock_documents(source, [BROWSER])
    inputs.require(set(lock["packageArtifacts"]) == {OWNER}, "Expected one Browser owner dependency")
    version = lock["packageArtifacts"][OWNER]["selectedPackageVersion"]
    # A shared job input bundle may contain several different Agent versions.
    owner, = scoped_candidates(source, state["candidates"], [BROWSER])
    owner_name = f"{OWNER}.{version}.sunderpkg"
    owner_record = native.file_record(owner, owner_name)
    inputs.require(owner_record["sha256"] == state["inputHashes"][str(owner)], "Browser owner bytes changed")

    directory = source / "artifacts/source-components"
    browser = directory / f"{BROWSER}.{row['version']}.sunderpkg"
    record = native.file_record(browser)
    tested = dict(packageId=BROWSER, version=row["version"], runtimeIdentifier=rid, archive=record)
    inputs.require(native.json_file(directory / "source-artifact-evidence.json") ==
                   dict(schemaVersion=1, packageIds=[BROWSER], packages=[tested]),
                   "Browser probe must run the exact tested native archive")
    output = new_directory(destination)
    for path, expected in ((browser, record), (owner, owner_record)):
        staged = output / expected["path"]
        shutil.copyfile(path, staged)
        inputs.require(native.file_record(staged) == expected, "Native Browser probe input changed during staging")


def test_dependency_scope(source, selected, *, integration=False):
    import project_scope
    from family_policy import FAMILY_PACKAGE_IDS
    from version_selection import INTEGRATION_PROJECT
    source = Path(source).resolve(strict=True)
    # Test references can only add packages from this family. Each native job
    # still discovers and validates its tests against its own evaluated graph.
    if selected is None or len(selected) == len(FAMILY_PACKAGE_IDS):
        return inputs.package_scope(source, selected)
    inventory = inputs.load(generate_inventory(source, selected))
    roots = project_scope.projects(source, selected, inventory, "source")
    if integration and INTEGRATION_PROJECT not in roots:
        roots.append(INTEGRATION_PROJECT)
    return project_scope.packages(source, roots, {"Configuration": "Release"}, inputs.without_credentials())


def arguments(properties):
    return ["-p:" + key + "=" + value for key, value in properties.items()]


def output_directory(project, env):
    value = subprocess.run(["dotnet", "msbuild", str(project), "-p:Configuration=Release", "-getProperty:TargetDir"],
        cwd=Path(project).parent, env=env, check=True, text=True, stdout=subprocess.PIPE).stdout.strip()
    inputs.require(value and Path(value).is_absolute(), "Missing evaluated test/tool output directory")
    return Path(value)


def prepare_native_graph(source, project, root, props, env):
    # Core binds the exact RID graph bytes in the restored selection. The Windows
    # SDK ships CRLF; give all producers and the composer the same input up front.
    result = subprocess.run(["dotnet", "msbuild", project, "-nologo", "-getProperty:RuntimeIdentifierGraphPath",
                             *arguments(props)], cwd=source, env=env, check=True, text=True, stdout=subprocess.PIPE)
    path = Path(result.stdout.strip())
    inputs.require(path.is_absolute() and path.name == "PortableRuntimeIdentifierGraph.json",
                   "Expected the SDK portable RID graph")
    data = inputs.regular(path).read_bytes().replace(b"\r\n", b"\n")
    inputs.require(inputs.sha(data) == PORTABLE_GRAPH_SHA256, "SDK portable RID graph differs from the reviewed input")
    graph = root / path.name
    graph.write_bytes(data)
    return graph


def verify_input_hashes(hashes):
    for path, expected in hashes.items():
        actual = inputs.file_sha(path)
        inputs.require(actual == expected,
                       f"CI input/tool bytes changed for {Path(path).name}: expected SHA-256 {expected}, got {actual}")


def prepare(args):
    import project_scope
    import version_selection
    source = Path(args.source).resolve(strict=True)
    commit = head(source)
    before = inputs.source_snapshot(source)
    output = Path(args.work).resolve()
    inputs.require(not output.is_relative_to(source), "Keep CI state outside source")
    home, cache = output / "home", output / "home/contracts/v1/sha256"
    env = inputs.isolated_env(home, cache)
    props = {"Configuration": "Release", "ContinuousIntegrationBuild": "true",
             "RestoreLockedMode": "true", "SunderContractCacheRoot": str(cache)}
    producer = getattr(args, "producer_rid", None)
    if getattr(args, "release_leaf", None) or producer is not None:
        from ci_platforms import RIDS
        if producer is None:
            producer = args.rid
        else:
            inputs.require(args.native, "A producer RID requires native preparation")
        inputs.require(producer in RIDS, "Unknown native producer")
        # Core replays the first requested RID with the Browser enabled at
        # prebuilt Pack. Keep the other native captures free of Browser inputs.
        if producer != RIDS[0]:
            props["SunderPackageBrowser"] = "false"
    app = getattr(args, "published_app", None)
    if app is not None:
        props.update(SunderPublishedAppDirectory=str(Path(app).resolve(strict=True)), SunderRequirePublishedApp="true")
    selection = getattr(args, "packages", None)
    selection = None if selection is None else version_selection.package_ids(source, json.loads(selection))
    projects = getattr(args, "project", None) or project_scope.projects(source, selection, {"projects": []}, args.mode)
    inputs.require(projects, "No component projects selected")
    for project in projects:
        inputs.source_file(source, project)
    scope = project_scope.packages(source, projects, props, env)
    candidates, catalog, hashes = selected_files(args, source, scope) if scope else ([], None, {})
    selected = inputs.verify_selected_files(source, candidates, catalog, scope) if scope else {}
    if scope and not hashes:
        hashes = {str(path): inputs.file_sha(path) for path in [*candidates, catalog]}
    mixed_versions = len(selected) != len({package_id for package_id, _ in selected})
    restore_inputs = {}
    if scope:
        paths = [str(selected[key]) for key in sorted(selected)]
        inputs.require(all(not any(c in path for c in "%\r\n;") for path in [str(catalog), *paths]), "Ambiguous MSBuild input path")
        # Core hydrates missing contracts during ordinary NuGet restore. Bind its
        # verified byte sources before that first restore, not just the later
        # explicit hydration. Do not leak these restore-only inputs into tests.
        if mixed_versions:
            # A project lock can select only one version of each dependency.
            # Restore the NuGet graph first, then hydrate each authored lock with
            # its own exact archive instead of passing both versions to Core.
            restore_inputs = dict(SunderRestoreContracts="false")
        else:
            restore_inputs = dict(SunderPlatformCatalogPath=str(catalog))
            if paths:
                restore_inputs["SunderPackageCandidatePath"] = "%3B".join(paths)
    root = new_directory(args.work)
    home.mkdir()
    try:
        graph = None
        if getattr(args, "native", False) or getattr(args, "release_leaf", None):
            inputs.require(scope, "Native preparation requires a canonical package")
            project = next(row["projectPath"] for row in inputs.inventory(source)["packages"] if row["packageId"] in scope)
            graph = prepare_native_graph(source, project, root, props, env)
            props["RuntimeIdentifierGraphPath"] = str(graph)
        build_project = project_scope.write_build_graph(source, projects, root)
        hashes[str(build_project)] = inputs.file_sha(build_project)
        if len(projects) > 1:
            solution = source / "Sunder.AgentPackage.slnx"
            hashes[str(solution)] = inputs.file_sha(solution)
        if graph:
            hashes[str(graph)] = PORTABLE_GRAPH_SHA256
        subprocess.run(["dotnet", "restore", str(build_project), "--configfile", str(source / "NuGet.Config"),
                        "--locked-mode", *arguments(props), *arguments(restore_inputs)], cwd=source, env=env, check=True)
        sdk = inputs.qualify_build_sdk(source, scope, root, env, arguments(props))
        if mixed_versions:
            for row, lock in inputs.lock_documents(source, scope):
                exact = {}
                paths = inputs.lock_candidate_paths(lock, selected)
                if paths:
                    exact["SunderPackageCandidatePath"] = "%3B".join(paths)
                if inputs.catalog_requirements(lock):
                    exact["SunderPlatformCatalogPath"] = str(catalog)
                if exact:
                    subprocess.run(["dotnet", "msbuild", str(source / row["projectPath"]), "-t:RestoreSunderContracts",
                                    *arguments(props), *arguments(exact)], cwd=source, env=env, check=True)
            inputs.bind_build_sdk(source, sdk, env, scope)
    finally:
        inputs.require(inputs.source_snapshot(source) == before, "CI hydration changed committed contract/release inputs")
    # Bind prepared state to the inputs that entered restore. Recomputing a
    # new baseline afterwards would approve files changed by a build step.
    inputs.require(head(source) == commit, "CI checkout identity changed during restore")
    verify_input_hashes(hashes)
    state = dict(schemaVersion=5, buildSdk=sdk, source=str(source), sourceCommit=commit,
                 home=str(home), cache=str(cache), properties=props, sourceInputs=before,
                 candidates=[str(path) for path in candidates], catalog=str(catalog) if catalog else None,
                 packages=scope, selectedPackages=selection, projects=projects, buildProject=str(build_project), inputHashes=hashes)
    (root / "ci-state.json").write_bytes(inputs.canonical(state) + b"\n")
    print(root / "ci-state.json")


def context(path):
    import project_scope
    path = Path(path).resolve(strict=True)
    state = inputs.load(path)
    inputs.closed(state, "schemaVersion buildSdk source sourceCommit home cache properties sourceInputs candidates catalog inputHashes"
                   " packages selectedPackages projects buildProject")
    inputs.require(state["schemaVersion"] == 5 and head(state["source"]) == state["sourceCommit"], "CI checkout identity changed")
    inputs.require(inputs.source_snapshot(state["source"]) == state["sourceInputs"], "CI contract/release inputs changed")
    target = project_scope.build_target(state["source"], state["projects"], path.parent)
    inputs.require(state["buildProject"] == str(target), "CI build graph differs from the prepared roots")
    expected = {str(target), *state["candidates"]}
    if state["catalog"] is not None:
        expected.add(state["catalog"])
    if len(state["projects"]) > 1:
        expected.add(str(Path(state["source"]) / "Sunder.AgentPackage.slnx"))
    props = state["properties"]
    if "RuntimeIdentifierGraphPath" in props:
        expected.add(props["RuntimeIdentifierGraphPath"])
        inputs.require(state["inputHashes"].get(props["RuntimeIdentifierGraphPath"]) == PORTABLE_GRAPH_SHA256,
                       "Prepared RID graph differs")
    inputs.require(state["inputHashes"].keys() == expected, "CI input hash inventory differs from the prepared inputs")
    verify_input_hashes(state["inputHashes"])
    if state.get("packages") == []:
        inputs.require(not state["candidates"] and state["catalog"] is None, "Dependency-free test roots cannot receive contract inputs")
    else:
        inputs.verify_selected_files(state["source"], state["candidates"], state["catalog"], state.get("packages"))
    if len(state["projects"]) > 1:
        inputs.require(inputs.load(target) == project_scope.filter_document(state["source"], state["projects"]),
                       "CI solution filter differs from the prepared roots")
    inputs.require(props["RestoreLockedMode"] == "true" and props["Configuration"] == "Release"
                    and props["SunderContractCacheRoot"] == state["cache"],
                   "CI build context differs")
    env = inputs.isolated_env(state["home"], state["cache"])
    inputs.bind_build_sdk(state["source"], state["buildSdk"], env, state["packages"])
    env.update(props)
    if state["catalog"] is not None:
        env["SUNDER_AGENT_SOURCE_PLATFORM_CATALOG"] = state["catalog"]
    return state, env


def execute(state_path, command, cwd=None, log=None):
    state, env = context(state_path)
    command = list(command)
    inputs.require(command, "A CI command is required")
    if command[0] == "dotnet":
        inputs.require(len(command) > 1 and command[1] in ("build", "test", "restore", "msbuild"), "Unsupported CI .NET command")
        if command[1] in ("build", "test"):
            inputs.require("--no-restore" in command, "Use the explicitly restored dependency graph")
        if state.get("projects"):
            target = Path(cwd or state["source"]) / command[2]
            prepared = {Path(state["source"]) / project for project in state["projects"]}
            if state.get("buildProject"):
                prepared.add(Path(state["buildProject"]))
            inputs.require("Sunder.AgentPackage.slnx" in state["projects"] or target.resolve() in {project.resolve() for project in prepared},
                           "Command targets a project outside the prepared component scope: " + str(target))
        command += arguments(state["properties"])
    started, status, process, failure = time.monotonic(), None, None, None
    errors = {}
    if log is not None:
        log = Path(log)
        log.parent.mkdir(parents=True, exist_ok=True)
        env.update(DOTNET_CLI_UI_LANGUAGE="en", VSLANG="1033")
    try:
        if log is None:
            status = subprocess.run(command, cwd=cwd or state["source"], env=env).returncode
        else:
            with log.open("w", encoding="utf-8") as output:
                with subprocess.Popen(command, cwd=cwd or state["source"], env=env, stdout=subprocess.PIPE,
                                      stderr=subprocess.STDOUT, text=True, encoding="utf-8", errors="replace") as process:
                    for line in process.stdout:
                        # A failed mirror must not close the pipe early, lose the
                        # child's status, or leave it blocked on a full pipe.
                        if "log" not in errors:
                            try:
                                output.write(line)
                                output.flush()
                            except (OSError, UnicodeError, ValueError) as error:
                                errors["log"] = describe_error(error)
                        if "console" not in errors:
                            try:
                                console_write(line)
                            except (OSError, UnicodeError, ValueError) as error:
                                errors["console"] = describe_error(error)
                    status = process.wait()
            if errors:
                raise OSError("CI output capture failed: " + json.dumps(errors))
        return status
    except BaseException as error:
        failure = error
        errors["execution"] = describe_error(error)
        raise
    finally:
        if process is not None:
            status = process.returncode
        try:
            context(state_path)
        except Exception as error:
            errors["verification"] = describe_error(error)
            if failure is None:
                failure = error
                raise
            note_error(failure, "Post-execution input verification also failed: " + describe_error(error))
        finally:
            if log is not None:
                try:
                    log.with_suffix(".command.json").write_text(json.dumps({
                        "command": command, "cwd": str(cwd or state["source"]), "state": str(Path(state_path).resolve()),
                        "exitCode": status, "elapsedMilliseconds": round((time.monotonic() - started) * 1000),
                        "output": log.name, "errors": errors,
                    }, indent=2) + "\n", encoding="utf-8")
                except Exception as error:
                    if failure is None: raise
                    note_error(failure, "Command evidence could not be written: " + describe_error(error))


def generate_inventory(source, selected=None, mode="source"):
    import version_selection
    reports = source / "artifacts/reports"
    reports.mkdir(parents=True, exist_ok=True)
    destination = reports / "test-inventory.json"
    destination.unlink(missing_ok=True)
    command, result, failure, temporary = [], None, None, None
    started = time.monotonic()
    try:
        command = bash_runtime.command("scripts/test/generate-test-inventory.sh")
        result = subprocess.run(command, cwd=source, env=inputs.without_credentials(),
                                capture_output=True, text=True, encoding="utf-8", errors="replace")
        result.check_returncode()
        inventory = json.loads(result.stdout)
        inputs.require(isinstance(inventory, dict) and inventory.get("schemaVersion") == 2
                       and inventory.get("solution") == "Sunder.AgentPackage.slnx"
                       and isinstance(inventory.get("projects"), list) and inventory["projects"], "Invalid test inventory header/projects")
        for row in inventory["projects"]:
            inputs.require(isinstance(row, dict) and isinstance(row.get("path"), str) and row["path"].endswith(".csproj")
                           and isinstance(row.get("owner"), str) and row["owner"]
                           and isinstance(row.get("modes"), list) and row["modes"]
                           and all(mode in ("source", "package") for mode in row["modes"]), "Invalid test inventory project")
        inputs.require(len({row["path"] for row in inventory["projects"]}) == len(inventory["projects"]), "Duplicate test inventory project")
        if selected is not None:
            inventory = version_selection.scope_inventory(inventory, selected, mode, sys.platform)
        with tempfile.NamedTemporaryFile(dir=reports, prefix=".test-inventory-", suffix=".json", delete=False) as output:
            temporary = Path(output.name)
            output.write(inputs.canonical(inventory) + b"\n")
        temporary.replace(destination)
        return destination
    except (ValueError, OSError, subprocess.SubprocessError) as error:
        failure = str(error)
        print(f"Test inventory failed: {failure}\nCommand: {command}\nDiagnostics: {reports}", file=sys.stderr)
        if result is not None:
            print(f"stdout:\n{result.stdout}\nstderr:\n{result.stderr}", file=sys.stderr)
        raise
    finally:
        if temporary is not None:
            temporary.unlink(missing_ok=True)
        for stream in ("stdout", "stderr"):
            (reports / f"test-inventory.{stream}.log").write_text(getattr(result, stream, ""), encoding="utf-8")
        (reports / "test-inventory.command.json").write_text(json.dumps(dict(
            command=command, cwd=str(source), exitCode=result.returncode if result is not None else None,
            error=failure, elapsedMilliseconds=round((time.monotonic() - started) * 1000)), indent=2) + "\n", encoding="utf-8")


def preflight(args):
    import version_selection
    source = Path(args.source).resolve()
    if args.packages is not None and version_selection.package_ids(source, json.loads(args.packages)) == []:
        print("No packages selected; preflight skipped.")
        return
    # Windows Git Bash path/exit-code coverage stays on the Windows behavior jobs.
    for group in (["source", "release"] if sys.platform == "linux" else ["source"]):
        subprocess.run([sys.executable, "-B", "scripts/test/run-ci-checks.py", group], cwd=source, check=True)


def validate(args):
    import test_lanes
    import version_selection
    source = Path(args.source).resolve()
    packages = getattr(args, "packages", None)
    selected = None if packages is None else version_selection.package_ids(source, json.loads(packages))
    focus = json.loads(args.integration) if getattr(args, "integration", None) is not None else []
    if getattr(args, "integration", None) is not None:
        inputs.require(type(focus) is list and focus and all(isinstance(case, str) for case in focus)
                       and len(set(focus)) == len(focus) and set(focus) <= set(version_selection.INTEGRATION_CASES.values())
                       and selected is None and args.mode == "source" and not args.shared
                       and not args.release_leaf and not args.builder_diagnostics,
                       "Focused integration requires known cases and an independent source job")
    leaf = getattr(args, "release_leaf", None)
    browser_inputs = getattr(args, "browser_probe_inputs", None)
    if browser_inputs:
        from native_runtime_evidence import BROWSER
        inputs.require(selected == [BROWSER] and args.mode == "source" and not leaf
                       and not args.shared and not args.builder_diagnostics,
                       "Browser probe inputs require the Browser source validation job")
    if leaf:
        inputs.require(selected and len(selected) == 1 and args.mode == "source"
                       and not args.shared and not args.builder_diagnostics, "One owned source job produces one release leaf")
        import runpy
        native = runpy.run_path(str(source / "scripts/release/native-family.py"))
        package, = selected
        row, = [item for item in inputs.inventory(source)["packages"] if item["packageId"] == package]
        native["frozen_baselines"](source, [row], row["version"])
        expected = native["component_identity"](source, package, head(source))
    if selected == []:
        print("No packages selected; validation skipped.")
        return
    builder_diagnostics = getattr(args, "builder_diagnostics", False)
    inputs.require(not builder_diagnostics or args.mode == "source", "Builder diagnostics require source mode")
    inventory_path = generate_inventory(source, selected, args.mode)
    if args.mode == "package":
        inventory = inputs.load(inventory_path)
        inventory["projects"] = [row for row in inventory["projects"]
                                 if "package" in row["modes"] and "PackageCompatibility" in row.get("lanes", [])]
        inventory_path.write_bytes(inputs.canonical(inventory) + b"\n")
        if not inventory["projects"]:
            (inventory_path.parent / "compatibility-selection.json").write_bytes(inputs.canonical(dict(
                schemaVersion=1, packageIds=selected, disposition="no-owned-compatibility", projects=[])) + b"\n")
            print("No locked-SDK compatibility cases belong to this component; selection retained.")
            return
    import project_scope
    if focus or getattr(args, "shared", False):
        inputs.require(selected is None, "Shared family validation is an explicit full-validation lane")
        inputs.require(args.mode == "source" and not builder_diagnostics, "Shared Agent validation requires a source job")
        inventory = inputs.load(inventory_path)
        inventory["projects"] = [row for row in inventory["projects"] if row["owner"] == "agent-family"
                                 and (not focus or row["path"] == version_selection.INTEGRATION_PROJECT)]
        inputs.require(inventory["projects"], "Empty family validation selection")
        inventory_path.write_bytes(inputs.canonical(inventory) + b"\n")
        args.project = [row["path"] for row in inventory["projects"] if args.mode in row["modes"]]
    else:
        args.project = project_scope.projects(source, selected, inputs.load(inventory_path) if selected is not None else {}, args.mode)
    with tempfile.TemporaryDirectory(prefix="sunder-agent-ci-", dir=os.environ.get("RUNNER_TEMP")) as temporary:
        root = Path(temporary)
        if not args.inputs and not args.candidate:
            # Include actual test dependencies when preparing local inputs, too.
            props = {"Configuration": "Release"}
            scope = project_scope.packages(source, args.project, props, os.environ)
            if scope:
                resolve(source, root / "inputs", scope)
            args.inputs = root / "inputs"
        # Both the full solution and the shared family lane require the hosted
        # presentation tests. Their references must be present at restore time.
        if selected is None and args.mode == "source" and not focus and not builder_diagnostics and not args.published_app:
            import published_app
            args.published_app = published_app.prepare(root / "app", root=source)
        args.work = root / "prepared"
        prepare(args)
        state = args.work / "ci-state.json"
        if builder_diagnostics:
            test_lanes.builder_diagnostics(state, inventory_path)
            return
        prepared = inputs.load(state)
        build_project = prepared["buildProject"]
        reports = source / "artifacts/reports"
        (reports / "build-selection.json").write_bytes(inputs.canonical(dict(
            schemaVersion=1, projects=prepared["projects"], buildProject=build_project,
            sha256=prepared["inputHashes"][build_project])) + b"\n")
        command = ["dotnet", "build", build_project, "-c", "Release", "--no-restore"]
        if leaf:
            # This fence belongs to the production build, not to scratch
            # projects that Maker/authoring tests create outside the checkout.
            command.append("-p:SunderPackageRoleInputSourceRoot=" + str(source))
        status = execute(state, command, log=reports / "build.log")
        if status: raise subprocess.CalledProcessError(status, command)
        if leaf:
            def tested_input():
                selection = native["select_native"](source, package, args.rid, expected["version"], prepared["buildSdk"])
                return inputs.file_sha(selection)
            before = tested_input()
            test_lanes.validate(state, args.mode, args.stress, rid=args.rid, pack_source=False)
            inputs.require(tested_input() == before, "Qualified role inputs changed during owned tests")
            native["collect_component"](source, leaf, args.rid, expected)
        else:
            test_lanes.validate(state, args.mode, args.stress, rid=getattr(args, "rid", None), focus=focus)
            if browser_inputs:
                stage_browser_probe(state, args.rid, browser_inputs)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="action", required=True)
    commands.add_parser("matrices")
    test_parser = commands.add_parser("test")
    test_parser.add_argument("--state", required=True)
    test_parser.add_argument("--lane", required=True, choices=("source", "artifact", "package", "required-linux", "stress"))
    report_parser = commands.add_parser("report")
    report_parser.add_argument("--mode", required=True, choices=("source", "package"))
    report_parser.add_argument("--platform", required=True, choices=("linux", "windows", "macos"))
    commands.add_parser("retain-verifier")
    commands.add_parser("prepare-verifier")
    resolve_parser = commands.add_parser("resolve")
    resolve_parser.add_argument("--source", default=str(Path(__file__).resolve().parents[2]))
    resolve_parser.add_argument("--output", required=True)
    resolve_parser.add_argument("--packages", help="JSON package IDs whose exact dependencies are required")
    resolve_parser.add_argument("--allow-missing", action="store_true", help="Prepare published inputs and schedule native unpublished owners")
    resolve_parser.add_argument("--test-dependencies", action="store_true", help="Include the evaluated owned test dependency closure")
    resolve_parser.add_argument("--integration", action="store_true", help="Include the focused integration project's dependencies")
    complete_parser = commands.add_parser("complete-inputs")
    complete_parser.add_argument("--source", default=str(Path(__file__).resolve().parents[2]))
    complete_parser.add_argument("--inputs", required=True)
    complete_parser.add_argument("--candidates", required=True)
    prepare_parser = commands.add_parser("prepare")
    prepare_parser.add_argument("--source", default=str(Path(__file__).resolve().parents[2]))
    prepare_parser.add_argument("--work", required=True)
    prepare_parser.add_argument("--native", action="store_true", help="Bind the portable SDK RID graph for native production or composition")
    prepare_parser.add_argument("--producer-rid", help="Native leaf RID in the distributed release matrix; omit for composition")
    prepare_parser.add_argument("--inputs")
    prepare_parser.add_argument("--candidate", action="append")
    prepare_parser.add_argument("--catalog")
    prepare_parser.add_argument("--mode", choices=("source", "package"), default="source")
    prepare_parser.add_argument("--packages", help="JSON component package IDs; omitted means explicit full preparation")
    prepare_parser.add_argument("--project", action="append", help="Explicit restore/build root, relative to the Agent repository")
    prepare_parser.add_argument("--published-app", help="Prepared published App directory for hosted presentation tests")
    preflight_parser = commands.add_parser("preflight")
    preflight_parser.add_argument("--source", default=str(Path(__file__).resolve().parents[2]))
    preflight_parser.add_argument("--packages", help="JSON version-selected package IDs; omitted means full validation")
    validate_parser = commands.add_parser("validate")
    validate_parser.add_argument("--source", default=str(Path(__file__).resolve().parents[2]))
    validate_parser.add_argument("--inputs")
    validate_parser.add_argument("--candidate", action="append")
    validate_parser.add_argument("--catalog")
    validate_parser.add_argument("--mode", choices=("source", "package"), default="source")
    validate_parser.add_argument("--stress", action="store_true")
    validate_parser.add_argument("--builder-diagnostics", action="store_true", help="Run focused then full source-mode Builder tests")
    validate_parser.add_argument("--shared", action="store_true", help="Run shared family behavior and authoring")
    validate_parser.add_argument("--integration", help="JSON list of explicitly selected integration cases")
    validate_parser.add_argument("--rid", help="Verify this native job's required test cases")
    validate_parser.add_argument("--release-leaf", type=Path, help="Retain this package's tested native leaf for one prebuilt composition")
    validate_parser.add_argument("--browser-probe-inputs", type=Path, help="Stage the tested Browser and its locked Agent for native validation")
    validate_parser.add_argument("--packages", help="JSON version-selected package IDs; omitted means full validation")
    validate_parser.add_argument("--published-app", help="Prepared published App directory for hosted presentation tests")
    run_parser = commands.add_parser("run")
    run_parser.add_argument("--state", required=True)
    run_parser.add_argument("--cwd")
    run_parser.add_argument("command", nargs=argparse.REMAINDER)
    args = parser.parse_args()
    if args.action == "matrices": matrices()
    elif args.action in ("test", "report", "retain-verifier", "prepare-verifier"):
        import test_lanes
        if args.action == "test": test_lanes.tests(args.state, args.lane)
        elif args.action == "report": test_lanes.report(args.mode, args.platform)
        elif args.action == "retain-verifier": test_lanes.retain_verifier()
        elif args.action == "prepare-verifier": test_lanes.prepare_verifier()
    elif args.action == "resolve":
        selected = None if args.packages is None else json.loads(args.packages)
        if args.integration and not args.test_dependencies:
            parser.error("--integration requires --test-dependencies")
        if args.test_dependencies:
            selected = test_dependency_scope(args.source, selected, integration=args.integration)
        resolve(args.source, args.output, selected, allow_missing=args.allow_missing)
    elif args.action == "complete-inputs":
        import dependency_inputs
        dependency_inputs.complete(args.source, args.inputs, args.candidates)
    elif args.action == "prepare": prepare(args)
    elif args.action == "preflight": preflight(args)
    elif args.action == "validate":
        import published_app
        actual = published_app.current_rid()
        inputs.require(args.rid is None or args.rid == actual, "Behavior job did not run on its native ABI")
        args.rid = actual
        validate(args)
    else:
        command = args.command[1:] if args.command[:1] == ["--"] else args.command
        return execute(args.state, command, args.cwd)
    return 0


if __name__ == "__main__":
    configure_console()
    try:
        raise SystemExit(main())
    except subprocess.CalledProcessError as error:
        console_write("Agent CI failed: " + describe_error(error) + "\n", sys.stderr)
        raise SystemExit(error.returncode)
    except (ValueError, KeyError, OSError, subprocess.SubprocessError) as error:
        raise SystemExit("Agent CI failed: " + describe_error(error))
