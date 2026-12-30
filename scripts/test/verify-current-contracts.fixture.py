#!/usr/bin/env python3
"""Offline negative controls for the independent current contract verifier."""
import copy
import importlib.util
import json
from pathlib import Path, PurePosixPath, PureWindowsPath
import tempfile
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("current_contracts", Path(__file__).with_name("verify-current-contracts.py"))
verifier = importlib.util.module_from_spec(spec)
spec.loader.exec_module(verifier)
ROOT = Path(__file__).resolve().parents[2]


class CurrentContractsTests(unittest.TestCase):
    def setUp(self):
        self.expected, self.inventory = verifier.expected_inventory(ROOT)
        self.contract = next(c for c in self.expected["contracts"] if c["contractId"] == "younics.ai.agent.chat.provider")
        self.version = verifier.contract_version(self.contract, self.expected)
        self.descriptor = dict(descriptorVersion=1, schemaProfile="sunder.rpc.values.v1", contractId=self.contract["contractId"], version=self.version,
                               services={self.contract["service"]: dict(methods={m: dict(kind="server-stream" if m in self.contract["streams"] else "unary") for m in self.contract["methods"]})})

    def snapshot(self):
        raw = json.dumps(self.descriptor, separators=(",", ":"))
        return dict(contractId=self.contract["contractId"], contractVersion=self.version, exposure="public",
                    canonicalDescriptor=raw, descriptorBytes=len(raw.encode()), descriptorSha256=verifier.release.sha(raw.encode()), abiSha256="a" * 64)

    def test_complete_source_review_inventory_is_separate_from_observed_records(self):
        self.assertEqual(73, sum(len(p["providers"]) for p in self.expected["packages"]))
        self.assertFalse(any("path.migrator" in c["contractId"] for c in self.expected["contracts"]))
        self.assertFalse(any("descriptorSha256" in c for c in self.expected["contracts"]))
        self.assertEqual(35, len(self.expected["contracts"]))
        load = verifier.release.load
        changed = copy.deepcopy(self.expected)
        changed["contracts"][0]["source"] = "src/Another.Package/Contract.cs"
        for native_path in (PurePosixPath, PureWindowsPath):
            with self.subTest(native_path=native_path.__name__), patch.object(verifier, "Path", native_path):
                self.assertEqual((self.expected, self.inventory), verifier.expected_inventory(ROOT))
                with patch.object(verifier.release, "load", side_effect=lambda path: changed if path == ROOT / verifier.INVENTORY else load(path)), \
                     self.assertRaisesRegex(ValueError, "Contract source owner differs"):
                    verifier.expected_inventory(ROOT)

    def test_matching_snapshot_is_a_proposal_not_an_expectation_write(self):
        before = copy.deepcopy(self.expected)
        value = verifier.contract_record(self.snapshot(), self.contract, self.expected)
        self.assertEqual(self.contract["contractId"], value["contractId"])
        self.assertEqual(before, self.expected)

    def test_private_version_projection_preserves_reviewed_body_abi_and_public_records(self):
        reviewed = verifier.release.load(ROOT / verifier.RECORDS)
        before = copy.deepcopy(reviewed)
        package_id = "younics.ai.agent.provider.openai"
        # Private records for the same package may have been reviewed at
        # different versions. Project them to the authored versions first.
        baseline = verifier.project_reviewed_records(reviewed, self.expected)
        self.expected["packageVersions"][package_id] = "2.3.1-rc.2+Build.7"
        projected = verifier.project_reviewed_records(reviewed, self.expected)
        self.assertEqual(before, reviewed)
        for old, new in zip(baseline["contracts"], projected["contracts"]):
            if old["packageId"] != package_id or old["exposure"] != "package":
                self.assertEqual(old, new)
                continue
            self.assertEqual(old["abiSha256"], new["abiSha256"])
            self.assertNotEqual(old["descriptorSha256"], new["descriptorSha256"])
            self.assertEqual(verifier.release.sha(new["canonicalDescriptor"].encode()), new["descriptorSha256"])
            actual, expected = json.loads(new["canonicalDescriptor"]), json.loads(old["canonicalDescriptor"])
            self.assertEqual("2.3.1-rc.2+Build.7", actual.pop("version"))
            expected.pop("version")
            self.assertEqual(expected, actual)

    def test_coordinated_method_and_hash_replacement_cannot_rebase_expectations(self):
        methods = self.descriptor["services"][self.contract["service"]]["methods"]
        methods["unexpected"] = methods.pop("describe")
        with self.assertRaisesRegex(ValueError, "Method inventory"):
            verifier.contract_record(self.snapshot(), self.contract, self.expected)

    def test_stream_downgrade_is_rejected_even_with_recomputed_hash(self):
        self.descriptor["services"][self.contract["service"]]["methods"]["stream-chat"]["kind"] = "unary"
        with self.assertRaisesRegex(ValueError, "Stream inventory"):
            verifier.contract_record(self.snapshot(), self.contract, self.expected)

    def test_identity_exposure_version_and_hash_tampering_fail(self):
        for field, value in (("contractId", "unknown"), ("exposure", "package"), ("contractVersion", "99.0.0"),
                             ("descriptorBytes", 0), ("descriptorSha256", "0" * 64)):
            with self.subTest(field=field), self.assertRaises(ValueError):
                verifier.contract_record(dict(self.snapshot(), **{field: value}), self.contract, self.expected)

    def test_current_required_and_app_authority_are_explicit(self):
        agent = next(p for p in self.expected["packages"] if p["key"] == "agent")
        policies = verifier.uses(agent, self.expected)
        self.assertEqual(16, sum(role == "runtime" for role, _ in policies))
        self.assertEqual(5, sum(role == "app" for role, _ in policies))
        self.assertEqual({"younics.ai.agent.behavior.loop", "younics.ai.agent.run.control", "younics.ai.agent.runtime.catalog"},
                         {cid for (role, cid), (required, _) in policies.items() if role == "runtime" and required})
        web = next(p for p in self.expected["packages"] if p["key"] == "agent-tools-web")
        self.assertEqual({("runtime", "younics.ai.agent.execution.target"): (False, ["discover"])}, verifier.uses(web, self.expected))
        maker = next(p for p in self.expected["packages"] if p["key"] == "agent-builder")
        maker_policies = verifier.uses(maker, self.expected)
        self.assertEqual({("runtime", "younics.ai.agent.execution.target"): (False, ["discover", "invoke"])},
                         {key: policy for key, policy in maker_policies.items() if key[0] == "runtime"})
        self.assertEqual({("app", "younics.sunder.package.maker.runtime"): (True, ["discover", "invoke"])},
                         {key: policy for key, policy in maker_policies.items() if key[0] == "app"})

    def test_duplicate_and_case_colliding_inputs_fail(self):
        with self.assertRaises(ValueError): verifier.index([{"id": "a"}, {"id": "a"}], "id")
        with self.assertRaises(ValueError): verifier.release.decode(b'{"contracts":[],"Contracts":[]}')

    def test_manifest_authority_actions_imports_and_caps_are_independent_expectations(self):
        package = next(p for p in self.expected["packages"] if p["key"] == "agent-tools-web")
        tool, target = "younics.ai.agent.tool.source", "younics.ai.agent.execution.target"
        contracts = {contract["contractId"]: contract for contract in self.expected["contracts"]}
        manifest = dict(id=package["packageId"], version=verifier.package_version(package["packageId"], self.expected),
                        contractBundles=[dict(contractId=cid, authorityId=verifier.AGENT, authorityKind="package", source="imported",
                                              exposure="public", version=verifier.contract_version(contracts[cid], self.expected), descriptorSha256="a" * 64, abiSha256="b" * 64) for cid in (tool, target)],
                        provides=[dict(providerId="web.tools", contractId=tool, role="runtime", audience="public", contractVersion=verifier.contract_version(contracts[tool], self.expected),
                                       descriptorSha256="a" * 64, abiSha256="b" * 64)],
                        usesContracts=[dict(role="runtime", contractId=target, required=False, actions=["discover"], contractVersion=verifier.contract_version(contracts[target], self.expected), abiSha256="b" * 64)],
                        dependsOn=[dict(packageId=verifier.AGENT, versionRange=">=2.0.0 <3.0.0", presence="required")],
                        providerImports=[dict(packageId=verifier.AGENT, contractId=tool)],
                        manifestVersion=1, targets=[dict(role="runtime", rid="osx-arm64", kind="worker",
                                                        requiredHostCapabilities=self.inventory["capabilities"][package["packageId"]])])
        verifier.verify_manifest(manifest, package, self.expected, self.inventory)
        changes = [
            lambda m: m["provides"][0].update(audience="owner"),
            lambda m: m["contractBundles"][0].update(authorityId="other.owner"),
            lambda m: m["usesContracts"][0].update(actions=["discover", "invoke"]),
            lambda m: m["usesContracts"][0].update(required=True),
            lambda m: m["providerImports"].clear(),
            lambda m: m["dependsOn"][0].update(presence="optional"),
            lambda m: m["targets"][0].update(role="app"),
            lambda m: m["targets"][0]["requiredHostCapabilities"].append("extra-capability"),
        ]
        for change in changes:
            bad = copy.deepcopy(manifest)
            change(bad)
            with self.assertRaises(ValueError): verifier.verify_manifest(bad, package, self.expected, self.inventory)

    def test_maker_optional_dependency_api_and_provider_presence_cannot_be_promoted_to_required(self):
        package = next(p for p in self.expected["packages"] if p["key"] == "agent-builder")
        policies = verifier.uses(package, self.expected)
        contracts = {c["contractId"]: c for c in self.expected["contracts"]}
        ids = {cid for _, cid in policies} | set(package["providers"].values())
        manifest = dict(id=package["packageId"], version=verifier.package_version(package["packageId"], self.expected),
                        contractBundles=[dict(contractId=cid, authorityId=contracts[cid]["packageId"], authorityKind="package",
                                              source="owned" if contracts[cid]["packageId"] == package["packageId"] else "imported",
                                              exposure=contracts[cid]["exposure"], version=verifier.contract_version(contracts[cid], self.expected),
                                              descriptorSha256="a" * 64, abiSha256="b" * 64) for cid in sorted(ids)],
                        provides=[dict(providerId=pid, contractId=cid, role="runtime", audience="owner" if cid.endswith("maker.runtime") else "public",
                                       contractVersion=verifier.contract_version(contracts[cid], self.expected), descriptorSha256="a" * 64, abiSha256="b" * 64)
                                  for pid, cid in package["providers"].items()],
                        usesContracts=[dict(role=role, contractId=cid, required=required, actions=actions,
                                            contractVersion=verifier.contract_version(contracts[cid], self.expected), abiSha256="b" * 64)
                                       for (role, cid), (required, actions) in policies.items()],
                        dependsOn=[dict(packageId=verifier.AGENT, versionRange=">=2.0.0 <3.0.0", presence="optional")],
                        packageApiImports=[dict(packageId=verifier.AGENT, presence="optional", selection="contracts",
                                                bundleRefs=[dict(contractId=cid) for cid in package["selectedContracts"]],
                                                useRefs=[dict(role="runtime", contractId=cid) for cid in package["selectedContracts"]])],
                        providerImports=[dict(packageId=verifier.AGENT, contractId=cid, presence="optional") for cid in package["providers"].values() if contracts[cid]["exposure"] == "public"],
                        manifestVersion=2, targets=[
                            dict(role="app", rid="osx-arm64", kind="avalonia", sdkVersion="1.4.0",
                                 requiredHostCapabilities=["rpc.v1", "rpc.consumer-requirements.v1"]),
                            dict(role="runtime", rid="osx-arm64", kind="worker",
                                 requiredHostCapabilities=self.inventory["capabilities"][package["packageId"]]),
                            dict(role="app", rid="browser-wasm", kind="browser", sdkVersion="1.4.0", entryPoint="index.html",
                                 views=[dict(viewId=package["packageId"] + ".projects", displayName="Projects",
                                             route="/" + package["packageId"] + ".projects", defaultPlacement="middle", showInHotbar=True)],
                                 browserAccess=dict(rpcMethods=[], settings=[]),
                                 requiredHostCapabilities=["browser-bridge.v1", "core.v1", "rpc.consumer-requirements.v1", "rpc.v1", "views.v1"])])
        verifier.verify_manifest(manifest, package, self.expected, self.inventory)
        for change in (lambda m: m.update(manifestVersion=1), lambda m: m["targets"].pop(),
                       lambda m: m["targets"].append(m["targets"][-1]),
                       lambda m: m["targets"][-1].update(targetFramework="net11.0"),
                       lambda m: m["targets"][-1]["requiredHostCapabilities"].append("worker-protocol.v2"),
                       lambda m: m["targets"][0]["requiredHostCapabilities"].remove("rpc.consumer-requirements.v1"),
                       lambda m: m["targets"][1].update(browserAccess={}),
                       lambda m: m["targets"][0]["requiredHostCapabilities"].append("package-api.selection.v1"),
                       lambda m: m["packageApiImports"][0].pop("selection"),
                       lambda m: m["packageApiImports"][0]["useRefs"].append(dict(role="runtime", contractId="younics.ai.agent.tool.source"))):
            bad = copy.deepcopy(manifest)
            change(bad)
            with self.assertRaises(ValueError): verifier.verify_manifest(bad, package, self.expected, self.inventory)
        for section in ("dependsOn", "packageApiImports", "providerImports"):
            with self.subTest(section=section):
                bad = copy.deepcopy(manifest)
                bad[section][0]["presence"] = "required"
                with self.assertRaises(ValueError): verifier.verify_manifest(bad, package, self.expected, self.inventory)

    def test_missing_family_or_stale_inventory_evidence_fails_before_artifacts(self):
        for inventory_hash in ("0" * 64, verifier.release.file_sha(ROOT / verifier.INVENTORY)):
            with tempfile.TemporaryDirectory() as directory:
                evidence = Path(directory) / "evidence.json"
                evidence.write_text(json.dumps(dict(schemaVersion=1, scope="local-unpublished-current-RID", inventorySha256=inventory_hash, packages=[])))
                with self.assertRaises(ValueError): verifier.propose(ROOT, evidence, self.expected, self.inventory)

    def test_qualification_source_paths_cannot_follow_links_or_escape(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            (root / "real").write_text("source")
            (root / "link").symlink_to(root / "real")
            for name in ("../real", "link"):
                with self.assertRaises(ValueError): verifier.release.source_file(root, name)

    def test_qualified_source_selection_uses_pinned_lock_without_changing_reviewed_intent(self):
        package = next(p for p in self.expected["packages"] if p["key"] == "agent-execution-local")
        reviewed = verifier.release.load(ROOT / Path(package["projectPath"]).parent / "sunder-contracts.lock.json")
        original = reviewed["packageArtifacts"][verifier.AGENT]
        # Model a published selection even when the current lock is local.
        original["registryOrigin"] = "https://registry.test/"
        # Exercise an older inventory with the same reviewed provider closure.
        for contract_id in (verifier.COMMANDS, verifier.SUBMISSIONS):
            original["contracts"].pop(contract_id)
        original["publicContractCount"] = len(original["contracts"])
        current = dict(state="release-frozen", exposure="public", contractVersion="1.0.0", descriptorBytes=3000,
                       descriptorSha256="c" * 64, abiSha256="d" * 64)
        reviews = {}
        additions = []
        for contract_id, model_type in [(verifier.COMMANDS, "AgentCommandTicket"), (verifier.SUBMISSIONS, "AgentSubmissionStatus")]:
            source_model = dict(models={model_type: model_type}, serviceReferences={})
            source_projection = json.dumps(dict(modelProjection=source_model))
            additions.append(dict(contractId=contract_id, contractVersion="1.0.0",
                                  descriptorSha256=current["descriptorSha256"], abiSha256=current["abiSha256"], modelProjection=source_model))
            reviews[contract_id] = dict(contractId=contract_id, current=current, projectionReviews=[dict(
                contractVersion="1.0.0", descriptorSha256=current["descriptorSha256"], abiSha256=current["abiSha256"],
                canonicalProjection=source_projection, projectionSha256=verifier.release.sha(source_projection.encode()))])

        def projection(version, extra):
            contracts = extra + [dict(contractId="younics.ai.agent.workspace.editor")]
            return json.dumps(dict(packageId=verifier.AGENT, packageVersion=version, contracts=contracts), indent=2).encode()
        old_model = projection(original["selectedPackageVersion"], [])
        original.update(modelProjectionBytes=len(old_model), modelProjectionSha256=verifier.release.sha(old_model))
        owner = dict(selectedPackageVersion="2.2.0", selectedPackageContentIdentity="f" * 64,
                      publicInventorySha256="e" * 64, publicContractCount=original["publicContractCount"] + 2)
        model = projection(owner["selectedPackageVersion"], additions)
        selected = copy.deepcopy(reviewed)
        artifact = selected["packageArtifacts"][verifier.AGENT]
        del artifact["registryOrigin"]
        artifact.update(owner, modelProjectionBytes=len(model), modelProjectionSha256=verifier.release.sha(model))
        for contract_id in reviews:
            artifact["contracts"][contract_id] = dict(artifactSource="owned", authorityKind="package", authorityId=verifier.AGENT,
                resolvedContractVersion="1.0.0", descriptorBytes=3000, descriptorSha256="c"*64, abiSha256="d"*64, etag='"' + "c"*64 + '"')
        for contract in artifact["contracts"].values():
            if contract["authorityKind"] == "package" and contract["authorityId"] == verifier.AGENT:
                contract["selectedAuthorityRelease"] = owner["selectedPackageVersion"]
                contract["selectedAuthorityContentIdentity"] = artifact["selectedPackageContentIdentity"]
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            authored = root / Path(package["projectPath"]).parent / "sunder-contracts.lock.json"
            authored.parent.mkdir(parents=True)
            authored.write_text(json.dumps(reviewed))
            qualified = authored.parent / "obj/qualified/sunder-contracts.lock.json"
            qualified.parent.mkdir(parents=True)

            def frame(value):
                qualified.write_text(json.dumps(value))
                return dict(contractLock=qualified.relative_to(root / "src").as_posix(),
                            contractLockSha256=verifier.release.file_sha(qualified))

            evidence = frame(selected)
            before = authored.read_bytes()
            for native_path in (PurePosixPath, PureWindowsPath):
                with self.subTest(native_path=native_path.__name__), patch.object(verifier, "Path", native_path):
                    self.assertEqual(selected, verifier.qualified_contract_lock(root, evidence, package, owner, model, reviews))
            with self.assertRaisesRegex(ValueError, "bytes differ"):
                verifier.qualified_contract_lock(root, dict(evidence, contractLockSha256="0" * 64), package, owner, model, reviews)
            with self.assertRaisesRegex(ValueError, "reviewed body"):
                verifier.qualified_contract_lock(root, evidence, package, owner, model.replace(b"workspace.editor", b"workspace.other"), reviews)
            for contract_id, changed in [(verifier.COMMANDS, b"AgentCommandTicket"), (verifier.SUBMISSIONS, b"AgentSubmissionStatus")]:
                with self.subTest(contract=contract_id), self.assertRaisesRegex(ValueError, "reviewed model projection for " + contract_id):
                    verifier.qualified_contract_lock(root, evidence, package, owner, model.replace(changed, b"UnreviewedModel"), reviews)
            changes = [
                lambda value: value["packageImports"].update(unreviewed=dict(consumerRoles=["app"])),
                lambda value: value["providerImports"].clear(),
                lambda value: value["providerImports"]["executionCommands"].update(contractId="younics.ai.agent.execution.target"),
                lambda value: value["platformImports"].update(unreviewed={}),
                lambda value: value["packageArtifacts"][verifier.AGENT].update(selectedPackageVersion="99.0.0"),
                lambda value: value["packageArtifacts"][verifier.AGENT].update(publicInventorySha256="a" * 64),
                lambda value: value["packageArtifacts"][verifier.AGENT].update(selectedPackageContentIdentity="a" * 64),
                lambda value: value["packageArtifacts"][verifier.AGENT].update(registryOrigin="https://unreviewed.invalid/"),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"].pop("younics.ai.agent.execution.target"),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"].pop(verifier.COMMANDS),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"][verifier.COMMANDS].update(descriptorBytes=4),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"].pop(verifier.SUBMISSIONS),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"][verifier.SUBMISSIONS].update(descriptorBytes=4),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"]["younics.ai.agent.execution.target"].update(abiSha256="0" * 64),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"]["younics.ai.agent.execution.target"].update(selectedAuthorityContentIdentity="0" * 64),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"]["sunder.stack.contributor"].update(selectedAuthorityContentIdentity="0" * 64),
                lambda value: value["packageArtifacts"][verifier.AGENT]["contracts"]["sunder.stack.contributor"].update(selectedAuthorityRelease="2.1.0"),
            ]
            for change in changes:
                bad = copy.deepcopy(selected)
                change(bad)
                with self.subTest(change=changes.index(change)), self.assertRaises(ValueError):
                    verifier.qualified_contract_lock(root, frame(bad), package, owner, model, reviews)
            self.assertEqual(before, authored.read_bytes())

    def test_private_baseline_absence_requires_core_marker_and_rejects_reappearance(self):
        with tempfile.TemporaryDirectory() as directory:
            root = Path(directory)
            relative = "sunder-contracts.owned.json"
            marker = dict(path="baseline-absent:" + relative, bytes=0, sha256=verifier.release.sha(b""))
            frame = dict(ownedBaseline=relative, ownedBaselineSha256=verifier.release.sha(b""), externalInputs=[marker])
            self.assertIsNone(verifier.release.qualified_owned_baseline(root, frame))
            for changes in (dict(externalInputs=[]), dict(ownedBaselineSha256="0" * 64), dict(externalInputs=[marker, marker])):
                with self.assertRaises(ValueError): verifier.release.qualified_owned_baseline(root, dict(frame, **changes))
            (root / relative).write_text("{}")
            with self.assertRaisesRegex(ValueError, "appeared"): verifier.release.qualified_owned_baseline(root, frame)


if __name__ == "__main__":
    unittest.main()
