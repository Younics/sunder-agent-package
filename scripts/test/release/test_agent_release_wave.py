"""Exercise the approval and per-package job/artifact joins without publishing."""
import copy
import os
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[3]
sys.path.insert(0, str(ROOT / "scripts/release"))
import agent_release as r
import agent_release_wave as wave
import agent_selection as selection


class ReleaseWaveTests(unittest.TestCase):
    def setUp(self):
        temporary = tempfile.TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.context = Path(temporary.name)
        self.source = "a" * 40
        self.hub = "https://hub.sunderapp.io"
        self.owner = selection.OWNER
        self.extension = "younics.ai.agent.tools.web"
        self.env = dict(GITHUB_RUN_ID="12", GITHUB_REPOSITORY_ID="34", GITHUB_SHA=self.source, GITHUB_EVENT_NAME="workflow_dispatch",
                        REGISTRY_API_URL=self.hub, PACKAGE=self.owner, GITHUB_ENV=str(self.context / "env"),
                        GITHUB_OUTPUT=str(self.context / "outputs"), GITHUB_STEP_SUMMARY=str(self.context / "summary"))
        environment = patch.dict(os.environ, self.env)
        environment.start()
        self.addCleanup(environment.stop)
        self.rows = r.inventory(ROOT)["packages"]
        self.scope = selection.release_scope(self.rows, [])

    def test_push_does_not_resume_unrelated_drafts_or_release_unchanged_unpublished_versions(self):
        event = self.context / "push.json"
        event.write_bytes(r.canonical(dict(before="b" * 40)))
        changed, unchanged = self.rows[:2]
        rows = [dict(changed, version="2.0.0"), dict(unchanged, version="1.0.0")]
        draft = dict(tag_name=unchanged["key"] + "/v1.0.0", draft=True, target_commitish="c" * 40)
        def previous(args, **kwargs):
            self.assertTrue(args[-1].startswith("b" * 40 + ":"))
            if args[-1].endswith(":packages.json"):
                return r.canonical(dict(packages=rows))
            return b"<Project><PropertyGroup><Version>1.0.0</Version></PropertyGroup></Project>"
        with patch.dict(os.environ, dict(GITHUB_EVENT_NAME="push", GITHUB_EVENT_PATH=str(event))), \
             patch.object(r, "inventory", return_value=dict(packages=rows)), \
             patch.object(selection.subprocess, "check_output", side_effect=previous), \
             patch.object(selection, "releases", return_value=[draft]) as releases, \
             patch.object(sys, "argv", ["agent_selection", "dispatch"]):
            selection.main()
            outputs = dict(line.split("=", 1) for line in (self.context / "outputs").read_text().splitlines())
            self.assertEqual([changed["packageId"]], list(r.decode(outputs["plan"].encode())["packages"]))
            rows[0]["version"] = "0.9.0"
            selection.main()
            releases.assert_called_once()
            self.assertIn('"packages":{}', (self.context / "outputs").read_text())

    def test_dispatch_displays_exact_scope_before_review_and_skips_completed_versions(self):
        published = [dict(tag_name=row["key"] + "/v" + row["version"], draft=False, prerelease=False) for row in self.rows]
        earlier = "d" * 40
        mixed = [dict(item, draft=True, target_commitish=earlier) if row["packageId"] == self.extension else item
                 for item, row in zip(published, self.rows) if row["packageId"] != self.owner]
        for remote, expected in ((published, {}), (mixed, {self.owner: self.source, self.extension: earlier})):
            with self.subTest(remote=len(remote)), patch.object(selection, "releases", return_value=remote), \
                 patch.object(sys, "argv", ["agent_selection", "dispatch", "--plan", str(self.context / "cutover")]):
                selection.main()
                outputs = dict(line.split("=", 1) for line in (self.context / "outputs").read_text().splitlines())
                plan = r.decode(outputs["plan"].encode())
                self.assertEqual(r.sha(r.canonical(plan)), outputs["plan_sha"])
                self.assertEqual(expected, {p: item["source"] for p, item in plan["packages"].items()})
                summary = (self.context / "summary").read_text()
                for value in (self.hub, self.source, *expected.values()):
                    self.assertIn(value, summary)
                for package, item in plan["packages"].items():
                    self.assertIn(f"`{package}@{item['version']}`", summary)
                self.assertEqual(not expected, "No approval" in summary)
                self.assertEqual(str(bool(expected)).lower(), outputs["owner"])
                self.assertEqual(sorted(set(expected) - {self.owner}), r.decode(outputs["extensions"].encode()))
                (self.context / "summary").unlink()
                (self.context / "outputs").unlink()

    def test_handoff_cannot_change_reviewed_run_hub_source_subject_or_version(self):
        with patch.object(selection, "registry_version", return_value=None), patch.object(selection.inputs, "gh_json", return_value=[]):
            plan, _ = selection.package_plan(ROOT, self.source, self.hub, self.owner, [])
        path = self.context / selection.PLAN
        (self.context / "staged.sha256").write_text("")
        path.write_bytes(r.canonical(plan))
        os.environ["SUNDER_AGENT_APPROVED_PLAN"] = r.canonical(self.scope).decode()
        wave.bind_handoff(self.context)
        self.assertIn("PLAN_SHA=" + r.file_sha(path), (self.context / "env").read_text())
        for values in (dict(GITHUB_RUN_ID="21"), dict(GITHUB_SHA="b" * 40),
                       dict(REGISTRY_API_URL="https://elsewhere.test"), dict(PACKAGE=self.extension)):
            with self.subTest(values=values), patch.dict(os.environ, values), self.assertRaises(r.Invalid):
                wave.bind_handoff(self.context)
        for entry in (None, dict(version="99.0.0", source=self.source), dict(version=self.scope["packages"][self.owner]["version"], source="b"*40)):
            wrong = copy.deepcopy(self.scope)
            if entry is None:
                del wrong["packages"][self.owner]
            else:
                wrong["packages"][self.owner] = entry
            with patch.dict(os.environ, SUNDER_AGENT_APPROVED_PLAN=r.canonical(wrong).decode()), self.assertRaises(r.Invalid):
                wave.bind_handoff(self.context)
        producer = "b" * 40
        plan["artifactSourceCommit"] = producer
        path.write_bytes(r.canonical(plan))
        self.scope["packages"][self.owner]["source"] = producer
        with patch.dict(os.environ, SUNDER_AGENT_APPROVED_PLAN=r.canonical(self.scope).decode()):
            with self.assertRaises(r.Invalid):
                wave.bind_handoff(self.context)
            (self.context / "staged.sha256").write_text("c" * 64)
            wave.bind_handoff(self.context)
            self.assertIn("original=" + producer, (self.context / "outputs").read_text())

    def test_full_rerun_can_only_finish_the_original_successfully_reviewed_plan(self):
        original = self.scope
        remaining = dict(original, packages={self.owner: original["packages"][self.owner]})
        job = dict(name="Approve release plan · " + r.sha(r.canonical(original)), run_id=12, run_attempt=1,
                   head_sha=self.source, status="completed", conclusion="success", started_at="10", completed_at="20")
        artifact = dict(id=5, expired=False, name=wave.APPROVAL, size_in_bytes=1234, digest="sha256:"+"a"*64,
                        created_at="15", workflow_run=dict(id=12, head_sha=self.source, head_branch="main",
                                                          repository_id=34, head_repository_id=34))
        def download(_, path):
            with ZipFile(path, "w") as archive:
                archive.writestr("review.json", r.canonical(dict(plan=original, attempt=1)))
        with patch.object(wave.hosted, "entries", return_value=[artifact]), patch.object(wave.hosted, "download", side_effect=download), \
             patch.object(wave.hosted, "attempt_jobs", return_value=[job]):
            self.assertTrue(wave.previous_approval(remaining, 3))
            for expanded in (dict(remaining, registryOrigin="https://another.test"),
                             dict(remaining, packages={"other": original["packages"][self.owner]}),
                             dict(remaining, packages={self.owner: dict(original["packages"][self.owner], source="c" * 40)})):
                with self.assertRaisesRegex(r.Invalid, "outside the original approval"):
                    wave.previous_approval(expanded, 3)
            for change in (dict(conclusion="failure"), dict(run_attempt=2), dict(name="some other job"), dict(completed_at="12")):
                with patch.object(wave.hosted, "attempt_jobs", return_value=[dict(job, **change)]), self.assertRaises(ValueError):
                    wave.previous_approval(remaining, 3)
        with patch.object(wave.hosted, "entries", return_value=[]):
            self.assertFalse(wave.previous_approval(remaining, 2))

    def test_routes_only_successful_uploads_and_complete_per_package_six_rid_sets(self):
        other = "younics.ai.agent.provider.openai"
        packages = [self.extension, other]
        jobs, artifacts = [], []
        def success(name, prefix):
            jobs.append(dict(name=name, status="completed", conclusion="success", started_at="10", completed_at="20"))
            artifacts.append(dict(name=prefix+"-1", id=len(artifacts)+1, expired=False, created_at="15"))
            return artifacts[-1]["id"]
        uploads = {}
        for p in packages:
            uploads[p] = success(p + " / Upload the GitHub release archive to Hub", "hub-ready-" + p)
        # An unassigned test runner skips its package's upload. Even if the
        # artifact exists, only the sibling with a successful job may proceed.
        for conclusion in ("failure", "skipped", "cancelled"):
            jobs[1]["conclusion"] = conclusion
            ready, errors = wave.eligible_packages("uploads", "extensions", dict.fromkeys(packages), jobs, artifacts, 2)
            self.assertEqual([dict(package=self.extension, handoff=uploads[self.extension])], ready)
            self.assertEqual(1, len(errors))
        receipts = {}
        for p in packages:
            receipts[p] = [success(f"Accept extensions / Install from Hub · {p} · {rid}", f"installed-{p}-{rid}") for rid in wave.RIDS]
        self.assertEqual({"win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64"}, set(wave.RIDS))
        first = dict(package=self.extension, handoff=uploads[self.extension], receipts=receipts[self.extension])
        second = dict(package=other, handoff=uploads[other], receipts=receipts[other])
        self.assertEqual(([first, second], []), wave.eligible_packages("installs", "extensions", uploads, jobs, artifacts, 2))
        # A failed current RID must not be credited with its older successful artifact.
        for result, available in (([*jobs[:-1], dict(jobs[-1], conclusion="failure")], artifacts),
                                  ([*jobs[:-1], dict(jobs[-1], conclusion="cancelled", runner_id=0, steps=[])], artifacts),
                                  (jobs[:-1], artifacts), (jobs, artifacts[:-1]),
                                  (jobs, [*artifacts[:-1], dict(artifacts[-1], expired=True)]),
                                  (jobs, [*artifacts[:-1], dict(artifacts[-1], created_at="05")]),
                                  (jobs, [*artifacts, dict(artifacts[-1], id=999)])):
            ready, errors = wave.eligible_packages("installs", "extensions", uploads, result, available, 2)
            self.assertEqual([first], ready)
            self.assertEqual(1, len(errors))
            self.assertIn(other, errors[0])

    def test_rerun_omits_an_announced_sibling_only_with_its_exact_receipts(self):
        with patch.object(selection, "registry_version", return_value=None), patch.object(selection.inputs, "gh_json", return_value=[]):
            plan, _ = selection.package_plan(ROOT, self.source, self.hub, self.owner, [])
        from agent_publication import WORKFLOW
        from native_runtime_evidence import INSTALLED
        os.environ["SUNDER_AGENT_APPROVED_PLAN"] = r.canonical(self.scope).decode()
        row, = selection.selected(plan)
        archive = selection.archive_name(row)
        record = dict(packageId=self.owner, version=row["version"], path=archive, size=91,
                      sha256="b" * 64, packageContentIdentity="c" * 64, publicInventorySha256="d" * 64)
        evidence = r.publication(record, "e" * 32)
        plan_bytes = r.canonical(plan) + b"\n"
        plan_sha = r.sha(plan_bytes)
        bundles = [dict(path=f"native-installed-{rid}{suffix}", size=19, sha256="a" * 64)
                   for rid in wave.RIDS for suffix in (".tar.gz", ".json")]
        installed = dict(planSha256=plan_sha, artifactSourceCommit=self.source, registryOrigin=self.hub,
                         nativeRuns=[dict(rid=rid) for rid in wave.RIDS], bundles=bundles,
                         archives=[dict(packageId=self.owner, archive=archive, size=91, sha256="b" * 64)])
        provenance = dict(planSha256=plan_sha, artifactSourceCommit=self.source,
                          invocation=dict(repository=selection.REPOSITORY, releaseId=5, workflowPath=WORKFLOW,
                                          workflowRef=f"{selection.REPOSITORY}/{WORKFLOW}@refs/heads/main"),
                          publication=dict(registryOrigin=self.hub), artifacts=[record])
        files = {selection.PLAN: plan_bytes, r.PUBLICATIONS: r.canonical([evidence]) + b"\n"}

        def source_files():
            files[INSTALLED] = r.canonical(installed) + b"\n"
            files["release-provenance.json"] = r.canonical(provenance) + b"\n"
            inventory = [dict(path=name, size=len(data), sha256=r.sha(data)) for name, data in files.items()]
            inventory += [dict(path=archive, size=91, sha256="b" * 64), *bundles]
            assets = [dict(name=item["path"], size=item["size"], id=index, state="uploaded", digest="sha256:" + item["sha256"])
                      for index, item in enumerate(inventory, 1)]
            return dict(id=5, tag_name=row["tag"], draft=False, target_commitish=self.source, assets=assets)

        def read_asset(locator, path, **_):
            path.write_bytes(files[locator["name"]])

        observed = dict(isYanked=False, canonicalArtifact=dict(size=91, sha256="b" * 64), publication=evidence)
        with patch("agent_publication.GitHubRelease.get", side_effect=lambda _: source_files()), \
             patch("agent_publication.remote_tag"), patch.object(selection, "registry_version", return_value=observed), \
             patch.object(selection.inputs, "download", side_effect=read_asset):
            self.assertTrue(selection.announced_package(ROOT, self.owner, self.scope, [source_files()]))
            observed["canonicalArtifact"]["sha256"] = "f" * 64
            with self.assertRaisesRegex(r.Invalid, "Hub does not match"):
                selection.announced_package(ROOT, self.owner, self.scope, [source_files()])
            installed["nativeRuns"].pop()
            with self.assertRaisesRegex(r.Invalid, "installed acceptance"):
                selection.announced_package(ROOT, self.owner, self.scope, [source_files()])

    def test_unknown_upload_ack_recovers_only_the_exact_existing_handoff(self):
        directory = self.context / "handoff"
        directory.mkdir()
        (directory / "plan.json").write_bytes(b"approved")
        inputs = directory / "inputs"
        inputs.mkdir()
        (inputs / "locked.json").write_bytes(b"original")
        origin = dict(id=12, head_sha=self.source, head_branch="main", repository_id=34, head_repository_id=34)
        artifact = dict(name="hub-ready-test", id=7, expired=False, size_in_bytes=1024, digest="sha256:" + "a" * 64,
                        workflow_run=origin)
        content = b"approved"

        def download(_, path):
            with ZipFile(path, "w") as archive:
                archive.writestr("plan.json", content)
                archive.writestr("inputs/locked.json", b"original")

        with patch.dict(os.environ, GITHUB_REF_NAME="main"), patch.object(wave.hosted, "entries", return_value=[]):
            self.assertIsNone(wave.hosted.reconcile_upload(artifact["name"], directory, allow_absent=True))
            with self.assertRaisesRegex(r.Invalid, "missing or ambiguous"):
                wave.hosted.reconcile_upload(artifact["name"], directory, allow_absent=False)
        with patch.dict(os.environ, GITHUB_REF_NAME="main"), patch.object(wave.hosted, "entries", return_value=[artifact]), \
             patch.object(wave.hosted, "download", side_effect=download):
            self.assertEqual(7, wave.hosted.reconcile_upload(artifact["name"], directory, allow_absent=False))
            content = b"tampered"
            with self.assertRaisesRegex(r.Invalid, "file bytes differ"):
                wave.hosted.reconcile_upload(artifact["name"], directory, allow_absent=True)
            origin["head_sha"] = "b" * 40
            with self.assertRaisesRegex(r.Invalid, "another run or repository"):
                wave.hosted.reconcile_upload(artifact["name"], directory, allow_absent=True)

    def test_required_release_handoffs_use_byte_verified_upload_recovery(self):
        workflows = ROOT / ".github/workflows"
        for workflow, names in {
            "release": ("reviewed-release-plan",),
            "ship": ("context-", "tested-leaf-", "verifier-", "inspected-", "runtime-${{ needs.",
                     "qualified-", "hub-ready-"),
            "accept": ("installed-${{ matrix.",),
        }.items():
            text = (workflows / f"sunder-package-{workflow}.yml").read_text()
            for name in names:
                with self.subTest(workflow=workflow, name=name):
                    before, found, _ = text.partition("\n          name: " + name)
                    self.assertTrue(found)
                    step = before.rsplit("\n      - ", 1)[1]
                    self.assertIn(".github/actions/retain-release-artifact", step)

    def test_failed_job_rerun_can_have_unassigned_copies_of_the_successful_matrix_job(self):
        name = "Accept extensions / Install from Hub · test.package · linux-x64"
        prefix = "installed-test.package-linux-x64"
        batch = dict(name=name, created_at="10", labels=["ubuntu-24.04"])
        success = dict(batch, status="completed", conclusion="success", runner_id=17, started_at="11", completed_at="20")
        queued = dict(batch, status="queued", conclusion=None, runner_id=None, runner_name=None,
                      runner_group_id=None, started_at="10", completed_at=None, steps=[])
        receipt = dict(name=prefix + "-2", id=42, expired=False, created_at="19")
        # GitHub can even mirror the real job's steps onto an unassigned row.
        copies = [queued, dict(queued, steps=[dict(status="completed", conclusion="success")])]
        self.assertEqual(42, wave.successful_artifact([*copies, success], [receipt], name, prefix, 2))

        stale = dict(receipt, name=prefix + "-1")
        for jobs, artifacts, attempt in (
            (copies, [receipt], 2),
            ([*copies, success], [stale], 2),
            ([*copies, success], [stale], 1),
            ([queued, success, success.copy()], [receipt], 2),
            ([success, dict(success, conclusion="failure")], [receipt], 2),
            ([success, dict(queued, runner_id=18)], [receipt], 2),
            ([success, dict(queued, status="in_progress")], [receipt], 2),
            ([success, dict(queued, created_at="21")], [receipt], 2),
        ):
            with self.subTest(jobs=jobs, artifacts=artifacts, attempt=attempt), self.assertRaises(r.Invalid):
                wave.successful_artifact(jobs, artifacts, name, prefix, attempt)

    def test_workflow_gates_only_nonempty_plans_and_orders_owner_upload_install_and_promotion(self):
        workflow = (ROOT / ".github/workflows/sunder-package-release.yml").read_text()
        select, review = workflow.split("\n  review:\n", 1)
        self.assertNotIn("\n    environment:", select)
        self.assertIn("steps.work.outputs.plan", select)
        self.assertEqual(1, workflow.count("\n    environment:"))
        self.assertIn("needs.select.outputs.owner == 'true' || needs.select.outputs.extensions != '[]'", review)
        self.assertIn("needs.approve.result == 'success'", workflow.split("\n  owner:\n")[1].split("\n  owner-accept:")[0])
        self.assertIn("needs: [select, approve, owner-accept]", workflow)
        self.assertIn("needs: [select, approve, extensions]", workflow)
        self.assertNotIn("needs.extensions.result", workflow)
        accept = (ROOT / ".github/workflows/sunder-package-accept.yml").read_text()
        self.assertNotIn("needs.installed.result", accept)
        self.assertEqual(4, workflow.count("approval: ${{ needs.approve.outputs.plan }}"))

    def test_owner_wave_uses_this_attempts_success_and_only_this_runs_artifact_ids(self):
        workflows = ROOT / ".github/workflows"
        caller = (workflows / "sunder-package-release.yml").read_text()
        ship = (workflows / "sunder-package-ship.yml").read_text()
        def job_name(workflow, job):
            return workflow.split(f"\n  {job}:\n    name: ", 1)[1].splitlines()[0]
        job = dict(name=job_name(caller, "owner") + " / " + job_name(ship, "publish"),
                   run_id=12, run_attempt=2, head_sha=self.source, status="completed", conclusion="success",
                   started_at="2026-11-27T10:15:00Z", completed_at="2026-11-27T10:16:00Z")
        origin = dict(id=12, head_sha=self.source)
        artifact = dict(id=123, workflow_run=origin, name=f"hub-ready-{self.owner}-1",
                        created_at="2026-11-27T10:15:55Z", expired=False)
        # GitHub credits a carried job to attempt 2 but keeps its original execution times.
        with patch.dict(os.environ, WAVE="owner", GITHUB_RUN_ATTEMPT="2", SUNDER_AGENT_APPROVED_PLAN=r.canonical(self.scope).decode()), \
             patch.object(selection, "releases", return_value=[]), \
             patch.object(wave.hosted, "attempt_jobs", return_value=[dict(job, run_attempt=1), job]), \
             patch.object(wave.hosted, "entries", return_value=[artifact, dict(artifact, id=124, workflow_run=dict(origin, id=13)),
                                                                dict(artifact, id=125, workflow_run=dict(origin, head_sha="b" * 40))]):
            wave.route("uploads")
        outputs = dict(line.split("=", 1) for line in (self.context / "outputs").read_text().splitlines())
        self.assertEqual("false", outputs["incomplete"])
        self.assertEqual([dict(package=self.owner, handoff=123)], r.decode(outputs["packages"].encode()))


if __name__ == "__main__":
    unittest.main()
