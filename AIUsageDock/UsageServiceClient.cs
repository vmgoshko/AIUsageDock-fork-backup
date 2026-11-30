using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using AIUsageDock.Models;

namespace AIUsageDock;

internal sealed class UsageServiceClient
{
    private sealed record Settings(string Url, string Token);
    public sealed record Profile(string Id, string Provider, string Name, string Status,
        DateTimeOffset? FetchedAt, Limit[]? Limits);
    public sealed record Limit(string Id, string Name, int? WindowMinutes, double UsedPercent, DateTimeOffset? ResetsAt);
    private sealed record HistoryPoint(DateTimeOffset At, Limit[] Limits);
    private sealed record HistoryEnvelope(HistoryPoint[] Samples);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient client;

    internal UsageServiceClient(Uri address, string token, HttpMessageHandler? handler = null)
    {
        client = new(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
        {
            BaseAddress = new Uri(address.GetLeftPart(UriPartial.Authority)),
            Timeout = TimeSpan.FromSeconds(4)
        };
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    public static UsageServiceClient? Load()
    {
        var path = Path.Combine(CodexProfiles.Root, "service.json");
        if (!File.Exists(path)) return null;
        var settings = JsonSerializer.Deserialize<Settings>(File.ReadAllText(path), Json);
        if (settings is null || !Uri.TryCreate(settings.Url, UriKind.Absolute, out var address) ||
            address.Scheme != "http" || !address.IsLoopback || string.IsNullOrWhiteSpace(settings.Token))
            throw new InvalidDataException("The AI Usage Service connection settings are invalid.");
        return new(address, settings.Token);
    }

    public async Task<Profile[]> GetProfilesAsync(CancellationToken token = default)
    {
        var document = await client.GetFromJsonAsync<JsonElement>("/v1/profiles", cancellationToken: token).ConfigureAwait(false);
        return document.GetProperty("profiles").Deserialize<Profile[]>(Json) ?? [];
    }

    public async Task<Profile> CreateAsync(string provider, string name)
    {
        using var response = await client.PostAsJsonAsync("/v1/profiles", new { provider, name }).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
        return await response.Content.ReadFromJsonAsync<Profile>().ConfigureAwait(false)
            ?? throw new IOException("The service returned an empty profile.");
    }

    private static string PathFor(string id) => "/v1/profiles/" + Uri.EscapeDataString(id);

    public async Task StartLoginAsync(string id)
    {
        using var response = await client.PostAsync(PathFor(id) + "/login", null).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task RenameAsync(string id, string name)
    {
        using var response = await client.PatchAsJsonAsync(PathFor(id), new { name }).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task RemoveAsync(string id)
    {
        using var response = await client.DeleteAsync(PathFor(id)).ConfigureAwait(false);
        await EnsureSuccessAsync(response).ConfigureAwait(false);
    }

    public async Task<Profile?> ReadAsync(string id, bool force, CancellationToken token)
    {
        if (force)
        {
            using var request = await client.PostAsync(PathFor(id) + "/refresh", null, token).ConfigureAwait(false);
            await EnsureSuccessAsync(request).ConfigureAwait(false);
        }
        return await client.GetFromJsonAsync<Profile>(PathFor(id), cancellationToken: token).ConfigureAwait(false);
    }

    public UsageSample[] History(string id, DateTimeOffset since)
    {
        var result = client.GetFromJsonAsync<HistoryEnvelope>(PathFor(id) + "/history").GetAwaiter().GetResult();
        return result?.Samples.Where(p => p.At >= since).OrderBy(p => p.At).Select(point =>
        {
            var session = point.Limits.FirstOrDefault(l => l.Id == "5h");
            var weekly = point.Limits.FirstOrDefault(l => l.Id == "weekly");
            return new UsageSample(point.At, session?.UsedPercent, weekly?.UsedPercent, session?.ResetsAt, weekly?.ResetsAt);
        }).ToArray() ?? [];
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response)
    {
        if (response.IsSuccessStatusCode) return;
        string? message = null;
        try
        {
            var result = await response.Content.ReadFromJsonAsync<JsonElement>().ConfigureAwait(false);
            if (result.TryGetProperty("error", out var error)) message = error.GetString();
        }
        catch (Exception e) when (e is JsonException or NotSupportedException) { }
        throw new HttpRequestException(message ?? $"AI Usage Service returned {(int)response.StatusCode}");
    }
}

internal sealed class RemoteUsageProvider(UsageServiceClient service, CodexAccount account) : IUsageProvider
{
    public string Id => account.Id;
    public string DisplayName { get; internal set; } = account.Name;
    public string IconName => account.Service;
    public UsageHistory History { get; } = new(since => service.History(account.Id, since));

    public async Task<UsageResult> GetAsync(bool force = false, CancellationToken cancellationToken = default)
    {
        try
        {
            var profile = await service.ReadAsync(Id, force, cancellationToken).ConfigureAwait(false);
            if (profile is { Status: "signing_in" }) return UsageResult.Failure(UsageFailureReason.InvalidData, "Sign-in in progress");
            if (profile is { Status: "sign_in_required" }) return UsageResult.Failure(UsageFailureReason.NotSignedIn, "Sign in from the band");
            if (profile is { Status: "cli_missing" }) return UsageResult.Failure(UsageFailureReason.CliUnavailable, "Provider CLI not installed");
            if (profile?.FetchedAt is not { } at || profile.Limits is not { Length: > 0 })
                return UsageResult.Failure(UsageFailureReason.InvalidData, "Waiting for first usage sample");
            var now = DateTimeOffset.UtcNow;
            var windows = profile.Limits.Where(w => w.ResetsAt is null || w.ResetsAt > now).Select(w => new UsageWindow(
                w.Id switch
                {
                    "5h" => UsageWindowKind.Session, "weekly" => UsageWindowKind.Weekly,
                    "monthly" => UsageWindowKind.Monthly, _ when w.Id.StartsWith("weekly-", StringComparison.Ordinal) => UsageWindowKind.Weekly,
                    _ => UsageWindowKind.Other
                }, w.Name, w.UsedPercent, w.ResetsAt, w.WindowMinutes)).ToArray();
            if (windows.Length == 0) return UsageResult.Failure(UsageFailureReason.InvalidData, "Waiting for renewed limits");
            return UsageResult.Success(new(account.Service == "codex" ? "Codex" : "Claude", null, windows, at,
                "AI Usage Service", profile.Status != "ok"));
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested &&
            error is HttpRequestException or JsonException or TaskCanceledException)
        {
            return UsageResult.Failure(UsageFailureReason.ProcessFailed, "AI Usage Service unavailable");
        }
    }

    public void Dispose() { }
}
