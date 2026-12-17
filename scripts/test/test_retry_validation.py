"""Only confirmed, current hosted runner failures are safe to retry."""
from pathlib import Path
import sys
import unittest
from unittest.mock import patch

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "ci"))
import retry_validation as retry


def job(name, identifier, *, attempt=1, conclusion="cancelled", started=False):
    return dict(name=name, id=identifier, run_attempt=attempt, conclusion=conclusion, status="completed",
                runner_id=1 if started else 0, steps=[dict(name="Run tests", conclusion=conclusion)] if started else [],
                check_run_url=f"https://api.github.com/repos/{retry.hosted.REPOSITORY}/check-runs/{identifier}")


class RetryValidationTests(unittest.TestCase):
    def test_only_unacquired_jobs_with_the_exact_annotation_can_be_retried(self):
        browser = job("Browser · osx-arm64", 10)
        provider = job("Provider · osx-arm64", 11)
        summary = job("Summary", 20, conclusion="failure", started=True)
        summary["steps"][0]["name"] = "Run python3 -B scripts/ci/workflow_summary.py validate"
        windows = job("family integration · win-arm64", 30, conclusion="failure", started=True)
        manual_cancel = job("Cancelled by a new push", 40)

        def annotations(url):
            if url.endswith("/40/annotations?per_page=100"):
                return [{"annotation_level": "notice", "message": "Cancelled by a newer run"}]
            return [{"annotation_level": "failure", "message": retry.ACQUISITION_ERROR}]

        with patch.object(retry.inputs, "gh_json", side_effect=annotations):
            self.assertEqual("jobs/10/rerun", retry.retry_route(7, [browser, summary]))
            self.assertEqual("runs/7/rerun-failed-jobs", retry.retry_route(7, [browser, provider, summary]))
            self.assertIsNone(retry.retry_route(7, [browser, windows, summary]))
            self.assertIsNone(retry.retry_route(7, [browser, manual_cancel, summary]))
            self.assertIsNone(retry.retry_route(7, [summary]))
            rerun = job(browser["name"], 50, attempt=2, conclusion="success", started=True)
            self.assertIsNone(retry.retry_route(7, [rerun, browser, summary]))

    def test_partial_rerun_does_not_hide_a_previous_failed_test(self):
        first_failure = job("Windows", 10, conclusion="failure", started=True)
        runner = job("Browser · osx-arm64", 20, attempt=2)
        with patch.object(retry.inputs, "gh_json",
                          return_value=[{"annotation_level": "failure", "message": retry.ACQUISITION_ERROR}]):
            self.assertIsNone(retry.retry_route(7, [runner, first_failure]))

    def test_a_stale_attempt_closed_pr_or_failing_runner_scope_does_not_retry(self):
        repository = dict(id=1, full_name=retry.hosted.REPOSITORY)
        base = dict(sha="a" * 40, ref="main", repo=repository)
        head = dict(sha="b" * 40, repo=repository)
        pull = dict(id=10, number=63, state="open", base=base, head=head)
        run = dict(id=7, path=".github/workflows/" + retry.WORKFLOW, event="pull_request",
                   head_repository=repository, repository=repository, run_attempt=2, status="completed",
                   conclusion="failure", head_sha=head["sha"], pull_requests=[pull])
        self.assertFalse(retry.ready_to_retry(run, 1))
        self.assertTrue(retry.ready_to_retry(run, 2))
        self.assertFalse(retry.ready_to_retry(dict(run, run_attempt=3), 3))
        self.assertFalse(retry.ready_to_retry(dict(run, event="push"), 2))
        self.assertFalse(retry.ready_to_retry(dict(run, head_repository=None), 2))
        for updated, eligible in (
                (pull, True), (dict(pull, state="closed"), False),
                (dict(pull, head=dict(head, sha="c" * 40)), False), (dict(pull, base=dict(base, sha="d" * 40)), False)):
            with patch.object(retry.inputs, "gh_json", return_value=updated):
                self.assertEqual(eligible, retry.current_pull_request(run))


if __name__ == "__main__":
    unittest.main()
