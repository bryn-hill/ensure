using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Ensure.Flags.Api;
using Microsoft.Extensions.Options;

namespace Ensure.Flags.Services;

/// <summary>
/// Optional Entra ID lookups for the admin UI, so people pick users and groups by name instead of pasting object ids.
/// Uses Microsoft Graph with an app registration (client credentials) that has User.Read.All and GroupMember.Read.All
/// (application permissions, admin consented). Nothing here is used for evaluation: SDKs match on the ids in tokens.
/// </summary>
public sealed class EntraDirectory(IHttpClientFactory httpFactory, IOptions<FlagsOptions> options, TimeProvider time)
{
    private HttpClient Http => httpFactory.CreateClient(HttpClientName);
    public const string HttpClientName = "Ensure.Flags.Entra";
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private string? _token;
    private DateTimeOffset _tokenExpires;

    private EntraDirectoryOptions O => options.Value.Entra;

    public bool Enabled => !string.IsNullOrWhiteSpace(O.TenantId) && !string.IsNullOrWhiteSpace(O.ClientId) && !string.IsNullOrWhiteSpace(O.ClientSecret);

    public DirectoryStatusDto Status() => new(Enabled, Enabled ? O.TenantId : null);

    public async Task<IReadOnlyList<DirectoryEntryDto>> SearchUsersAsync(string query, CancellationToken ct)
    {
        var q = Clean(query);
        if (q.Length == 0) return [];
        var search = Uri.EscapeDataString($"\"displayName:{q}\" OR \"mail:{q}\" OR \"userPrincipalName:{q}\"");
        var doc = await GetAsync($"users?$search={search}&$select=id,displayName,mail,userPrincipalName,jobTitle&$top=15", ct);
        return doc.RootElement.GetProperty("value").EnumerateArray().Select(User).ToList();
    }

    public async Task<IReadOnlyList<DirectoryEntryDto>> SearchGroupsAsync(string query, CancellationToken ct)
    {
        var q = Clean(query);
        if (q.Length == 0) return [];
        var search = Uri.EscapeDataString($"\"displayName:{q}\" OR \"mail:{q}\"");
        var doc = await GetAsync($"groups?$search={search}&$select=id,displayName,description,mail&$top=15", ct);
        return doc.RootElement.GetProperty("value").EnumerateArray().Select(Group).ToList();
    }

    /// <summary>Names for ids stored in segments. Unknown or deleted ids are left out.</summary>
    public async Task<IReadOnlyList<DirectoryEntryDto>> ResolveAsync(IReadOnlyList<string> ids, CancellationToken ct)
    {
        var valid = ids.Where(id => Guid.TryParse(id, out _)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var result = new List<DirectoryEntryDto>();
        foreach (var chunk in valid.Chunk(1000)) // getByIds takes up to 1000 ids
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, Url("directoryObjects/getByIds"))
            {
                Content = JsonContent.Create(new { ids = chunk, types = new[] { "user", "group" } })
            };
            using var doc = await SendAsync(req, ct);
            foreach (var o in doc.RootElement.GetProperty("value").EnumerateArray())
            {
                var type = o.TryGetProperty("@odata.type", out var t) ? t.GetString() : null;
                result.Add(type == "#microsoft.graph.group" ? Group(o) : User(o));
            }
        }
        return result;
    }

    private static DirectoryEntryDto User(JsonElement u) =>
        new(Str(u, "id")!, "user", Str(u, "displayName") ?? Str(u, "userPrincipalName") ?? Str(u, "id")!,
            Str(u, "mail") ?? Str(u, "userPrincipalName"));

    private static DirectoryEntryDto Group(JsonElement g) =>
        new(Str(g, "id")!, "group", Str(g, "displayName") ?? Str(g, "id")!, Str(g, "description") ?? Str(g, "mail"));

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>$search terms are quoted; drop characters that would break out of the quotes.</summary>
    private static string Clean(string? q) => new string((q ?? "").Where(c => c is not ('"' or '\\')).ToArray()).Trim();

    private string Url(string path) => O.GraphBaseUrl.TrimEnd('/') + "/" + path;

    private async Task<JsonDocument> GetAsync(string path, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, Url(path));
        req.Headers.Add("ConsistencyLevel", "eventual"); // required for $search
        return await SendAsync(req, ct);
    }

    private async Task<JsonDocument> SendAsync(HttpRequestMessage req, CancellationToken ct)
    {
        if (!Enabled) throw new DirectoryNotConfiguredException();
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(ct));
        using var res = await Http.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
        {
            var body = await res.Content.ReadAsStringAsync(ct);
            throw new DirectoryException($"Microsoft Graph returned {(int)res.StatusCode}: {Truncate(body)}");
        }
        return await JsonDocument.ParseAsync(await res.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    private async Task<string> TokenAsync(CancellationToken ct)
    {
        if (_token is not null && time.GetUtcNow() < _tokenExpires) return _token;
        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_token is not null && time.GetUtcNow() < _tokenExpires) return _token;
            var url = $"{O.AuthorityHost.TrimEnd('/')}/{Uri.EscapeDataString(O.TenantId!)}/oauth2/v2.0/token";
            using var res = await Http.PostAsync(url, new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["grant_type"] = "client_credentials",
                ["client_id"] = O.ClientId!,
                ["client_secret"] = O.ClientSecret!,
                ["scope"] = O.GraphBaseUrl.Contains("graph.microsoft.us", StringComparison.OrdinalIgnoreCase)
                    ? "https://graph.microsoft.us/.default" : "https://graph.microsoft.com/.default",
            }), ct);
            var body = await res.Content.ReadAsStringAsync(ct);
            if (!res.IsSuccessStatusCode) throw new DirectoryException($"Entra ID refused the app credentials ({(int)res.StatusCode}): {Truncate(body)}");
            using var doc = JsonDocument.Parse(body);
            _token = doc.RootElement.GetProperty("access_token").GetString();
            var seconds = doc.RootElement.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
            _tokenExpires = time.GetUtcNow().AddSeconds(Math.Max(60, seconds - 120));
            return _token!;
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private static string Truncate(string s) => s.Length > 300 ? s[..300] + "…" : s;
}

public sealed class EntraDirectoryOptions
{
    public string? TenantId { get; set; }
    public string? ClientId { get; set; }
    /// <summary>App registration secret. Keep it in a secret store or environment variable, never in source.</summary>
    public string? ClientSecret { get; set; }
    public string GraphBaseUrl { get; set; } = "https://graph.microsoft.com/v1.0";
    public string AuthorityHost { get; set; } = "https://login.microsoftonline.com";
}

public sealed class DirectoryNotConfiguredException() : Exception("Entra ID lookup isn't configured. Set Ensure:Flags:Entra:TenantId, ClientId and ClientSecret.");

public sealed class DirectoryException(string message) : Exception(message);
