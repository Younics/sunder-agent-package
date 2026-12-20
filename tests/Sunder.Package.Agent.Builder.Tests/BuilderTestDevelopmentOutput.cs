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

    internal static async Task WriteFilesAsync(MakerApp.BuilderProjectInspection project, string folder,
        string workerFramework, string? appFramework = null)
    {
        var rid = MakerApp.BuilderToolchainPlatform.Current.DotnetRid;
        Directory.CreateDirectory(Path.Combine(folder, "manifest"));
        var payload = Path.Combine(folder, "payload", "runtime", rid);
        Directory.CreateDirectory(payload);
        var entryPoint = workerFramework == "node24" ? "worker.cjs" : "Worker.dll";
        await File.WriteAllTextAsync(Path.Combine(payload, entryPoint), "// inert output fixture, never executed\n");
        List<object> targets = [new { role = "runtime", rid, kind = "worker", entryPoint, targetFramework = workerFramework }];
        if (appFramework is not null)
        {
            var app = Directory.CreateDirectory(Path.Combine(folder, "payload", "app", rid));
            await File.WriteAllTextAsync(Path.Combine(app.FullName, "App.dll"), "inert output fixture");
            targets.Add(new { role = "app", rid, kind = "avalonia", entryPoint = "App.dll", targetFramework = appFramework });
        }
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest", "sunder-package.json"), JsonSerializer.Serialize(new
        {
            archiveFormatVersion = 1, manifestVersion = 1, id = project.PackageId, version = "1.0.0", targets,
        }));
        var files = Directory.GetFiles(folder, "*", SearchOption.AllDirectories).Where(path => Path.GetFileName(path) != "content-index.json")
            .Select(path => new { path = Path.GetRelativePath(folder, path).Replace('\\', '/'), size = new FileInfo(path).Length,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path))) }).ToArray();
        await File.WriteAllTextAsync(Path.Combine(folder, "manifest", "content-index.json"), JsonSerializer.Serialize(new { schemaVersion = 1, files }));
    }
}
