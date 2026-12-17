"""Release recovery stays on the same approved run and rejects real failures."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / "ci"))
import retry_validation as retry


def job(name, identifier, conclusion, *, attempt=1, runner=0, steps=()):
    return dict(name=name, id=identifier, status="completed", conclusion=conclusion,
                run_attempt=attempt, runner_id=runner, steps=list(steps),
                check_run_url=f"https://api.github.com/repos/{retry.hosted.REPOSITORY}/check-runs/{identifier}")


class ReleaseRetryTests(unittest.TestCase):
    def test_release_retry_handles_only_no_runner_and_expected_aggregate_failures(self):
        missing = job("Main Agent / Exercise composed archive · osx-arm64", 10, "cancelled")
        second = job("Accept extensions / Install from Hub · package · osx-arm64", 12, "failure")
        aggregate = job("Accept extensions / Select packages with six successful installs", 13, "failure", runner=20,
                        steps=[dict(name="Report incomplete packages", conclusion="failure")])
        real = job("Accept extensions / Install from Hub · package · win-x64", 14, "failure", runner=20,
                   steps=[dict(name="Run installed native acceptance", conclusion="failure")])
        annotation = [{"annotation_level": "failure", "message": retry.ACQUISITION_ERROR}]
        carried = dict(job("Main Agent / Compose and inspect archive", 32, "success", attempt=2, runner=30),
                       labels=["ubuntu-24.04"], created_at="10")
        shadow = dict(carried, runner_id=None, conclusion=None, status="queued")
        with patch.object(retry.inputs, "gh_json", return_value=annotation):
            self.assertEqual("jobs/10/rerun", retry.retry_route(7, [missing, aggregate], release=True))
            self.assertEqual("jobs/10/rerun", retry.retry_route(7, [missing, carried, shadow], release=True))
            self.assertIsNone(retry.retry_route(7, [missing, carried, dict(shadow, created_at="11")], release=True))
            self.assertEqual("runs/7/rerun-failed-jobs", retry.retry_route(7, [missing, second, aggregate], release=True))
            self.assertIsNone(retry.retry_route(7, [missing, aggregate, real], release=True))
            self.assertIsNone(retry.retry_route(7, [missing, dict(aggregate, name="Some other package failure")], release=True))
            self.assertIsNone(retry.retry_route(7, [missing, dict(missing, run_attempt=2, conclusion="success")], release=True))
        with patch.object(retry.inputs, "gh_json", return_value=[]):
            self.assertIsNone(retry.retry_route(7, [missing, aggregate], release=True))

    def test_retry_rechecks_the_original_attempt_and_protected_branch(self):
        repository = dict(id=1, full_name=retry.hosted.REPOSITORY)
        run = dict(repository=repository, head_repository=repository, path=".github/workflows/" + retry.RELEASE_WORKFLOW,
                   event="push", head_branch="main", head_sha="a" * 40, run_attempt=1, status="completed", conclusion="failure")
        self.assertTrue(retry.ready_to_retry(run, 1, release=True))
        self.assertFalse(retry.ready_to_retry(dict(run, event="pull_request"), 1, release=True))
        self.assertFalse(retry.ready_to_retry(dict(run, run_attempt=3), 3, release=True))
        branch = dict(protected=True, commit=dict(sha=run["head_sha"]))
        with patch.object(retry.hosted, "api_json", side_effect=[run, dict(run, run_attempt=2)]), \
             patch.object(retry.inputs, "gh_json", return_value=branch), patch.object(retry.hosted, "entries", return_value=[]), \
             patch.object(retry, "retry_route", return_value="jobs/10/rerun"), patch.object(retry.subprocess, "run") as request:
            retry.retry(7, 1, release=True)
            request.assert_not_called()
        with patch.object(retry.inputs, "gh_json", return_value=dict(branch, protected=False)):
            self.assertFalse(retry.current_release(run))


if __name__ == "__main__":
    unittest.main()
