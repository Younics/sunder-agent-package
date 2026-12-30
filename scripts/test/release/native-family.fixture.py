#!/usr/bin/env python3
"""Transport/orchestration regressions; synthetic bytes and mocked MSBuild, no native attestation.

Fixtures use the published Core V1 input/selection shapes. Opaque receipt contents
are carried unchanged; Core's own prebuilt suite owns receipt/compiler validation.
"""

import copy
import gzip
import importlib.util
import io
import json
import os
from pathlib import Path
import shlex
import shutil
import subprocess
import sys
import tarfile
import tempfile
import unittest
from unittest.mock import patch
import zipfile

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "release"))
sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "ci"))
sys.path.insert(0, str(Path(__file__).resolve().parents[1]))
import bash_runtime
import current_source_inputs
import native_release_inputs as inputs
from test_native_runtime_evidence import fixture_app_release, native_documents, published_app

SCRIPT = Path(__file__).resolve().parents[2] / "release"
SPEC = importlib.util.spec_from_file_location("native_family", SCRIPT / "native-family.py")
family = importlib.util.module_from_spec(SPEC)
SPEC.loader.exec_module(family)
VERSION = "2.0.0"
VERSIONS = [VERSION, "a" * 40, "sdk/v1.1.0", "c" * 40, "1.1.0"]


def write(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data if isinstance(data, bytes) else inputs.compact(data))


def zip_bytes(path, files):
    with zipfile.ZipFile(path, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        for name, data in sorted(files.items()):
            archive.writestr(zipfile.ZipInfo(name), data)


def file_list(files):
    return [{"path": name, "bytes": len(data), "sha256": inputs.digest(data)} for name, data in sorted(files.items())]


def create_producer(root):
    repository = root / "native checkout"
    rows = [{"key": str(i), "packageId": package_id, "artifactType": "sunderpkg",
             "projectPath": "src/P" + str(i) + "/P" + str(i) + ".csproj"}
            for i, package_id in enumerate(family.FAMILY_PACKAGE_IDS)]
    write(repository / "packages.json", {"packages": rows})
    write(repository / "compatibility/agent-current-inventory.json", {"schemaVersion": 1, "packages": rows})
    write(repository / "eng/ci/native-release.json", {"installedProjectionGate": {
        "phase0BaselineBytes": 1000000, "requiredReductionPercent": 75, "maximumBytes": 250000}})
    for row in rows:
        directory = repository / Path(row["projectPath"]).parent
        write(directory / "Source.cs", b"// reviewed source\n")
        write(repository / row["projectPath"], b"<Project />")
        write(directory / "sunder-contracts.owned.json", {"schemaVersion": 1, "authorityKind": "package",
              "authorityId": row["packageId"], "packageId": row["packageId"], "contracts": {}})
        write(directory / "sunder-contracts.lock.json", {})
    for rid in inputs.RIDS:
        archives = root / "smoke archives" / rid
        metrics = root / "metrics" / rid
        archives.mkdir(parents=True)
        for row in rows:
            project = row["projectPath"]
            name, package_id = Path(project).stem, row["packageId"]
            directory = repository / Path(project).parent
            has_app = name == "P0"
            target = {"role": "runtime", "rid": rid, "kind": "worker", "entryPoint": "lib/" + name + ".dll",
                      "sdkVersion": "1.3.0", "requiredHostCapabilities": [
                          "execution-runtime.v1", "rpc.v1", "worker-framework-selection.v1", "worker-protocol.v2"],
                      "targetFramework": "net11.0", "executionRuntime": {"id": "sunder.runtime.dotnet",
                      "versionRange": ">=11.0.0 <12.0.0", "moduleAbi": "sunder.dotnet-worker-module.v1"}}
            manifest = {"archiveFormatVersion": 1, "manifestVersion": 1, "id": package_id, "version": VERSION, "targets": [target]}
            base = "payload/runtime/" + rid + "/lib/" + name
            config_base = ("payload/runtime/shared/lib/" if has_app else "payload/shared/lib/") + name
            common = "payload/runtime/shared/lib/Common.dll" if has_app else "payload/shared/lib/Common.dll"
            files = {base + ".dll": b"retained managed Worker bytes " + rid.encode(),
                     config_base + ".runtimeconfig.json": b'{"runtimeOptions":{"tfm":"net11.0","framework":{"name":"Microsoft.NETCore.App","version":"11.0.0"}}}',
                     config_base + ".deps.json": inputs.compact({"rid": rid}), common: b"shared exact bytes"}
            # Force the bounded POSIX path-extension round trip, not just short tar names.
            files["payload/runtime/" + rid + "/" + "/".join(["long-segment" * 3] * 5) + "/asset.bin"] = b"long path bytes"
            if has_app:
                manifest["targets"].append({"role": "app", "rid": rid, "kind": "avalonia", "sdkVersion": "1.3.0", "targetFramework": "net11.0",
                                            "requiredHostCapabilities": ["app-bridge.v1", "rpc.v1"]})
                files["payload/app/shared/lib/P0.App.dll"] = b"retained App bytes " + rid.encode()
            files["manifest/sunder-package.json"] = inputs.compact(manifest)
            files["manifest/content-index.json"] = inputs.compact({"schemaVersion": 1, "files": [
                {"path": f["path"], "sha256": f["sha256"], "size": f["bytes"]} for f in file_list(files)]})
            bundle = directory / "bin/Release/net11.0/sunder-targets" / rid
            for filename, data in files.items():
                write(bundle / "sunder-dev" / filename, data)
            baseline = (Path(project).parent / "sunder-contracts.owned.json").as_posix()
            lock = (Path(project).parent / "sunder-contracts.lock.json").as_posix()
            fingerprint = inputs.digest(b"fixture compilation frame")
            receipt = {"schemaVersion": 1, "producer": {"name": "Sunder.Package.Build", "version": "1.1.0", "language": "csharp"},
                       "inputFingerprint": fingerprint, "lockSha256": inputs.digest((repository / lock).read_bytes()),
                       "packageId": package_id, "packageVersion": VERSION, "contracts": [], "packageArtifacts": [], "bundles": [],
                       "packageArtifactImports": [], "packageApiImports": [], "providerImports": [], "platformImports": [], "providers": [], "uses": []}
            roles = []
            for role in (["worker", "app"] if has_app else ["worker"]):
                retained_receipt = dict(receipt, role="app") if role == "app" else receipt
                roles.append({"role": role, "libraries": [], "generatedInputs": [{"path": "generated.cs", "bytes": 0, "sha256": inputs.digest(b"")}],
                              "references": [], "runtimeReferences": [], "receipt": inputs.compact(retained_receipt).decode()})
            frame = {"packageId": package_id, "packageVersion": VERSION, "project": project, "projectIdentity": name,
                     "configuration": "Release", "targetFramework": "net11.0", "runtimeIdentifier": rid, "assemblyName": name,
                     "ownedBaseline": baseline, "ownedBaselineSha256": inputs.digest((repository / baseline).read_bytes()),
                     "contractLock": lock, "contractLockSha256": inputs.digest((repository / lock).read_bytes()), "properties": {}, "items": [],
                     "sources": [{"path": (Path(project).parent / "Source.cs").as_posix(), "bytes": len(b"// reviewed source\n"), "sha256": inputs.digest(b"// reviewed source\n")}],
                     "toolset": [], "externalInputs": []}
            evidence = inputs.compact({"schemaVersion": 1, "inputs": frame,
                                      "rolePlan": {"inputFingerprint": fingerprint, "nativePlanSha256": inputs.digest(b"native plan"),
                                                   "hasApp": has_app, "roles": roles}, "leaf": "sunder-dev", "files": file_list(files)})
            write(bundle / inputs.ROLE_INPUTS, evidence)
            write(bundle / (inputs.ROLE_INPUTS + ".sha256"), (inputs.digest(evidence) + "\n").encode())
            archive = archives / (package_id + "." + VERSION + ".sunderpkg")
            zip_bytes(archive, files)
            metric = {"measurement": {"formatVersion": 1, "profile": "dotnetWorker", "rid": rid, "archive": archive.name,
                                      "archiveBytes": archive.stat().st_size, "capturedAtUtc": "2026-10-05T01:02:03Z",
                                      "currentRidInstalledBytes": 10000, "startupMilliseconds": 1.5, "workerProcessCount": 1, "workerRssBytes": 100000},
                      "thresholds": {"expectedWorkerProcessCount": 1, "maximumArchiveBytes": 1000000, "maximumCurrentRidInstalledBytes": 20000,
                                     "maximumStartupMilliseconds": 20, "maximumWorkerRssBytes": 200000}}
            write(metrics / (package_id + "." + rid + ".json"), metric)
    return repository


def mock_dotnet(args):
    with open(os.environ["NATIVE_FIXTURE_LOG"], "a", encoding="utf-8") as log:
        log.write(json.dumps(args) + "\n")
    assert args[0] == "msbuild" and "-t:PackSunderPackage" in args
    assert "-p:SunderPackageUsePrebuiltLeaves=true" in args and "-p:BuildProjectReferences=false" in args
    assert not any(arg.lower() in ("build", "compile", "restore", "-restore", "-t:build", "-t:getsunderpackageroleinputs") for arg in args)
    props = dict(arg[3:].split("=", 1) for arg in args if arg.startswith("-p:"))
    assert props["Configuration"] == "Release" and props["ContinuousIntegrationBuild"] == "true"
    assert props["SunderPackageComposeRuntimeIdentifiers"].strip('"').split(";") == list(inputs.RIDS)
    assert props["RestoreLockedMode"] == "true"
    if os.environ.get("NATIVE_FIXTURE_CORE_FAILURE"):
        sys.exit(31)  # No retry/fallback after Core rejection.
    selection_path = Path(props["SunderPackagePrebuiltRoleInputsFile"])
    selection_bytes = selection_path.read_bytes()
    selection = json.loads(selection_bytes)
    assert inputs.compact(selection) == selection_bytes  # no BOM/LF/reordered members
    assert list(selection) == ["schemaVersion", "inputs"] and selection["schemaVersion"] == 1
    assert len(selection["inputs"]) == 6
    source = Path(props["SunderPackageRoleInputSourceRoot"])
    files, targets = {}, []
    package_id = None
    package_version = None
    for selected in selection["inputs"]:
        assert list(selected) == ["runtimeIdentifier", "path", "sha256"]
        evidence_path = selection_path.parent / selected["path"]
        data = evidence_path.read_bytes()
        assert inputs.digest(data) == selected["sha256"]
        evidence = json.loads(data)
        package_id = evidence["inputs"]["packageId"]
        package_version = evidence["inputs"]["packageVersion"]
        # An explicit mock of Core's current-source refusal, not a production bypass.
        for record in evidence["inputs"]["sources"]:
            if inputs.digest((source / record["path"]).read_bytes()) != record["sha256"]:
                sys.exit(32)
        leaf = evidence_path.parent / "sunder-dev"
        targets.extend(json.loads((leaf / "manifest/sunder-package.json").read_bytes())["targets"])
        for record in evidence["files"]:
            if record["path"] in inputs.METADATA:
                continue
            name = record["path"]
            # Exercise Core's common-file storage projection on final verification.
            if name.startswith("payload/app/browser-wasm/"):
                pass  # Browser files never participate in native factoring.
            elif name.endswith("/Common.dll"):
                name = "payload/runtime/shared/lib/Common.dll"
            elif name.endswith(".deps.json"):
                name = "payload/runtime/" + selected["runtimeIdentifier"] + "/lib/" + Path(name).name
            elif name.endswith("/P0.App.dll"):
                name = "payload/app/" + selected["runtimeIdentifier"] + "/lib/P0.App.dll"
            data = (leaf / record["path"]).read_bytes()
            assert name not in files or files[name] == data
            files[name] = data
    version = 2 if any(t["rid"] == "browser-wasm" for t in targets) else 1
    files["manifest/sunder-package.json"] = inputs.compact({"archiveFormatVersion": 1, "manifestVersion": version,
        "id": package_id, "version": package_version, "targets": targets})
    files["manifest/content-index.json"] = inputs.compact({"schemaVersion": 1, "files": [
        {"path": f["path"], "sha256": f["sha256"], "size": f["bytes"]} for f in file_list(files)]})
    zip_bytes(Path(props["SunderPackageOutputPath"]), files)


class NativeFamilyFixture(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.scope = tempfile.TemporaryDirectory(prefix="sunder-native-inputs-")
        cls.root = Path(cls.scope.name).resolve()
        cls.template = cls.root / "template"
        repository = create_producer(cls.template)
        for rid in inputs.RIDS:
            subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "record", rid, *VERSIONS,
                            str(cls.template / "smoke archives" / rid), str(cls.template / "metrics" / rid),
                            str(cls.template / "handoff"), str(repository)], check=True, capture_output=True, text=True)

    @classmethod
    def tearDownClass(cls):
        cls.scope.cleanup()

    def setUp(self):
        self.work = self.root / self._testMethodName
        shutil.copytree(self.template, self.work)
        # Relocate the checkout and remove every native producer output.
        self.repository = self.work / "relocated checkout"
        (self.work / "native checkout").rename(self.repository)
        for directory in (self.repository / "src").iterdir():
            shutil.rmtree(directory / "bin")
        self.handoff = self.work / "handoff"
        self.output = self.work / "family"
        self.log = self.work / "dotnet-calls.jsonl"
        mock_bin = self.work / "mock bin"
        mock_bin.mkdir()
        shim = mock_bin / "dotnet"
        shim.write_text("#!/bin/sh\nexec " + shlex.quote(sys.executable) + " -B " + shlex.quote(str(Path(__file__).resolve())) + " --mock-dotnet \"$@\"\n")
        shim.chmod(0o755)
        self.env = dict(os.environ, PATH=str(mock_bin) + os.pathsep + os.environ["PATH"], NATIVE_FIXTURE_LOG=str(self.log),
                        SUNDER_NATIVE_USE_SOURCE_SDK="false", SUNDER_NATIVE_TASK_ASSEMBLY="")

    def assemble(self, success=True):
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "assemble", str(self.handoff), str(self.output),
                                 *VERSIONS, str(self.repository)], env=self.env, capture_output=True, text=True)
        if success:
            self.assertEqual(result.returncode, 0, result.stdout + result.stderr)
        else:
            self.assertNotEqual(result.returncode, 0, "Accepted invalid input")
        return result

    def verify(self, success=True):
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "verify", str(self.output / "native-test-evidence.json"),
                                 str(self.output), str(self.repository / "packages.json"), *VERSIONS], capture_output=True, text=True)
        self.assertEqual(result.returncode == 0, success, result.stdout + result.stderr)

    def mutate_tar(self, change):
        rid = inputs.RIDS[0]
        bundle = self.handoff / ("native-leaves-" + rid + ".tar.gz")
        with tarfile.open(bundle, "r:gz") as archive:
            entries = [(copy.copy(entry), archive.extractfile(entry).read()) for entry in archive]
        entries = change(entries)
        with tarfile.open(bundle, "w:gz", format=tarfile.PAX_FORMAT) as archive:
            for entry, data in entries:
                archive.addfile(entry, io.BytesIO(data) if entry.isreg() else None)
        path = self.handoff / ("native-leaf-evidence-" + rid + ".json")
        run = json.loads(path.read_bytes())
        run["bundle"] = inputs.file_record(bundle, maximum=inputs.MAX_RUN)
        write(path, run)  # Even a recomputed outer bundle hash cannot bypass closure checks.

    def browser_leaf(self, rid, separate):
        row = next(r for r in family.inventory(self.repository) if r["key"] == "0")
        project = row["projectPath"]
        relative = Path(project).parent / "bin/Release/net11.0/sunder-targets" / rid
        root = self.repository / relative
        shutil.copytree(self.template / "native checkout" / relative, root)
        q = json.loads((root / inputs.ROLE_INPUTS).read_bytes())
        props = q["inputs"]["properties"]
        props.update(SunderPackageBrowser="true", DefineConstants="TRACE;RELEASE",
                     SunderBrowserRpcMethod="example.api:notes:list", SunderBrowserSetting="",
                     SunderBrowserStackProvider="", SunderBrowserViewLink="")
        if separate:
            props["SunderPackageBrowserCompile"] = "true"
            app = copy.deepcopy(q["rolePlan"]["roles"][1])
            fingerprint = inputs.digest(b"separate App")
            app["receipt"] = inputs.compact(dict(json.loads(app["receipt"]), inputFingerprint=fingerprint)).decode()
            q["browserApp"] = dict(inputs=copy.deepcopy(q["inputs"]), app=app,
                                   inputFingerprint=fingerprint, planSha256=inputs.digest(b"separate plan"))
            q["browserApp"]["inputs"]["properties"]["DefineConstants"] += ";SUNDER_BROWSER"
        leaf = root / "sunder-dev"
        manifest = json.loads((leaf / "manifest/sunder-package.json").read_bytes())
        manifest["manifestVersion"] = 2
        view_id = row["packageId"] + ".notes"
        manifest["targets"].append(dict(role="app", kind="browser", rid="browser-wasm", entryPoint="index.html",
            sdkVersion="1.3.0", requiredHostCapabilities=["browser-bridge.v1", "core.v1", "rpc.v1", "views.v1"],
            views=[dict(viewId=view_id, displayName="Notes", route="/" + view_id, defaultPlacement="middle", showInHotbar=True)],
            browserAccess=dict(rpcMethods=["example.api:notes:list"], settings=[])))
        write(leaf / "manifest/sunder-package.json", manifest)
        write(leaf / "payload/app/browser-wasm/index.html", b"Browser entry")
        write(leaf / "payload/app/browser-wasm/lib/P0.App.dll", b"isolated Browser App")
        write(leaf / "manifest/content-index.json", dict(schemaVersion=1,
            files=[r for r in inputs.tree(leaf).values() if r["path"] != "manifest/content-index.json"]))
        q["files"] = file_list({key: (leaf / key).read_bytes() for key in inputs.tree(leaf)})
        write(root / inputs.ROLE_INPUTS, q)
        write(root / (inputs.ROLE_INPUTS + ".sha256"), (inputs.digest(inputs.compact(q)) + "\n").encode())
        return row, q, manifest

    def test_separate_browser_qualification_binds_app_frame_and_consumer_rights(self):
        rid = inputs.RIDS[0]
        row, q, manifest = self.browser_leaf(rid, True)
        def check(document):
            return inputs.qualification(inputs.compact(document), row["packageId"], row["projectPath"], rid, VERSION)
        self.assertEqual(check(q)[0], q)
        self.assertTrue(family.select_native(self.repository, row["packageId"], rid, VERSION).is_file())
        for entries, payload in (("z;a", b"a\nz"), ("z;a", b"z\na"), ("z;a", None), ("", b"a\nz")):
            altered = copy.deepcopy(q)
            for frame in (altered["inputs"], altered["browserApp"]["inputs"]):
                frame["properties"]["SunderBrowserViewLink"] = entries
            if payload:
                altered["files"].extend(file_list({inputs.BROWSER_ROOT + "sunder-view-links.v1.txt": payload}))
                altered["files"].sort(key=lambda f: f["path"])
            with self.subTest(entries=entries, payload=payload):
                if entries and payload == b"a\nz": check(altered)
                else:
                    with self.assertRaisesRegex(ValueError, "Browser link"): check(altered)
        for mutation in ("omitted", "wrong-role", "identity", "sources", "rights", "symbols", "disabled", "plan"):
            bad = copy.deepcopy(q)
            browser = bad["browserApp"]
            if mutation == "omitted": del bad["browserApp"]
            if mutation == "wrong-role": browser["app"] = bad["rolePlan"]["roles"][0]
            if mutation == "identity": browser["inputs"]["runtimeIdentifier"] = inputs.RIDS[-1]
            if mutation == "sources": browser["inputs"]["sources"] = []
            if mutation == "rights": browser["app"]["receipt"] = browser["app"]["receipt"].replace('"uses":[]', '"uses":[{}]')
            if mutation == "symbols": browser["inputs"]["properties"]["DefineConstants"] += ";EXTRA"
            if mutation == "disabled": del bad["inputs"]["properties"]["SunderPackageBrowserCompile"]
            if mutation == "plan": browser["planSha256"] = ""
            with self.subTest(mutation=mutation), self.assertRaises(ValueError): check(bad)

    def test_browser_target_requires_v2_and_native_app(self):
        rid = inputs.RIDS[0]
        row, q, manifest = self.browser_leaf(rid, False)
        def check(value):
            return inputs.validate_manifest(inputs.compact(value), row["packageId"], VERSION, [rid])
        self.assertEqual(check(manifest), manifest)
        for mutation in ("v1", "missing", "duplicate", "runtime", "native", "entry", "bridge", "no-app", "foreign-access",
                         "sdk", "sdk-mismatch", "managed", "worker", "views", "duplicated-access", "wildcard", "missing-setting",
                         "foreign-view", "null-view", "duplicate-view", "route", "placement", "hotbar", "unknown-capability",
                         "duplicate-capability", "invalid-method", "invalid-provider", "no-settings-view", "no-rpc"):
            bad = copy.deepcopy(manifest)
            browser = bad["targets"][-1]
            if mutation == "v1": bad["manifestVersion"] = 1
            if mutation == "missing": bad["targets"].pop()
            if mutation == "duplicate": bad["targets"].append(browser)
            if mutation == "runtime": browser["role"] = "runtime"
            if mutation == "native": browser["targetFramework"] = "net11.0"
            if mutation == "entry": browser["entryPoint"] = "../index.html"
            if mutation == "bridge": browser["requiredHostCapabilities"].remove("browser-bridge.v1")
            if mutation == "no-app": bad["targets"].pop(1)
            if mutation == "foreign-access": bad["targets"][0]["browserAccess"] = browser["browserAccess"]
            if mutation == "sdk": browser["sdkVersion"] = None
            if mutation == "sdk-mismatch": browser["sdkVersion"] = "1.0.0"
            if mutation == "managed": browser["avaloniaVersion"] = None
            if mutation == "worker": browser["executionRuntime"] = None
            if mutation == "views": browser["views"] = []
            if mutation == "duplicated-access": browser["browserAccess"]["rpcMethods"] *= 2
            if mutation == "wildcard": browser["browserAccess"]["settings"] = ["*"]
            if mutation == "missing-setting": del browser["browserAccess"]["settings"]
            if mutation == "foreign-view": browser["views"][0].update(viewId="other.notes", route="/other.notes")
            if mutation == "null-view": browser["views"] = [None]
            if mutation == "duplicate-view": browser["views"] *= 2
            if mutation == "route": browser["views"][0]["route"] = "/../notes"
            if mutation == "placement": browser["views"][0]["defaultPlacement"] = "outside"
            if mutation == "hotbar": browser["views"][0]["showInHotbar"] = 1
            if mutation == "unknown-capability": browser["requiredHostCapabilities"].append("worker-protocol.v2")
            if mutation == "duplicate-capability": browser["requiredHostCapabilities"].append("views.v1")
            if mutation == "invalid-method": browser["browserAccess"]["rpcMethods"] = ["example.api:notes:"]
            if mutation == "invalid-provider": browser["browserAccess"]["stackProviders"] = ["notes..stack"]
            if mutation == "no-settings-view": browser["browserAccess"]["settings"] = ["display.mode"]
            if mutation == "no-rpc":
                for target in bad["targets"][1:]: target["requiredHostCapabilities"].remove("rpc.v1")
            with self.subTest(mutation=mutation), self.assertRaises(ValueError): check(bad)

    def test_browser_view_icons_require_canonical_paths_in_the_isolated_payload(self):
        rid = inputs.RIDS[0]
        row, q, manifest = self.browser_leaf(rid, False)
        assets = inputs.file_set(q["files"], core=True)
        view = inputs.browser_target(manifest)["views"][0]
        def check(files):
            return inputs.validate_manifest(inputs.compact(manifest), row["packageId"], VERSION, [rid], files=files)
        icon = "assets/notes~1.png"
        view["icon"] = icon
        def with_file(path):
            return {**assets, path: dict(path=path, size=10, sha256=inputs.digest(b"test image"))}
        self.assertEqual(check(with_file(inputs.BROWSER_ROOT + icon)), manifest)
        for prefix in ("payload/shared/", "payload/app/shared/", "payload/app/" + rid + "/"):
            with self.subTest(prefix=prefix), self.assertRaisesRegex(ValueError, "Missing isolated Browser view icon"):
                check(with_file(prefix + icon))
        for path in ("assets/note 1.png", "notes%20.png", "notes#.png", "a/../notes.png", "a/" * 24 + "b", "a" * 201):
            with self.subTest(path=path):
                view["icon"] = path
                with self.assertRaises(ValueError):
                    check(with_file(inputs.BROWSER_ROOT + path))
                del view["icon"]
                with self.assertRaises(ValueError):
                    check(with_file(inputs.BROWSER_ROOT + path))

    def test_current_handoff_authenticates_browser_sources_access_and_payload(self):
        rid = inputs.RIDS[-1]  # Standalone builds produce the presentation on the local platform.
        row, q, manifest = self.browser_leaf(rid, True)
        project = row["projectPath"]
        body = (b'<Project><PropertyGroup><SunderPackageBrowserCompile>true</SunderPackageBrowserCompile></PropertyGroup>'
                b'<ItemGroup><SunderBrowserRpcMethod Include="example.api:notes:list" /></ItemGroup></Project>')
        write(self.repository / project, body)
        portable = q["browserApp"]["inputs"]
        name = "src/P0/Browser.cs"
        write(self.repository / name, b"// Browser\n")
        resource = "src/P0/assets/notes.png"
        write(self.repository / resource, b"image bytes")
        for frame in (q["inputs"], portable):
            frame["sources"].extend(file_list({project: body, name: b"// Browser\n"}))
            # Image resources can be evaluated and pinned outside the C# source inventory.
            frame["items"].append(dict(kind="resource", identity=resource))
            frame["externalInputs"].extend(file_list({"resource:" + resource: b"image bytes"}))
        portable["items"].append(dict(kind="compile", identity=name))
        portable["externalInputs"].extend(file_list({"compile:" + name: b"// Browser\n"}))

        def verify(document):
            def pin(path, digest):
                inputs.require(inputs.digest(path.read_bytes()) == digest, "Source bytes differ")
            current_source_inputs.verify_sources(self.repository, dict(row, hasApp=True), VERSION, document, "Release", rid, pin)

        verify(q)
        write(self.repository / name, b"// changed\n")
        with self.assertRaisesRegex(ValueError, "Source bytes differ"):
            verify(q)
        write(self.repository / name, b"// Browser\n")
        write(self.repository / resource, b"changed image")
        with self.assertRaisesRegex(ValueError, "Source bytes differ"):
            verify(q)
        write(self.repository / resource, b"image bytes")
        wrong = copy.deepcopy(q)
        wrong["inputs"]["runtimeIdentifier"] = inputs.RIDS[0]
        with self.assertRaisesRegex(ValueError, "coordinates differ"):
            verify(wrong)
        omitted = copy.deepcopy(q)
        omitted["browserApp"]["inputs"]["items"].clear()
        with self.assertRaisesRegex(ValueError, "missing from evaluated items"):
            verify(omitted)
        missing = copy.deepcopy(q)
        missing["browserApp"]["inputs"]["externalInputs"].clear()
        with self.assertRaisesRegex(ValueError, "lacks qualification"):
            verify(missing)
        for role in ("native", "browser"):
            for field in ("items", "externalInputs"):
                for action in ("duplicate", "omit"):
                    bad = copy.deepcopy(q)
                    frame = bad["inputs"] if role == "native" else bad["browserApp"]["inputs"]
                    entries = frame[field]
                    if action == "duplicate": entries.append(entries[-1])
                    else: entries.pop()
                    with self.subTest(role=role, field=field, action=action), self.assertRaises(ValueError):
                        verify(bad)
        changed = copy.deepcopy(q)
        for frame in (changed["inputs"], changed["browserApp"]["inputs"]):
            frame["properties"]["SunderBrowserRpcMethod"] = "example.api:notes:remove"
        with self.assertRaisesRegex(ValueError, "Browser selection differs"):
            verify(changed)

        leaf = self.repository / Path(project).parent / "bin/Release/net11.0/sunder-targets" / rid / "sunder-dev"
        files = {f["path"]: (leaf / f["path"]).read_bytes() for f in q["files"]}
        archive = self.work / "local.sunderpkg"
        zip_bytes(archive, files)
        with zipfile.ZipFile(archive) as packed:
            self.assertEqual(current_source_inputs.verify_archive(packed, q), manifest)
            with self.assertRaisesRegex(ValueError, "Browser access differs"):
                current_source_inputs.verify_archive(packed, changed)
        zip_bytes(archive, {k: v for k, v in files.items() if k != inputs.BROWSER_ROOT + "lib/P0.App.dll"})
        with zipfile.ZipFile(archive) as packed, self.assertRaisesRegex(ValueError, "file closure differs"):
            current_source_inputs.verify_archive(packed, q)
        files[inputs.BROWSER_ROOT + "index.html"] = b"Changed entry"
        zip_bytes(archive, files)
        with zipfile.ZipFile(archive) as packed, self.assertRaisesRegex(ValueError, "Qualified archive bytes differ"):
            current_source_inputs.verify_archive(packed, q)

    def test_component_fanin_binds_one_isolated_browser_projection_and_its_declaration(self):
        producer = inputs.RIDS[0]
        row, q, manifest = self.browser_leaf(producer, False)
        project = row["projectPath"]
        selected = dict(schemaVersion=3, packageId=row["packageId"], workerProject=project, version=VERSION)
        leaves = self.work / "leaves"
        for rid in inputs.RIDS:
            if rid != producer:
                relative = Path(project).parent / "bin/Release/net11.0/sunder-targets" / rid
                shutil.copytree(self.template / "native checkout" / relative, self.repository / relative)
            family.collect_component(self.repository, leaves, rid, selected)
        with patch.dict(os.environ, self.env):
            family.compose_component(self.repository, leaves, self.output, selected)
        self.assertEqual(1, len(self.log.read_text().splitlines()))
        receipt = family.candidate_receipt(self.output, selected)
        packages = [(run["rid"], run["packages"][0]) for run in receipt["nativeRuns"]]
        archive = self.output / receipt["archive"]["path"]
        with zipfile.ZipFile(archive) as z:
            original = {path: z.read(path) for path in z.namelist()}
        entry = "payload/app/browser-wasm/index.html"
        self.assertEqual(b"Browser entry", original[entry])
        for mutation in ("changed", "missing", "shared", "extra", "declaration", "second-producer", "wrong-producer"):
            files, rows = original.copy(), copy.deepcopy(packages)
            if mutation == "changed": files[entry] = b"other"
            if mutation == "missing": del files[entry]
            if mutation == "shared": files["payload/app/shared/index.html"] = files.pop(entry)
            if mutation == "extra": files["payload/app/browser-wasm/other"] = b"extra"
            if mutation == "declaration": files["manifest/sunder-package.json"] = files["manifest/sunder-package.json"].replace(b":list", b":edit")
            if mutation in ("second-producer", "wrong-producer"):
                first, second = (record["leaf"] for rid, record in rows[:2])
                browser = [r for r in first["files"] if r["path"].startswith("payload/app/browser-wasm/")]
                second["files"].extend(browser)
                second["browserTargetSha256"] = first["browserTargetSha256"]
                if mutation == "wrong-producer":
                    first["files"] = [r for r in first["files"] if r not in browser]
                    del first["browserTargetSha256"]
            zip_bytes(archive, files)
            with self.subTest(mutation=mutation), self.assertRaises(ValueError): inputs.verify_archive(archive, rows, VERSION)

    def test_relocated_six_rid_fanin_preserves_worker_app_shared_bytes_and_provenance(self):
        before = {path.relative_to(self.handoff): inputs.digest(path.read_bytes()) for path in self.handoff.rglob("*") if path.is_file()}
        self.assemble()
        self.verify()
        self.assertEqual(len(self.log.read_text().splitlines()), 16)
        # Exercise the real CLI/item boundary that the transport mock cannot model.
        # Percent-escaped semicolons look correct as text but evaluate as one RID.
        command = json.loads(self.log.read_text().splitlines()[0])
        rid_property = next(arg for arg in command if arg.startswith("-p:SunderPackageComposeRuntimeIdentifiers="))
        probe = self.work / "rid-list.proj"
        probe.write_text('<Project><Target Name="Probe"><ItemGroup>'
            '<Rid Include="$(SunderPackageComposeRuntimeIdentifiers)" />'
            '</ItemGroup></Target></Project>')
        result = subprocess.run(["dotnet", "msbuild", str(probe), "-t:Probe", "-getItem:Rid", rid_property],
            capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(list(inputs.RIDS), [item["Identity"] for item in json.loads(result.stdout)["Items"]["Rid"]])
        document = json.loads((self.output / "native-test-evidence.json").read_bytes())
        self.assertEqual(document["schemaVersion"], 3)
        self.assertEqual(len(document["finalArtifacts"]), 16)
        for run in document["nativeRuns"]:
            for package in run["packages"]:
                lock = self.repository / Path(package["workerProject"]).parent / "sunder-contracts.lock.json"
                self.assertEqual({"lockSha256": inputs.digest(lock.read_bytes()), "roleUses": []}, package["sourceRoleUses"])
        after = {path.relative_to(self.handoff): inputs.digest(path.read_bytes()) for path in self.handoff.rglob("*") if path.is_file()}
        self.assertEqual(before, after)
        self.assertFalse(list(self.repository.rglob("bin")))
        # Run the actual audit over the transport fixture: framework/runtimeconfig,
        # changed SDK versions and installed metrics must survive extracted tooling.
        audit = self.work / "package-output-audit.json"
        result = subprocess.run(bash_runtime.command(SCRIPT / "generate-package-output-audit.sh", self.output,
            self.output / "native-test-evidence.json", self.repository, audit), capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        report = json.loads(audit.read_bytes())
        self.assertEqual(set(family.FAMILY_PACKAGE_IDS), {row["packageId"] for row in report["packages"]})
        self.assertTrue(all({row["rid"] for row in package["rids"]} == set(inputs.RIDS) for package in report["packages"]))
        for package in report["packages"]:
            for row in package["rids"]:
                self.assertEqual("1.3.0", row["sdkVersion"])
                self.assertIn("worker-framework-selection.v1", row["requiredHostCapabilities"])
                self.assertEqual(row["layers"]["projected"]["files"] + 2, row["installedProjection"]["files"])
        self.assertTrue(all(row["installedProjection"]["bytes"] == 160000 and row["meetsInstalledProjectionGate"]
            for row in report["family"]["rids"]))

    def test_browser_output_audit_keeps_all_six_native_projections_and_excludes_presentation_bytes(self):
        rid = inputs.RIDS[0]
        row, _, _ = self.browser_leaf(rid, True)
        package_id = row["packageId"]
        for other in family.inventory(self.repository):
            if other["packageId"] != package_id:
                relative = Path(other["projectPath"]).parent / "bin"
                shutil.copytree(self.template / "native checkout" / relative, self.repository / relative)
        # Refresh only the producer's archive and measurement before recording its handoff.
        leaf = family.native_root(self.repository, row["projectPath"], rid) / "sunder-dev"
        archives, metrics = self.work / "smoke archives" / rid, self.work / "metrics" / rid
        archive = archives / (package_id + "." + VERSION + ".sunderpkg")
        zip_bytes(archive, {name: (leaf / name).read_bytes() for name in inputs.tree(leaf)})
        metric = metrics / (package_id + "." + rid + ".json")
        measurement = json.loads(metric.read_bytes())
        measurement["measurement"]["archiveBytes"] = archive.stat().st_size
        write(metric, measurement)
        family.capture([rid, *VERSIONS, archives, metrics, self.handoff, self.repository])
        self.assemble()

        evidence = self.output / "native-test-evidence.json"
        path = self.output / archive.name
        with zipfile.ZipFile(path) as z:
            files = {name: z.read(name) for name in z.namelist()}
        def audit(name):
            report = self.work / (name + ".json")
            result = subprocess.run(bash_runtime.command(SCRIPT / "generate-package-output-audit.sh", self.output,
                evidence, self.repository, report), capture_output=True, text=True)
            if name == "valid":
                self.assertEqual(0, result.returncode, result.stdout + result.stderr)
                return json.loads(report.read_bytes())
            self.assertNotEqual(0, result.returncode, name)
            self.assertFalse(report.exists())

        report = audit("valid")
        package = next(p for p in report["packages"] if p["packageId"] == package_id)
        self.assertEqual(len(files), package["archive"]["files"])
        self.assertEqual(set(inputs.RIDS), {r["rid"] for r in package["rids"]})
        self.assertTrue(any(name.startswith(inputs.BROWSER_ROOT) for name in files))
        for item in package["rids"]:
            prefixes = ("payload/shared/", "payload/app/shared/", "payload/runtime/shared/",
                        f"payload/app/{item['rid']}/", f"payload/runtime/{item['rid']}/")
            projected = {name for name in files if name.startswith(prefixes)}
            self.assertEqual(projected, {entry["path"] for entry in item["largest25"]})
            self.assertEqual(sum(len(files[name]) for name in projected), item["layers"]["projected"]["bytes"])
            self.assertEqual(dict(files=len(projected) + 2, bytes=10000), item["installedProjection"])
        self.assertTrue(all(row["installedProjection"]["bytes"] == 160000 for row in report["family"]["rids"]))

        document = json.loads(evidence.read_bytes())
        record = next(r for r in document["finalArtifacts"] if r["path"] == path.name)
        for change in ("missing-app", "missing-worker", "duplicate-browser", "browser-framework", "native-access", "worker-capability"):
            altered = files.copy()
            manifest = json.loads(files["manifest/sunder-package.json"])
            targets = manifest["targets"]
            browser = inputs.browser_target(manifest)
            app = next(t for t in targets if t["kind"] == "avalonia")
            worker = next(t for t in targets if t["kind"] == "worker")
            if change == "missing-app": targets.remove(app)
            if change == "missing-worker": targets.remove(worker)
            if change == "duplicate-browser": targets.append(browser)
            if change == "browser-framework": browser["targetFramework"] = "net11.0"
            if change == "native-access": app["browserAccess"] = browser["browserAccess"]
            if change == "worker-capability": worker["requiredHostCapabilities"].remove("worker-framework-selection.v1")
            altered["manifest/sunder-package.json"] = inputs.compact(manifest)
            del altered["manifest/content-index.json"]
            altered["manifest/content-index.json"] = inputs.compact(dict(schemaVersion=1, files=[
                dict(path=f["path"], size=f["bytes"], sha256=f["sha256"]) for f in file_list(altered)]))
            zip_bytes(path, altered)
            record.update(inputs.file_record(path))
            write(evidence, document)
            with self.subTest(change=change): audit(change)

    @patch.object(published_app, "release_provenance", fixture_app_release)
    def test_owner_fanin_needs_no_sibling_inputs_and_binds_all_six_executions(self):
        import agent_release as release
        import agent_selection as selection
        rows = family.inventory(self.repository)
        write(self.repository / "packages.json", dict(releaseVersion=VERSION, packages=rows))
        for row in rows:
            project = self.repository / row["projectPath"]
            project.write_text(f"<Project><PropertyGroup><Version>{VERSION}</Version></PropertyGroup></Project>")
            write(project.with_name("packages.release.lock.json"), {"dependencies": {}})
        owner = next(row for row in rows if row["packageId"] == selection.OWNER)
        project = self.repository / owner["projectPath"]
        write(project.with_name("sunder-contracts.lock.json"), dict(packageArtifacts={}))
        plan = dict(schemaVersion=3, repository=selection.REPOSITORY, artifactSourceCommit=VERSIONS[1],
            lockSetSha256=release.locks(self.repository), registryOrigin="https://registry.test", cutoverPlan=None,
            releasePackage=selection.OWNER, packages=[{key: owner[key] for key in ("key", "packageId", "projectPath")} |
                dict(version=VERSION, tag=owner["key"]+"/v"+VERSION, selected=True, retainedArchive=None, retainedEvidence=None)])
        plan_path = self.work / "release-plan.json"
        write(plan_path, plan)
        relative = Path(owner["projectPath"]).parent / "bin"
        shutil.copytree(self.template / "native checkout" / relative, self.repository / relative)
        leaves, candidates, archives, smoke = (self.work / name for name in ("leaves", "composed", "archives", "smoke"))
        with patch.dict(os.environ, self.env):
            component = family.component_identity(self.repository, selection.OWNER, VERSIONS[1])
            for rid in inputs.RIDS: family.collect_component(self.repository, leaves, rid, component)
            family.compose_component(self.repository, leaves, candidates, component)
            expected = dict(family.identity(str(plan_path), VERSIONS[1], repository=self.repository), schemaVersion=6)
            record, = family.gather_candidates(self.repository, candidates, archives, expected)
            index_sha = release.file_sha(archives / family.ARCHIVE_SET)
            records = [dict(packageId=selection.OWNER, archive=record["path"], size=record["size"], sha256=record["sha256"])]
            for rid in inputs.RIDS:
                metrics = self.work / "owner-metrics" / rid
                name = selection.OWNER+"."+rid+".json"
                metric = json.loads((self.work / "metrics" / rid / name).read_bytes())
                metric["measurement"]["archiveBytes"] = record["size"]
                write(metrics / name, metric)
                receipt, documents = native_documents(records, rid, None, package=selection.OWNER)
                for name, data in documents.items(): write(metrics / name, data)
                write(metrics / family.runtime_evidence.RECEIPT, receipt)
                family.record_final(self.repository, leaves, archives, metrics, smoke, rid, expected, index_sha)
            family.finalize_candidates(self.repository, smoke, archives, expected)
        final = json.loads((archives / "native-test-evidence.json").read_bytes())
        self.assertEqual([record], final["finalArtifacts"])
        self.assertEqual(set(inputs.RIDS), {run["rid"] for run in final["nativeRuns"]})
        self.assertEqual(1, len(self.log.read_text().splitlines()), "The owner must compose exactly once")

    def test_selective_mixed_version_fanin_packs_two_but_tests_and_retains_the_family(self):
        self.assemble()
        old_evidence = self.output / "native-test-evidence.json"
        old_bytes = {path.name: path.read_bytes() for path in self.output.glob("*.sunderpkg")}
        rows = family.inventory(self.repository)
        selected_ids = {rows[0]["packageId"], rows[1]["packageId"]}
        plan_rows = []
        for row in rows:
            version = "2.1.0" if row == rows[0] else VERSION
            project = self.repository / row["projectPath"]
            project.write_text(f'<Project><PropertyGroup><Version>{version}</Version></PropertyGroup></Project>')
            selected = row["packageId"] in selected_ids
            name = row["packageId"] + "." + version + ".sunderpkg"
            def locator(path, name, identifier):
                return dict(repository="Younics/sunder-agent-package", releaseId=42, assetId=identifier,
                    name=name, size=path.stat().st_size, sha256=inputs.digest(path.read_bytes()))
            plan_rows.append({key: row[key] for key in ("key", "packageId", "projectPath")} | dict(version=version,
                tag=row["key"] + "/v" + version, selected=selected,
                retainedArchive=None if selected else locator(self.output / name, name, 100 + rows.index(row)),
                retainedEvidence=None if selected else locator(old_evidence, "native-test-evidence.json", 999)))
        inventory = json.loads((self.repository / "packages.json").read_bytes())
        inventory["releaseVersion"] = VERSION
        write(self.repository / "packages.json", inventory)
        import agent_selection as selection
        import agent_release as release
        plan = dict(schemaVersion=2, repository=selection.REPOSITORY, artifactSourceCommit="a" * 40,
            lockSetSha256=release.locks(self.repository), registryOrigin="https://registry.test",
            packages=sorted(plan_rows, key=lambda row: row["packageId"]))
        plan_path = self.work / "release-plan.json"
        write(plan_path, plan)
        selection.validate(plan, self.repository)
        reference = next(row["retainedEvidence"] for row in plan_rows if not row["selected"])
        shutil.copyfile(old_evidence, self.output / selection.evidence_name(reference))
        env = dict(self.env, SUNDER_AGENT_RETAINED_ARCHIVE_DIR=str(self.output))
        handoff = self.work / "selective-handoff"
        for rid in inputs.RIDS:
            archives = self.work / "smoke archives" / rid
            metrics = self.work / "metrics" / rid
            for row in plan_rows:
                package_id, version = row["packageId"], row["version"]
                archive_path = archives / (package_id + "." + version + ".sunderpkg")
                if row["selected"]:
                    relative = Path(row["projectPath"]).parent / "bin/Release/net11.0/sunder-targets" / rid
                    root = self.repository / relative
                    shutil.copytree(self.template / "native checkout" / relative, root)
                    leaf = root / "sunder-dev"
                    manifest = json.loads((leaf / "manifest/sunder-package.json").read_bytes())
                    manifest["version"] = version
                    write(leaf / "manifest/sunder-package.json", manifest)
                    files = {str(path.relative_to(leaf)).replace(os.sep, "/"): path.read_bytes()
                        for path in leaf.rglob("*") if path.is_file() and path.name != "content-index.json"}
                    write(leaf / "manifest/content-index.json", dict(schemaVersion=1, files=[
                        dict(path=item["path"], size=item["bytes"], sha256=item["sha256"]) for item in file_list(files)]))
                    files["manifest/content-index.json"] = (leaf / "manifest/content-index.json").read_bytes()
                    q = json.loads((root / inputs.ROLE_INPUTS).read_bytes())
                    q["inputs"]["packageVersion"] = version
                    for role in q["rolePlan"]["roles"]:
                        receipt = json.loads(role["receipt"]); receipt["packageVersion"] = version
                        role["receipt"] = inputs.compact(receipt).decode()
                    q["files"] = file_list(files)
                    data = inputs.compact(q)
                    write(root / inputs.ROLE_INPUTS, data)
                    write(root / (inputs.ROLE_INPUTS + ".sha256"), (inputs.digest(data) + "\n").encode())
                    zip_bytes(archive_path, files)
                    if version != VERSION:
                        (archives / (package_id + "." + VERSION + ".sunderpkg")).unlink()
                else:
                    shutil.copyfile(self.output / archive_path.name, archive_path)
                metric_path = metrics / (package_id + "." + rid + ".json")
                metric = json.loads(metric_path.read_bytes())
                metric["measurement"].update(archive=archive_path.name, archiveBytes=archive_path.stat().st_size)
                write(metric_path, metric)
            result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "record", rid, str(plan_path), *VERSIONS[1:],
                str(archives), str(metrics), str(handoff), str(self.repository)], env=env, capture_output=True, text=True)
            self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        output = self.work / "selective-family"
        self.log.write_text("")
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "assemble", str(handoff), str(output),
            str(plan_path), *VERSIONS[1:], str(self.repository)], env=env, capture_output=True, text=True)
        self.assertEqual(0, result.returncode, result.stdout + result.stderr)
        self.assertEqual(2, len(self.log.read_text().splitlines()))
        evidence = json.loads((output / "native-test-evidence.json").read_bytes())
        self.assertEqual(4, evidence["schemaVersion"])
        self.assertEqual(16, len(evidence["finalArtifacts"]))
        self.assertTrue(all(len(run["packages"]) == 2 and len(run["familyTests"]) == 16 for run in evidence["nativeRuns"]))
        for row in plan_rows:
            if not row["selected"]:
                name = selection.archive_name(row)
                self.assertEqual(old_bytes[name], (output / name).read_bytes())
        # Removing a supposedly unchanged Worker test must fail even with a valid
        # selected leaf/qualification set. This is not subset integration coverage.
        with patch.dict(os.environ, env):
            expected = family.identity(str(plan_path), *VERSIONS[1:])
        bad = copy.deepcopy(evidence)
        bad["nativeRuns"][0]["familyTests"].pop()
        with self.assertRaisesRegex(ValueError, "all scoped Worker tests"):
            family.verify_document(bad, output, family.release_rows(self.repository, str(plan_path)), expected)

        # The new producer retains one package/RID without a provisional archive.
        # Compose each selected package once, then bind all six smoke runs to those
        # exact final bytes and the unchanged family members.
        leaves, candidates, final, smoke = (self.work / name for name in ("component-leaves", "component-candidates", "component-final", "component-smoke"))
        with patch.dict(os.environ, env):
            for row in plan_rows:
                if not row["selected"]: continue
                component = family.component_identity(self.repository, row["packageId"], *VERSIONS[1:])
                for rid in inputs.RIDS:
                    family.collect_component(self.repository, leaves, rid, component)
                family.compose_component(self.repository, leaves, candidates, component)
                with self.assertRaisesRegex(ValueError, "immutable"):
                    family.compose_component(self.repository, leaves, candidates, component)
            final_identity = dict(expected, schemaVersion=6)
            records = family.gather_candidates(self.repository, candidates, final, final_identity)
            index_sha = family.digest((final / family.ARCHIVE_SET).read_bytes())
            before_smoke = {path.name: path.read_bytes() for path in final.glob("*.sunderpkg")}
            changed = final / records[0]["path"]
            changed.write_bytes(before_smoke[changed.name] + b"substitution")
            with self.assertRaisesRegex(ValueError, "exact inspected family"):
                family.verify_archive_set(final, index_sha)
            changed.write_bytes(before_smoke[changed.name])
            for rid in inputs.RIDS:
                metrics = self.work / "metrics" / rid
                for path in metrics.glob("*.json"):
                    metric = json.loads(path.read_bytes())
                    metric["measurement"]["archiveBytes"] = (final / metric["measurement"]["archive"]).stat().st_size
                    write(path, metric)
                execution_records = [dict(packageId=next(key for key, version in expected["familyVersions"].items()
                    if record["path"] == key + "." + version + ".sunderpkg"), archive=record["path"], size=record["size"], sha256=record["sha256"])
                    for record in records]
                execution_records.sort(key=lambda row: row["packageId"])
                receipt, documents = native_documents(execution_records, rid, expected["core"]["commit"])
                for name, data in documents.items(): write(metrics / name, data)
                write(metrics / family.runtime_evidence.RECEIPT, receipt)
                family.record_final(self.repository, leaves, final, metrics, smoke, rid, final_identity, index_sha)
            family.finalize_candidates(self.repository, smoke, final, final_identity)
            self.assertEqual(4, len(self.log.read_text().splitlines()), "Only two legacy and two new component packs may execute")
            self.assertEqual(before_smoke, {path.name: path.read_bytes() for path in final.glob("*.sunderpkg")})
            final_document = json.loads((final / "native-test-evidence.json").read_bytes())
            self.assertEqual(records, final_document["finalArtifacts"])
            self.assertEqual(6, len(final_document["executionBundles"]))
            bundle = final / final_document["executionBundles"][0]["path"]
            original = bundle.read_bytes()
            bundle.write_bytes(original + b"changed original reports")
            with self.assertRaisesRegex(ValueError, "execution report bundle differs"):
                family.verify_document(final_document, final, family.release_rows(self.repository, str(plan_path)), final_identity)
            bundle.write_bytes(original)
            changed = copy.deepcopy(final_document)
            run = changed["nativeRuns"][0]
            selected_package = run["packages"][0]
            selected_package["testedArchive"]["sha256"] = "f" * 64
            next(test for test in run["familyTests"] if test["packageId"] == selected_package["packageId"])["testedArchive"]["sha256"] = "f" * 64
            with self.assertRaisesRegex(ValueError, "exact final archive|receipt differs"):
                family.verify_document(changed, final, family.release_rows(self.repository, str(plan_path)), final_identity)
            component = family.component_identity(self.repository, next(iter(selected_ids)), *VERSIONS[1:])
            receipt = candidates / (component["packageId"] + ".candidate.json")
            value = json.loads(receipt.read_bytes())
            value["nativeRuns"].pop()
            write(receipt, value)
            with self.assertRaisesRegex(ValueError, "exactly six"):
                family.candidate_receipt(candidates, component)
        unchanged = next(row for row in plan_rows if not row["selected"])
        path = self.output / selection.archive_name(unchanged)
        path.write_bytes(path.read_bytes() + b"changed retained archive")
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "assemble", str(handoff), str(output),
            str(plan_path), *VERSIONS[1:], str(self.repository)], env=env, capture_output=True, text=True)
        self.assertNotEqual(0, result.returncode)
        self.assertIn("Retained archive differs from the release plan", result.stderr)
        self.assertEqual(4, len(self.log.read_text().splitlines()), "Pack ran after retained-byte substitution")

    def test_source_use_projection_cannot_be_changed_apart_from_qualified_receipt(self):
        path = self.handoff / ("native-leaf-evidence-" + inputs.RIDS[0] + ".json")
        run = json.loads(path.read_bytes())
        run["packages"][0]["sourceRoleUses"]["lockSha256"] = "a" * 64
        write(path, run)
        result = self.assemble(success=False)
        self.assertIn("Native source role uses differ from the qualified Worker receipt", result.stderr)
        self.assertFalse(self.log.exists(), "Pack ran before source-use evidence was authenticated")

    def test_bundle_rejects_traversal_links_duplicates_extras_missing_and_corruption_before_pack(self):
        original = self.handoff / ("native-leaves-" + inputs.RIDS[0] + ".tar.gz")
        original_bytes = original.read_bytes()
        evidence = self.handoff / ("native-leaf-evidence-" + inputs.RIDS[0] + ".json")
        evidence_bytes = evidence.read_bytes()
        for mutation in ("traversal", "rooted", "drive", "backslash", "device", "symlink", "hardlink", "directory", "duplicate", "case", "extra", "missing", "corrupt"):
            with self.subTest(mutation=mutation):
                original.write_bytes(original_bytes)
                evidence.write_bytes(evidence_bytes)

                def change(entries):
                    header, data = entries[0]
                    if mutation == "missing":
                        return entries[1:]
                    if mutation == "duplicate":
                        return entries + [entries[0]]
                    if mutation == "extra":
                        extra = tarfile.TarInfo("unreviewed.bin")
                        extra.size = 1
                        return entries + [(extra, b"x")]
                    if mutation in ("symlink", "hardlink", "directory"):
                        header.type = {"symlink": tarfile.SYMTYPE, "hardlink": tarfile.LNKTYPE, "directory": tarfile.DIRTYPE}[mutation]
                        header.linkname = "../../outside" if mutation != "directory" else ""
                        header.size = 0
                        entries[0] = (header, b"")
                    elif mutation == "corrupt":
                        entries[0] = (header, bytes([data[0] ^ 1]) + data[1:])
                    else:
                        header.name = {"traversal": "../outside", "rooted": "/outside", "drive": "C:/outside", "backslash": "a\\b",
                                       "device": "NUL.txt", "case": header.name.upper()}[mutation]
                        header.pax_headers = {}
                    return entries

                self.mutate_tar(change)
                self.assemble(success=False)
                self.assertFalse(self.log.exists(), "MSBuild ran before complete transport validation")
                self.assertFalse(list(self.output.glob(".native-fanin-*")), "Rejected transport was extracted")
        self.assertFalse((self.work / "outside").exists())

    def test_qualification_sidecar_identity_and_file_closure_are_bound_before_extraction(self):
        original = self.handoff / ("native-leaves-" + inputs.RIDS[0] + ".tar.gz")
        original_bytes = original.read_bytes()
        evidence_path = self.handoff / ("native-leaf-evidence-" + inputs.RIDS[0] + ".json")
        original_run = json.loads(evidence_path.read_bytes())
        for mutation in ("sidecar", "qualification-hash", "rid", "version", "project", "role", "file"):
            with self.subTest(mutation=mutation):
                original.write_bytes(original_bytes)
                run = copy.deepcopy(original_run)
                package = run["packages"][0]
                name = package["qualification"]["path"]

                def change(entries):
                    for index, (header, data) in enumerate(entries):
                        if mutation == "sidecar" and header.name == name + ".sha256":
                            entries[index] = (header, b"f" * 64 + b"\n")
                        elif header.name == name and mutation != "sidecar":
                            doc = json.loads(data)
                            if mutation == "qualification-hash":
                                data += b" "
                            else:
                                if mutation in ("rid", "version", "project"):
                                    doc["inputs"][{"rid": "runtimeIdentifier", "version": "packageVersion", "project": "project"}[mutation]] = "wrong"
                                elif mutation == "role":
                                    doc["rolePlan"]["roles"] = []
                                else:
                                    doc["files"][0]["sha256"] = "f" * 64
                                data = inputs.compact(doc)
                                package["qualification"].update(sha256=inputs.digest(data), size=len(data))
                            header.size = len(data)
                            entries[index] = (header, data)
                    # Re-sign the outer declarations in the negative fixture; semantic mismatch must still fail.
                    if mutation not in ("sidecar", "qualification-hash"):
                        for index, (header, _) in enumerate(entries):
                            if header.name == name + ".sha256":
                                entries[index] = (header, (package["qualification"]["sha256"] + "\n").encode())
                    write(evidence_path, run)
                    return entries

                write(evidence_path, run)
                self.mutate_tar(change)
                self.assemble(success=False)
                self.assertFalse(self.log.exists())

    def test_missing_mixed_rid_and_failed_metrics_refuse_all_pack_calls(self):
        path = self.handoff / ("native-leaf-evidence-" + inputs.RIDS[-1] + ".json")
        original = path.read_bytes()
        for mutation in ("missing", "mixed", "metric", "schema2", "duplicate-json"):
            with self.subTest(mutation=mutation):
                path.write_bytes(original)
                doc = json.loads(original)
                if mutation == "missing":
                    path.unlink()
                elif mutation == "duplicate-json":
                    path.write_bytes(original.replace(b'"schemaVersion":3', b'"schemaVersion":3,"SchemaVersion":3', 1))
                else:
                    if mutation == "mixed":
                        doc["rid"] = inputs.RIDS[0]
                    elif mutation == "metric":
                        doc["packages"][0]["metrics"]["measurement"]["workerProcessCount"] = 2
                    else:
                        doc["schemaVersion"] = 2
                    write(path, doc)
                self.assemble(success=False)
                self.assertFalse(self.log.exists())

    def test_extra_fanin_inputs_and_tampered_metric_copies_refuse_pack(self):
        unexpected = self.handoff / "native-leaves-linux-musl-x64.tar.gz"
        write(unexpected, b"unselected input")
        self.assemble(success=False)
        self.assertFalse(self.log.exists())
        unexpected.unlink()
        metric = next((self.handoff / "metrics").iterdir())
        metric.write_bytes(b"changed metric")
        self.assemble(success=False)
        self.assertFalse(self.log.exists())

    def test_native_selection_and_preflight_do_not_freeze_or_build(self):
        native = self.work / "native selection checkout"
        shutil.copytree(self.template / "native checkout", native)
        app = next(row for row in family.inventory(native) if row["key"] == "0")
        with self.assertRaisesRegex(ValueError, "Expected one Browser presentation"):
            family.select_native(native, app["packageId"], inputs.RIDS[0], VERSION)
        # Use a Worker-only package for the ordinary SDK check. Maker also
        # requires the locked inspector in both native roles, covered below.
        row = next(row for row in family.inventory(native) if row["packageId"] == "younics.ai.agent.tools.files")
        baseline = native / Path(row["projectPath"]).parent / "sunder-contracts.owned.json"
        before = baseline.read_bytes()
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "producer-preflight", str(native), VERSION],
                                env=self.env, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "select-native", str(native), row["packageId"], inputs.RIDS[0], VERSION],
                                env=self.env, capture_output=True, text=True)
        self.assertEqual(result.returncode, 0, result.stderr)
        selection = Path(result.stdout.strip())
        data = selection.read_bytes()
        document = json.loads(data)
        self.assertEqual(inputs.compact(document), data)
        self.assertEqual(document, {"schemaVersion": 1, "inputs": [{"runtimeIdentifier": inputs.RIDS[0], "path": inputs.ROLE_INPUTS,
                          "sha256": inputs.digest((selection.parent / inputs.ROLE_INPUTS).read_bytes())}]})
        evidence = selection.parent / inputs.ROLE_INPUTS
        leaf = json.loads(evidence.read_bytes())
        leaf["inputs"]["externalInputs"] = file_list({"build-sdk:Sdk.props": b"props", "build-sdk:Sdk.targets": b"targets"})
        leaf["inputs"]["toolset"] = file_list({"path.dll": b"tasks"})
        write(evidence, leaf)
        write(evidence.with_name(inputs.ROLE_INPUTS + ".sha256"), (inputs.digest(evidence.read_bytes()) + "\n").encode())
        locked = {"Sdk/Sdk.props": inputs.digest(b"props"), "Sdk/Sdk.targets": inputs.digest(b"targets"),
                  "tasks/net11.0/path.dll": inputs.digest(b"tasks")}
        write(native / row["projectPath"], b'<Project Sdk="Sunder.Package.Build" />')
        with self.assertRaisesRegex(ValueError, "Missing native Build SDK qualification"):
            family.select_native(native, row["packageId"], inputs.RIDS[0], VERSION)
        family.select_native(native, row["packageId"], inputs.RIDS[0], VERSION, dict(files=locked))
        with self.assertRaisesRegex(ValueError, "locked Build SDK"):
            family.verify_build_sdk({**leaf["inputs"], "externalInputs": []}, dict(files=locked), {})
        for name in locked:
            with self.subTest(name=name), self.assertRaisesRegex(ValueError, "locked Build SDK"):
                family.select_native(native, row["packageId"], inputs.RIDS[0], VERSION,
                                     dict(files={**locked, name: inputs.digest(b"different")}))
        self.assertFalse(self.log.exists())
        self.assertEqual(baseline.read_bytes(), before)
        document = json.loads(before)
        document["contracts"] = {"api": {"contractId": "sunder.fixture.api", "current": {"state": "draft", "exposure": "public"}, "history": []}}
        write(baseline, document)
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "producer-preflight", str(native), VERSION],
                                env=self.env, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("Freeze every public owned baseline", result.stderr)
        self.assertFalse(self.log.exists())
        document["contracts"]["api"]["current"]["exposure"] = "package"
        write(baseline, document)
        with self.assertRaisesRegex(ValueError, "private-baseline-unsupported"):
            family.frozen_baselines(native, [row], VERSION)
        document["retiredPrivateContracts"] = document["contracts"]
        document["contracts"] = {}
        write(baseline, document)
        retired = baseline.read_bytes()
        family.frozen_baselines(native, [row], VERSION)
        self.assertEqual(retired, baseline.read_bytes())
        baseline.unlink()
        family.frozen_baselines(native, [row], VERSION)
        self.assertFalse(baseline.exists())
        result = subprocess.run([sys.executable, "-B", str(SCRIPT / "native-family.py"), "producer-preflight", str(native), "../invalid"],
                                env=self.env, capture_output=True, text=True)
        self.assertNotEqual(result.returncode, 0)
        self.assertIn("explicit release version", result.stderr)

    def test_maker_must_reference_and_ship_the_locked_inspector_in_both_roles(self):
        rid = inputs.RIDS[0]
        dll = "Sunder.Package.Format.dll"
        reference = "reference:Sunder.Package.Format"
        sdk = {"files": {"tasks/net11.0/" + dll: inputs.digest(b"reviewed")}}
        frame = dict(packageId=family.runtime_evidence.MAKER_ID, runtimeIdentifier=rid,
                     toolset=file_list({dll: b"reviewed"}), externalInputs=file_list({reference: b"reviewed"}))
        shared = "payload/shared/lib/" + dll
        data = {"sha256": inputs.digest(b"reviewed")}
        family.verify_build_sdk(frame, sdk, {shared: data})
        for key in ("reference", "runtime", "app"):
            with self.subTest(key=key), self.assertRaisesRegex(ValueError, "locked Build SDK inspector"):
                changed = {**frame, "externalInputs": file_list({reference: b"other"})} if key == "reference" else frame
                files = {"payload/" + role + "/" + rid + "/lib/" + dll:
                         {"sha256": inputs.digest(b"other")} if key == role else data for role in ("app", "runtime")}
                family.verify_build_sdk(changed, sdk, files)

    def test_qualified_absent_baseline_marker_preserves_exact_package_version(self):
        row = family.inventory(self.template / "native checkout")[0]
        rid = inputs.RIDS[0]
        evidence = self.template / "native checkout" / Path(row["projectPath"]).parent / "bin/Release/net11.0/sunder-targets" / rid / inputs.ROLE_INPUTS
        document = json.loads(evidence.read_bytes())
        frame = document["inputs"]
        frame["ownedBaseline"] = "baseline-absent:" + frame["ownedBaseline"]
        frame["ownedBaselineSha256"] = inputs.digest(b"")
        version = "2.0.0-beta.1+Build.7"
        self.assertEqual(version, family.identity(version, VERSIONS[1], VERSIONS[2], VERSIONS[3], VERSIONS[4])["version"])
        for text in ("2.0.0-rc.json", "2.0.0+build.json"):
            self.assertEqual(text, family.identity(text, *VERSIONS[1:])["version"])
        for invalid in ("2.0.0-01", "2.0.0+", "2.0.0+" + "x" * 251):
            with self.assertRaisesRegex(ValueError, "explicit release version"):
                family.release_version(invalid)
        frame["packageVersion"] = version
        data = inputs.compact(document)
        actual, _ = inputs.qualification(data, row["packageId"], row["projectPath"], rid, version)
        self.assertEqual(document, actual)
        with self.assertRaisesRegex(ValueError, "Mixed/stale"):
            inputs.qualification(data, row["packageId"], row["projectPath"], rid, version.lower())
        for marker, digest in (("baseline-absent:../escape.json", inputs.digest(b"")),
                               (frame["ownedBaseline"], "f" * 64), ("baseline-absent:", inputs.digest(b""))):
            frame.update(ownedBaseline=marker, ownedBaselineSha256=digest)
            with self.assertRaises(ValueError):
                inputs.qualification(inputs.compact(document), row["packageId"], row["projectPath"], rid, version)

    def test_core_failure_and_stale_source_preserve_prior_family_and_resume_without_rebuild(self):
        self.assemble()
        before = {p.name: p.read_bytes() for p in self.output.iterdir()}
        source = self.repository / "src/P0/Source.cs"
        original = source.read_bytes()
        source.write_bytes(b"// stale source\n")
        self.assemble(success=False)
        self.assertEqual(before, {p.name: p.read_bytes() for p in self.output.iterdir()})
        source.write_bytes(original)
        self.env["NATIVE_FIXTURE_CORE_FAILURE"] = "1"
        count = len(self.log.read_text().splitlines())
        self.assemble(success=False)
        self.assertEqual(len(self.log.read_text().splitlines()), count + 1, "Core failure was retried/fell back")
        self.assertEqual(before, {p.name: p.read_bytes() for p in self.output.iterdir()})
        del self.env["NATIVE_FIXTURE_CORE_FAILURE"]
        self.assemble()
        self.assertEqual(before, {p.name: p.read_bytes() for p in self.output.iterdir()})

    def test_final_verifier_rejects_rehashed_tampered_native_bytes_and_extra_archives(self):
        self.assemble()
        archive = next(self.output.glob("*.sunderpkg"))
        with zipfile.ZipFile(archive) as packed:
            files = {name: packed.read(name) for name in packed.namelist()}
        original = archive.read_bytes()
        module = next(name for name in files if name.endswith(".dll"))
        files[module] += b"changed after native test"
        zip_bytes(archive, files)
        document_path = self.output / "native-test-evidence.json"
        document = json.loads(document_path.read_bytes())
        old_document = document_path.read_bytes()
        document["finalArtifacts"] = [inputs.file_record(archive) if r["path"] == archive.name else r for r in document["finalArtifacts"]]
        write(document_path, document)
        self.verify(success=False)
        archive.write_bytes(original)
        document_path.write_bytes(old_document)
        write(self.output / "obsolete.nupkg", b"extra")
        self.verify(success=False)

    def test_final_verifier_rejects_ambiguous_shared_layers_and_changed_app_role(self):
        self.assemble()
        archive = self.output / ("younics.ai.agent." + VERSION + ".sunderpkg")
        original = archive.read_bytes()
        document_path = self.output / "native-test-evidence.json"
        document_bytes = document_path.read_bytes()
        for mutation in ("ambiguous", "app"):
            with self.subTest(mutation=mutation):
                with zipfile.ZipFile(io.BytesIO(original)) as packed:
                    files = {name: packed.read(name) for name in packed.namelist()}
                if mutation == "ambiguous":
                    files["payload/shared/lib/Common.dll"] = files["payload/runtime/shared/lib/Common.dll"]
                else:
                    manifest = json.loads(files["manifest/sunder-package.json"])
                    manifest["targets"] = [target for target in manifest["targets"] if target["role"] != "app"]
                    files["manifest/sunder-package.json"] = inputs.compact(manifest)
                zip_bytes(archive, files)
                document = json.loads(document_bytes)
                document["finalArtifacts"] = [inputs.file_record(archive) if r["path"] == archive.name else r for r in document["finalArtifacts"]]
                write(document_path, document)
                self.verify(success=False)

    def test_json_tar_and_filesystem_bounds(self):
        for data in (b"[" * 17 + b"0" + b"]" * 17, b'{"A":1,"a":2}', b"[NaN]", b"\xef\xbb\xbf{}"):
            with self.subTest(data=data), self.assertRaises(ValueError):
                inputs.parse(data)
        with self.assertRaises(ValueError):
            inputs.parse(b"[0,0,0,0]", budget=3)
        path = self.work / "oversized-pax.tar.gz"
        header = tarfile.TarInfo("pax")
        header.type, header.size = tarfile.XHDTYPE, 2 ** 30
        with gzip.open(path, "wb") as stream:
            stream.write(header.tobuf())
        with self.assertRaisesRegex(ValueError, "PAX"):
            inputs.scan_tar(path, {}, lambda *_: None)
        leaf = self.work / "linked leaf"
        leaf.mkdir()
        (leaf / "link").symlink_to(self.repository / "packages.json")
        with self.assertRaisesRegex(ValueError, "Linked"):
            inputs.tree(leaf)


if __name__ == "__main__":
    if len(sys.argv) > 1 and sys.argv[1] == "--mock-dotnet":
        mock_dotnet(sys.argv[2:])
    else:
        unittest.main(verbosity=2)
