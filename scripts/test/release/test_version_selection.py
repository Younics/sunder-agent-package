"""Change-based validation: real shallow Git history, owned suites and outcome gates."""
import copy
import json
import os
from pathlib import Path, PurePosixPath
import runpy
import subprocess
import sys
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(SCRIPTS / "ci"))
import version_selection as selection
import workflow_summary as summary

fixture_setup = runpy.run_path(str(Path(__file__).with_name("release-inputs.fixture.py")))["ColdInputsTests"].setUp


class VersionSelectionTests(unittest.TestCase):
    setUp = fixture_setup

    def git(self, *arguments, cwd=None):
        return subprocess.check_output(["git", "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test",
            "-c", "commit.gpgsign=false", *arguments], cwd=cwd or self.source, text=True).strip()

    def initialize(self):
        (self.source / "Sunder.AgentPackage.slnx").write_text("<Solution />")
        self.git("init", "-q")
        self.git("add", ".")
        self.git("commit", "-qm", "base")
        return self.git("rev-parse", "HEAD")

    def commit(self):
        self.git("add", "-A")
        self.git("commit", "-qm", "change")

    def selected(self, base, source=None):
        return sorted(selection.changed_scope(source or self.source, base)[0])

    def test_automatic_workflows_cover_the_same_project_versions(self):
        projects = [row["projectPath"] for row in selection.r.inventory(selection.ROOT)["packages"]]
        for workflow in ("sunder-package-smoke.yml", "sunder-package-release.yml"):
            text = (selection.ROOT / ".github/workflows" / workflow).read_text()
            paths = text.split("    paths:\n")[1].split("  workflow_dispatch:", 1)[0]
            patterns = [line.removeprefix("      - ") for line in paths.splitlines() if line.startswith("      - ")]
            for path in ["packages.json", *projects]:
                self.assertTrue(any(PurePosixPath(path).match(pattern) for pattern in patterns), (workflow, path))

    def test_shallow_event_base_selects_unbumped_package_without_sdk_or_registry(self):
        base = self.initialize()
        changed = self.rows[2]
        (self.source / changed["projectPath"]).with_name("Provider.cs").write_text("// Unversioned source change")
        self.commit()
        checkout = self.root / "shallow"
        self.git("clone", "-q", "--depth=1", self.source.as_uri(), str(checkout))
        self.assertEqual("true", self.git("rev-parse", "--is-shallow-repository", cwd=checkout))
        self.assertNotEqual(0, subprocess.run(["git", "cat-file", "-e", base + "^{commit}"], cwd=checkout,
            stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL).returncode)
        self.assertEqual([changed["packageId"]], self.selected(base, checkout))
        self.assertEqual(({}, set(), False), selection.versioned_scope(checkout, base))
        self.assertEqual([], self.selected(self.git("rev-parse", "HEAD", cwd=checkout), checkout))
        with self.assertRaises(selection.r.Invalid):
            self.selected("main", checkout)
        with self.assertRaises(subprocess.CalledProcessError):
            self.selected("f" * 40, checkout)

    def test_automatic_matrix_needs_an_increase_then_includes_affected_owners(self):
        base = self.initialize()
        changed, other = self.rows[2:4]
        project = self.source / changed["projectPath"]
        original = project.read_text()
        (self.source / other["projectPath"]).with_name("Provider.cs").write_text("// affected")
        for version in ("2.0.0", "1.9.9", "2.0.1"):
            project.write_text(original.replace("<Version>2.0.0", "<Version>" + version)
                               .replace("</PropertyGroup>", "<Description>Revised</Description></PropertyGroup>"))
            self.commit()
            output = self.root / ("outputs-" + version)
            with self.subTest(version=version), patch.dict(os.environ, {"GITHUB_OUTPUT": str(output), "PATH": os.environ["PATH"]}, clear=True), \
                 patch.object(sys, "argv", ["version_selection.py", "--source", str(self.source),
                                             "--matrix", "--increased-since", base]):
                selection.main()
            planned = dict(line.split("=", 1) for line in output.read_text().splitlines())
            expected = sorted([changed["packageId"], other["packageId"]]) if version == "2.0.1" else []
            self.assertEqual(expected, json.loads(planned["packages"]))
            self.assertEqual(bool(expected), json.loads(planned["checks"]))
            self.assertEqual(bool(expected), int(planned["behavior_jobs"]) > 0)
        with self.assertRaises(selection.r.Invalid):
            selection.versioned_scope(self.source, "main")

    def test_docs_only_can_skip_but_workflow_only_and_unowned_source_cannot(self):
        base = self.initialize()
        (self.source / "docs").mkdir()
        (self.source / "docs/guide.md").write_text("Documentation")
        self.commit()
        self.assertEqual(({}, set(), False), selection.changed_scope(self.source, base))
        for name in (".github/workflows/validate.yml", "src/Shared/Helper.cs"):
            path = self.source / name
            path.parent.mkdir(parents=True)
            path.write_text("changed")
            self.commit()
            self.assertEqual(sorted(selection.r.FAMILY_PACKAGE_IDS), self.selected(base))
            base = self.git("rev-parse", "HEAD")

    def test_owned_test_and_cross_folder_rename_select_both_ends_and_reverse_dependencies(self):
        self.initialize()
        package, consumer, other = self.rows[2:5]
        project = self.source / "tests/Owned/Owned.csproj"
        project.parent.mkdir(parents=True)
        project.write_text(f'<Project><PropertyGroup><SunderTestOwner>{other["packageId"]}</SunderTestOwner></PropertyGroup>'
                           f'<ItemGroup><SunderPackageReference Include="../../{consumer["projectPath"]}" Role="worker" /></ItemGroup></Project>')
        (self.source / "Sunder.AgentPackage.slnx").write_text('<Solution><Project Path="tests/Owned/Owned.csproj" /></Solution>')
        test = project.with_name("Behavior.cs")
        test.write_text("// First location.")
        lock = (self.source / consumer["projectPath"]).with_name("sunder-contracts.lock.json")
        value = json.loads(lock.read_bytes())
        value["packageArtifacts"][package["packageId"]] = {}
        lock.write_text(json.dumps(value))
        self.commit()
        base = self.git("rev-parse", "HEAD")
        test.write_text("// Changed test.")
        self.commit()
        self.assertEqual([other["packageId"]], self.selected(base))
        base = self.git("rev-parse", "HEAD")
        test.rename((self.source / package["projectPath"]).with_name(test.name))
        self.commit()
        self.assertEqual(sorted([package["packageId"], consumer["packageId"], other["packageId"]]),
                         self.selected(base))
        base = self.git("rev-parse", "HEAD")
        (self.source / consumer["projectPath"]).with_name("Engine.cs").write_text("// Also exercises the owning test's role reference.")
        self.commit()
        self.assertEqual(sorted([consumer["packageId"], other["packageId"]]), self.selected(base))

    def test_private_contracts_version_labels_and_transcript_compile_owners_do_not_expand_old_locks(self):
        owner_projects = {row["packageId"]: self.source / row["projectPath"] for row in self.rows}
        for key in (selection.AGENT, selection.SUBAGENTS):
            project = owner_projects[key]
            project.write_text(project.read_text().replace("</PropertyGroup>",
                "<SunderAgentSharedTranscript>true</SunderAgentSharedTranscript></PropertyGroup>"))
        shared = self.source / selection.TRANSCRIPT_SOURCES
        shared.mkdir()
        (shared / "Sunder.Package.Agent.Shared.props").write_text("""
<Project><ItemGroup Condition="'$(SunderAgentSharedTranscript)' == 'true'">
<Compile Include="$(MSBuildThisFileDirectory)PackageViews\\Transcript*.cs" />
<Compile Include="$(MSBuildThisFileDirectory)PackageViews\\StableMarkdownRenderer.cs" />
</ItemGroup></Project>""")
        source = shared / "PackageViews/TranscriptToolExpansion.cs"
        source.parent.mkdir()
        source.write_text("// baseline")
        records = self.source / "compatibility/agent-current-contracts.json"
        record = dict(contractId="example.private", packageId=selection.AGENT, exposure="package")
        records.write_text(json.dumps(dict(schemaVersion=1, contracts=[record])))
        base = self.initialize()
        source.write_text("// change")
        records.write_text(json.dumps(dict(schemaVersion=1, contracts=[dict(record, abiSha256="new")])))
        project = owner_projects[selection.AGENT]
        project.write_text(project.read_text().replace("<Version>2.0.0", "<Version>2.0.1"))
        self.commit()
        reasons, cases, checks = selection.changed_scope(self.source, base)
        self.assertEqual({selection.AGENT, selection.SUBAGENTS}, reasons.keys())
        self.assertEqual({selection.AGENT, selection.SUBAGENTS}, cases)
        self.assertTrue(checks)
        self.assertIn("compiles the shared transcript sources", reasons[selection.SUBAGENTS])
        known = {row["projectPath"]: row["packageId"] for row in self.rows}
        _, authored, _ = selection.project_owners(self.source, known)
        for name in ["TranscriptRetired.cs", "StableMarkdownRenderer.cs", "Nested/TranscriptOther.cs", "Transcript.md"]:
            with self.subTest(name=name):
                self.assertEqual({selection.AGENT, selection.SUBAGENTS} if name.endswith(".cs") and "/" not in name else set(),
                    selection.transcript_packages(self.source, authored, known,
                        selection.TRANSCRIPT_SOURCES + "PackageViews/" + name))

    def test_public_contract_source_selects_its_declared_consumers(self):
        owner = next(row for row in self.rows if row["packageId"] == selection.AGENT)
        consumer = next(row for row in self.rows if row["packageId"] == selection.SHELL)
        service = Path(owner["projectPath"]).with_name("Service.cs")
        (self.source / service).write_text("// baseline")
        inventory = self.source / selection.r.REVIEWED_INVENTORY
        data = json.loads(inventory.read_bytes())
        data["contracts"] = [dict(contractId="example.public", packageId=selection.AGENT, exposure="public", source=service.as_posix())]
        inventory.write_text(json.dumps(data))
        lock = self.source / Path(consumer["projectPath"]).with_name("sunder-contracts.lock.json")
        value = json.loads(lock.read_bytes())
        value["providerImports"]["service"] = dict(packageId=selection.AGENT, contractId="example.public")
        lock.write_text(json.dumps(value))
        base = self.initialize()
        (self.source / service).write_text("// changed service behavior")
        self.commit()
        self.assertEqual(sorted([selection.AGENT, selection.SHELL]), self.selected(base))

    def test_validation_scripts_and_known_family_test_select_preflight_and_only_its_role_probe(self):
        base = self.initialize()
        for path in (".github/workflows/sunder-package-smoke.yml",
                     selection.INTEGRATION_ROOT + "AgentSourceArtifactMigrationTests.ShellLive.cs"):
            file = self.source / path
            file.parent.mkdir(parents=True)
            file.write_text("change")
        self.commit()
        self.assertEqual(({}, {selection.SHELL}, True), selection.changed_scope(self.source, base))
        output = self.root / "outputs"
        with patch.dict(os.environ, {"GITHUB_OUTPUT": str(output)}, clear=True):
            selection.write_outputs([], {}, {selection.SHELL}, True, matrix=True)
        planned = dict(line.split("=", 1) for line in output.read_text().splitlines())
        self.assertEqual([selection.INTEGRATION_CASES[selection.SHELL]], json.loads(planned["integration"]))
        jobs = json.loads(planned["behavior"])["include"]
        self.assertEqual(set(summary.RIDS), {job["rid"] for job in jobs})
        self.assertTrue(all(job["lane"] == "integration" for job in jobs))

    def test_explicit_full_and_empty_selection_do_not_evaluate_or_resolve_dependencies(self):
        for option, expected in ((["--all"], len(self.rows)), (["--packages", "[]"], 0)):
            output = self.root / "outputs"
            with patch.dict(os.environ, {"GITHUB_OUTPUT": str(output)}, clear=True), \
                 patch.object(sys, "argv", ["version_selection.py", "--source", str(self.source), *option]), \
                 patch.object(selection.subprocess, "run", side_effect=AssertionError("no SDK/network")), \
                 patch.object(selection.subprocess, "check_output", side_effect=AssertionError("no SDK/network")):
                selection.main()
            self.assertIn(f"selected_count={expected}\n", output.read_text())
            output.unlink()
        for invalid in (["unknown"], [self.rows[0]["packageId"]] * 2, "all"):
            with self.assertRaises(selection.r.Invalid): selection.package_ids(self.source, invalid)

    def test_component_selection_does_not_expand_to_family_or_unrelated_security_suites(self):
        inventory = dict(projects=[dict(path="family", owner="agent-family", modes=["source", "package"]),
            dict(path="agent", owner="younics.ai.agent", modes=["source", "package"]),
            dict(path="openai", owner="younics.ai.agent.provider.openai", modes=["source", "package"]),
            dict(path="gemini", owner="younics.ai.agent.provider.gemini", modes=["source", "package"]),
            dict(path="filesystem", owner="younics.ai.agent.execution.local", modes=["source", "package"], sourceOnlyTests=["ordinary"])])
        before = copy.deepcopy(inventory)
        selected = ["younics.ai.agent.provider.openai"]
        for platform in ("linux", "win32", "darwin"):
            for mode in ("source", "package"):
                with self.subTest(platform=platform, mode=mode):
                    value = selection.scope_inventory(inventory, selected, mode, platform)
                    self.assertEqual(["openai"], [row["path"] for row in value["projects"]])
                    self.assertEqual([], selection.scope_inventory(inventory, [], mode, platform)["projects"])
                    self.assertEqual(["agent"], [row["path"] for row in selection.scope_inventory(inventory, ["younics.ai.agent"], mode, platform)["projects"]])
                    self.assertEqual(inventory, selection.scope_inventory(inventory, None, mode, platform))
                    local = selection.scope_inventory(inventory, ["younics.ai.agent.execution.local"], mode, platform)
                    self.assertEqual([inventory["projects"][-1]], local["projects"])
        self.assertEqual(before, inventory)

    def test_summary_rejects_failure_cancellation_and_unexpected_skips_in_every_selected_stage(self):
        def audit(jobs, mode):
            summary.verify(jobs, mode)
            for name in jobs:
                for outcome in ("failure", "cancelled", "skipped" if jobs[name]["result"] == "success" else "success"):
                    broken = copy.deepcopy(jobs)
                    broken[name]["result"] = outcome
                    with self.subTest(mode=mode, job=name, outcome=outcome), self.assertRaises(ValueError):
                        summary.verify(broken, mode)
        family_size = len(self.rows)
        for count, pending, checks, integration in (
                (0, False, False, []), (0, False, True, []), (0, False, True, [selection.INTEGRATION_CASES[selection.SHELL]]),
                (1, False, True, []), (family_size, True, True, []), (1, True, True, [])):
            active = count > 0 or bool(integration)
            required = {"prepare": True, "checks": checks, "bootstrap": pending, "dependencies": active,
                         "admit-owner": pending, "behavior": active}
            jobs = {name: dict(result="success" if value else "skipped", outputs={}) for name, value in required.items()}
            jobs["prepare"]["outputs"] = dict(selected_count=str(count), checks=json.dumps(checks),
                integration=json.dumps(integration), behavior_jobs=str((count + bool(integration or count == family_size)) * len(summary.RIDS)))
            jobs["dependencies"]["outputs"]["pending"] = json.dumps(["younics.ai.agent"] if pending else [])
            audit(jobs, "validate")
            jobs["prepare"]["outputs"]["behavior_jobs"] = "-1"
            with self.assertRaises(ValueError):
                summary.verify(jobs, "validate")


if __name__ == "__main__": unittest.main()
