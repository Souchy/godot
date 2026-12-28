#:property TargetFramework=net10.0
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length != 1)
    throw new ArgumentException("Usage: build_libgodot_artifact.cs <output-directory> | --check-only");
var checkOnly = args[0] == "--check-only";
var root = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(SourcePath())!, "..", ".."));
var output = checkOnly ? "" : Path.GetFullPath(args[0]);
if (!checkOnly && Path.Exists(output))
    throw new IOException($"Output directory already exists: {output}");
Directory.SetCurrentDirectory(root);

if (Run("git", ["status", "--porcelain=v1", "--untracked-files=no"], capture: true) != "")
    throw new InvalidOperationException("The Godot source checkout must be clean before building a release artifact.");
var commit = Run("git", ["rev-parse", "--verify", "HEAD"], capture: true);
if (!Regex.IsMatch(commit, "^[0-9a-f]{40}$"))
    throw new InvalidOperationException("Unable to identify the Godot source commit.");
var forkVersion = File.ReadAllText("libgodot-version.txt").Trim();
if (!Regex.IsMatch(forkVersion, @"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$"))
    throw new InvalidOperationException("libgodot-version.txt must contain a three-part fork version.");
var upstreamCommit = File.ReadAllText(Path.Combine(".github", "libgodot-upstream.txt")).Trim();
if (!Regex.IsMatch(upstreamCommit, "^[0-9a-f]{40}$"))
    throw new InvalidDataException(".github/libgodot-upstream.txt must contain the full upstream commit SHA.");
Run("git", ["merge-base", "--is-ancestor", upstreamCommit, "HEAD"]);
var versions = Run("python",
    ["-c", "import version; base=f'{version.major}.{version.minor}.{version.patch}'; print(base + ('' if version.status == 'stable' else '-' + version.status)); print(f'{version.major}.{version.minor}' + (f'.{version.patch}' if version.patch else '') + '-' + version.status)"],
    capture: true).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
if (versions.Length != 2 || !Regex.IsMatch(versions[0], @"^[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?$") ||
    !Regex.IsMatch(versions[1], @"^[0-9]+\.[0-9]+(?:\.[0-9]+)?-[A-Za-z0-9.-]+$"))
    throw new InvalidOperationException("Unable to read the upstream Godot version.");
var releaseRef = $"refs/tags/{versions[1]}";
var remoteTags = Run("git", ["ls-remote", "--tags", "upstream", releaseRef, $"{releaseRef}^{{}}"], capture: true)
    .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
    .Select(line => line.Split('\t', 2)).Where(parts => parts.Length == 2).ToArray();
var upstreamTagCommit = remoteTags.FirstOrDefault(parts => parts[1] == $"{releaseRef}^{{}}") ??
    remoteTags.FirstOrDefault(parts => parts[1] == releaseRef);
var upstreamVersion = upstreamTagCommit is not null && upstreamTagCommit[0] == upstreamCommit
    ? versions[0] : $"{versions[0]}-commit.{upstreamCommit[..12]}";
var packageVersion = $"{upstreamVersion}-fork.{forkVersion}";
var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
var api = Environment.GetEnvironmentVariable("GITHUB_API_URL")?.TrimEnd('/');
var token = Environment.GetEnvironmentVariable("GH_TOKEN");
if (!Regex.IsMatch(repository, "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") ||
    string.IsNullOrEmpty(api) || string.IsNullOrEmpty(token))
    throw new InvalidOperationException("GITHUB_REPOSITORY, GITHUB_API_URL and GH_TOKEN are required to check the release version.");
using (var client = new HttpClient())
{
    client.DefaultRequestHeaders.UserAgent.ParseAdd("LibGodot-fork-build");
    client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
    client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    var baseUrl = $"{api}/repos/{repository}";
    using var reference = await client.GetAsync($"{baseUrl}/git/ref/tags/{packageVersion}");
    if (reference.StatusCode != HttpStatusCode.NotFound)
    {
        reference.EnsureSuccessStatusCode();
        throw new InvalidOperationException($"Tag {packageVersion} already exists; choose a new fork version.");
    }
    for (var page = 1; ; page++)
    {
        using var response = await client.GetAsync($"{baseUrl}/releases?per_page=100&page={page}");
        response.EnsureSuccessStatusCode();
        using var releases = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
        var items = releases.RootElement.EnumerateArray().ToArray();
        if (items.Any(item => string.Equals(item.GetProperty("tag_name").GetString(), packageVersion, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"A release for {packageVersion} already exists; choose a new fork version.");
        if (items.Length < 100) break;
    }
}
if (checkOnly)
{
    Console.WriteLine($"Release version {packageVersion} is available.");
    return;
}
var angle = Environment.GetEnvironmentVariable("GODOT_ANGLE_LIBS");
if (string.IsNullOrEmpty(angle))
    throw new InvalidOperationException("Set GODOT_ANGLE_LIBS to the directory containing the ANGLE libraries.");
string[] options =
[
    "module_mono_enabled=yes", "target=editor", "dev_build=no", "optimize=speed",
    "debug_symbols=yes", "scu_build=yes", "d3d12=yes", $"angle_libs={angle}"
];
Run("scons", [.. options, "extra_suffix=executable"]);
Run(Path.Combine(root, "bin", "godot.windows.editor.x86_64.executable.mono.exe"),
    ["--headless", "--generate-mono-glue", "./modules/mono/glue"]);
Directory.CreateDirectory(Path.Combine("bin", "GodotSharp", "Tools", "nupkgs"));
Run("python", ["modules/mono/build_scripts/build_assemblies.py", "--godot-output-dir", "./bin", "--no-deprecated"]);
Run("scons", [.. options, "library_type=shared_library", "extra_suffix=shared_library"]);

string[] required =
[
    @"bin\godot.windows.editor.x86_64.executable.mono.exe",
    @"bin\godot.windows.editor.x86_64.shared_library.dll",
    @"bin\D3D12Core.dll", @"bin\d3d12SDKLayers.dll",
    @"bin\GodotSharp\Api\Debug\GodotSharp.dll", @"bin\GodotSharp\Api\Debug\GodotSharp.xml",
    @"bin\GodotSharp\Api\Debug\GodotSharpEditor.dll", @"bin\GodotSharp\Api\Debug\GodotSharpEditor.xml",
    @"bin\GodotSharp\Api\Debug\GodotPlugins.runtimeconfig.json", @"bin\GodotSharp\Api\Debug\GodotPlugins.deps.json",
    @"bin\GodotSharp\Api\Release\GodotSharp.dll", @"bin\GodotSharp\Api\Release\GodotPlugins.runtimeconfig.json",
    @"bin\GodotSharp\Api\Release\GodotPlugins.deps.json", @"bin\GodotSharp\Tools\nupkgs"
];
foreach (var path in required)
    if (!Path.Exists(path)) throw new FileNotFoundException($"Required build output is missing: {path}");
var packages = Path.Combine("bin", "GodotSharp", "Tools", "nupkgs");
if (Directory.GetFiles(packages, "Godot.NET.Sdk.*.nupkg").Length == 0)
    throw new InvalidDataException("The Godot.NET.Sdk NuGet package is missing.");
if (Directory.GetFiles(packages, "Godot.SourceGenerators.*.nupkg").Length == 0)
    throw new InvalidDataException("The Godot.SourceGenerators NuGet package is missing.");
if (Directory.GetFiles("bin", "godot.windows.editor.x86_64.shared_library*.pdb").Length == 0)
    throw new InvalidDataException("The native shared-library symbols are missing.");
var localData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
if (string.IsNullOrEmpty(localData)) throw new InvalidOperationException("LOCALAPPDATA is required for Direct3D12 notices.");
var agility = Path.Combine(localData, "Godot", "build_deps", "agility_sdk");
string[] notices = ["LICENSE.txt", "LICENSE-CODE.txt", "distributable files.txt"];
foreach (var name in notices)
    if (!File.Exists(Path.Combine(agility, name))) throw new FileNotFoundException($"Direct3D12 notice is missing: {name}");

var content = Path.Combine(output, "content");
var destinationBin = Path.Combine(content, "bin");
Directory.CreateDirectory(destinationBin);
Directory.CreateDirectory(Path.Combine(content, "agility_sdk"));
foreach (var name in new[]
{
    "godot.windows.editor.x86_64.executable.mono.exe", "godot.windows.editor.x86_64.shared_library.dll",
    "D3D12Core.dll", "d3d12SDKLayers.dll"
})
    File.Copy(Path.Combine("bin", name), Path.Combine(destinationBin, name));
foreach (var pattern in new[]
{
    "godot.windows.editor.x86_64.executable.mono*.pdb",
    "godot.windows.editor.x86_64.shared_library*.pdb",
    "godot.windows.editor.x86_64.executable.mono.console.exe"
})
    foreach (var file in Directory.EnumerateFiles("bin", pattern))
        File.Copy(file, Path.Combine(destinationBin, Path.GetFileName(file)));
foreach (var configuration in new[] { "Debug", "Release" })
{
    var source = Path.Combine("bin", "GodotSharp", "Api", configuration);
    var destination = Path.Combine(destinationBin, "GodotSharp", "Api", configuration);
    Directory.CreateDirectory(destination);
    foreach (var file in Directory.EnumerateFiles(source))
        if (new[] { ".dll", ".json", ".xml", ".pdb" }.Contains(Path.GetExtension(file), StringComparer.OrdinalIgnoreCase))
            File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
}
CopyDirectory(Path.Combine("bin", "GodotSharp", "Tools"), Path.Combine(destinationBin, "GodotSharp", "Tools"));
foreach (var name in notices) File.Copy(Path.Combine(agility, name), Path.Combine(content, "agility_sdk", name));
var archive = Path.Combine(output, "libgodot-windows-x64.zip");
ZipFile.CreateFromDirectory(content, archive);
if (new FileInfo(archive).Length >= 2147483648L)
    throw new InvalidDataException("The runtime archive exceeds the GitHub release asset size limit.");
using var stream = File.OpenRead(archive);
var manifest = new JsonObject
{
    ["schemaVersion"] = 1, ["godotCommit"] = commit, ["upstreamVersion"] = upstreamVersion,
    ["upstreamCommit"] = upstreamCommit, ["forkVersion"] = forkVersion, ["packageVersion"] = packageVersion,
    ["platform"] = "windows-x64", ["configuration"] = "editor-mono-speed",
    ["archive"] = "libgodot-windows-x64.zip", ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(stream))
};
File.WriteAllText(Path.Combine(output, "manifest.json"), manifest.ToJsonString());

static string SourcePath([CallerFilePath] string path = "") => path;
static string Run(string executable, string[] arguments, bool capture = false)
{
    var start = new ProcessStartInfo(executable) { RedirectStandardOutput = capture };
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException($"Unable to start {executable}.");
    var output = capture ? process.StandardOutput.ReadToEnd().Trim() : "";
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"{executable} failed with exit code {process.ExitCode}.");
    return output;
}
static void CopyDirectory(string source, string destination)
{
    Directory.CreateDirectory(destination);
    foreach (var directory in Directory.EnumerateDirectories(source))
        if (!new[] { "bin", "obj" }.Contains(Path.GetFileName(directory), StringComparer.OrdinalIgnoreCase))
            CopyDirectory(directory, Path.Combine(destination, Path.GetFileName(directory)));
    foreach (var file in Directory.EnumerateFiles(source))
        File.Copy(file, Path.Combine(destination, Path.GetFileName(file)));
}
