#:property TargetFramework=net10.0
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length != 2) throw new ArgumentException("Usage: publish_libgodot_release.cs <artifact-directory> <commit>");
var (directory, commit) = (args[0], args[1]);
var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY") ?? "";
var api = Environment.GetEnvironmentVariable("GITHUB_API_URL")?.TrimEnd('/');
var token = Environment.GetEnvironmentVariable("GH_TOKEN");
if (!Regex.IsMatch(commit, "^[0-9a-f]{40}$") ||
    !Regex.IsMatch(repository, "^[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$") ||
    string.IsNullOrEmpty(api) || string.IsNullOrEmpty(token))
    throw new InvalidOperationException("A full commit SHA, GitHub repository, API URL and GH_TOKEN are required.");
var archive = Path.Combine(directory, "libgodot-windows-x64.zip");
var manifestFile = Path.Combine(directory, "manifest.json");
using var manifestDocument = JsonDocument.Parse(File.ReadAllText(manifestFile));
var manifest = manifestDocument.RootElement;
string Get(JsonElement item, string name) =>
    item.GetProperty(name).GetString() ?? throw new InvalidDataException($"Missing manifest field: {name}");
var packageVersion = Get(manifest, "packageVersion");
if (manifest.GetProperty("schemaVersion").GetInt32() != 1 || Get(manifest, "godotCommit") != commit ||
    !Regex.IsMatch(Get(manifest, "upstreamCommit"), "^[0-9a-f]{40}$") ||
    Get(manifest, "platform") != "windows-x64" || Get(manifest, "configuration") != "editor-mono-speed" ||
    Get(manifest, "archive") != "libgodot-windows-x64.zip" ||
    !Regex.IsMatch(packageVersion, @"^[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?-fork\.[0-9]+\.[0-9]+\.[0-9]+$") ||
    packageVersion != $"{Get(manifest, "upstreamVersion")}-fork.{Get(manifest, "forkVersion")}" ||
    Get(manifest, "sha256") != Hash(archive))
    throw new InvalidDataException("The artifact manifest does not match the commit or archive.");

using var client = new HttpClient();
client.DefaultRequestHeaders.UserAgent.ParseAdd("LibGodot-fork-release");
client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
var baseUrl = $"{api}/repos/{repository}";
async Task<JsonElement?> OptionalGet(string url)
{
    using var response = await client.GetAsync(url);
    if (response.StatusCode == HttpStatusCode.NotFound) return null;
    response.EnsureSuccessStatusCode();
    using var result = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    return result.RootElement.Clone();
}
for (var page = 1; ; page++)
{
    using var response = await client.GetAsync($"{baseUrl}/releases?per_page=100&page={page}");
    response.EnsureSuccessStatusCode();
    using var releases = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    var items = releases.RootElement.EnumerateArray().ToArray();
    if (items.Any(item => string.Equals(Get(item, "tag_name"), packageVersion, StringComparison.OrdinalIgnoreCase)))
        throw new InvalidOperationException($"A release for {packageVersion} already exists; refusing to publish.");
    if (items.Length < 100) break;
}
if (await OptionalGet($"{baseUrl}/git/ref/tags/{packageVersion}") is not null)
    throw new InvalidOperationException($"Tag {packageVersion} already exists; refusing to publish.");
var reference = new JsonObject { ["ref"] = $"refs/tags/{packageVersion}", ["sha"] = commit };
using (var content = new StringContent(reference.ToJsonString(), Encoding.UTF8, "application/json"))
using (var response = await client.PostAsync($"{baseUrl}/git/refs", content))
{
    response.EnsureSuccessStatusCode();
    using var created = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    var obj = created.RootElement.GetProperty("object");
    if (Get(obj, "type") != "commit" || Get(obj, "sha") != commit)
        throw new InvalidOperationException($"Tag {packageVersion} does not identify the expected commit.");
}
RunGh(["release", "create", packageVersion, archive, manifestFile, "--repo", repository, "--verify-tag",
    "--title", $"LibGodot {packageVersion}", "--notes", $"Windows x64 LibGodot build of commit {commit}."]);

static string Hash(string path)
{
    using var stream = File.OpenRead(path);
    return Convert.ToHexStringLower(SHA256.HashData(stream));
}
static void RunGh(string[] arguments)
{
    var start = new ProcessStartInfo("gh");
    foreach (var argument in arguments) start.ArgumentList.Add(argument);
    using var process = Process.Start(start) ?? throw new InvalidOperationException("Unable to start gh.");
    process.WaitForExit();
    if (process.ExitCode != 0) throw new InvalidOperationException($"gh release {arguments[1]} failed (exit {process.ExitCode}).");
}
