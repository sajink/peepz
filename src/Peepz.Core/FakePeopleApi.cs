using System.Text.Json.Nodes;

namespace Peepz.Core;

/// <summary>
/// An in-memory stand-in for the People API: sync tokens, etags and deletions behave like Google's.
/// Used by tests and by Development when no Google client is configured.
/// </summary>
public sealed class FakePeopleApi : IPeopleApi
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (JsonObject Person, int Version, bool Deleted)> _people = [];
    private readonly Dictionary<string, GoogleGroup> _groups = [];
    private int _version;
    private int _nextId = 1000;

    public int Writes { get; private set; }

    // ------------------------------------------------------------------ seeding & outside edits

    public string AddGroup(string name)
    {
        lock (_lock)
        {
            var id = "g" + _nextId++;
            _groups[id] = new GoogleGroup("contactGroups/" + id, name, Etag());
            return id;
        }
    }

    public string AddPerson(ContactData d)
    {
        lock (_lock)
        {
            var id = "c" + _nextId++;
            var groups = _groups.Keys.ToHashSet();
            var p = PersonMapper.NewPerson(d, groups, g => "contactGroups/" + g);
            AddMyContacts(p);
            Store(id, p);
            return id;
        }
    }

    /// <summary>Someone edits in Google: change a field directly, bumping the version and etag.</summary>
    public void EditOutside(string id, Action<JsonObject> edit)
    {
        lock (_lock)
        {
            var p = (JsonObject)_people[id].Person.DeepClone();
            edit(p);
            Store(id, p);
        }
    }

    public void DeleteOutside(string id)
    {
        lock (_lock) { _people[id] = (_people[id].Person, ++_version, true); }
    }

    public JsonObject Peek(string id) { lock (_lock) return (JsonObject)_people[id].Person.DeepClone(); }

    /// <summary>A few realistic outside changes, so the manual check has something to show in development.</summary>
    public string SimulateOutsideChanges()
    {
        lock (_lock)
        {
            var alive = _people.Where(kv => !kv.Value.Deleted).Select(kv => kv.Key).Order().ToList();
            if (alive.Count < 6) return "Not enough contacts to change.";
            var rnd = new Random(_version);
            var picks = alive.OrderBy(_ => rnd.Next()).Take(4).ToList();
            EditOutside(picks[0], p => SetFirst(p, "organizations", "title", "Changed in Google"));
            EditOutside(picks[1], p => p["phoneNumbers"] = new JsonArray(new JsonObject { ["value"] = "+91 90000 " + rnd.Next(10000, 99999), ["type"] = "mobile" }));
            EditOutside(picks[2], p => SetFirst(p, "names", "familyName", (string?)p["names"]?[0]?["familyName"] + " (Google)"));
            DeleteOutside(picks[3]);
            AddPerson(new ContactData { Given = "Added", Family = "In Google " + _nextId, Emails = [new() { Value = $"added{_nextId}@example.com", Type = "work" }] });
            return $"Changed {picks[0]}, {picks[1]}, {picks[2]}; deleted {picks[3]}; added one.";
        }
    }

    /// <summary>Roughly the prototype's data set: a handful of groups and a few hundred people.</summary>
    public static FakePeopleApi Seeded(int count = 300)
    {
        var api = new FakePeopleApi();
        var groupIds = new[] { "Clients", "Suppliers", "Board & advisors", "Family", "Kochi meetup 2026", "Legal & accounts" }.Select(api.AddGroup).ToArray();
        string[] first = ["Aarav", "Abel", "Ada", "Aditi", "Akira", "Alba", "Amir", "Ananya", "Anika", "Asha", "Ben", "Bianca", "Carlos", "Chen", "Clara", "Deepa",
            "Dev", "Diego", "Divya", "Elise", "Emma", "Farah", "Felix", "Gita", "Hana", "Hannah", "Hugo", "Ibrahim", "Jai", "Jonah", "Kavya", "Kenji", "Lara", "Lena",
            "Maya", "Meera", "Noah", "Nora", "Omar", "Priya", "Rahul", "Ravi", "Rhea", "Sofia", "Tara", "Theo", "Tomás", "Uma", "Vera", "Yara", "Zoya"];
        string[] last = ["Abraham", "Bhat", "Castro", "Das", "Eapen", "Ferreira", "George", "Hegde", "Ito", "Jacob", "Kapoor", "Lopez", "Menon", "Nair", "Okafor",
            "Patel", "Rao", "Silva", "Thomas", "Unni", "Varma", "Weber", "Yadav", "Zacharias"];
        string[] cos = ["", "", "", "Halden Logistics", "Brightwater Foods", "Nordmark Packaging", "Cardamom Labs", "Greyline Capital", "Spice Route Exports", "Hoshi Trading"];
        var rnd = new Random(7);
        for (var i = 0; i < count; i++)
        {
            var g = first[rnd.Next(first.Length)]; var f = last[rnd.Next(last.Length)]; var co = cos[rnd.Next(cos.Length)];
            var dom = co.Length > 0 ? new string(co.ToLowerInvariant().Where(char.IsAsciiLetter).Take(12).ToArray()) + ".com" : "gmail.com";
            api.AddPerson(new ContactData
            {
                Given = g, Family = f, Company = co,
                Emails = rnd.NextDouble() < .85 ? [new() { Value = $"{g}.{f}@{dom}".ToLowerInvariant(), Type = co.Length > 0 ? "work" : "home" }] : [],
                Phones = rnd.NextDouble() < .75 ? [new() { Value = $"+91 9{rnd.Next(1000, 9999)} {rnd.Next(10000, 99999)}", Type = "mobile" }] : [],
                Groups = rnd.NextDouble() < .35 ? [groupIds[rnd.Next(groupIds.Length)]] : [],
            });
        }
        return api;
    }

    // ------------------------------------------------------------------ IPeopleApi

    public Task<ConnectionsPage> ListConnectionsAsync(string? syncToken, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var since = 0;
            if (syncToken is not null && (!syncToken.StartsWith('v') || !int.TryParse(syncToken[1..], out since)))
                throw new SyncTokenExpiredException();
            var list = _people.Where(kv => syncToken is null ? !kv.Value.Deleted : kv.Value.Version > since)
                .Select(kv =>
                {
                    var p = (JsonObject)kv.Value.Person.DeepClone();
                    if (kv.Value.Deleted) p = new JsonObject { ["resourceName"] = p["resourceName"]!.DeepClone(), ["etag"] = p["etag"]!.DeepClone(), ["metadata"] = new JsonObject { ["deleted"] = true } };
                    return p;
                }).ToList();
            return Task.FromResult(new ConnectionsPage(list, "v" + _version));
        }
    }

    public Task<List<GoogleGroup>> ListGroupsAsync(CancellationToken ct = default)
    {
        lock (_lock) return Task.FromResult(_groups.Values.ToList());
    }

    public Task<Dictionary<string, JsonObject?>> GetPeopleAsync(IReadOnlyCollection<string> resourceNames, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (resourceNames.Count > IPeopleApi.MaxBatch) throw new HttpRequestException("Too many people in one call", null, System.Net.HttpStatusCode.BadRequest);
            Reads++;
            return Task.FromResult(resourceNames.ToDictionary(r => r, r =>
                _people.TryGetValue(r["people/".Length..], out var e) && !e.Deleted ? (JsonObject?)e.Person.DeepClone() : null));
        }
    }

    public Task<Dictionary<string, PersonUpdate>> UpdatePeopleAsync(IReadOnlyDictionary<string, JsonObject> people, string updatePersonFields, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (people.Count > IPeopleApi.MaxBatch) throw new HttpRequestException("Too many people in one call", null, System.Net.HttpStatusCode.BadRequest);
            Writes++;
            var before = BeforeUpdate; BeforeUpdate = null; before?.Invoke();
            var result = new Dictionary<string, PersonUpdate>();
            foreach (var (name, person) in people)
            {
                var id = name["people/".Length..];
                if (!_people.TryGetValue(id, out var e) || e.Deleted) { result[name] = new PersonUpdate(null, "Not found"); continue; }
                if ((string?)person["etag"] != (string?)e.Person["etag"])
                {
                    result[name] = new PersonUpdate(null, "Changed in Google while pushing. Check Google, then push again.", EtagMismatch: true);
                    continue;
                }
                var p = (JsonObject)e.Person.DeepClone();
                foreach (var f in updatePersonFields.Split(','))
                    p[f] = person[f]?.DeepClone() ?? new JsonArray();
                result[name] = new PersonUpdate(Store(id, p), null);
            }
            return Task.FromResult(result);
        }
    }

    /// <summary>Batch reads made, for tests.</summary>
    public int Reads { get; private set; }
    /// <summary>Runs inside the next batch update, before it applies: lets a test change Google mid-push.</summary>
    public Action? BeforeUpdate { get; set; }

    public Task<JsonObject> CreatePersonAsync(JsonObject person, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var id = "c" + _nextId++;
            var p = (JsonObject)person.DeepClone();
            AddMyContacts(p);
            Writes++;
            return Task.FromResult(Store(id, p));
        }
    }

    public Task DeletePersonAsync(string resourceName, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var id = resourceName["people/".Length..];
            if (!_people.TryGetValue(id, out var e) || e.Deleted) throw new HttpRequestException("Not found", null, System.Net.HttpStatusCode.NotFound);
            Writes++;
            _people[id] = (e.Person, ++_version, true);
            return Task.CompletedTask;
        }
    }

    private readonly Dictionary<string, byte[]> _photos = [];
    /// <summary>A photo pushed to the made-up Google, served in development at /api/dev/fake-photo/{id}.</summary>
    public byte[]? Photo(string id) { lock (_lock) return _photos.GetValueOrDefault(id); }

    public Task<JsonObject> UpdatePhotoAsync(string resourceName, byte[] jpeg, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var id = resourceName["people/".Length..];
            if (!_people.TryGetValue(id, out var e) || e.Deleted) throw new HttpRequestException("Not found", null, System.Net.HttpStatusCode.NotFound);
            Writes++;
            _photos[id] = jpeg;
            var p = (JsonObject)e.Person.DeepClone();
            p["photos"] = new JsonArray(new JsonObject { ["url"] = $"/api/dev/fake-photo/{id}?v={_version + 1}" });
            return Task.FromResult(Store(id, p));
        }
    }

    public Task<JsonObject> DeletePhotoAsync(string resourceName, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var id = resourceName["people/".Length..];
            if (!_people.TryGetValue(id, out var e) || e.Deleted) throw new HttpRequestException("Not found", null, System.Net.HttpStatusCode.NotFound);
            Writes++;
            _photos.Remove(id);
            var p = (JsonObject)e.Person.DeepClone();
            p.Remove("photos");
            return Task.FromResult(Store(id, p));
        }
    }

    public bool Exists(string id) { lock (_lock) return _people.TryGetValue(id, out var e) && !e.Deleted; }

    public Task<GoogleGroup> CreateGroupAsync(string name, CancellationToken ct = default)
    {
        lock (_lock) { Writes++; return Task.FromResult(_groups[AddGroup(name)]); }
    }

    public Task<GoogleGroup> RenameGroupAsync(string resourceName, string etag, string name, CancellationToken ct = default)
    {
        lock (_lock)
        {
            var id = resourceName["contactGroups/".Length..];
            if (_groups[id].Etag != etag) throw new EtagMismatchException();
            Writes++;
            return Task.FromResult(_groups[id] = new GoogleGroup(resourceName, name, Etag()));
        }
    }

    public Task<GroupModifyResult> ModifyGroupMembersAsync(string groupResourceName, IReadOnlyCollection<string> add, IReadOnlyCollection<string> remove, CancellationToken ct = default)
    {
        lock (_lock)
        {
            if (add.Count > IPeopleApi.MaxGroupModify || remove.Count > IPeopleApi.MaxGroupModify)
                throw new HttpRequestException("Too many members in one call", null, System.Net.HttpStatusCode.BadRequest);
            if (!_groups.ContainsKey(groupResourceName["contactGroups/".Length..]))
                throw new HttpRequestException("Group not found", null, System.Net.HttpStatusCode.NotFound);
            Writes++;
            GroupCalls++;
            var notFound = new List<string>();
            foreach (var (names, adding) in new[] { (add, true), (remove, false) })
                foreach (var rn in names)
                {
                    var id = rn["people/".Length..];
                    if (!_people.TryGetValue(id, out var e) || e.Deleted) { notFound.Add(rn); continue; }
                    var p = (JsonObject)e.Person.DeepClone();
                    var m = p["memberships"] as JsonArray ?? [];
                    var has = m.Any(x => (string?)x?["contactGroupMembership"]?["contactGroupResourceName"] == groupResourceName);
                    if (adding && !has)
                        m.Add(new JsonObject { ["contactGroupMembership"] = new JsonObject { ["contactGroupResourceName"] = groupResourceName } });
                    else if (!adding && has)
                        foreach (var x in m.Where(x => (string?)x?["contactGroupMembership"]?["contactGroupResourceName"] == groupResourceName).ToList()) m.Remove(x);
                    else continue;
                    p["memberships"] = m;
                    Store(id, p);
                }
            return Task.FromResult(new GroupModifyResult(notFound, []));
        }
    }

    /// <summary>members:modify calls made, for tests.</summary>
    public int GroupCalls { get; private set; }

    // ------------------------------------------------------------------ helpers

    private JsonObject Store(string id, JsonObject p)
    {
        p["resourceName"] = "people/" + id;
        p["etag"] = Etag();
        p["metadata"] = new JsonObject { ["sources"] = new JsonArray(new JsonObject { ["type"] = "CONTACT", ["id"] = id, ["updateTime"] = DateTimeOffset.UtcNow.ToString("O") }) };
        _people[id] = (p, ++_version, false);
        return (JsonObject)p.DeepClone();
    }

    private static void AddMyContacts(JsonObject p)
    {
        var m = p["memberships"] as JsonArray ?? [];
        m.Add(new JsonObject { ["contactGroupMembership"] = new JsonObject { ["contactGroupResourceName"] = "contactGroups/myContacts" } });
        p["memberships"] = m;
    }

    private static void SetFirst(JsonObject p, string key, string prop, string value)
    {
        var arr = p[key] as JsonArray ?? [];
        if (arr.Count == 0) arr.Add(new JsonObject());
        arr[0]![prop] = value;
        p[key] = arr;
    }

    private static string Etag() => "%" + Convert.ToBase64String(Guid.NewGuid().ToByteArray())[..16];
}
