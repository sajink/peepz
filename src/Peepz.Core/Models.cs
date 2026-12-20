using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Peepz.Core;

/// <summary>The part of a Google contact that peepz shows and edits. Same shape the browser sends and receives.</summary>
public sealed class ContactData
{
    public string Given { get; set; } = "";
    public string Family { get; set; } = "";
    public string Company { get; set; } = "";
    public string Title { get; set; } = "";
    public List<Labeled> Emails { get; set; } = [];
    public List<Labeled> Phones { get; set; } = [];
    /// <summary>Ids of user contact groups (labels), as <see cref="GroupRow.Id"/>.</summary>
    public List<string> Groups { get; set; } = [];
    public string Address { get; set; } = "";
    /// <summary>"yyyy-MM-dd", or "--MM-dd" when Google has no year.</summary>
    public string Birthday { get; set; } = "";
    public string Notes { get; set; } = "";

    public ContactData Clone() => JsonSerializer.Deserialize<ContactData>(JsonSerializer.Serialize(this, Json.Options), Json.Options)!;
}

public sealed class Labeled
{
    public string Value { get; set; } = "";
    public string Type { get; set; } = "";
}

/// <summary>Field-by-field access to <see cref="ContactData"/>, used by the merge and the push.</summary>
public static class ContactFields
{
    public static readonly string[] All = ["given", "family", "company", "title", "emails", "phones", "groups", "address", "birthday", "notes"];

    public static JsonNode? Get(ContactData d, string field) => field switch
    {
        "given" => d.Given, "family" => d.Family, "company" => d.Company, "title" => d.Title,
        "address" => d.Address, "birthday" => d.Birthday, "notes" => d.Notes,
        "emails" => JsonSerializer.SerializeToNode(d.Emails, Json.Options),
        "phones" => JsonSerializer.SerializeToNode(d.Phones, Json.Options),
        // Group order means nothing, so compare them sorted.
        "groups" => JsonSerializer.SerializeToNode(d.Groups.Order(StringComparer.Ordinal).ToList(), Json.Options),
        _ => throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown contact field"),
    };

    public static void Set(ContactData d, string field, JsonNode? value)
    {
        switch (field)
        {
            case "given": d.Given = Str(value); break;
            case "family": d.Family = Str(value); break;
            case "company": d.Company = Str(value); break;
            case "title": d.Title = Str(value); break;
            case "address": d.Address = Str(value); break;
            case "birthday": d.Birthday = Str(value); break;
            case "notes": d.Notes = Str(value); break;
            case "emails": d.Emails = value?.Deserialize<List<Labeled>>(Json.Options) ?? []; break;
            case "phones": d.Phones = value?.Deserialize<List<Labeled>>(Json.Options) ?? []; break;
            case "groups": d.Groups = value?.Deserialize<List<string>>(Json.Options) ?? []; break;
            default: throw new ArgumentOutOfRangeException(nameof(field), field, "Unknown contact field");
        }
    }

    public static bool Same(JsonNode? a, JsonNode? b) => JsonNode.DeepEquals(a, b);
    public static bool Same(ContactData a, ContactData b, string field) => Same(Get(a, field), Get(b, field));
    public static bool Same(ContactData a, ContactData b) => All.All(f => Same(a, b, f));
    public static IEnumerable<string> Changed(ContactData from, ContactData to) => All.Where(f => !Same(from, to, f));

    private static string Str(JsonNode? v) => v?.GetValue<string>() ?? "";
}

/// <summary>Google changed a field that you also changed, to something else.</summary>
public sealed class FieldConflict
{
    public JsonNode? Theirs { get; set; }
    public DateTimeOffset At { get; set; }
}

/// <summary>
/// One contact. <see cref="Base"/> is what Google had at the last check or push; <see cref="Draft"/> is your
/// edited copy (null when you haven't changed anything). What's waiting to push is Draft minus Base.
/// </summary>
public sealed class ContactRow
{
    /// <summary>Google's id without the "people/" prefix (Table keys can't hold '/').</summary>
    public required string Id { get; set; }
    public string ResourceName => "people/" + Id;
    public string Etag { get; set; } = "";
    public ContactData Base { get; set; } = new();
    public ContactData? Draft { get; set; }
    public Dictionary<string, FieldConflict> Conflicts { get; set; } = [];
    /// <summary>Set when Google deleted the contact while you had unpushed edits.</summary>
    public DateTimeOffset? GoneAt { get; set; }
    /// <summary>You chose to recreate a contact that Google deleted.</summary>
    public bool Recreate { get; set; }
    /// <summary>You marked it to be deleted in Google on the next push. The draft is kept so undo restores it.</summary>
    public bool Delete { get; set; }
    /// <summary>Set when this contact was merged into another: the id of the one that stays.</summary>
    public string? MergedInto { get; set; }
    /// <summary>"set" (a new photo waits in the photos table) or "remove"; null when Google has your photo.</summary>
    public string? PhotoChange { get; set; }
    /// <summary>Google changed a contact you marked for deletion: you look at it before it goes.</summary>
    public DateTimeOffset? ChangedBeforeDelete { get; set; }
    /// <summary>Arrived on the latest check.</summary>
    public bool Fresh { get; set; }
    /// <summary>Fields Google changed that merged without asking, on the latest check.</summary>
    public List<string> Merged { get; set; } = [];
    public string? Photo { get; set; }

    public bool Held => GoneAt is not null || ChangedBeforeDelete is not null || Conflicts.Count > 0;
    public bool HasEdits => Recreate || Delete || PhotoChange is not null || (Draft is not null && !ContactFields.Same(Base, Draft));
    public ContactData Current => Draft ?? Base;

    /// <summary>Drops the draft once it matches Google again.</summary>
    public void Tidy()
    {
        if (Draft is not null && ContactFields.Same(Base, Draft)) Draft = null;
    }
}

/// <summary>A user contact group (Google calls them labels in the Contacts app).</summary>
public sealed class GroupRow
{
    /// <summary>Google's id without "contactGroups/", or "new-…" for a group made here and not pushed yet.</summary>
    public required string Id { get; set; }
    public string ResourceName => "contactGroups/" + Id;
    public string Name { get; set; } = "";
    /// <summary>The name in Google. Differs from <see cref="Name"/> after a rename here.</summary>
    public string BaseName { get; set; } = "";
    public string Etag { get; set; } = "";
    public bool Created => Id.StartsWith(NewPrefix, StringComparison.Ordinal);
    public int Hue { get; set; }

    public const string NewPrefix = "new-";
}

public sealed class AccountRow
{
    public string? Email { get; set; }
    public string? SyncToken { get; set; }
    public DateTimeOffset? LastCheck { get; set; }
    /// <summary>Google refresh token, protected with ASP.NET Data Protection before it gets here.</summary>
    public string? RefreshToken { get; set; }
    /// <summary>Pairs you said aren't the same person, as "idA|idB" with the ids in order.</summary>
    public List<string> NotDupes { get; set; } = [];
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };
}
