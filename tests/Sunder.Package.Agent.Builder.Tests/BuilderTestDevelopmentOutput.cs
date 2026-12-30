extern alias BuilderApp;

using System.Security.Cryptography;
using System.Text.Json;
using MakerApp = BuilderApp::Sunder.Package.Agent.Builder;

namespace Sunder.Package.Agent.Tests;

internal static class BuilderTestDevelopmentOutput
{
    internal static async Task<string> WriteAsync(MakerApp.BuilderProjectInspection project, string folder)
    {
        var framework = project.TargetFramework ?? (project.Kind == MakerApp.BuilderProjectKind.Dotnet ? "net11.0" : "node24");
        await WriteFilesAsync(project, folder, framework);
        return await MakerApp.BuilderProjectDriverOutputs.ValidateDevelopmentAsync(
            folder, project, MakerApp.BuilderToolchainPlatform.Current.DotnetRid, false, default);
    }

    internal static Task WriteFilesAsync(MakerApp.BuilderProjectInspection project, string folder,
        string workerFramework, string? appFramework = null, int version = 1, bool browser = false,
        string? browserHtml = null, bool sharedHtml = false, string? invalidBrowserField = null)
        => WritePackageAsync(folder, project.PackageId, workerFramework, appFramework,
            version: version, browser: browser, browserHtml: browserHtml, sharedHtml: sharedHtml, invalidBrowserField: invalidBrowserField);

    // Inert payloads, with the same runtime descriptors and projection rules
    // as real packages. This fixture does not call the implementation to index them.
    internal static async Task WritePackageAsync(string folder, string id, string workerFramework, string? appFramework = null,
        string layer = "target", bool foreignRid = false, string workerContents = "worker",
        int version = 1, bool browser = false,
        string? browserHtml = null, bool sharedHtml = false, string? invalidBrowserField = null)
    {
        var current = MakerApp.BuilderToolchainPlatform.Current.DotnetRid;
        var other = current == "win-x64" ? "osx-x64" : "win-x64";
        var rid = foreignRid ? other : current;
        if (foreignRid && Directory.Exists(Path.Combine(folder, "payload", "runtime", current)))
            Directory.Move(Path.Combine(folder, "payload", "runtime", current), Path.Combine(folder, "payload", "runtime", rid));
        Directory.CreateDirectory(Path.Combine(folder, "manifest"));
        var prefix = layer switch
        {
            "shared" => "payload/shared",
            "role-shared" or "overlap" => "payload/runtime/shared",
            "foreign" => "payload/runtime/" + other,
            _ => "payload/runtime/" + rid,
        };
        var payload = Directory.CreateDirectory(Path.Combine(folder, prefix)).FullName;
        var node = workerFramework == "node24";
        var entryPoint = node ? "worker.cjs" : "Worker.dll";
        await File.WriteAllTextAsync(Path.Combine(payload, entryPoint), workerContents);
        if (layer == "overlap")
        {
            var duplicate = Directory.CreateDirectory(Path.Combine(folder, "payload", "runtime", rid));
            await File.WriteAllTextAsync(Path.Combine(duplicate.FullName, entryPoint), workerContents);
        }
        var major = node ? 24 : int.Parse(workerFramework[3..].Split('.')[0], System.Globalization.CultureInfo.InvariantCulture);
        if (!node)
        {
            var target = $".NETCoreApp,Version=v{major}.0/{rid}";
            await File.WriteAllTextAsync(Path.Combine(payload, "Worker.runtimeconfig.json"), JsonSerializer.Serialize(new
            {
                runtimeOptions = new { tfm = workerFramework, framework = new { name = "Microsoft.NETCore.App", version = $"{major}.0.0" } },
            }));
            await File.WriteAllTextAsync(Path.Combine(payload, "Worker.deps.json"), JsonSerializer.Serialize(new
            {
                runtimeTarget = new { name = target, signature = "" },
                targets = new Dictionary<string, object> { [target] = new Dictionary<string, object>
                {
                    ["Worker/1.0.0"] = new { runtime = new Dictionary<string, object> { [entryPoint] = new { } } },
                } },
                libraries = new Dictionary<string, object> { ["Worker/1.0.0"] = new { type = "project", serviceable = false, sha512 = "" } },
            }));
        }
        List<object> targets = [new
        {
            role = "runtime", rid, kind = "worker", entryPoint, targetFramework = workerFramework, sdkVersion = "1.4.0",
            requiredHostCapabilities = new[] { "core.v1", "execution-runtime.v1", "rpc.v1", "worker-protocol.v2" },
            executionRuntime = new
            {
                id = node ? "sunder.runtime.node" : "sunder.runtime.dotnet",
                versionRange = $">={major}.0.0 <{major + 1}.0.0",
                moduleAbi = node ? "sunder.node-worker-module.v1" : "sunder.dotnet-worker-module.v1",
            },
        }];
        if (appFramework == "web")
        {
            var app = Directory.CreateDirectory(Path.Combine(folder, "payload", "app", "shared"));
            await File.WriteAllTextAsync(Path.Combine(app.FullName, "index.html"), "app");
            targets.Add(new
            {
                role = "app", rid, kind = "web", entryPoint = "index.html", sdkVersion = "1.4.0",
                requiredHostCapabilities = new[] { "core.v1", "web-bridge.v1" },
                views = new[] { new { viewId = id + ".main", displayName = "Example", route = "/", defaultPlacement = "middle", showInHotbar = true } },
            });
        }
        else if (appFramework is not null)
        {
            var app = Directory.CreateDirectory(Path.Combine(folder, "payload", "app", rid));
            await File.WriteAllTextAsync(Path.Combine(app.FullName, "App.dll"), "inert output fixture");
            targets.Add(new { role = "app", rid, kind = "avalonia", entryPoint = "App.dll", targetFramework = appFramework,
                sdkVersion = "1.4.0", avaloniaVersion = "12.2.2", requiredHostCapabilities = new[] { "core.v1", "app-bridge.v1" } });
        }
        if (browser)
        {
            var presentation = new Dictionary<string, object?>
            {
                ["role"] = "app", ["rid"] = "browser-wasm", ["kind"] = "browser", ["entryPoint"] = "index.html",
                ["sdkVersion"] = "1.4.0", ["views"] = new[] { new { viewId = id + ".notes", displayName = "Notes", route = "/notes", defaultPlacement = "middle", showInHotbar = true } },
                ["requiredHostCapabilities"] = new[] { "browser-bridge.v1" }
            };
            if (invalidBrowserField is not null)
                presentation[invalidBrowserField] = invalidBrowserField switch
                {
                    "role" => "runtime",
                    "kind" => "web",
                    "entryPoint" => "app.js",
                    "requiredHostCapabilities" => new[] { "web-bridge.v1" },
                    _ => null
                };
            targets.Add(presentation);
        }
        if (browserHtml is not null || sharedHtml)
        {
            var presentation = Directory.CreateDirectory(Path.Combine(folder, "payload", "app", "browser-wasm"));
            await File.WriteAllTextAsync(Path.Combine(presentation.FullName, "app.js"), "// inert fixture");
            if (browserHtml is not null)
                await File.WriteAllTextAsync(Path.Combine(presentation.FullName, "index.html"), browserHtml);
            if (sharedHtml)
            {
                var appShared = Directory.CreateDirectory(Path.Combine(folder, "payload", "app", "shared"));
                await File.WriteAllTextAsync(Path.Combine(appShared.FullName, "index.html"), "native");
            }
        }
        var shared = Directory.CreateDirectory(Path.Combine(folder, "payload", "shared"));
        await File.WriteAllTextAsync(Path.Combine(shared.FullName, "help.txt"), "example");
        var contracts = shared.CreateSubdirectory("contracts");
        await File.WriteAllTextAsync(Path.Combine(contracts.FullName, "rpc-model-projection.v1.json"),
            "{\n  \"schemaVersion\": 1,\n  \"packageId\": " + JsonSerializer.Serialize(id)
            + ",\n  \"packageVersion\": \"1.0.0\",\n  \"contracts\": []\n}\n");
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest", "sunder-package.json"), JsonSerializer.Serialize(new
        {
            archiveFormatVersion = 1, manifestVersion = version, id, name = "Example", version = "1.0.0", targets,
        }));
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(path => Path.GetFileName(path) != "content-index.json")
            .Select(path => new { path = Path.GetRelativePath(folder, path).Replace('\\', '/'), size = new FileInfo(path).Length,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray();
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest", "content-index.json"), JsonSerializer.Serialize(new { schemaVersion = 1, files }));
    }
}
