"""Shared checks for the two read-only current-RID evidence fixtures."""

from pathlib import PurePosixPath
import xml.etree.ElementTree as ET

import agent_release as release
import native_release_inputs as native

require = release.require


def by_path(records):
    result = {item["path"]: item for item in records}
    require(len(result) == len(records), "Duplicate qualified input path")
    return result


def verify_sources(root, package, version, qualification, configuration, rid, pin):
    frame, plan = qualification["inputs"], qualification["rolePlan"]
    require(qualification["schemaVersion"] == 1 and qualification["leaf"] == "sunder-dev", "Expected Core role qualification V1")
    # Native producers capture the repository; the source-artifact lane captures src/.
    project = PurePosixPath(package["projectPath"])
    repository_frame = frame["project"] == project.as_posix()
    source = root if repository_frame else root / "src"
    require(frame["packageId"] == package["packageId"] and frame["packageVersion"] == version
            and (repository_frame or frame["project"] == project.relative_to("src").as_posix())
            and frame["configuration"] == configuration and frame["runtimeIdentifier"] == rid
            and rid in native.RIDS and frame["targetFramework"] == "net11.0", "Qualified source coordinates differ")
    has_app = package["hasApp"]
    require(plan["hasApp"] is has_app and [r["role"] for r in plan["roles"]] == (["worker", "app"] if has_app else ["worker"]),
            "Qualified roles differ")
    sources = by_path(frame["sources"])
    require(frame["project"] in sources, "Missing qualified project")
    for name, item in sources.items():
        path = release.regular(root / name) if repository_frame and name == ".editorconfig" else release.source_file(source, name)
        pin(path, item["sha256"])
    for field in ("ownedBaseline", "contractLock"):
        path = release.qualified_owned_baseline(source, frame) if field == "ownedBaseline" else release.source_file(source, frame[field])
        if path is not None:
            pin(path, frame[field + "Sha256"])

    native.check_browser_inputs(qualification, native.file_set(qualification["files"], core=True))
    authored = ET.parse(release.source_file(root, package["projectPath"]))
    separate = any(authored.findtext(".//" + key) == "true" for key in ("SunderPackageBrowserCompile", "SunderAgentSharedTranscript"))
    require(separate == ("browserApp" in qualification), "Authored Browser compilation differs")
    require((frame["properties"].get("SunderPackageBrowser") == "true") == has_app, "Missing or unexpected Browser presentation")
    if has_app:
        for name in ("SunderBrowserRpcMethod", "SunderBrowserSetting", "SunderBrowserStackProvider", "SunderBrowserViewLink"):
            declared = [item.attrib["Include"] for item in authored.iter(name)]
            require(frame["properties"].get(name) == ";".join(declared), "Qualified Browser selection differs: " + name)
    for compilation in [frame] + ([qualification["browserApp"]["inputs"]] if separate else []):
        tracked = by_path(compilation["externalInputs"])
        evaluated = set()
        for item in compilation["items"]:
            if item["kind"] in ("compile", "resource"):
                key = item["kind"] + ":" + item["identity"]
                require(key not in evaluated and key in tracked, "Duplicate or evaluated source/resource lacks qualification: " + key)
                evaluated.add(key)
                pin(release.source_file(source, item["identity"]), tracked[key]["sha256"])
        require(evaluated == {key for key in tracked if key.startswith(("compile:", "resource:"))},
                "Qualified source/resource missing from evaluated items")
    return source


def verify_archive(archive, qualification):
    files = native.file_set(qualification["files"], core=True)
    entries = archive.infolist()
    require(len(entries) == len(files) and {e.filename for e in entries} == files.keys(), "Qualified/archive file closure differs")
    for entry in entries:
        record = files[entry.filename]
        require(entry.file_size == record["size"], "Qualified archive size differs: " + entry.filename)
        with archive.open(entry) as stream:
            require(native.stream_hash(stream, entry.file_size) == record["sha256"] and not stream.read(1),
                    "Qualified archive bytes differ: " + entry.filename)
    frame = qualification["inputs"]
    manifest = native.validate_manifest(archive.read("manifest/sunder-package.json"), frame["packageId"],
                                        frame["packageVersion"], [frame["runtimeIdentifier"]], qualification["rolePlan"]["hasApp"],
                                        files=files)
    require((native.browser_target(manifest) or {}).get("browserAccess") == native.browser_access(frame["properties"]),
            "Qualified Browser access differs")
    return manifest
