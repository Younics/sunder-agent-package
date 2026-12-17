"""Read GitHub Actions results as data, never as sources or executable inputs."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
import os
from pathlib import Path
import stat
import sys
import tempfile
from urllib.parse import quote
from zipfile import ZipFile

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "release"))
import release_inputs as inputs
import read_retry

REPOSITORY = "Younics/sunder-agent-package"
API = f"repos/{REPOSITORY}/actions"


def api_json(route):
    return inputs.gh_json(f"{API}/{route}")


def entries(route, key, *, limit=100):
    separator = "&" if "?" in route else "?"
    page_size = 20  # Full jobs can contain large step inventories on six-RID runs.
    for page in range(1, limit + 1):
        values = api_json(f"{route}{separator}per_page={page_size}&page={page}")[key]
        inputs.require(type(values) is list and len(values) <= page_size, "Invalid Actions inventory")
        yield from values
        if len(values) < page_size:
            return
    raise ValueError("Actions inventory exceeded its bound")


def attempt_jobs(run, attempt):
    """Read one completed authoring attempt."""
    route = f"runs/{inputs.positive(run)}/attempts/{inputs.positive(attempt)}/jobs"
    size = 20
    first = api_json(f"{route}?per_page={size}&page=1")
    total = inputs.positive(first["total_count"])
    inputs.require(total <= 2000, "Completed Actions job inventory exceeded its bound")
    count = (total + size - 1) // size

    def page(index):
        result = first if index == 1 else api_json(f"{route}?per_page={size}&page={index}")
        jobs = result["jobs"]
        inputs.require(result["total_count"] == total and type(jobs) is list
                       and len(jobs) == min(size, total - (index - 1) * size),
                       "Completed Actions job inventory changed")
        return jobs

    with ThreadPoolExecutor(max_workers=4) as executor:
        values = [job for jobs in executor.map(page, range(1, count + 1)) for job in jobs]
    inputs.require(len({inputs.positive(job["id"]) for job in values}) == total, "Duplicate Actions job in completed attempt")
    return values


def run_origin(run, path, event):
    return (run["path"] == ".github/workflows/" + path
            and run["repository"]["full_name"] == REPOSITORY
            and run["head_repository"]["id"] == run["repository"]["id"]
            and run["head_repository"]["full_name"] == REPOSITORY
            and run["event"] == event and run["status"] == "completed")


def artifact_receipt(run, artifact, name, maximum):
    repository = inputs.positive(run["repository"]["id"])
    origin = dict(id=inputs.positive(run["id"]), repository_id=repository, head_repository_id=repository,
                  head_branch=run["head_branch"], head_sha=inputs.digest(run["head_sha"], 40))
    inputs.require(artifact["name"] == name and all(artifact["workflow_run"][k] == v for k, v in origin.items()),
                   "Actions artifact came from another run or repository")
    inputs.require(artifact["expired"] is False and artifact["digest"].startswith("sha256:"),
                   "Original Actions artifact is unavailable or has no digest")
    size = inputs.positive(artifact["size_in_bytes"])
    inputs.require(size <= maximum, "Actions artifact exceeds its byte bound")
    return dict(artifactId=inputs.positive(artifact["id"]), size=size, zipSha256=inputs.digest(artifact["digest"][7:]))


def download(record, path):
    route = f"{API}/artifacts/{inputs.positive(record['artifactId'])}/zip"
    try:
        read_retry.verified_download(lambda: ["gh", "api", "--allow-escape-sequences", route],
                                     path, inputs.positive(record["size"]), inputs.digest(record["zipSha256"]),
                                     "GitHub Actions artifact", timeout=120)
    except ValueError as error:
        raise inputs.Invalid(str(error)) from error


def verify_zip(record, path):
    path = inputs.regular(path)
    inputs.require(path.stat().st_size == record["size"] and inputs.file_sha(path) == record["zipSha256"],
                    "Original Actions artifact size or ZIP digest differs")


def reconcile_upload(name, directory, *, allow_absent):
    """Recover an upload acknowledgement only if the existing ZIP has the exact files."""
    run_id = inputs.positive(int(os.environ["GITHUB_RUN_ID"]))
    repository_id = inputs.positive(int(os.environ["GITHUB_REPOSITORY_ID"]))
    matches = list(entries(f"runs/{run_id}/artifacts?name={quote(name, safe='')}", "artifacts"))
    if not matches and allow_absent:
        return
    inputs.require(len(matches) == 1, "Required artifact is missing or ambiguous")
    run = dict(id=run_id, repository=dict(id=repository_id), head_branch=os.environ["GITHUB_REF_NAME"],
               head_sha=os.environ["GITHUB_SHA"])
    receipt = artifact_receipt(run, matches[0], name, 2 * 1024**3)
    directory = inputs.directory(directory)
    expected = {}
    for path in directory.rglob("*"):
        relative = path.relative_to(directory)
        if any(part.startswith(".") for part in relative.parts):
            continue  # upload-artifact's default excludes hidden inputs.
        inputs.require(not path.is_symlink(), "Artifact inputs cannot contain links")
        if not path.is_dir():
            expected[relative.as_posix()] = inputs.regular(path)
    inputs.require(expected, "Cannot reconcile an empty artifact")
    parents = {parent.as_posix() + "/" for name in expected for parent in Path(name).parents if parent != Path(".")}
    with tempfile.TemporaryDirectory() as temporary:
        path = Path(temporary) / "artifact.zip"
        download(receipt, path)
        with ZipFile(path) as archive:
            members = []
            for member in archive.infolist():
                mode = stat.S_IFMT(member.external_attr >> 16)
                if member.is_dir():
                    inputs.require(member.filename in parents and mode in (0, stat.S_IFDIR), "Unexpected artifact directory")
                else:
                    inputs.require(mode in (0, stat.S_IFREG), "Invalid artifact member type")
                    members.append(member)
            inputs.require(len(members) == len(expected) and {member.filename for member in members} == expected.keys(),
                           "Existing Actions artifact file inventory differs")
            for member in members:
                source = expected[member.filename]
                inputs.require(member.file_size == source.stat().st_size, "Existing Actions artifact file size differs")
                digest = hashlib.sha256()
                with archive.open(member) as stream:
                    while chunk := stream.read(1024 * 1024):
                        digest.update(chunk)
                inputs.require(digest.hexdigest() == inputs.file_sha(source), "Existing Actions artifact file bytes differ")
    return receipt["artifactId"]


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=reconcile_upload.__doc__)
    parser.add_argument("name")
    parser.add_argument("directory", type=Path)
    parser.add_argument("--allow-absent", action="store_true")
    args = parser.parse_args()
    artifact = reconcile_upload(args.name, args.directory, allow_absent=args.allow_absent)
    if artifact is not None:
        with open(os.environ["GITHUB_OUTPUT"], "a", encoding="utf-8") as output:
            output.write(f"artifact_id={artifact}\n")
