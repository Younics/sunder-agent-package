#!/usr/bin/env python3
"""Prepare an import-free owner for local lock authoring."""
import argparse
import os
from pathlib import Path
import subprocess

import agent_ci  # Adds scripts/release to the direct CLI module path.
import agent_selection
import project_scope
import release_inputs as inputs


def prepare(source, package, source_sha, output):
    source = Path(source).resolve(strict=True)
    inputs.clean_source(source, inputs.digest(source_sha, 40))
    selected = inputs.package_scope(source, [package])
    (row, lock), = inputs.lock_documents(source, selected)
    inputs.require(not lock["packageImports"] and not lock["packageArtifacts"],
                   "Authoring requires an import-free canonical project")
    properties = dict(Configuration="Release")
    env = inputs.isolated_env(Path(output) / "evaluation", Path(output) / "evaluation" / "contracts")
    inputs.require(project_scope.packages(source, [row["projectPath"]], properties, env) == selected,
                   "An authoring root cannot reach other canonical package projects")
    agent_selection.evaluated_packages(source, selected)
    value = inputs.fetch(source, output, source_sha, packages=selected)
    inputs.require(not value["candidates"], "An authoring root cannot consume a candidate package")
    return dict(package=package, sha256=inputs.file_sha(Path(output) / inputs.MANIFEST))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    commands = parser.add_subparsers(dest="operation", required=True)
    command = commands.add_parser("prepare")
    command.add_argument("package")
    command.add_argument("source_sha")
    command.add_argument("output", type=Path)
    args = parser.parse_args()
    result = prepare(Path.cwd(), args.package, args.source_sha, args.output)
    if os.environ.get("GITHUB_OUTPUT"):
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as stream:
            stream.writelines(f"{key}={value}\n" for key, value in result.items())
    print("Prepared inputs for lock authoring only; no tests or publication.")


if __name__ == "__main__":
    try:
        main()
    except (OSError, ValueError, subprocess.SubprocessError) as error:
        raise SystemExit("Owner authoring inputs rejected: " + str(error))
