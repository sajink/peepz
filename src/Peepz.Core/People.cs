using System.Text.Json.Nodes;

namespace Peepz.Core;

/// <summary>The People API calls peepz makes. <see cref="GooglePeopleApi"/> is the real one; <see cref="FakePeopleApi"/> runs in memory.</summary>
public interface IPeopleApi
{
    /// <summary>
    /// All connections (no token) or the changes since <paramref name="syncToken"/>, every page.
    /// Throws <see cref="SyncTokenExpiredException"/> when Google no longer accepts the token.
    /// </summary>
    Task<ConnectionsPage> ListConnectionsAsync(string? syncToken, CancellationToken ct = default);
    Task<List<GoogleGroup>> ListGroupsAsync(CancellationToken ct = default);
    /// <summary>Up to <see cref="MaxBatch"/> people in one call. A person Google doesn't have maps to null.</summary>
    Task<Dictionary<string, JsonObject?>> GetPeopleAsync(IReadOnlyCollection<string> resourceNames, CancellationToken ct = default);
    /// <summary>
    /// Updates up to <see cref="MaxBatch"/> people in one call, all with the same field mask. Each body carries
    /// its etag; a person changed in Google since then comes back as a failure, and the others still go.
    /// </summary>
    Task<Dictionary<string, PersonUpdate>> UpdatePeopleAsync(IReadOnlyDictionary<string, JsonObject> people, string updatePersonFields, CancellationToken ct = default);
    Task<JsonObject> CreatePersonAsync(JsonObject person, CancellationToken ct = default);
    /// <summary>Deletes one contact. Google takes no etag here. Throws HttpRequestException 404 if it's already gone.</summary>
    Task DeletePersonAsync(string resourceName, CancellationToken ct = default);
    /// <summary>Sets the contact's photo (JPEG bytes). Returns the updated person. Takes no etag.</summary>
    Task<JsonObject> UpdatePhotoAsync(string resourceName, byte[] jpeg, CancellationToken ct = default);
    /// <summary>Removes the contact's photo. Returns the updated person. Takes no etag.</summary>
    Task<JsonObject> DeletePhotoAsync(string resourceName, CancellationToken ct = default);
    Task<GoogleGroup> CreateGroupAsync(string name, CancellationToken ct = default);
    Task<GoogleGroup> RenameGroupAsync(string resourceName, string etag, string name, CancellationToken ct = default);
    /// <summary>
    /// Adds and removes people in one user group, up to <see cref="MaxGroupModify"/> of each per call.
    /// Membership is a set, so this needs no etag and can't overwrite anything else on the person.
    /// </summary>
    Task<GroupModifyResult> ModifyGroupMembersAsync(string groupResourceName, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken ct = default);

    const int MaxGroupModify = 1000;
    const int MaxBatch = 200;
}

/// <summary>One person's result from a batch update: Google's new copy, or why it didn't take.</summary>
public sealed record PersonUpdate(JsonObject? Person, string? Error, bool EtagMismatch = false);

/// <summary>People Google didn't find, and people it wouldn't remove because it's their last group.</summary>
public sealed record GroupModifyResult(List<string> NotFound, List<string> CannotRemove);

public sealed record ConnectionsPage(List<JsonObject> People, string? NextSyncToken);
/// <summary>A user contact group. System groups (My Contacts, Starred…) are never returned.</summary>
public sealed record GoogleGroup(string ResourceName, string Name, string Etag)
{
    public string Id => ResourceName["contactGroups/".Length..];
}

public sealed class SyncTokenExpiredException() : Exception("Google's sync token expired; a full pull is needed.");
public sealed class EtagMismatchException() : Exception("The contact changed in Google since it was read.");
/// <summary>Google refused the stored refresh token; the owner has to sign in again.</summary>
public sealed class GoogleReauthException(string message) : Exception(message);

/// <summary>Turns a People API person into <see cref="ContactData"/> and writes edits back onto one.</summary>
public static class PersonMapper
{
    public const string PersonFields = "names,emailAddresses,phoneNumbers,organizations,addresses,birthdays,biographies,memberships,photos,metadata";

    /// <summary>The People API field (and update mask entry) behind each peepz field.</summary>
    public static string MaskFor(string field) => field switch
    {
        "given" or "family" => "names",
        "company" or "title" => "organizations",
        "emails" => "emailAddresses",
        "phones" => "phoneNumbers",
        "groups" => "memberships",
        "address" => "addresses",
        "birthday" => "birthdays",
        "notes" => "biographies",
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, null),
    };

    public sealed record Mapped(string Id, string Etag, bool Deleted, ContactData Data, string? Photo, DateTimeOffset UpdatedAt);

    public static Mapped FromPerson(JsonObject p, ISet<string> userGroupIds)
    {
        var resource = (string)p["resourceName"]!;
        var meta = p["metadata"] as JsonObject;
        var deleted = meta?["deleted"]?.GetValue<bool>() ?? false;
        var updated = (meta?["sources"] as JsonArray)?.Select(s => s?["updateTime"]?.GetValue<string>())
            .Where(s => s is not null).Select(s => DateTimeOffset.Parse(s!)).DefaultIfEmpty(DateTimeOffset.UtcNow).Max()
            ?? DateTimeOffset.UtcNow;

        var name = First(p, "names");
        var org = First(p, "organizations");
        var addr = First(p, "addresses");
        var data = new ContactData
        {
            Given = S(name, "givenName"),
            Family = S(name, "familyName"),
            Company = S(org, "name"),
            Title = S(org, "title"),
            Emails = Labeled(p, "emailAddresses"),
            Phones = Labeled(p, "phoneNumbers"),
            Address = addr is null ? "" : S(addr, "formattedValue") is { Length: > 0 } fv ? fv
                : string.Join(", ", new[] { "streetAddress", "city", "region", "postalCode", "country" }.Select(k => S(addr, k)).Where(x => x.Length > 0)),
            Birthday = Birthday(First(p, "birthdays")),
            Notes = S(First(p, "biographies"), "value"),
            Groups = (p["memberships"] as JsonArray ?? [])
                .Select(m => m?["contactGroupMembership"]?["contactGroupResourceName"]?.GetValue<string>())
                .Where(r => r is not null).Select(r => r!["contactGroups/".Length..])
                .Where(userGroupIds.Contains).ToList(),
        };
        var photo = (p["photos"] as JsonArray ?? []).FirstOrDefault(x => x?["default"]?.GetValue<bool>() != true)?["url"]?.GetValue<string>();
        return new Mapped(resource["people/".Length..], (string?)p["etag"] ?? "", deleted, data, photo, updated);
    }

    /// <summary>
    /// The body and update mask for writing <paramref name="fields"/> of <paramref name="draft"/> onto
    /// <paramref name="current"/> (Google's latest copy). Entries peepz doesn't show, such as a second
    /// organisation or the My Contacts membership, are kept as they are.
    /// </summary>
    public static (JsonObject Body, string Mask) ApplyTo(JsonObject current, ContactData draft, IEnumerable<string> fields,
        ISet<string> userGroupIds, Func<string, string> groupResource)
    {
        var body = new JsonObject { ["etag"] = current["etag"]?.DeepClone() };
        var masks = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var f in fields) masks.Add(MaskFor(f));
        foreach (var mask in masks)
        {
            switch (mask)
            {
                case "names":
                    body[mask] = WithFirst(current, mask, n =>
                    {
                        n["givenName"] = draft.Given; n["familyName"] = draft.Family;
                        foreach (var k in new[] { "displayName", "displayNameLastFirst", "unstructuredName", "middleName" }) n.Remove(k);
                    });
                    break;
                case "organizations":
                    body[mask] = draft.Company.Length == 0 && draft.Title.Length == 0 ? Rest(current, mask)
                        : WithFirst(current, mask, o => { o["name"] = draft.Company; o["title"] = draft.Title; });
                    break;
                case "emailAddresses":
                    body[mask] = new JsonArray([.. draft.Emails.Where(e => e.Value.Trim().Length > 0)
                        .Select(e => (JsonNode)new JsonObject { ["value"] = e.Value.Trim(), ["type"] = e.Type })]);
                    break;
                case "phoneNumbers":
                    body[mask] = new JsonArray([.. draft.Phones.Where(e => e.Value.Trim().Length > 0)
                        .Select(e => (JsonNode)new JsonObject { ["value"] = e.Value.Trim(), ["type"] = e.Type })]);
                    break;
                case "addresses":
                    body[mask] = draft.Address.Trim().Length == 0 ? Rest(current, mask)
                        : WithFirst(current, mask, a =>
                        {
                            var type = a["type"]?.DeepClone() ?? "home";
                            a.Clear();
                            a["formattedValue"] = draft.Address.Trim();
                            a["type"] = type;
                        });
                    break;
                case "birthdays":
                    body[mask] = draft.Birthday.Trim().Length == 0 ? new JsonArray() : new JsonArray(BirthdayNode(draft.Birthday.Trim()));
                    break;
                case "biographies":
                    body[mask] = draft.Notes.Length == 0 ? new JsonArray()
                        : new JsonArray(new JsonObject { ["value"] = draft.Notes, ["contentType"] = "TEXT_PLAIN" });
                    break;
                case "memberships":
                    // Keep memberships peepz doesn't manage: My Contacts, Starred and other system groups.
                    var keep = (current["memberships"] as JsonArray ?? [])
                        .Where(m => m?["contactGroupMembership"]?["contactGroupResourceName"]?.GetValue<string>() is { } r
                                    && !userGroupIds.Contains(r["contactGroups/".Length..]))
                        .Select(m => (JsonNode)new JsonObject
                        {
                            ["contactGroupMembership"] = new JsonObject
                            {
                                ["contactGroupResourceName"] = m!["contactGroupMembership"]!["contactGroupResourceName"]!.DeepClone(),
                            },
                        });
                    var mine = draft.Groups.Select(g => (JsonNode)new JsonObject
                    {
                        ["contactGroupMembership"] = new JsonObject { ["contactGroupResourceName"] = groupResource(g) },
                    });
                    body[mask] = new JsonArray([.. keep, .. mine]);
                    break;
            }
        }
        return (body, string.Join(',', masks));
    }

    /// <summary>A new person from a draft, for recreating one Google deleted.</summary>
    public static JsonObject NewPerson(ContactData draft, ISet<string> userGroupIds, Func<string, string> groupResource)
    {
        var (body, _) = ApplyTo(new JsonObject(), draft, ContactFields.All, userGroupIds, groupResource);
        body.Remove("etag");
        foreach (var k in body.Select(kv => kv.Key).ToList())
            if (body[k] is JsonArray { Count: 0 }) body.Remove(k);
        return body;
    }

    private static JsonObject? First(JsonObject p, string key) => (p[key] as JsonArray)?.FirstOrDefault() as JsonObject;
    private static string S(JsonObject? o, string key) => o?[key]?.GetValue<string>() ?? "";

    private static List<Labeled> Labeled(JsonObject p, string key) =>
        (p[key] as JsonArray ?? []).OfType<JsonObject>()
            .Select(o => new Labeled { Value = S(o, "value"), Type = S(o, "type") is { Length: > 0 } t ? t : "other" })
            .Where(l => l.Value.Length > 0).ToList();

    private static string Birthday(JsonObject? b)
    {
        if (b?["date"] is JsonObject d)
        {
            int month = d["month"]?.GetValue<int>() ?? 0, day = d["day"]?.GetValue<int>() ?? 0, year = d["year"]?.GetValue<int>() ?? 0;
            if (month > 0 && day > 0) return year > 0 ? $"{year:0000}-{month:00}-{day:00}" : $"--{month:00}-{day:00}";
        }
        return S(b, "text");
    }

    private static JsonObject BirthdayNode(string s)
    {
        var parts = s.Split('-', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 && int.TryParse(parts[0], out var y) && int.TryParse(parts[1], out var m) && int.TryParse(parts[2], out var d))
            return new JsonObject { ["date"] = new JsonObject { ["year"] = y, ["month"] = m, ["day"] = d } };
        if (s.StartsWith("--") && parts.Length == 2 && int.TryParse(parts[0], out m) && int.TryParse(parts[1], out d))
            return new JsonObject { ["date"] = new JsonObject { ["month"] = m, ["day"] = d } };
        return new JsonObject { ["text"] = s };
    }

    private static JsonArray WithFirst(JsonObject current, string key, Action<JsonObject> edit)
    {
        var arr = (current[key] as JsonArray)?.DeepClone() as JsonArray ?? [];
        if (arr.Count == 0 || arr[0] is not JsonObject) { arr.Clear(); arr.Add(new JsonObject()); }
        var first = (JsonObject)arr[0]!;
        first.Remove("metadata");
        edit(first);
        return arr;
    }

    private static JsonArray Rest(JsonObject current, string key)
    {
        var arr = (current[key] as JsonArray)?.DeepClone() as JsonArray ?? [];
        if (arr.Count > 0) arr.RemoveAt(0);
        return arr;
    }
}
