using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SecuroLauncher.Core;

public sealed record SecuroUpdate(string InstalledTag, string AvailableTag);

internal sealed class ReleaseRegistry(HttpClient http)
{
    private const string Api = "https://api.github.com/repos/securo-finance/securo";
    private const string Registry = "https://ghcr.io";

    internal async Task<string> LatestTagAsync(CancellationToken token)
    {
        using var release = await GetGitHubAsync(Api + "/releases/latest", token);
        var tag = ReadString(release.RootElement, "tag_name");
        return ParseVersion(tag) is not null ? tag! :
            throw new LauncherException("GitHub returned an unsupported Securo release tag.");
    }

    internal async Task<(byte[] Compose, string Backend, string Frontend)> DownloadAsync(string tag, CancellationToken token)
    {
        if (ParseVersion(tag) is not { } version)
            throw new LauncherException("The selected Securo release tag is unsupported.");
        using var commit = await GetGitHubAsync(Api + "/commits/" + tag, token);
        var sha = ReadString(commit.RootElement, "sha");
        if (sha is null || !Regex.IsMatch(sha, @"\A[0-9a-f]{40}\z"))
            throw new LauncherException("GitHub did not return an immutable Securo commit for the release.");

        var compose = http.GetByteArrayAsync(
            $"https://raw.githubusercontent.com/securo-finance/securo/{sha}/docker-compose.prod.yml", token);
        var backend = DigestAsync("securo-backend", version.ToString(), token);
        var frontend = DigestAsync("securo-frontend", version.ToString(), token);
        await Task.WhenAll(compose, backend, frontend);
        return (await compose, await backend, await frontend);
    }

    internal static Version? ParseVersion(string? tag) =>
        tag is not null && Regex.IsMatch(tag, @"\Av\d+\.\d+\.\d+\z") &&
        Version.TryParse(tag.AsSpan(1), out var version) ? version : null;

    internal static bool IsDigest(string? digest) =>
        digest is not null && Regex.IsMatch(digest, @"\Asha256:[0-9a-f]{64}\z");

    private async Task<JsonDocument> GetGitHubAsync(string url, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd("SecuroLauncher/1.0");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var response = await http.SendAsync(request, token);
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonDocument>(cancellationToken: token) ?? throw new JsonException();
    }

    private async Task<string> DigestAsync(string image, string version, CancellationToken token)
    {
        var name = "securo-finance/" + image;
        using var credentials = await http.GetFromJsonAsync<JsonDocument>(
            $"{Registry}/token?service=ghcr.io&scope=repository:{name}:pull", token);
        var bearer = credentials is null ? null : ReadString(credentials.RootElement, "token");
        if (string.IsNullOrWhiteSpace(bearer))
            throw new LauncherException("GitHub Container Registry did not authorize access to the release image.");

        using var manifest = new HttpRequestMessage(HttpMethod.Head, $"{Registry}/v2/{name}/manifests/{version}");
        manifest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        manifest.Headers.Accept.ParseAdd("application/vnd.oci.image.index.v1+json");
        manifest.Headers.Accept.ParseAdd("application/vnd.oci.image.manifest.v1+json");
        manifest.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.list.v2+json");
        manifest.Headers.Accept.ParseAdd("application/vnd.docker.distribution.manifest.v2+json");
        using var response = await http.SendAsync(manifest, token);
        response.EnsureSuccessStatusCode();
        var digest = response.Headers.TryGetValues("Docker-Content-Digest", out var values) ? values.FirstOrDefault() : null;
        return IsDigest(digest) ? digest! : throw new LauncherException("The release image did not have a verifiable registry digest.");
    }

    private static string? ReadString(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) &&
        property.ValueKind == JsonValueKind.String ? property.GetString() : null;
}
