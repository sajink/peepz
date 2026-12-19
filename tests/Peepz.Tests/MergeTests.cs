using System.Text.Json.Nodes;
using Peepz.Core;

namespace Peepz.Tests;

public class MergeTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    private static ContactData Person(string title = "Partner", string company = "Halden", params string[] groups) => new()
    {
        Given = "Sofia", Family = "Lopez", Title = title, Company = company,
        Emails = [new() { Value = "sofia@halden.com", Type = "work" }],
        Groups = [.. groups],
    };

    [Fact]
    public void Google_only_change_merges_into_base_and_draft()
    {
        var row = new ContactRow { Id = "c1", Etag = "e1", Base = Person(), Draft = Person(company: "Halden Ltd") };
        var outcome = ContactMerge.Merge(row, Person(title: "Senior Partner"), "e2", At);

        Assert.Equal(["title"], outcome.Merged);
        Assert.Empty(outcome.Conflicts);
        Assert.Equal("Senior Partner", row.Base.Title);
        Assert.Equal("Senior Partner", row.Draft!.Title);
        Assert.Equal("Halden Ltd", row.Draft.Company);   // your edit survives
        Assert.Equal("e2", row.Etag);
        Assert.False(row.Held);
    }

    [Fact]
    public void No_draft_just_takes_googles_copy()
    {
        var row = new ContactRow { Id = "c1", Base = Person() };
        ContactMerge.Merge(row, Person(title: "CFO"), "e2", At);
        Assert.Null(row.Draft);
        Assert.Equal("CFO", row.Base.Title);
        Assert.False(row.HasEdits);
    }

    [Fact]
    public void Both_changed_same_field_differently_is_a_conflict()
    {
        var row = new ContactRow { Id = "c1", Base = Person(), Draft = Person(title: "Founder") };
        var outcome = ContactMerge.Merge(row, Person(title: "Creative Director"), "e2", At);

        Assert.Equal(["title"], outcome.Conflicts);
        Assert.True(row.Held);
        Assert.Equal("Partner", row.Base.Title);        // base stays put until you choose
        Assert.Equal("Founder", row.Draft!.Title);
        Assert.Equal("Creative Director", row.Conflicts["title"].Theirs!.GetValue<string>());
    }

    [Fact]
    public void Both_made_the_same_change_is_not_a_conflict()
    {
        var row = new ContactRow { Id = "c1", Base = Person(), Draft = Person(title: "CFO") };
        var outcome = ContactMerge.Merge(row, Person(title: "CFO"), "e2", At);
        Assert.Empty(outcome.Conflicts);
        Assert.Null(row.Draft);                          // nothing left to push
    }

    [Fact]
    public void Groups_merge_as_sets()
    {
        // You added g2 and removed g1; Google added g3.
        var row = new ContactRow { Id = "c1", Base = Person(groups: ["g1"]), Draft = Person(groups: ["g2"]) };
        var outcome = ContactMerge.Merge(row, Person(groups: ["g1", "g3"]), "e2", At);

        Assert.Empty(outcome.Conflicts);
        Assert.Equal(["g1", "g3"], row.Base.Groups.Order());
        Assert.Equal(["g2", "g3"], row.Draft!.Groups.Order());
    }

    [Fact]
    public void Group_order_is_not_a_change()
    {
        var row = new ContactRow { Id = "c1", Base = Person(groups: ["a", "b"]), Draft = Person(groups: ["b", "a"]) };
        Assert.False(row.HasEdits);
    }

    [Fact]
    public void Resolve_theirs_takes_google_value_and_clears_the_draft_when_nothing_else_differs()
    {
        var row = new ContactRow { Id = "c1", Base = Person(), Draft = Person(title: "Founder") };
        ContactMerge.Merge(row, Person(title: "Creative Director"), "e2", At);
        ContactMerge.Resolve(row, "title", "theirs");

        Assert.False(row.Held);
        Assert.Equal("Creative Director", row.Base.Title);
        Assert.Null(row.Draft);
    }

    [Fact]
    public void Resolve_mine_keeps_your_value_to_push_over_googles()
    {
        var row = new ContactRow { Id = "c1", Base = Person(), Draft = Person(title: "Founder") };
        ContactMerge.Merge(row, Person(title: "Creative Director"), "e2", At);
        ContactMerge.Resolve(row, "title", "mine");

        Assert.False(row.Held);
        Assert.Equal("Creative Director", row.Base.Title);
        Assert.Equal("Founder", row.Draft!.Title);
        Assert.Equal(["title"], ContactFields.Changed(row.Base, row.Draft));
    }

    [Fact]
    public void Google_reverting_its_change_drops_the_conflict()
    {
        var row = new ContactRow { Id = "c1", Base = Person(), Draft = Person(title: "Founder") };
        ContactMerge.Merge(row, Person(title: "Creative Director"), "e2", At);
        ContactMerge.Merge(row, Person(), "e3", At);
        Assert.False(row.Held);
        Assert.Equal("Founder", row.Draft!.Title);
    }

    [Fact]
    public void Resolve_rejects_unknown_choice()
    {
        var row = new ContactRow { Id = "c1", Base = Person(), Draft = Person(title: "Founder") };
        ContactMerge.Merge(row, Person(title: "CD"), "e2", At);
        Assert.Throws<ArgumentException>(() => ContactMerge.Resolve(row, "title", "both"));
        Assert.True(row.Held);
    }
}

public class MapperTests
{
    private static JsonObject Google() => JsonNode.Parse("""
        {
          "resourceName": "people/c42", "etag": "%E1",
          "names": [{ "givenName": "Kiran", "familyName": "Joseph", "displayName": "Kiran Joseph", "metadata": { "primary": true } }],
          "organizations": [{ "name": "Cardamom Labs", "title": "CTO" }, { "name": "Side gig" }],
          "emailAddresses": [{ "value": "kiran@cardamom.dev", "type": "work" }],
          "phoneNumbers": [{ "value": "+91 98450 12345", "type": "mobile" }],
          "birthdays": [{ "date": { "month": 4, "day": 21 } }],
          "memberships": [
            { "contactGroupMembership": { "contactGroupResourceName": "contactGroups/myContacts" } },
            { "contactGroupMembership": { "contactGroupResourceName": "contactGroups/g1" } },
            { "contactGroupMembership": { "contactGroupResourceName": "contactGroups/starred" } }
          ],
          "metadata": { "sources": [{ "type": "CONTACT", "updateTime": "2026-11-30T10:00:00Z" }] }
        }
        """)!.AsObject();

    private static readonly HashSet<string> UserGroups = ["g1", "g2"];

    [Fact]
    public void Reads_the_fields_peepz_shows()
    {
        var m = PersonMapper.FromPerson(Google(), UserGroups);
        Assert.Equal("c42", m.Id);
        Assert.Equal("Kiran", m.Data.Given);
        Assert.Equal("Cardamom Labs", m.Data.Company);
        Assert.Equal("CTO", m.Data.Title);
        Assert.Equal("--04-21", m.Data.Birthday);
        Assert.Equal(["g1"], m.Data.Groups);          // system groups are not peepz groups
        Assert.False(m.Deleted);
    }

    [Fact]
    public void Writing_groups_keeps_system_memberships()
    {
        var draft = PersonMapper.FromPerson(Google(), UserGroups).Data;
        draft.Groups = ["g2"];
        var (body, mask) = PersonMapper.ApplyTo(Google(), draft, ["groups"], UserGroups, g => "contactGroups/" + g);

        Assert.Equal("memberships", mask);
        var names = body["memberships"]!.AsArray().Select(m => (string)m!["contactGroupMembership"]!["contactGroupResourceName"]!).ToList();
        Assert.Equal(["contactGroups/myContacts", "contactGroups/starred", "contactGroups/g2"], names);
        Assert.Equal("%E1", (string)body["etag"]!);
    }

    [Fact]
    public void Writing_company_keeps_second_organisation_and_names_drop_display_name()
    {
        var draft = PersonMapper.FromPerson(Google(), UserGroups).Data;
        draft.Company = "Cardamom Labs Pvt"; draft.Family = "Joseph K.";
        var (body, mask) = PersonMapper.ApplyTo(Google(), draft, ["company", "family"], UserGroups, g => "contactGroups/" + g);

        Assert.Equal("names,organizations", mask);
        Assert.Equal(2, body["organizations"]!.AsArray().Count);
        Assert.Equal("Cardamom Labs Pvt", (string)body["organizations"]![0]!["name"]!);
        Assert.Equal("CTO", (string)body["organizations"]![0]!["title"]!);
        Assert.Null(body["names"]![0]!["displayName"]);
        Assert.Equal("Joseph K.", (string)body["names"]![0]!["familyName"]!);
    }

    [Fact]
    public void Round_trips_through_the_fake_people_api()
    {
        var api = new FakePeopleApi();
        var g = api.AddGroup("Clients");
        var data = new ContactData { Given = "Asha", Family = "Nair", Birthday = "1990-04-21", Groups = [g], Notes = "Met at the meetup" };
        var id = api.AddPerson(data);
        var back = PersonMapper.FromPerson(api.Peek(id), new HashSet<string> { g }).Data;
        Assert.True(ContactFields.Same(data, back), string.Join(",", ContactFields.Changed(data, back)));
    }
}
