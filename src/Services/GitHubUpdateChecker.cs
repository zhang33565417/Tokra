using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tokra.Services;

internal static class GitHubUpdateChecker
{
    private const string Repository = "zhang33565417/Tokra";

    internal sealed record Release(Version Version, Uri DownloadPage);

    private sealed record ReleaseResponse(
        [property: JsonPropertyName("tag_name")] string? Tag,
        [property: JsonPropertyName("draft")] bool Draft,
        [property: JsonPropertyName("prerelease")] bool Prerelease);

    internal static async Task<Release?> CheckAsync(
        HttpClient client, Version currentVersion, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get,
            $"https://api.github.com/repos/{Repository}/releases/latest");
        request.Headers.UserAgent.ParseAdd("Tokra");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");

        try
        {
            using HttpResponseMessage response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            ReleaseResponse? release = await response.Content.ReadFromJsonAsync<ReleaseResponse>(
                cancellationToken: cancellationToken).ConfigureAwait(false);
            if (release is not { Draft: false, Prerelease: false, Tag: { } tag })
            {
                return null;
            }

            string versionText = tag.StartsWith('v') || tag.StartsWith('V') ? tag[1..] : tag;
            if (!Version.TryParse(versionText, out Version? version)
                || version.Build < 0 || version.Revision >= 0
                || versionText != version.ToString(3)
                || version <= currentVersion)
            {
                return null;
            }

            return new Release(version, new Uri($"https://github.com/{Repository}/releases/tag/{tag}"));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException
            or InvalidOperationException)
        {
            return null;
        }
    }
}
