"""Exercise the documented cleaner with the packed template and the tested owner."""
import os
from pathlib import Path
import subprocess
import tempfile
import xml.etree.ElementTree as ET
import zipfile

import maker_public_feed
import release_inputs as inputs

OWNER = "younics.ai.agent"
CLEANER = OWNER + ".session.cleaner"
NAME = "Acme.SessionNotes"


def verify_family(source, catalog):
    artifacts = source / "artifacts/source-family"
    receipt = inputs.load(artifacts / "source-artifact-evidence.json")
    owner, = [p for p in receipt["packages"] if p["packageId"] == OWNER]
    archive = inputs.source_file(artifacts, owner["archive"])
    inputs.require(inputs.file_sha(archive) == owner["sha256"], "The source-tested owner changed")
    with tempfile.TemporaryDirectory(prefix="sunder-cleaner-") as tmp:
        root = Path(tmp).resolve()
        maker_public_feed.prepare(root, source)
        packages = Path(os.environ.get("NUGET_PACKAGES", Path.home() / ".nuget/packages")).resolve(strict=True)
        verify(source, root, root / "feed", packages, archive, Path(catalog))


def verify(source, root, feed, dependencies, archive, catalog):
    # Only use the C# sample. Shell commands in Markdown are never executed.
    guide = (source / "docs/extension-quickstart.md").read_text(encoding="utf-8")
    implementation = guide.split("## 3. Implement The Business Operation", 1)[1].split("```csharp\n", 1)[1].split("```", 1)[0]
    template, = feed.glob("Sunder.Package.Templates.*.nupkg")
    config = ET.Element("configuration")
    sources = ET.SubElement(config, "packageSources")
    ET.SubElement(sources, "clear")
    mapping = ET.SubElement(config, "packageSourceMapping")
    ET.SubElement(mapping, "clear")
    for key, path, pattern in (("toolset", feed, "Sunder.*"), ("restored", dependencies, "Microsoft.*")):
        ET.SubElement(sources, "add", key=key, value=str(path))
        ET.SubElement(ET.SubElement(mapping, "packageSource", key=key), "package", pattern=pattern)
    ET.ElementTree(config).write(root / "NuGet.Config", encoding="utf-8")
    env = inputs.isolated_env(root / "home", root / "first")
    env = {k: v for k, v in env.items() if not k.lower().startswith(("sunder", "restore", "nuget_"))}
    env.update(HOME=str(root), DOTNET_CLI_HOME=str(root), NUGET_PACKAGES=str(root / "packages"),
               DOTNET_GENERATE_ASPNET_CERTIFICATE="false", DOTNET_CLI_TELEMETRY_OPTOUT="1")

    def run(*arguments, review=False):
        output = subprocess.run(["dotnet", *arguments], cwd=root, env=env, timeout=600,
                                stdout=subprocess.PIPE if review else None, stderr=subprocess.STDOUT, text=True)
        if review:
            print(output.stdout, flush=True)
        output.check_returncode()
        return output.stdout

    run("new", "install", str(template))
    run("new", "sunder-package", "--name", NAME, "--packageId", "com.acme.sessionnotes",
        "--packageName", "Acme Session Notes", "--output", NAME)
    directory = root / NAME
    (directory / "Services/SampleService.cs").unlink()
    project = str(directory / (NAME + ".csproj"))
    lock = directory / "sunder-contracts.lock.json"
    evidence = ["-p:SunderPackageCandidatePath=" + str(archive), "-p:SunderPlatformCatalogPath=" + str(catalog)]
    run("restore", project, "-p:SunderContractCacheRoot=" + str(root / "first"))
    selection = ["-p:SunderPackageId=" + OWNER, "-p:SunderPackageVersionRange=>=2.0.0 <3.0.0",
                 "-p:SunderContractCacheRoot=" + str(root / "first"), *evidence]
    report = run("msbuild", project, "-t:ImplementSunderPackageApi", "-p:SunderContractId=" + CLEANER, *selection, review=True)
    alias, = [line.strip() for line in report.splitlines() if line.strip().startswith("using ICleanerProviderService = ")]
    inputs.require(alias in implementation.splitlines(), "The cleaner must use the file-local alias printed by selection")
    reviewed = lock.read_bytes()
    selected = inputs.load(lock)
    inputs.require(list(selected["providerImports"].values()) == [dict(packageId=OWNER, contractId=CLEANER)]
                   and not selected["packageImports"] and not selected["platformImports"]
                   and all(str(path).encode() not in reviewed for path in (root, archive, catalog))
                   and "registryOrigin" not in selected["packageArtifacts"][OWNER], "Unexpected extension selection")
    (directory / "Services/SessionNotesCleaner.cs").write_text(implementation, encoding="utf-8")
    grant = OWNER + ".execution.target:discover"
    preview = run("msbuild", project, "-t:AddSunderPackageApi", *selection, "-p:SunderPackageApiConsumerRoles=runtime",
                  "-p:SunderPackageApiServices=" + grant, "-p:SunderPackageApiPreview=true", review=True)
    inputs.require(lock.read_bytes() == reviewed and grant in preview and grant + "+invoke" not in preview,
                   "The optional preview changed the provider lock or its advertised permission")
    cold = root / "second"
    inputs.require(not cold.exists(), "Contract replay needs a fresh cache")
    env["SunderContractCacheRoot"] = str(cold)
    run("restore", project, "--force", "--locked-mode", *evidence)
    inputs.require(any(path.is_file() for path in cold.rglob("*")), "Cold restore did not populate the new cache")
    run("build", project, "--no-restore")
    run("msbuild", project, "-t:PackSunderPackage", "-p:Configuration=Release")
    package, = (directory / "bin/Release/net11.0").glob("*.sunderpkg")
    with zipfile.ZipFile(package) as z:
        manifest = inputs.decode(z.read("manifest/sunder-package.json"))
    provider, = manifest["provides"]
    inputs.require(provider["providerId"] == "acme.session.notes.cleaner" and provider["contractId"] == CLEANER
                   and provider["role"] == "runtime" and not manifest["usesContracts"]
                   and [item["packageId"] for item in manifest["dependsOn"]] == [OWNER]
                   and sorted((t["role"], t["rid"]) for t in manifest["targets"]) ==
                   [("runtime", rid) for rid in ("linux-arm64", "linux-x64", "osx-arm64", "osx-x64", "win-arm64", "win-x64")]
                   and lock.read_bytes() == reviewed, "Cleaner projection, grants or reviewed selection changed")
