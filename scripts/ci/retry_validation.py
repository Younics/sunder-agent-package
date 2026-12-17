"""Retry a completed PR validation only when hosted runners never acquired jobs."""
import argparse
from pathlib import Path
import subprocess
import sys

sys.dont_write_bytecode = True
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release"))
import hosted_evidence as hosted
import release_inputs as inputs

WORKFLOW = "sunder-package-smoke.yml"
MAX_ATTEMPTS = 3
ACQUISITION_ERROR = "The job was not acquired by Runner of type hosted even after multiple attempts"


def ready_to_retry(run, attempt):
    return (bool(run.get("head_repository")) and hosted.run_origin(run, WORKFLOW, "pull_request") and run["run_attempt"] == attempt
            and attempt < MAX_ATTEMPTS and run["conclusion"] in ("failure", "cancelled", "startup_failure"))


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


def recovery_jobs(jobs):
    # A partial rerun can retain a failure from an older attempt.
    latest = {}
    for job in jobs:
        previous = latest.get(job["name"])
        if previous is not None and previous["run_attempt"] == job["run_attempt"]:
            raise ValueError("Ambiguous validation job name")
        if previous is None or job["run_attempt"] > previous["run_attempt"]:
            latest[job["name"]] = job
    return [job for job in latest.values() if job["conclusion"] not in ("success", "skipped")]


def unavailable_runner(job):
    if job["runner_id"] not in (0, None) or job["steps"] or job["status"] != "completed":
        return False
    prefix = f"https://api.github.com/repos/{hosted.REPOSITORY}/check-runs/"
    url = job["check_run_url"]
    if not url.startswith(prefix):
        return False
    check = inputs.positive(int(url[len(prefix):]))
    annotations = inputs.gh_json(f"repos/{hosted.REPOSITORY}/check-runs/{check}/annotations?per_page=100")
    return any(note["annotation_level"] == "failure" and note["message"] == ACQUISITION_ERROR for note in annotations)


def retry_route(run_id, jobs):
    missing = []
    for job in recovery_jobs(jobs):
        if unavailable_runner(job):
            missing.append(inputs.positive(job["id"]))
        elif not (job["name"] == "Summary" and job["conclusion"] == "failure"):
            # A real test/setup failure or intentional cancellation needs attention.
            return None
    if len(missing) == 1:
        return f"jobs/{missing[0]}/rerun"
    if missing:
        return f"runs/{run_id}/rerun-failed-jobs"
    return None


def retry(run_id, attempt, *, dry_run=False):
    route = f"runs/{inputs.positive(run_id)}"
    inputs.positive(attempt)
    run = hosted.api_json(route)
    if not ready_to_retry(run, attempt) or not current_pull_request(run):
        print("Validation is stale, ineligible, or has reached its retry limit.")
        return
    jobs = hosted.entries(f"{route}/jobs?filter=all", "jobs")
    rerun = retry_route(run_id, jobs)
    if rerun is None:
        print("No isolated hosted runner acquisition failure to retry.")
        return
    # The PR head or attempt may have changed while reading job annotations.
    if not current_pull_request(run) or not ready_to_retry(hosted.api_json(route), attempt):
        print("A newer validation superseded this attempt.")
        return
    if not dry_run:
        subprocess.run(["gh", "api", "--method", "POST", f"{hosted.API}/{rerun}"], check=True, timeout=45)
    print(f"{'Would request' if dry_run else 'Requested'} validation retry {attempt + 1}/{MAX_ATTEMPTS}: {rerun}")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("run", type=int)
    parser.add_argument("attempt", type=int)
    parser.add_argument("--dry-run", action="store_true")
    args = parser.parse_args()
    retry(args.run, args.attempt, dry_run=args.dry_run)
