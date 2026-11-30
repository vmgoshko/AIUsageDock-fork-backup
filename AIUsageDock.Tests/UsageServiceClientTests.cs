using System.Net;
using System.Net.Http.Json;
using Xunit;

namespace AIUsageDock.Tests;

public sealed class UsageServiceClientTests
{
    [Fact]
    public async Task ExistingDockBandAndProfileIdSurviveServiceSync()
    {
        var root = Path.Combine(Path.GetTempPath(), "AIUsageServiceTest", Guid.NewGuid().ToString("N"));
        try
        {
            var client = new UsageServiceClient(new Uri("http://127.0.0.1:8770"), "test-key",
                new FixtureHandler(MessageFor));
            // Use an existing catalog to exercise the original pinned band's identity.
            var existingPath = Path.Combine(root, "existing.json");
            _ = new AccountCatalog(existingPath);
            var catalog = new AccountCatalog(existingPath, service: client);
            using var commands = new AIUsageDockCommandsProvider(catalog, false);
            var bandId = Assert.Single(commands.GetDockBands()!).Command.Id;
            await catalog.SyncAsync();
            Assert.Equal(bandId, Assert.Single(commands.GetDockBands()!).Command.Id);
            var account = Assert.Single(catalog.Accounts);
            Assert.Equal("codex", account.Id);
            Assert.Equal("Imported profile", account.Name);

            using var provider = new RemoteUsageProvider(client, account);
            var result = await provider.GetAsync();
            Assert.Equal(72, result.Snapshot?.Session?.RemainingPercent);
            Assert.Single(provider.History.GetSamples(DateTimeOffset.UtcNow.AddDays(-1)));
        }
        finally
        {
            var target = Path.GetFullPath(root);
            var testBase = Path.Combine(Path.GetTempPath(), "AIUsageServiceTest") + Path.DirectorySeparatorChar;
            if (target.StartsWith(testBase, StringComparison.OrdinalIgnoreCase) && Directory.Exists(target))
                Directory.Delete(target, recursive: true);
        }
    }

    private static HttpResponseMessage MessageFor(HttpRequestMessage request)
    {
        Assert.Equal("test-key", request.Headers.Authorization?.Parameter);
        var at = DateTimeOffset.UtcNow;
        var limit = new { id = "5h", name = "Session", windowMinutes = 300, usedPercent = 28, resetsAt = at.AddHours(1) };
        var profile = new { id = "codex", provider = "codex", name = "Imported profile", status = "ok",
            fetchedAt = at, limits = new[] { limit } };
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = request.RequestUri!.AbsolutePath switch
            {
                "/v1/profiles" => JsonContent.Create(new { profiles = new[] { profile } }),
                "/v1/profiles/codex" => JsonContent.Create(profile),
                "/v1/profiles/codex/history" => JsonContent.Create(new { samples = new[] { new { at, limits = new[] { limit } } } }),
                _ => throw new InvalidOperationException("Unexpected route")
            }
        };
    }

    private sealed class FixtureHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
