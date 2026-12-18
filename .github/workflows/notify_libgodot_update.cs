#:property TargetFramework=net10.0
using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

if (args.Length is < 2 or > 3 || (args.Length == 3 && (!int.TryParse(args[2], out var parsed) || parsed < 0)))
    throw new ArgumentException("Usage: notify_libgodot_update.cs <commit> <package-version> [pull-request-number]");
var commit = args[0];
var packageVersion = args[1];
var pullRequest = args.Length == 3 ? int.Parse(args[2]) : 0;
var repository = Environment.GetEnvironmentVariable("GITHUB_REPOSITORY");
var api = Environment.GetEnvironmentVariable("GITHUB_API_URL")?.TrimEnd('/');
var readToken = Environment.GetEnvironmentVariable("GH_TOKEN");
var dispatchToken = Environment.GetEnvironmentVariable("LIBGODOT_SYNC_SUBMODULE");
if (!Regex.IsMatch(commit, "^[0-9a-f]{40}$") ||
    !Regex.IsMatch(packageVersion, @"^[0-9]+\.[0-9]+\.[0-9]+(?:-[A-Za-z0-9.-]+)?-fork\.[0-9]+\.[0-9]+\.[0-9]+$") ||
    repository != "Souchy/godot" ||
    string.IsNullOrEmpty(api) || string.IsNullOrEmpty(readToken) || string.IsNullOrEmpty(dispatchToken))
    throw new InvalidOperationException("Expected the Souchy/godot repository, a full commit SHA, API URL and both workflow tokens.");

using var client = new HttpClient();
client.DefaultRequestHeaders.UserAgent.ParseAdd("LibGodot-fork-notify");
client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
client.DefaultRequestHeaders.Add("X-GitHub-Api-Version", "2022-11-28");
var baseUrl = $"{api}/repos/{repository}";
async Task<JsonElement> Get(string url)
{
    using var request = new HttpRequestMessage(HttpMethod.Get, url);
    request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readToken);
    using var response = await client.SendAsync(request);
    response.EnsureSuccessStatusCode();
    using var document = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
    return document.RootElement.Clone();
}

var release = await Get($"{baseUrl}/releases/tags/{packageVersion}");
if (release.GetProperty("draft").GetBoolean() || StringValue(release, "tag_name") != packageVersion)
    throw new InvalidOperationException("The versioned release is not published.");
var reference = await Get($"{baseUrl}/git/ref/tags/{packageVersion}");
if (StringValue(reference, "object", "type") != "commit" || StringValue(reference, "object", "sha") != commit)
    throw new InvalidOperationException("The release tag does not identify the expected fork commit.");

var candidates = new List<JsonElement>();
if (pullRequest > 0)
    candidates.Add(await Get($"{baseUrl}/pulls/{pullRequest}"));
else
{
    var page = 1;
    int count;
    do
    {
        var batch = await Get($"{baseUrl}/commits/{commit}/pulls?per_page=100&page={page++}");
        count = batch.GetArrayLength();
        candidates.AddRange(batch.EnumerateArray());
    } while (count == 100);
}
var matches = candidates.Where(candidate =>
    !string.IsNullOrEmpty(StringValue(candidate, "merged_at")) &&
    StringValue(candidate, "merge_commit_sha") == commit &&
    StringValue(candidate, "base", "ref") == "libgodot" &&
    string.Equals(StringValue(candidate, "base", "repo", "full_name"), repository, StringComparison.OrdinalIgnoreCase) &&
    string.Equals(StringValue(candidate, "head", "repo", "full_name"), repository, StringComparison.OrdinalIgnoreCase)).ToArray();
if (matches.Length != 1)
    throw new InvalidOperationException($"Expected one merged fork PR for commit {commit}; found {matches.Length}. Supply the PR number on manual retry or inspect the push.");

var branch = StringValue(matches[0], "head", "ref");
if (string.IsNullOrEmpty(branch) || branch.StartsWith('-') || branch.Equals("csharp", StringComparison.OrdinalIgnoreCase))
    throw new InvalidOperationException("The merged PR has an invalid source branch.");
var git = new ProcessStartInfo("git") { RedirectStandardOutput = true };
foreach (var argument in new[] { "check-ref-format", "--branch", branch }) git.ArgumentList.Add(argument);
using (var process = Process.Start(git) ?? throw new InvalidOperationException("Unable to start git."))
{
    await process.StandardOutput.ReadToEndAsync();
    await process.WaitForExitAsync();
    if (process.ExitCode != 0) throw new InvalidOperationException("The merged PR has an invalid source branch.");
}
var number = matches[0].GetProperty("number").GetInt32();
var body = new JsonObject
{
    ["event_type"] = "libgodot-fork-release",
    ["client_payload"] = new JsonObject { ["commit"] = commit, ["package_version"] = packageVersion, ["branch"] = branch, ["pull_request"] = number }
};
using var dispatch = new HttpRequestMessage(HttpMethod.Post, $"{api}/repos/Souchy/libgodot_example/dispatches");
dispatch.Headers.Authorization = new AuthenticationHeaderValue("Bearer", dispatchToken);
dispatch.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
using var dispatchResponse = await client.SendAsync(dispatch);
dispatchResponse.EnsureSuccessStatusCode();
Console.WriteLine($"Sent notification for {commit} from PR #{number}, branch {branch}.");

static string? StringValue(JsonElement element, params string[] path)
{
    foreach (var name in path)
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out element))
            return null;
    return element.ValueKind == JsonValueKind.String ? element.GetString() : null;
}
