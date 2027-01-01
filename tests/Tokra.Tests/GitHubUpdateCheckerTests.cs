using System.Net;
using System.Net.Http;
using System.Text;
using Tokra.Services;

namespace Tokra.Tests;

internal static partial class Program
{
    private static async Task TestGitHubUpdateCheckerAsync()
    {
        var current = new Version(1, 2, 0);
        using var handler = new GitHubReleaseHandler();
        using var client = new HttpClient(handler);

        handler.Json = """{"tag_name":"v1.10.0","draft":false,"prerelease":false,"html_url":"https://example.com"}""";
        var update = await GitHubUpdateChecker.CheckAsync(client, current, CancellationToken.None);
        AssertEqual(new Version(1, 10, 0), update?.Version, "版本按数字比较");
        AssertEqual("https://github.com/zhang33565417/Tokra/releases/tag/v1.10.0",
            update?.DownloadPage.AbsoluteUri, "打开对应的 GitHub 发布页");

        foreach (string json in new[]
        {
            """{"tag_name":"v1.2.0"}""",
            """{"tag_name":"v1.1.9"}""",
            """{"tag_name":"v2.0.0-rc.1"}""",
            """{"tag_name":"v2.0.0","prerelease":true}""",
            """{"tag_name":"v2.0.0","draft":true}""",
            """{"tag_name":"latest"}""",
            "{ broken JSON"
        })
        {
            handler.Json = json;
            AssertEqual<GitHubUpdateChecker.Release?>(null,
                await GitHubUpdateChecker.CheckAsync(client, current, CancellationToken.None), json);
        }

        handler.Status = HttpStatusCode.NotFound;
        AssertEqual<GitHubUpdateChecker.Release?>(null,
            await GitHubUpdateChecker.CheckAsync(client, current, CancellationToken.None), "暂无发布");
        handler.Offline = true;
        AssertEqual<GitHubUpdateChecker.Release?>(null,
            await GitHubUpdateChecker.CheckAsync(client, current, CancellationToken.None), "离线");
    }

    private sealed class GitHubReleaseHandler : HttpMessageHandler
    {
        public string Json { get; set; } = "{}";
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public bool Offline { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            AssertEqual(HttpMethod.Get, request.Method, "GitHub 请求方法");
            AssertEqual("https://api.github.com/repos/zhang33565417/Tokra/releases/latest",
                request.RequestUri?.AbsoluteUri, "查询最新正式版本");
            AssertEqual("Tokra", request.Headers.UserAgent.ToString(), "GitHub 请求 User-Agent");
            if (Offline)
            {
                throw new HttpRequestException("Offline");
            }

            return Task.FromResult(new HttpResponseMessage(Status)
            {
                Content = new StringContent(Json, Encoding.UTF8, "application/json")
            });
        }
    }
}
