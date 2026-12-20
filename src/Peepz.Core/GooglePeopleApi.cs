using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;

namespace Peepz.Core;

/// <summary>
/// The People API over plain HTTP (https://developers.google.com/people/api/rest). Writes go one at a
/// time, as Google asks for mutations from one user. 429 and 5xx are retried with backoff.
/// </summary>
public sealed class GooglePeopleApi(HttpClient http, Func<CancellationToken, Task<string>> accessToken) : IPeopleApi
{
    private const string Root = "https://people.googleapis.com/v1/";

    public async Task<ConnectionsPage> ListConnectionsAsync(string? syncToken, CancellationToken ct = default)
    {
        var people = new List<JsonObject>();
        string? pageToken = null, nextSync = null;
        do
        {
            var url = $"people/me/connections?personFields={PersonMapper.PersonFields}&pageSize=1000&requestSyncToken=true"
                      + (syncToken is null ? "" : "&syncToken=" + Uri.EscapeDataString(syncToken))
                      + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken));
            var page = await Send(HttpMethod.Get, url, null, ct);
            people.AddRange((page["connections"] as JsonArray ?? []).OfType<JsonObject>().Select(p => (JsonObject)p.DeepClone()));
            pageToken = (string?)page["nextPageToken"];
            nextSync = (string?)page["nextSyncToken"] ?? nextSync;
        } while (pageToken is not null);
        return new ConnectionsPage(people, nextSync);
    }

    public async Task<List<GoogleGroup>> ListGroupsAsync(CancellationToken ct = default)
    {
        var list = new List<GoogleGroup>();
        string? pageToken = null;
        do
        {
            var page = await Send(HttpMethod.Get, "contactGroups?pageSize=1000&groupFields=name,groupType"
                + (pageToken is null ? "" : "&pageToken=" + Uri.EscapeDataString(pageToken)), null, ct);
            list.AddRange((page["contactGroups"] as JsonArray ?? []).OfType<JsonObject>()
                .Where(g => (string?)g["groupType"] == "USER_CONTACT_GROUP")
                .Select(ToGroup));
            pageToken = (string?)page["nextPageToken"];
        } while (pageToken is not null);
        return list;
    }

    public async Task<Dictionary<string, JsonObject?>> GetPeopleAsync(IReadOnlyCollection<string> resourceNames, CancellationToken ct = default)
    {
        var result = resourceNames.ToDictionary(r => r, _ => (JsonObject?)null);
        if (resourceNames.Count == 0) return result;
        var query = string.Join('&', resourceNames.Select(r => "resourceNames=" + Uri.EscapeDataString(r)));
        var res = await Send(HttpMethod.Get, $"people:batchGet?personFields={PersonMapper.PersonFields}&{query}", null, ct);
        foreach (var r in (res["responses"] as JsonArray ?? []).OfType<JsonObject>())
            if ((string?)r["requestedResourceName"] is { } name && r["person"] is JsonObject p && (r["status"]?["code"]?.GetValue<int>() ?? 0) == 0)
                result[name] = (JsonObject)p.DeepClone();
        return result;
    }

    public async Task<Dictionary<string, PersonUpdate>> UpdatePeopleAsync(IReadOnlyDictionary<string, JsonObject> people, string updatePersonFields, CancellationToken ct = default)
    {
        var result = new Dictionary<string, PersonUpdate>();
        if (people.Count == 0) return result;
        var contacts = new JsonObject();
        foreach (var (name, body) in people) contacts[name] = body.DeepClone();
        var res = await Send(HttpMethod.Post, "people:batchUpdateContacts", new JsonObject
        {
            ["contacts"] = contacts,
            ["updateMask"] = updatePersonFields,
            ["readMask"] = PersonMapper.PersonFields,
        }, ct);
        var results = res["updateResult"] as JsonObject ?? [];
        foreach (var name in people.Keys)
        {
            var r = results[name] as JsonObject;
            var code = r?["status"]?["code"]?.GetValue<int>() ?? 0;
            var message = (string?)r?["status"]?["message"];
            if (r?["person"] is JsonObject p && code == 0) result[name] = new PersonUpdate((JsonObject)p.DeepClone(), null);
            else if (code == 9 || message?.Contains("etag", StringComparison.OrdinalIgnoreCase) == true)
                result[name] = new PersonUpdate(null, "Changed in Google while pushing. Check Google, then push again.", EtagMismatch: true);
            else result[name] = new PersonUpdate(null, message ?? "Google didn't say what went wrong.");
        }
        return result;
    }

    public Task<JsonObject> CreatePersonAsync(JsonObject person, CancellationToken ct = default) =>
        Send(HttpMethod.Post, $"people:createContact?personFields={PersonMapper.PersonFields}", person, ct);

    public async Task<GoogleGroup> CreateGroupAsync(string name, CancellationToken ct = default) =>
        ToGroup(await Send(HttpMethod.Post, "contactGroups", new JsonObject { ["contactGroup"] = new JsonObject { ["name"] = name } }, ct));

    public async Task<GoogleGroup> RenameGroupAsync(string resourceName, string etag, string name, CancellationToken ct = default) =>
        ToGroup(await Send(HttpMethod.Put, resourceName, new JsonObject
        {
            ["contactGroup"] = new JsonObject { ["name"] = name, ["etag"] = etag },
            ["updateGroupFields"] = "name",
        }, ct));

    public async Task<GroupModifyResult> ModifyGroupMembersAsync(string groupResourceName, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken ct = default)
    {
        var body = new JsonObject();
        if (add.Count > 0) body["resourceNamesToAdd"] = new JsonArray([.. add.Select(r => (JsonNode)r)]);
        if (remove.Count > 0) body["resourceNamesToRemove"] = new JsonArray([.. remove.Select(r => (JsonNode)r)]);
        var res = await Send(HttpMethod.Post, $"{groupResourceName}/members:modify", body, ct);
        static List<string> Names(JsonNode? n) => (n as JsonArray ?? []).Select(x => x?.GetValue<string>()).OfType<string>().ToList();
        return new GroupModifyResult(Names(res["notFoundResourceNames"]), Names(res["canNotRemoveLastContactGroupResourceNames"]));
    }

    private static GoogleGroup ToGroup(JsonObject g) => new((string)g["resourceName"]!, (string?)g["name"] ?? "", (string?)g["etag"] ?? "");

    public Task DeletePersonAsync(string resourceName, CancellationToken ct = default) =>
        Send(HttpMethod.Delete, $"{resourceName}:deleteContact", null, ct);

    public async Task<JsonObject> UpdatePhotoAsync(string resourceName, byte[] jpeg, CancellationToken ct = default)
    {
        var res = await Send(HttpMethod.Patch, $"{resourceName}:updateContactPhoto", new JsonObject
        {
            ["photoBytes"] = Convert.ToBase64String(jpeg),
            ["personFields"] = PersonMapper.PersonFields,
        }, ct);
        return res["person"] as JsonObject ?? throw new HttpRequestException("Google didn't send the contact back after the photo change.");
    }

    public async Task<JsonObject> DeletePhotoAsync(string resourceName, CancellationToken ct = default)
    {
        var res = await Send(HttpMethod.Delete, $"{resourceName}:deleteContactPhoto?personFields={PersonMapper.PersonFields}", null, ct);
        return res["person"] as JsonObject ?? throw new HttpRequestException("Google didn't send the contact back after the photo change.");
    }

    private async Task<JsonObject> Send(HttpMethod method, string url, JsonObject? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var req = new HttpRequestMessage(method, Root + url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await accessToken(ct));
            if (body is not null) req.Content = JsonContent.Create(body);
            using var res = await http.SendAsync(req, ct);
            var text = await res.Content.ReadAsStringAsync(ct);
            if (res.IsSuccessStatusCode)
                return text.Length == 0 ? [] : JsonNode.Parse(text) as JsonObject ?? [];

            var retry = res.StatusCode == HttpStatusCode.TooManyRequests || (int)res.StatusCode >= 500;
            if (retry && attempt < 4)
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Pow(2, attempt)) + TimeSpan.FromMilliseconds(Random.Shared.Next(250)), ct);
                continue;
            }
            if (res.StatusCode == HttpStatusCode.BadRequest && text.Contains("EXPIRED_SYNC_TOKEN", StringComparison.Ordinal))
                throw new SyncTokenExpiredException();
            if (res.StatusCode == HttpStatusCode.BadRequest && text.Contains("etag", StringComparison.OrdinalIgnoreCase)
                && text.Contains("FAILED_PRECONDITION", StringComparison.Ordinal))
                throw new EtagMismatchException();
            if (res.StatusCode == HttpStatusCode.Unauthorized)
                throw new GoogleReauthException("Google no longer accepts peepz's access. Sign in with Google again.");
            string message;
            try { message = (JsonNode.Parse(text) as JsonObject)?["error"]?["message"]?.GetValue<string>() ?? text; }
            catch (System.Text.Json.JsonException) { message = text; }
            throw new HttpRequestException($"Google People API {(int)res.StatusCode}: {message}", null, res.StatusCode);
        }
    }
}
