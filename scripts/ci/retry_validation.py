"""Retry a current Agent validation or release after isolated runner acquisition failures."""
import argparse
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release"))
import hosted_evidence as hosted
import release_inputs as inputs

WORKFLOW = "sunder-package-smoke.yml"
RELEASE_WORKFLOW = "sunder-package-release.yml"
MAX_ATTEMPTS = 3
ACQUISITION_ERROR = "The job was not acquired by Runner of type hosted even after multiple attempts"
RELEASE_AGGREGATES = ("Select successful Hub uploads", "Select packages with six successful installs")


def ready_to_retry(run, attempt, *, release=False):
    if (not run.get("head_repository") or run["run_attempt"] != attempt or attempt >= MAX_ATTEMPTS
            or run["conclusion"] not in ("failure", "cancelled", "startup_failure")):
        return False
    if release:
        return (run["event"] in ("push", "workflow_dispatch") and run["head_branch"] == "main"
                and hosted.run_origin(run, RELEASE_WORKFLOW, run["event"]))
    return hosted.run_origin(run, WORKFLOW, "pull_request")


def current_pull_request(run):
    if len(run["pull_requests"]) != 1:
        return False
    recorded, = run["pull_requests"]
    number = inputs.positive(recorded["number"])
    pull = inputs.gh_json(f"repos/{hosted.REPOSITORY}/pulls/{number}")
    return (pull["id"] == recorded["id"] and pull["state"] == "open"
            and pull["head"]["repo"] is not None
            and pull["head"]["repo"]["id"] == run["repository"]["id"]
            and pull["base"]["repo"]["id"] == run["repository"]["id"] and pull["base"]["ref"] == "main"
            and pull["head"]["sha"] == recorded["head"]["sha"] == run["head_sha"]
            and pull["base"]["sha"] == recorded["base"]["sha"])


def current_release(run):
    branch = inputs.gh_json(f"repos/{hosted.REPOSITORY}/branches/main")
    return branch["protected"] and branch["commit"]["sha"] == run["head_sha"]


def recovery_jobs(jobs):
    # A partial rerun can retain a failure from an older attempt.
    latest = {}
    queued = []
    for job in jobs:
        if job["status"] != "completed":
            queued.append(job)
            continue
        previous = latest.get(job["name"])
        if previous is not None and previous["run_attempt"] == job["run_attempt"]:
            if all(row["conclusion"] == "skipped" and not row["steps"] and not row["runner_id"]
                   for row in (previous, job)):
                continue
            return None
        if previous is None or job["run_attempt"] > previous["run_attempt"]:
            latest[job["name"]] = job
    for job in queued:
        executed = latest.get(job["name"], {})
        # The API can include unassigned copies of a finished matrix execution.
        if not (job["status"] == "queued" and job["run_attempt"] > 1 and executed.get("runner_id")
                and all(job[key] == executed[key] for key in ("run_attempt", "labels", "created_at"))
                and all(job.get(key) is None for key in ("runner_id", "runner_name", "runner_group_id", "completed_at", "conclusion"))):
            return None
    return [job for job in latest.values() if job["conclusion"] not in ("success", "skipped")]


def unavailable_runner(job):
    if (job["conclusion"] not in ("cancelled", "failure", "startup_failure")
            or job["runner_id"] not in (0, None) or job["steps"]):
        return False
    check = job["check_run_url"].removeprefix(f"https://api.github.com/repos/{hosted.REPOSITORY}/check-runs/")
    if not check.isascii() or not check.isdecimal():
        return False
    annotations = inputs.gh_json(f"repos/{hosted.REPOSITORY}/check-runs/{inputs.positive(int(check))}/annotations?per_page=100")
    return any(note["annotation_level"] == "failure" and note["message"] == ACQUISITION_ERROR for note in annotations)


def consequential_failure(job, release):
    if job["conclusion"] != "failure":
        return False
    failed = [step["name"] for step in job["steps"] if step["conclusion"] in ("failure", "cancelled", "timed_out")]
    if release:
        wave, _, name = job["name"].partition(" / ")
        return (wave in ("Accept main Agent", "Accept extensions") and name in RELEASE_AGGREGATES
                and failed == ["Report incomplete packages"])
    return job["name"] == "Summary" and failed == ["Run python3 -B scripts/ci/workflow_summary.py validate"]


def retry_route(run_id, jobs, *, release=False):
    failed = recovery_jobs(jobs)
    if failed is None:
        return None
    missing = []
    for job in failed:
        if unavailable_runner(job):
            missing.append(inputs.positive(job["id"]))
        elif not consequential_failure(job, release):
            # A real test/setup failure or intentional cancellation needs attention.
            return None
    if len(missing) == 1:
        return f"jobs/{missing[0]}/rerun"
    if missing:
        return f"runs/{run_id}/rerun-failed-jobs"
    return None


def retry(run_id, attempt, *, release=False, dry_run=False):
    route = f"runs/{inputs.positive(run_id)}"
    inputs.positive(attempt)
    run = hosted.api_json(route)
    current = current_release if release else current_pull_request
    if not ready_to_retry(run, attempt, release=release) or not current(run):
        print("Run is stale, ineligible, or has reached its retry limit.")
        return
    jobs = hosted.entries(f"{route}/jobs?filter=all", "jobs")
    rerun = retry_route(run_id, jobs, release=release)
    if rerun is None:
        print("No isolated hosted runner acquisition failure to retry.")
        return
    # The PR head or attempt may have changed while reading job annotations.
    if not ready_to_retry(hosted.api_json(route), attempt, release=release) or not current(run):
        print("A newer source or attempt superseded this run.")
        return
    if not dry_run:
        subprocess.run(["gh", "api", "--method", "POST", f"{hosted.API}/{rerun}"], check=True, timeout=45)
    print(f"{'Would request' if dry_run else 'Requested'} retry {attempt + 1}/{MAX_ATTEMPTS}: {rerun}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=int)
    parser.add_argument("attempt", type=int)
    parser.add_argument("--release", action="store_true")
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    retry(args.run, args.attempt, release=args.release, dry_run=args.dry_run)
