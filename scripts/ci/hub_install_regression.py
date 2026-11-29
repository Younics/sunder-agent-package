"""Exercise the release installer on a Listed reference, with no draft or publication access."""
from pathlib import Path
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "scripts/release"))
import bash_runtime
import agent_channel
import agent_selection
import release_inputs as inputs

ORIGIN = "https://hub.sunderapp.io"


def main():
    with tempfile.TemporaryDirectory(prefix="agent-hub-check-") as temporary:
        root = Path(temporary).resolve()
        archives = root / "archives"
        archives.mkdir()
        owner = agent_selection.OWNER
        version = agent_channel.snapshot(ORIGIN, dict(packageId=owner))["tags"]["latest"]
        listed = agent_selection.registry_version(ORIGIN, dict(packageId=owner, version=version))
        inputs.require(listed and listed["isYanked"] is False, "Hub latest must select a Listed version")
        artifact = listed["canonicalArtifact"]
        size = inputs.positive(artifact["size"])
        inputs.require(size <= 384 * 1024**2, "Oversized Hub reference archive")
        path = archives / f"{owner}.{version}.sunderpkg"
        env = dict(inputs.without_credentials(), SUNDER_AGENT_NATIVE_REGISTRY_ORIGIN=ORIGIN)
        subprocess.run(["curl", "--disable", "--fail", "--silent", "--show-error", "--proto", "=https",
                         "--max-time", "180", "--max-filesize", str(size), "--output", str(path),
                         f"{ORIGIN}/api/v1/packages/{owner}/versions/{version}/canonical"], env=env, check=True)
        inputs.require(path.stat().st_size == size and inputs.file_sha(path) == artifact["sha256"], "Hub download changed")
        subprocess.run(bash_runtime.command(ROOT / "scripts/release/run-native-runtime-smoke.sh", archives,
                       root / "metrics", "published", owner), env=env, cwd=ROOT, check=True)


if __name__ == "__main__":
    main()
