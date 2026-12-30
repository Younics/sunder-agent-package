"""Recover the same approved producer on a later protected release controller."""
import copy
import os
from pathlib import Path
from types import SimpleNamespace
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "scripts/release"))
import agent_pipeline as pipeline
import agent_release as r
import agent_staged_source as staged
import native_runtime_evidence as native
import package_release


class StagedSourceTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.directory = Path(temp.name).resolve()
        self.producer, self.controller = "a" * 40, "b" * 40
        package = "younics.ai.agent"
        self.plan = dict(schemaVersion=3, artifactSourceCommit=self.producer, releasePackage=package,
                         packages=[dict(packageId=package, version="3.1.2", tag="agent/v3.1.2", selected=True)])
        self.info = dict(id=12, tag_name="agent/v3.1.2", target_commitish=self.producer, assets=[
            dict(name=name, id=index+1, size=len(name), state="uploaded", digest="sha256:" + r.sha(name.encode()))
            for index, name in enumerate(sorted(staged.primary(self.plan)))])

    def test_binding_pins_original_asset_ids_and_release_but_allows_later_receipts(self):
        before = staged.fingerprint(self.info, self.plan, self.controller)
        self.info["assets"].append(dict(name=r.PUBLICATIONS))
        self.assertEqual(before, staged.fingerprint(self.info, self.plan, self.controller))
        for mutate in (lambda i: i.update(id=77), lambda i: i["assets"][0].update(id=99)):
            info = copy.deepcopy(self.info); mutate(info)
            with patch.dict(os.environ, GITHUB_SHA=self.controller, SUNDER_STAGED_INPUTS_SHA256=before), self.assertRaises(r.Invalid):
                pipeline.require_staged_binding(info, self.plan)
        self.info["assets"].pop(0)
        with self.assertRaises(r.Invalid):
            staged.fingerprint(self.info, self.plan, self.controller)

    def test_qualification_is_the_successful_producer_job_even_after_a_failed_run_or_retry(self):
        package = self.plan["releasePackage"]
        repo = dict(id=17, full_name=staged.selection.REPOSITORY)
        run = dict(id=23, repository=repo, head_repository=repo, head_sha=self.producer, head_branch="main",
                   path=staged.publication.WORKFLOW, event="push", status="completed", conclusion="failure",
                   run_started_at="10", run_attempt=1)
        job = dict(id=29, name="Main Agent / Verify six native receipts", status="completed", conclusion="success",
                   started_at="11", completed_at="13", run_id=23, run_attempt=1, head_sha=self.producer)
        artifact = dict(id=31, name=f"qualified-{package}-1", expired=False, size_in_bytes=20, created_at="12",
                        digest="sha256:" + "d"*64, workflow_run=dict(id=23, repository_id=17, head_repository_id=17,
                                                                     head_branch="main", head_sha=self.producer))
        with patch.dict(os.environ, GITHUB_REPOSITORY_ID="17"), patch.object(staged.hosted, "api_json", return_value=run):
            for jobs, artifacts, succeeds in (([job], [artifact], True), ([], [artifact], False),
                    ([job], [artifact, dict(artifact, id=32)], False),
                    ([dict(job, conclusion="failure")], [artifact], False),
                    ([dict(job, head_sha=self.controller)], [artifact], False),
                    ([job], [dict(artifact, created_at="14")], False), ([job], [dict(artifact, expired=True)], False)):
                with patch.object(staged.hosted, "entries", side_effect=[[dict(run, run_attempt=2)], artifacts]), \
                        patch.object(staged.hosted, "attempt_jobs", return_value=jobs):
                    if succeeds:
                        result = staged.qualification(self.producer, package)
                        self.assertEqual((23, 1, 29, 31), tuple(result[k] for k in ("runId", "runAttempt", "jobId", "artifactId")))
                    else:
                        with self.assertRaises(ValueError):
                            staged.qualification(self.producer, package)
        retry = dict(run, run_attempt=2, run_started_at="20")
        retry_job = dict(job, id=30, run_attempt=2, started_at="21", completed_at="23")
        retry_artifact = dict(artifact, id=32, name=f"qualified-{package}-2", created_at="22")
        with patch.dict(os.environ, GITHUB_REPOSITORY_ID="17"), \
                patch.object(staged.hosted, "entries", side_effect=[[retry], [artifact, retry_artifact]]), \
                patch.object(staged.hosted, "api_json", side_effect=[run, retry]), \
                patch.object(staged.hosted, "attempt_jobs", side_effect=[[dict(job, conclusion="failure")], [retry_job]]):
            result = staged.qualification(self.producer, package)
        self.assertEqual((23, 2, 30, 32), tuple(result[key] for key in ("runId", "runAttempt", "jobId", "artifactId")))

    def test_interrupted_draft_reads_plan_and_all_payloads_from_the_original_artifact(self):
        context = self.directory / "context"
        info = dict(self.info, draft=True, assets=[])
        package = self.plan["releasePackage"]
        archive = self.directory / "transport.zip"
        with ZipFile(archive, "w") as z:
            for name in staged.qualified_files(self.plan):
                z.writestr(name, r.canonical(self.plan) if name == staged.selection.PLAN else name.encode())
        record = dict(artifactId=5, size=archive.stat().st_size, zipSha256=r.file_sha(archive))
        with patch.object(staged.publication, "GitHubRelease") as store, patch.object(staged.publication, "remote_tag"), \
             patch.object(staged, "qualification", return_value=record), patch.object(staged, "checkout", return_value=ROOT), \
             patch.object(staged.hosted, "download", side_effect=lambda _, path: path.write_bytes(archive.read_bytes())), \
             patch.object(staged.selection, "validate") as validate:
            store.return_value.get.return_value = info
            store.return_value.api.return_value = dict(status="ahead", merge_base_commit=dict(sha=self.producer))
            plan = staged.original_draft(ROOT, self.controller, info, package, context)
            validate.assert_called_once_with(plan, ROOT, self.producer)
            self.assertEqual(self.plan, plan)
        release = self.directory / "release"
        release.mkdir()
        self.assertEqual(info["id"], staged.unpack(context, release, plan)["releaseId"])
        self.assertEqual({p.name for p in release.iterdir()}, staged.qualified_files(plan) - {staged.selection.PLAN})
        (context/"qualified.zip").write_bytes(b"another archive")
        with self.assertRaisesRegex(ValueError, "ZIP digest"):
            staged.unpack(context, release, plan)

    def test_cross_source_staging_cannot_create_a_new_tag_or_assume_an_incomplete_draft_is_complete(self):
        with patch.dict(os.environ, GITHUB_SHA=self.controller), patch.object(pipeline, "source_guard"), \
             patch.object(pipeline.selection, "retain") as retain, patch.object(pipeline, "stores") as stores:
            with self.assertRaisesRegex(r.Invalid, "complete original draft"):
                pipeline.recover(None, self.directory, self.plan, resume_staging=True)
            with self.assertRaisesRegex(r.Invalid, "original source can stage"):
                pipeline.stage(None, self.directory, self.plan, family={})
            retain.assert_not_called(); stores.assert_not_called()

    def test_recovery_uses_clean_tagged_source_independently_of_later_controller_changes(self):
        current = self.directory/"control"; current.mkdir()
        original = self.directory/"sunder-agent-producer"
        def git(root,*cmd):return subprocess.check_output(["git","-C",str(root),*cmd],text=True,stderr=subprocess.DEVNULL).strip()
        git(current,"init","-q");git(current,"config","user.name","Fixture");git(current,"config","user.email","fixture@example.invalid")
        (current/"worker").write_text("original");git(current,"add",".");git(current,"commit","-qm","producer")
        self.plan["artifactSourceCommit"] = git(current,"rev-parse","HEAD")
        git(current,"worktree","add","-q","--detach",str(original),"HEAD")
        (current/"worker").write_text("new version");git(current,"add",".");git(current,"commit","-qm","later work")
        with patch.dict(os.environ, GITHUB_SHA=git(current,"rev-parse","HEAD")):
            self.assertEqual(original, staged.checkout(current, self.plan))
            (original/"worker").write_text("dirty")
            with self.assertRaises(r.Invalid):
                staged.checkout(current, self.plan)

    def test_recovered_install_uses_controller_after_authenticating_the_producer(self):
        import bash_runtime
        context = self.directory/"context"
        context.mkdir()
        self.plan["registryOrigin"] = "https://registry.example"
        (context/"release-plan.json").write_bytes(r.canonical(self.plan))
        (self.directory/"artifacts/release").mkdir(parents=True)
        package = self.plan["releasePackage"]
        args = SimpleNamespace(action="installed", context=context, package=package, rid="linux-arm64",
                               plan_sha256=r.file_sha(context/"release-plan.json"))
        producer = self.directory/"producer"
        expected = bash_runtime.command(self.directory / "scripts/release/run-native-runtime-smoke.sh",
                                        self.directory / "artifacts/release",
                                        self.directory / "artifacts/installed-metrics/linux-arm64", "published", package)
        with patch.dict(os.environ), patch.object(package_release, "ROOT", self.directory), \
             patch.object(package_release.ci, "head", return_value=self.controller), \
             patch.object(pipeline, "source_guard", return_value=producer) as guard, \
             patch.object(package_release.subprocess, "run") as run, patch.object(native, "export_installed") as export:
            package_release.main(args)
        guard.assert_called_once_with(None, self.plan)
        run.assert_called_once()
        self.assertEqual(self.directory, run.call_args.kwargs["cwd"])
        self.assertEqual(expected, run.call_args.args[0])
        self.assertEqual(self.plan["registryOrigin"], run.call_args.kwargs["env"]["SUNDER_AGENT_NATIVE_REGISTRY_ORIGIN"])
        export.assert_called_once()

    def test_native_release_forwards_the_producers_digest_to_both_manifest_readers(self):
        context = self.directory / "context"
        deps = context / "inputs"
        deps.mkdir(parents=True)
        manifest = deps / package_release.inputs.MANIFEST
        manifest.write_bytes(b"{}\n")
        plan = context / staged.selection.PLAN
        plan.write_bytes(r.canonical(self.plan))
        args = SimpleNamespace(context=context, package=self.plan["releasePackage"], rid="osx-arm64",
                               plan_sha256=r.file_sha(plan), inputs_sha256=r.file_sha(manifest))
        for action, command in (("leaf", "validate"), ("compose", "prepare")):
            args.action = action
            with self.subTest(action=action), patch.dict(os.environ, RUNNER_TEMP=str(self.directory), INPUTS_SHA256="0" * 64), \
                 patch.object(package_release.ci, "head", return_value=self.producer), patch.object(staged.selection, "validate"), \
                 patch.object(package_release.subprocess, "run", side_effect=InterruptedError) as run:
                # Stop at the first child process; no archive should be built in this fixture.
                with self.assertRaises(InterruptedError):
                    package_release.main(args)
                self.assertIn(command, run.call_args.args[0])
                self.assertEqual(args.inputs_sha256, run.call_args.kwargs.get("env", os.environ).get("INPUTS_SHA256"))
                self.assertEqual("0" * 64, os.environ["INPUTS_SHA256"])

    def test_prepared_release_context_contains_retained_producers_contract_records(self):
        source = self.directory / "source"
        reviewed = source / "compatibility"
        reviewed.mkdir(parents=True)
        inventory = reviewed / "agent-current-inventory.json"
        inventory.write_bytes(b'{"schemaVersion":1}')
        records = reviewed / "agent-current-contracts.json"
        original = r.canonical(dict(schemaVersion=1, inventorySha256=r.file_sha(inventory), contracts=[]))
        records.write_bytes(original)
        subprocess.run(["git", "init", "-q"], cwd=source, check=True)
        subprocess.run(["git", "add", "compatibility"], cwd=source, check=True)
        subprocess.run(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.invalid",
                        "commit", "-qm", "producer records"], cwd=source, check=True)
        producer = package_release.ci.head(source)
        records.write_bytes(b"different controller records")

        context = self.directory / "context"
        retained = context / "retained"
        retained.mkdir(parents=True)
        deps = context / "inputs"
        deps.mkdir()
        (deps / package_release.inputs.MANIFEST).write_bytes(b"{}")
        package, version = "example.dependency", "2.1.0"
        archive_bytes = b"archive"
        archive = dict(name="example.dependency.2.1.0.sunderpkg", size=len(archive_bytes), sha256=r.sha(archive_bytes))
        (deps / archive["name"]).write_bytes(archive_bytes)
        evidence = r.canonical(dict(agentCommit=producer, packageVersions={package: version},
            finalArtifacts=[dict(path=archive["name"], size=archive["size"], sha256=archive["sha256"])]))
        locator = dict(size=len(evidence), sha256=r.sha(evidence))
        path = retained / staged.selection.evidence_name(locator)
        path.write_bytes(evidence)
        row = dict(packageId=package, selected=False, version=version, retainedArchive=archive, retainedEvidence=locator)
        selected, = self.plan["packages"]
        plan = dict(self.plan, artifactSourceCommit=producer,
                    packages=[dict(selected, retainedArchive=None, retainedEvidence=None), row])
        plan_path = context / staged.selection.PLAN
        plan_path.write_bytes(r.canonical(plan))
        args = SimpleNamespace(action="inputs", context=context, package=plan["releasePackage"],
                               plan_sha256=r.file_sha(plan_path), rid=None)
        with patch.dict(os.environ), patch.object(package_release, "ROOT", source), \
             patch.object(package_release, "output"), patch.object(package_release.ci, "test_dependency_scope"), \
             patch.object(package_release.inputs, "fetch"), patch.object(staged.selection, "validate"), \
             patch.object(staged.selection, "evaluated_packages"), patch.object(staged.selection, "retain"):
            package_release.main(args)
        self.assertEqual(original, (retained / f"contract-records-{locator['sha256']}.json").read_bytes())
        self.assertEqual(inventory.read_bytes(), (retained / f"contract-inventory-{locator['sha256']}.json").read_bytes())
        with patch.object(package_release, "ROOT", source):
            row["retainedArchive"] = dict(archive, sha256="b" * 64)
            with self.assertRaisesRegex(r.Invalid, "original producer"):
                package_release.prepare_retained_contract_records(plan, retained)
            path.write_bytes(evidence + b"\n")
            with self.assertRaisesRegex(r.Invalid, "Retained native evidence changed"):
                package_release.prepare_retained_contract_records(plan, retained)

    def test_publication_credential_check_never_prints_a_value_or_contacts_hub(self):
        script=ROOT/"scripts/release/publish-registry-package.sh"
        import bash_runtime
        for value,expected in (("",1),("wrong-format",1),("sunder_pub_v1_"+"X"*43,0)):
            process=subprocess.run(bash_runtime.command(script,"--check-credential"),capture_output=True,text=True,
                                   env={**os.environ,"SUNDER_REGISTRY_API_KEY":value},timeout=5)
            self.assertEqual(expected,process.returncode)
            if value:self.assertNotIn(value,process.stderr+process.stdout)

    def test_hub_writer_recovers_github_release_bytes_before_publication(self):
        callee=(ROOT/".github/workflows/sunder-package-ship.yml").read_text()
        stage=callee.split("\n  stage:\n",1)[1].split("\n  publish:\n",1)[0]
        self.assertIn("agent_pipeline.py stage",stage)
        publish=callee.split("\n  publish:\n",1)[1]
        self.assertIn("needs: [prepare, stage]",publish)
        self.assertLess(publish.index("--check-credential"),publish.index("agent_pipeline.py publish"))
        self.assertLess(publish.index("agent_pipeline.py recover"),publish.index("agent_pipeline.py publish"))
        self.assertNotIn("secrets.SUNDER_REGISTRY_API_KEY",callee.split("\n  publish:\n",1)[0])
        self.assertLess(publish.index("agent_pipeline.py publish"),publish.index("name: hub-ready-"))


if __name__ == "__main__": unittest.main()
