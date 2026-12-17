#!/usr/bin/env python3
"""Audit selected job outcomes, including unexpected skips and cancellation."""
import json
import os
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release"))
from family_policy import FAMILY_PACKAGE_IDS
from ci_platforms import RIDS

def outcomes(jobs, expected):
    if set(jobs) != set(expected):
        raise ValueError("Workflow job inventory differs from its outcome audit")
    for name, required in expected.items():
        outcome = "success" if required else "skipped"
        if jobs[name]["result"] != outcome:
            raise ValueError(f"{name}: expected {outcome}, observed {jobs[name]['result']}")


def verify(jobs, mode):
    incomplete = [f"{name}: {job['result']}" for name, job in jobs.items() if job["result"] not in ("success", "skipped")]
    if incomplete:
        raise ValueError("; ".join(incomplete))
    if jobs["prepare"]["result"] != "success":
        raise ValueError("Package selection did not succeed")
    outputs = jobs["prepare"]["outputs"]
    count = int(outputs["selected_count"])
    if not 0 <= count <= len(FAMILY_PACKAGE_IDS):
        raise ValueError("Invalid package selection count")
    checks = json.loads(outputs["checks"])
    integration = json.loads(outputs["integration"])
    active = count > 0 or bool(integration)
    expected_native_jobs = (count + int(bool(integration) or count == len(FAMILY_PACKAGE_IDS))) * len(RIDS)
    if (type(checks) is not bool or type(integration) is not list or (active and not checks)
            or int(outputs["behavior_jobs"]) != expected_native_jobs):
        raise ValueError("Invalid validation scope or native job count")
    if mode == "validate":
        pending = json.loads(jobs["dependencies"]["outputs"]["pending"]) if active else []
        expected = {"checks": checks, "dependencies": active, "bootstrap": active and bool(pending),
                     "admit-owner": active and bool(pending), "behavior": active}
    else:
        raise ValueError("Unknown workflow summary")
    outcomes(jobs, dict(prepare=True, **expected))
    if checks:
        return f"{count} selected packages, {expected_native_jobs} native jobs: all planned checks passed."
    return "No executable changes."


if __name__ == "__main__":
    try:
        message = verify(json.loads(os.environ["JOB_RESULTS"]), sys.argv[1])
        print(message)
        if os.environ.get("GITHUB_STEP_SUMMARY"):
            with open(os.environ["GITHUB_STEP_SUMMARY"], "a", encoding="utf-8") as stream:
                stream.write(message + "\n")
    except (ValueError, KeyError) as error:
        raise SystemExit("Workflow result rejected: " + str(error))
