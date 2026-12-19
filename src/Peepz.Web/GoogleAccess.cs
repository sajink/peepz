using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.DataProtection;
using Peepz.Core;

namespace Peepz.Web;

/// <summary>Gives each signed-in account its People API client.</summary>
public interface IPeopleApiFactory
{
    IPeopleApi For(string account);
    bool IsFake { get; }
}

/// <summary>Development without Google credentials: everyone shares one in-memory Google.</summary>
public sealed class FakePeopleApiFactory(FakePeopleApi api) : IPeopleApiFactory
{
    public FakePeopleApi Api => api;
    public IPeopleApi For(string account) => api;
    public bool IsFake => true;
}

public sealed class GooglePeopleApiFactory(IHttpClientFactory http, GoogleTokens tokens) : IPeopleApiFactory
{
    public IPeopleApi For(string account) => new GooglePeopleApi(http.CreateClient("people"), ct => tokens.AccessTokenAsync(account, ct));
    public bool IsFake => false;
}

/// <summary>
/// Keeps the Google refresh token from sign-in (protected with ASP.NET Data Protection, in the account row)
/// and trades it for short-lived access tokens, cached in memory.
/// </summary>
public sealed class GoogleTokens(IPeepzStore store, IDataProtectionProvider dp, IHttpClientFactory http, IConfiguration config)
{
    private readonly IDataProtector _protector = dp.CreateProtector("Peepz.GoogleRefreshToken");
    private readonly ConcurrentDictionary<string, (string Token, DateTimeOffset Expires)> _cache = new();

    public async Task SaveAsync(string account, string? email, string? refreshToken, string? accessToken, TimeSpan? expiresIn, CancellationToken ct = default)
    {
        var row = await store.GetAccountAsync(account, ct);
        row.Email = email ?? row.Email;
        if (!string.IsNullOrEmpty(refreshToken)) row.RefreshToken = _protector.Protect(refreshToken);
        await store.SaveAccountAsync(account, row, ct);
        if (!string.IsNullOrEmpty(accessToken))
            _cache[account] = (accessToken, DateTimeOffset.UtcNow + (expiresIn ?? TimeSpan.FromMinutes(30)));
    }

    public async Task<string> AccessTokenAsync(string account, CancellationToken ct)
    {
        if (_cache.TryGetValue(account, out var c) && c.Expires > DateTimeOffset.UtcNow.AddMinutes(2)) return c.Token;

        var row = await store.GetAccountAsync(account, ct);
        if (row.RefreshToken is null) throw new GoogleReauthException("peepz has no access to your Google contacts yet. Sign in with Google.");
        string refresh;
        try { refresh = _protector.Unprotect(row.RefreshToken); }
        catch (System.Security.Cryptography.CryptographicException) { throw new GoogleReauthException("Sign in with Google again to reconnect your contacts."); }

        using var res = await http.CreateClient("google-oauth").PostAsync("https://oauth2.googleapis.com/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = config["Google:ClientId"]!,
            ["client_secret"] = config["Google:ClientSecret"]!,
            ["refresh_token"] = refresh,
            ["grant_type"] = "refresh_token",
        }), ct);
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonObject;
        if (!res.IsSuccessStatusCode || body?["access_token"] is null)
        {
            _cache.TryRemove(account, out _);
            throw new GoogleReauthException("Google turned down peepz's stored access. Sign in with Google again.");
        }
        var token = (string)body["access_token"]!;
        _cache[account] = (token, DateTimeOffset.UtcNow.AddSeconds(body["expires_in"]?.GetValue<int>() ?? 3000));
        return token;
    }
}
