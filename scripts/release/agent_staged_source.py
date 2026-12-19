"""Resume a package from the protected Release job that qualified its archive."""
import os
from pathlib import Path
import re
import shutil
import sys
from zipfile import ZipFile

import agent_publication as publication
import agent_release as r
import agent_selection as selection
from ci_platforms import RIDS

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "ci"))
import hosted_evidence as hosted


def qualified_files(plan):
    return {selection.PLAN, "native-test-evidence.json", "package-output-audit.json",
            *(selection.archive_name(row) for row in plan["packages"]),
            *(f"native-execution-{rid}.tar.gz" for rid in RIDS)}


def primary(plan):
    dependencies = {selection.archive_name(row) for row in plan["packages"] if not row["selected"]}
    return (qualified_files(plan) - dependencies) | {
        "release-provenance.json", "toolchain.txt", "SHA256SUMS", "release-sbom.spdx.json"}


def fingerprint(info, plan, controller):
    row, = selection.selected(plan)
    r.require(plan["schemaVersion"] == 3 and row["packageId"] == plan["releasePackage"]
              and info["target_commitish"] == plan["artifactSourceCommit"] and info["tag_name"] == row["tag"],
              "Staged package/source differs")
    # GitHub asset IDs are immutable. Adding install or publication receipts
    # must not change the identity of the qualified inputs.
    assets = {name: selection.asset_locator(info, name)["assetId"] for name in primary(plan)}
    return r.sha(r.canonical(dict(controller=controller, source=plan["artifactSourceCommit"],
                                  releaseId=r.positive(info["id"]), assets=assets)))


def qualification(producer, package):
    """Find one successful execution, including an earlier attempt of a failed run."""
    workflow = Path(publication.WORKFLOW).name
    repo_id = int(os.environ["GITHUB_REPOSITORY_ID"])
    name = re.compile(r"qualified-" + re.escape(package) + r"-([1-9][0-9]*)")
    prefix = "Main Agent" if package == selection.OWNER else package
    matches = []
    for listed in hosted.entries(f"workflows/{workflow}/runs?branch=main&head_sha={r.digest(producer, 40)}", "workflow_runs"):
        if (listed["head_sha"] != producer or listed["head_branch"] != "main"
                or listed["event"] not in ("push", "workflow_dispatch") or listed["repository"]["id"] != repo_id):
            continue
        run_id = r.positive(listed["id"])
        for artifact in hosted.entries(f"runs/{run_id}/artifacts", "artifacts"):
            suffix = name.fullmatch(artifact["name"])
            if not suffix:
                continue
            attempt = r.positive(int(suffix[1]))
            run = hosted.api_json(f"runs/{run_id}/attempts/{attempt}")
            r.require(hosted.run_origin(run, workflow, listed["event"]) and run["head_branch"] == "main"
                      and (run["id"], run["run_attempt"], run["head_sha"], run["repository"]["id"])
                      == (run_id, attempt, producer, repo_id), "Wrong qualified artifact producer")
            jobs = [job for job in hosted.attempt_jobs(run_id, attempt)
                    if job["name"] == prefix + " / Verify six native receipts" and job["status"] == "completed"
                    and (job["run_id"], job["run_attempt"], job["head_sha"])
                    == (run_id, attempt, producer) and run["run_started_at"] <= job["started_at"]
                    <= artifact["created_at"] <= job["completed_at"]]
            r.require(len(jobs) == 1, "Archive has no unique qualification job")
            if jobs[0]["conclusion"] != "success":
                # A failed job can leave a finalized upload behind. Only a
                # later successful execution can qualify a draft's inputs.
                continue
            receipt = hosted.artifact_receipt(run, artifact, artifact["name"], 896 * 1024**2)
            matches.append(dict(receipt, runId=run_id, runAttempt=attempt, jobId=jobs[0]["id"], event=run["event"]))
    r.require(len(matches) == 1, "Missing or ambiguous original qualified artifact for " + package)
    return matches[0]


def original_draft(source, controller, info, package, context):
    producer = r.digest(info["target_commitish"], 40)
    store = publication.GitHubRelease(selection.REPOSITORY, info["tag_name"])
    info = store.get(info["id"])
    r.require(info["draft"] and info["target_commitish"] == producer, "Draft changed during selection")
    publication.remote_tag(store, producer)
    if producer != controller:
        ancestry = store.api(f"compare/{producer}...{r.digest(controller, 40)}")
        r.require(ancestry["status"] == "ahead" and ancestry["merge_base_commit"]["sha"] == producer,
                  "Draft producer is not an ancestor of the protected controller")
    context.mkdir(parents=True, exist_ok=True)
    record = qualification(producer, package)
    archive = context / "qualified.zip"
    hosted.download(record, archive)
    with ZipFile(archive) as z:
        plans = [i for i in z.infolist() if i.filename == selection.PLAN]
        r.require(len(plans) == 1 and 0 < plans[0].file_size <= 1024**2, "Invalid qualified release plan")
        plan = r.decode(z.read(plans[0]))
        row, = selection.selected(plan)
        r.require(plan["releasePackage"] == package == row["packageId"] and row["tag"] == info["tag_name"]
                  and plan["artifactSourceCommit"] == producer, "Qualification does not belong to this draft")
        selection.validate(plan, checkout(source, plan), producer)
        members = z.infolist()
        r.require(len(members) == len(qualified_files(plan)) and {i.filename for i in members} == qualified_files(plan)
                  and all(0 < i.file_size <= 384 * 1024**2 for i in members)
                  and sum(i.file_size for i in members) <= 896 * 1024**2, "Invalid qualified artifact inventory")
    with (context / "qualification.json").open("xb") as output:
        output.write(r.canonical(dict(record, releaseId=info["id"])) + b"\n")
    return plan


def unpack(context, directory, plan):
    record = r.load(context / "qualification.json")
    archive = context / "qualified.zip"
    hosted.verify_zip(record, archive)
    with ZipFile(archive) as z:
        r.require(r.decode(z.read(selection.PLAN)) == plan, "Qualification belongs to another release plan")
        for name in sorted(qualified_files(plan)):
            if name != selection.PLAN:
                with z.open(name) as member, (directory / name).open("xb") as output:
                    shutil.copyfileobj(member, output)
    return record


def checkout(control_root, plan):
    producer = r.digest(plan["artifactSourceCommit"], 40)
    if producer == os.environ["GITHUB_SHA"]:
        return control_root
    original = control_root.parent / "sunder-agent-producer"
    r.require(plan["schemaVersion"] == 3 and original.resolve(strict=True) == original
              and r.git(original, "rev-parse", "HEAD").decode().strip() == producer
              and not r.git(original, "status", "--porcelain", "--untracked-files=all").strip(),
              "Missing, dirty or wrong original producer checkout")
    return original
