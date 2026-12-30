"""Agent CI test selection and evidence, shared by workflows and local commands."""
import functools
import json
import os
from pathlib import Path
import runpy
import shutil
import subprocess
import sys
import tempfile
from argparse import Namespace
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
POLICY = json.loads((ROOT / "scripts/test/ci-scenarios.json").read_text())
BUILDER_PROJECT = "tests/Sunder.Package.Agent.Builder.Tests/Sunder.Package.Agent.Builder.Tests.csproj"
ARCHIVE_PROJECT = "tests/Sunder.Package.Agent.Archive.Tests/Sunder.Package.Agent.Archive.Tests.csproj"
OWNER_ROLE_HANDOFF = (
    "Sunder.Package.Agent.Tests.AgentOwnerSourceMigrationTests.OwnerSource_MatchesCurrentContractsWithRoleHandoff"
)
BUILDER_FOCUS = ("BuilderLocalNuGetTests", "BuilderTemplateCacheTests", "BuilderProjectMetadataTests", "BuilderToolSourceTests", "BuilderToolchainTests")


class TestProjectFailure(subprocess.CalledProcessError):
    """A completed test run with assertion failures and complete discovery/TRX."""


@functools.cache
def evidence_reader():
    return runpy.run_path(str(ROOT / "scripts/test/generate-test-duration-report.py"))


def project_results(output, name, discovery):
    reader = evidence_reader()
    results, run = reader["read_trx"](output, output / (name + ".trx"))
    violations = run["violations"] + reader["discovery_violations"](output, results, [(output / (name + ".discovery.json"), discovery)])
    if any(row["outcome"] not in ("passed", "failed", "skipped") for row in results):
        violations.append("Unexpected test result outcome")
    if violations: raise ValueError(f"Incomplete test evidence for {name}: " + "; ".join(violations))
    return results


def completed_test_failure(output, name, discovery):
    try:
        return any(row["outcome"] == "failed" for row in project_results(output, name, discovery))
    except (OSError, ValueError, ET.ParseError):
        return False


def run(*args, cwd=ROOT, env=None):
    subprocess.run([str(arg) for arg in args], cwd=cwd, env=env, check=True)


def discovered_tests(output):
    marker = "The following Tests are available:"
    if marker not in output:
        raise ValueError("Test adapter produced no discovery header; see discovery log")
    return [line[4:] for line in output.split(marker, 1)[1].splitlines() if line.startswith("    ")]


def run_project(state_path, source, project, common, filter_value, output):
    import agent_ci
    name = Path(project).stem
    base = [*common[:2], project, *common[3:]]
    if filter_value: base += ["--filter", filter_value]
    log = output / (name + ".discovery.log")
    command = [*base, "--list-tests", "--verbosity", "quiet"]
    status = agent_ci.execute(state_path, command, log=log)
    if status: raise subprocess.CalledProcessError(status, command)
    cases = discovered_tests(log.read_text(encoding="utf-8"))
    _, environment = agent_ci.context(state_path)
    discovery = {
        "schemaVersion": 1, "project": name, "filter": filter_value,
        "report": name + ".trx", "tests": cases,
        "prerequisites": {key: environment.get(key, "") for key in (
            "SUNDER_REQUIRE_TEST_PREREQUISITES", "SUNDER_REQUIRE_FILESYSTEM_TEST_PREREQUISITES", "SUNDER_DOCKER_INTEGRATION",
            "SUNDER_AGENT_PACKAGE_ARCHIVE_DIR", "SUNDER_AGENT_NATIVE_ARCHIVE_DIR", "SUNDER_BROWSER_DESKTOP_TESTS")},
    }
    (output / (name + ".discovery.json")).write_text(json.dumps(discovery, indent=2) + "\n", encoding="utf-8")
    if not cases:
        return 0
    # The all-family case owns bounded child builds and the existing CI job budget;
    # one ordinary-case watchdog must not truncate production of the full family.
    # The owner handoff also runs several individually bounded source builds
    # sequentially. Its inactivity budget must cover the whole recovery probe.
    hang_timeout = "30m" if OWNER_ROLE_HANDOFF in cases else "15m"
    diagnostics = (["--blame", "--logger", "console;verbosity=normal"]
                   if any(POLICY["artifactProducer"] in case for case in cases)
                   else ["--blame-hang", "--blame-hang-timeout", hang_timeout])
    command = [*base, "--logger", f"trx;LogFileName={name}.trx", "--results-directory", str(output),
               "--diag", str(output / (name + ".vstest.log")), *diagnostics]
    status = agent_ci.execute(state_path, command, log=output / (name + ".run.log"))
    if status:
        error = TestProjectFailure if status == 1 and completed_test_failure(output, name, discovery) else subprocess.CalledProcessError
        raise error(status, command)
    # The job report checks discovery and execution together on success. On
    # failure read here only to decide whether independent projects can continue.
    return len(cases)


def run_project_with_filesystems(state_path, source, project, common, filter_value, output, inventory, mode):
    rows = [row for row in inventory["projects"] if row["path"] == project and row.get("sources")]
    policies = evidence_reader()["skip_policy"](source, dict(projects=rows), mode, None, None) if sys.platform == "darwin" else []
    methods = sorted({row["fullyQualifiedName"] for row in policies
                      if "CaseSensitiveDirectories" in [row["capability"], *row["additionalCapabilities"]]})
    if not methods:
        return run_project(state_path, source, project, common, filter_value, output)
    # Keep alias/security cases on the ordinary volume. Only cases declaring the
    # distinct-name prerequisite move to the provisioned volume, exactly once.
    base = f"({filter_value})&" if filter_value else ""
    ordinary = base + "&".join("FullyQualifiedName!=" + method for method in methods)
    sensitive = base + "(" + "|".join("FullyQualifiedName=" + method for method in methods) + ")"
    count, failure = 0, None
    try:
        count += run_project(state_path, source, project, common, ordinary, output)
    except TestProjectFailure as error:
        failure = error
    import agent_ci
    from test_filesystems import case_sensitive_volume
    scoped = output / "case-sensitive"
    scoped.mkdir(exist_ok=True)
    previous = os.environ.get("TMPDIR")
    try:
        with case_sensitive_volume(scoped / "filesystem.log") as temporary:
            try:
                os.environ["TMPDIR"] = str(temporary)
                count += run_project(state_path, source, project, common, sensitive, scoped)
            except TestProjectFailure as error:
                if failure is None: failure = error
                else: agent_ci.note_error(failure, str(error))
            finally:
                if previous is None: os.environ.pop("TMPDIR", None)
                else: os.environ["TMPDIR"] = previous
    except BaseException as error:
        if failure is None: raise
        agent_ci.note_error(failure, "Case-sensitive prerequisite also failed: " + agent_ci.describe_error(error))
        raise failure from error
    if failure is not None: raise failure
    return count


def tests(state_path, lane):
    import agent_ci
    state, _ = agent_ci.context(state_path)
    source = Path(state["source"])
    common = ["dotnet", "test", "Sunder.AgentPackage.slnx", "-c", "Release", "--no-build", "--no-restore"]
    inventory = json.loads((source / "artifacts/reports/test-inventory.json").read_text())
    mode = "package" if lane == "package" else "source"
    projects = [row["path"] for row in inventory["projects"] if mode in row["modes"]
                and (lane != "package" or "PackageCompatibility" in row.get("lanes", []))]
    artifact = POLICY["artifactProducer"]
    owners = {row["owner"] for row in inventory["projects"]}
    selected = state.get("selectedPackages")
    required_linux = [name for name, owner in POLICY["requiredLinuxOwners"].items()
                      if owner in owners and (selected is None or owner in selected)]
    directory = source / "artifacts/test-results" / ("artifact" if lane == "artifact" else "required" if lane == "required-linux" else "full")
    if lane == "source":
        from version_selection import INTEGRATION_CASES
        projects = [row["path"] for row in inventory["projects"] if mode in row["modes"] and not row.get("requiredOnly")]
        filter_value = "FullyQualifiedName!~" + artifact
        # Full family qualification exercises these views with its packed artifacts.
        filter_value += "&FullyQualifiedName!=" + INTEGRATION_CASES["app-views"]
        if sys.platform == "linux":
            filter_value += "".join("&FullyQualifiedName!~" + name for name in POLICY["requiredLinuxOwners"])
    elif lane == "artifact":
        projects = ["tests/Sunder.Package.Agent.Integration.Tests/Sunder.Package.Agent.Integration.Tests.csproj"]
        filter_value = "FullyQualifiedName~" + artifact
    elif lane == "package": filter_value = "Lane=PackageCompatibility&Category!=Artifact"
    elif lane == "required-linux":
        if not required_linux: raise ValueError("No required Linux cases belong to this component")
        filter_value = "|".join("FullyQualifiedName~" + name for name in required_linux)
    elif lane == "stress": filter_value = POLICY["stress"]["filter"]
    else: raise ValueError("Unknown Agent test lane")
    repetitions = POLICY["stress"]["repetitions"] if lane == "stress" else 1
    if type(repetitions) is not int or repetitions < 1: raise ValueError("Empty stress selection")
    for attempt in range(repetitions):
        output = source / "artifacts/stress" / str(attempt + 1) if lane == "stress" else directory
        if output.exists(): shutil.rmtree(output)
        output.mkdir(parents=True)
        count, failures = 0, []
        for project in projects:
            try:
                count += run_project_with_filesystems(state_path, source, project, common, filter_value, output, inventory, mode)
            except TestProjectFailure as error:
                if lane not in ("source", "package"): raise
                failures.append((project, error))
        if failures:
            error = failures[0][1]
            agent_ci.note_error(error, "Failed independent projects: " + ", ".join(project for project, _ in failures))
            raise error
        if not count and lane == "stress":
            print("No stress cases belong to the selected component; discovery retained.")
            return
        if not count: raise ValueError(f"{lane} selected zero tests")
    if lane == "stress":
        run(sys.executable, "-B", source / "scripts/test/generate-test-duration-report.py",
            source / "artifacts/stress", "--expected-skips", "0", cwd=source)


def source_artifacts(state_path):
    """Pack selected source outputs and preserve the bytes used by their tests."""
    import agent_ci
    import native_release_inputs as native
    state, _ = agent_ci.context(state_path)
    source = Path(state["source"])
    selected = state["selectedPackages"]
    rows = [row for row in agent_ci.inputs.inventory(source)["packages"] if row["packageId"] in selected]
    native.require(selected and len(rows) == len(selected), "Empty or unknown source-artifact selection")
    output = agent_ci.new_directory(source / "artifacts/source-components")
    evidence = dict(schemaVersion=1, packageIds=selected, packages=[])
    for row in rows:
        package_id, project, version = row["packageId"], row["projectPath"], row["version"]
        log = output / (package_id + ".evaluation.log")
        command = ["dotnet", "msbuild", project, "-nologo", "-getProperty:NETCoreSdkRuntimeIdentifier,TargetDir"]
        status = agent_ci.execute(state_path, command, log=log)
        if status: raise subprocess.CalledProcessError(status, command)
        properties = json.loads(log.read_text(encoding="utf-8"))["Properties"]
        rid, target = properties["NETCoreSdkRuntimeIdentifier"], Path(properties["TargetDir"])
        native.require(rid in native.RIDS and target.is_absolute(), "Invalid evaluated source-artifact output")
        leaf = target.resolve(strict=True) / "sunder-targets" / rid / "sunder-dev"
        files = native.tree(leaf)
        manifest = native.validate_manifest(native.read_bytes(leaf / "manifest/sunder-package.json"), package_id, version, [rid],
                                            files=files)
        package = dict(packageId=package_id, leaf=dict(hasApp=any(item["role"] == "app" for item in manifest["targets"]),
                                                      files=list(files.values()), **native.browser_identity(manifest)))
        (output / (package_id + ".source.json")).write_bytes(native.compact(dict(runtimeIdentifier=rid, **package)) + b"\n")
        archive = output / (package_id + "." + version + ".sunderpkg")
        command = ["dotnet", "msbuild", project, "-t:PackSunderPackage", "-p:RuntimeIdentifier=" + rid,
                   "-p:BuildProjectReferences=false", "-p:SunderPackageOutputPath=" + str(archive),
                   "-bl:" + str(output / (package_id + ".pack.binlog"))]
        status = agent_ci.execute(state_path, command, log=output / (package_id + ".pack.log"))
        if status: raise subprocess.CalledProcessError(status, command)
        native.require(native.tree(leaf) == files, "Source role bytes changed after component tests")
        native.verify_archive(archive, [(rid, package)], version)
        evidence["packages"].append(dict(packageId=package_id, version=version, runtimeIdentifier=rid, archive=native.file_record(archive)))
    (output / "source-artifact-evidence.json").write_bytes(native.compact(evidence) + b"\n")


def integration_tests(state_path, source, cases):
    from version_selection import INTEGRATION_PROJECT
    project = INTEGRATION_PROJECT
    name = Path(project).stem
    output = source / "artifacts/test-results/full"
    output.mkdir(parents=True)
    common = ["dotnet", "test", project, "-c", "Release", "--no-build", "--no-restore"]
    selection = "|".join("FullyQualifiedName=" + case for case in cases)
    count = run_project(state_path, source, project, common, selection, output)
    if count != len(cases):
        raise ValueError(f"Expected {len(cases)} focused integration cases, discovered {count}")
    discovery = json.loads((output / (name + ".discovery.json")).read_bytes())
    results = project_results(output, name, discovery)
    if len(results) != len(cases) or {row["fullyQualifiedName"] for row in results if row["outcome"] == "passed"} != set(cases):
        raise ValueError("A selected integration case did not execute once and pass")


def validate(state_path, mode, stress=False, *, rid=None, pack_source=True, focus=()):
    import agent_ci
    state, environment = agent_ci.context(state_path)
    source = Path(state["source"])
    previous = dict(os.environ)
    # Match inventory scoping and required-case filters, which use sys.platform.
    platform = "windows" if sys.platform == "win32" else "macos" if sys.platform == "darwin" else "linux"
    try:
        # Filesystem security is required for every selected native source/package
        # lane. Unselected external archive/daemon lanes keep their own opt-ins.
        os.environ["SUNDER_REQUIRE_FILESYSTEM_TEST_PREREQUISITES"] = "1"
        if mode == "source":
            os.environ.update(SUNDER_REQUIRE_AGENT_SOURCE_MIGRATION="1",
                SUNDER_AGENT_SOURCE_ARTIFACT_EVIDENCE=str(source / "artifacts/source-family"),
                SUNDER_AGENT_SOURCE_ARTIFACT_COMMAND_EVIDENCE=str(source / "artifacts/source-commands"))
            for directory in ("test-results", "stress", "source-family", "source-commands", "source-components"):
                path = source / "artifacts" / directory
                if path.exists(): shutil.rmtree(path)
        else:
            path = source / "artifacts/test-results"
            if path.exists(): shutil.rmtree(path)
        try:
            if focus:
                integration_tests(state_path, source, focus)
            else:
                tests(state_path, mode)
            if mode == "source" and not focus:
                if state.get("selectedPackages") is None:
                    tests(state_path, "artifact")
                    if rid == "linux-x64":
                        import extension_quickstart
                        extension_quickstart.verify_family(source, state["catalog"])
                if platform == "linux":
                    os.environ.update(SUNDER_DOCKER_INTEGRATION="1", SUNDER_REQUIRE_TEST_PREREQUISITES="1")
                    inventory = json.loads((source / "artifacts/reports/test-inventory.json").read_text())
                    required_owners = set(POLICY["requiredLinuxOwners"].values())
                    selected = state.get("selectedPackages")
                    required_projects = [row for row in inventory["projects"] if row["owner"] in required_owners
                                         and (selected is None or row["owner"] in selected)]
                    if required_projects:
                        if any("Docker" in row["capabilities"] for row in required_projects):
                            # The test deliberately inspects an already-provisioned
                            # image. Acquisition belongs to the owning CI lane.
                            run("docker", "pull", "--", os.environ.get("SUNDER_DOCKER_INTEGRATION_IMAGE", "node:22-alpine"),
                                cwd=source, env=environment)
                        tests(state_path, "required-linux")
                    if stress: tests(state_path, "stress")
                if state.get("selectedPackages") is not None and pack_source:
                    source_artifacts(state_path)
        except BaseException as error:
            try:
                report(mode, platform, rid=rid)
            except Exception as reporting:
                agent_ci.note_error(error, "Report verification also failed: " + agent_ci.describe_error(reporting))
            raise
        else:
            report(mode, platform, rid=rid)
    finally:
        os.environ.clear()
        os.environ.update(previous)


def builder_diagnostics(state_path, inventory_path):
    import agent_ci
    state, _ = agent_ci.context(state_path)
    source = Path(state["source"])
    inventory = json.loads(inventory_path.read_text(encoding="utf-8"))
    inventory["projects"] = [row for row in inventory["projects"] if row["path"] == BUILDER_PROJECT]
    if len(inventory["projects"]) != 1: raise ValueError("Builder project missing from diagnostic selection")
    root = source / "artifacts/builder-diagnostics"
    if root.exists(): shutil.rmtree(root)
    root.mkdir(parents=True)
    inventory_path = root / "test-inventory.json"
    inventory_path.write_text(json.dumps(inventory, indent=2) + "\n", encoding="utf-8")
    command = ["dotnet", "build", BUILDER_PROJECT, "-c", "Release", "--no-restore"]
    status = agent_ci.execute(state_path, command, log=root / "build.log")
    if status: raise subprocess.CalledProcessError(status, command)
    common = ["dotnet", "test", BUILDER_PROJECT, "-c", "Release", "--no-build", "--no-restore"]
    platform = "windows" if sys.platform == "win32" else "macos" if sys.platform == "darwin" else "linux"
    for stage, selection in (("focused", "|".join("FullyQualifiedName~" + name for name in BUILDER_FOCUS)), ("full", "")):
        output = root / stage
        output.mkdir()
        report_args = dict(results=output, inventory=inventory_path, output=root / (stage + ".json"))
        try:
            if not run_project_with_filesystems(state_path, source, BUILDER_PROJECT, common, selection, output, inventory, "source"):
                raise ValueError("Builder diagnostics selected zero tests")
        except BaseException as error:
            try:
                report("source", platform, **report_args)
            except Exception as reporting:
                agent_ci.note_error(error, "Report verification also failed: " + agent_ci.describe_error(reporting))
            raise
        else:
            report("source", platform, **report_args)


def report(mode, platform, *, results="artifacts/test-results", inventory="artifacts/reports/test-inventory.json", output=None, rid=None):
    import agent_ci
    command = [sys.executable, "-B", ROOT / "scripts/test/generate-test-duration-report.py", results,
               "--inventory", inventory, "--mode", mode, "--platform", platform,
                "--verify"]
    if mode == "package": command += ["--lane", "PackageCompatibility", "--exclude-category", "Artifact"]
    if rid is not None: command += ["--rid", rid]
    path = Path(output) if output is not None else ROOT / "artifacts/reports/results.json"
    with path.open("w", encoding="utf-8") as stream:
        result = subprocess.run([str(arg) for arg in command], cwd=ROOT, stdout=stream)
    try:
        value = json.loads(path.read_text(encoding="utf-8"))
        summary = value["summary"]
        lines = [f"{mode} / {platform}: {summary['passed']} passed, {summary['failed']} failed, {summary['skipped']} skipped. Evidence: {path}"]
        for row in value["failures"][:20]:
            message = (row.get("message") or "Test failed").splitlines()[0]
            lines.append(f"  FAIL {row['test']}: {message} ({row['trx']})")
        if len(value["failures"]) > 20: lines.append(f"  See results.json for {len(value['failures']) - 20} further failures.")
        lines.extend("  EVIDENCE " + message for message in value["evidenceViolations"][:20])
        if len(value["evidenceViolations"]) > 20:
            lines.append(f"  See results.json for {len(value['evidenceViolations']) - 20} further evidence violations.")
        agent_ci.console_write("\n".join(lines) + "\n", sys.stderr)
    except Exception as error:
        if result.returncode:
            failure = subprocess.CalledProcessError(result.returncode, result.args)
            agent_ci.note_error(failure, "Report summary could not be rendered: " + agent_ci.describe_error(error))
            raise failure from error
        raise
    result.check_returncode()


def prepare_verifier():
    """Build the archive-only verifier once, without any package implementation."""
    import agent_ci
    output = ROOT / "artifacts/verifier-results"
    output.mkdir(parents=True, exist_ok=True)
    with tempfile.TemporaryDirectory(prefix="sunder-archive-verifier-", dir=os.environ.get("RUNNER_TEMP")) as temporary:
        args = Namespace(source=ROOT, work=Path(temporary) / "prepared", mode="package",
                         packages="[]", project=[ARCHIVE_PROJECT], inputs=None, candidate=None, catalog=None)
        agent_ci.prepare(args)
        state = args.work / "ci-state.json"
        command = ["dotnet", "build", ARCHIVE_PROJECT, "-c", "Release", "--no-restore"]
        status = agent_ci.execute(state, command, log=output / "build.log")
        if status: raise subprocess.CalledProcessError(status, command)
        _, env = agent_ci.context(state)
        retain_verifier(env)


def retain_verifier(env=None):
    import agent_ci
    project = ROOT / ARCHIVE_PROJECT
    output = agent_ci.output_directory(project, os.environ if env is None else env)
    destination = ROOT / "artifacts/package-test-binaries"
    if destination.exists(): shutil.rmtree(destination)
    shutil.copytree(output, destination)
