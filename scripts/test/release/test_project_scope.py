"""Selected CI roots hydrate their actual evaluated package dependency closure."""
import json
import copy
from pathlib import Path
import runpy
import subprocess
import sys
import unittest
from unittest.mock import patch

SCRIPTS = Path(__file__).resolve().parents[2]
sys.path[:0] = [str(SCRIPTS / "ci"), str(SCRIPTS / "release")]
import project_scope
import agent_ci
from version_selection import INTEGRATION_PROJECT

fixture_setup = runpy.run_path(str(Path(__file__).with_name("release-inputs.fixture.py")))["ColdInputsTests"].setUp


class ProjectScopeTests(unittest.TestCase):
    setUp = fixture_setup

    def test_selected_roots_follow_real_references_without_restoring_unrelated_packages(self):
        owner, component, unrelated = self.rows[:3]
        test = "tests/Component.Tests/Component.Tests.csproj"
        (self.source / test).parent.mkdir(parents=True)
        (self.source / test).write_text("<Project />")
        inventory = dict(projects=[dict(path=test, modes=["source"])])
        roots = project_scope.projects(self.source, [component["packageId"]], inventory, "source")
        self.assertEqual(sorted([component["projectPath"], test]), roots)
        references = {test: [component["projectPath"], owner["projectPath"]], component["projectPath"]: [], owner["projectPath"]: []}
        commands = []
        def evaluate(command, **kwargs):
            commands.append(command)
            self.assertEqual(["dotnet", "msbuild"], command[:2])
            self.assertIn("-getItem:ProjectReference", command)
            self.assertIn("-p:Configuration=Release", command)
            name = Path(command[2]).relative_to(self.source.resolve()).as_posix()
            return subprocess.CompletedProcess(command, 0, json.dumps(dict(Items=dict(ProjectReference=[
                dict(FullPath=str(self.source / path)) for path in references[name]]))))
        with patch.object(project_scope.subprocess, "run", side_effect=evaluate):
            selected = project_scope.packages(self.source, roots, {"Configuration": "Release"}, {})
        self.assertEqual(sorted([owner["packageId"], component["packageId"]]), selected)
        self.assertEqual(3, len(commands))
        self.assertFalse(any(unrelated["projectPath"] in command[2] for command in commands))
        with patch.object(project_scope.subprocess, "run", side_effect=AssertionError("no evaluation for explicit full graph")):
            self.assertEqual(16, len(project_scope.packages(self.source, ["Sunder.AgentPackage.slnx"], {}, {})))

    def test_discovery_covers_owned_test_dependencies_in_the_scoped_handoff(self):
        owner, component = self.rows[:2]
        path = self.root / "inventory.json"
        path.write_text(json.dumps(dict(projects=[
            dict(path="tests/Source.csproj", modes=["source"]),
            dict(path="tests/Package.csproj", modes=["package"])])))
        def closure(source, roots, properties, env):
            self.assertIn(component["projectPath"], roots)
            self.assertIn("tests/Source.csproj", roots)
            return sorted([owner["packageId"], component["packageId"]])
        with patch.object(agent_ci, "generate_inventory", return_value=path), \
             patch.object(project_scope, "packages", side_effect=closure):
            scope = agent_ci.test_dependency_scope(self.source, [component["packageId"]])
        self.assertEqual(sorted(row["packageId"] for row in self.rows[:2]), scope)
        path.write_text(json.dumps(dict(projects=[])))
        with patch.object(agent_ci, "generate_inventory", return_value=path), \
             patch.object(project_scope, "packages", return_value=scope) as evaluate:
            self.assertEqual(scope, agent_ci.test_dependency_scope(self.source, [], integration=True))
            self.assertEqual([INTEGRATION_PROJECT], evaluate.call_args.args[1])
        manifest = copy.deepcopy(self.manifest)
        manifest.update(schemaVersion=4, packageIds=scope)
        manifest.pop("core")
        for item in [*manifest["candidates"], manifest["platformCatalog"]]:
            item["asset"] = {key: item["asset"][key] for key in ("name", "size", "sha256")}
        self.assertEqual(manifest, agent_ci.inputs.validate_manifest(
            self.source, manifest, self.source_sha, packages=[owner["packageId"], component["packageId"]]))

    def test_full_dependency_selection_needs_no_test_graph_evaluation(self):
        packages = sorted(row["packageId"] for row in self.rows)
        with patch.object(agent_ci, "generate_inventory", side_effect=AssertionError("redundant discovery")):
            self.assertEqual(packages, agent_ci.test_dependency_scope(self.source, None))
            self.assertEqual(packages, agent_ci.test_dependency_scope(self.source, packages[::-1], integration=True))
            with self.assertRaises(ValueError):
                agent_ci.test_dependency_scope(self.source, packages[:-1] + [packages[0]])

    def test_selected_graph_uses_the_authored_solution_and_keeps_every_root(self):
        roots = [row["projectPath"] for row in self.rows[:2]]
        solution = self.source / "Sunder.AgentPackage.slnx"
        solution.write_text("<Solution>" + "".join(f'<Project Path="{row["projectPath"]}" />' for row in self.rows) + "</Solution>")
        target = project_scope.write_build_graph(self.source, roots[::-1], self.root)
        self.assertEqual(self.root / "selected.slnf", target)
        self.assertEqual(dict(solution=dict(path=str(solution), projects=sorted(roots))), json.loads(target.read_text()))
        self.assertEqual(roots, [row["projectPath"] for row in self.rows[:2]])
        self.assertEqual(solution, project_scope.write_build_graph(self.source, [solution.name], self.root))
        self.assertEqual(self.source / roots[0], project_scope.write_build_graph(self.source, [roots[0]], self.root))
        self.assertEqual({row["projectPath"] for row in self.rows},
                         {row.attrib["Path"] for row in project_scope.ET.parse(solution).iter("Project")})

    def test_empty_duplicate_and_nonmember_graph_roots_fail_closed(self):
        solution = self.source / "Sunder.AgentPackage.slnx"
        solution.write_text(f'<Solution><Project Path="{self.rows[0]["projectPath"]}" /></Solution>')
        for roots in ([], [self.rows[0]["projectPath"]] * 2,
                      [self.rows[0]["projectPath"], self.rows[1]["projectPath"]]):
            with self.subTest(roots=roots), self.assertRaises(ValueError):
                project_scope.write_build_graph(self.source, roots, self.root)
        self.assertFalse((self.root / "selected.slnf").exists())


if __name__ == "__main__":
    unittest.main()
