using System.Text.Json.Nodes;
using Peepz.Core;

namespace Peepz.Tests;

public class SyncTests
{
    private const string Me = "acct";
    private readonly MemoryStore _store = new();
    private readonly FakePeopleApi _google = new();
    private readonly SyncService _sync;
    private readonly string _clients;
    private readonly string _sofia, _kiran, _fatima;

    public SyncTests()
    {
        _sync = new SyncService(_store);
        _clients = _google.AddGroup("Clients");
        _sofia = _google.AddPerson(new ContactData { Given = "Sofia", Family = "Lopez", Title = "Partner", Company = "Halden" });
        _kiran = _google.AddPerson(new ContactData { Given = "Kiran", Family = "Joseph", Phones = [new() { Value = "+91 98450 12345", Type = "mobile" }] });
        _fatima = _google.AddPerson(new ContactData { Given = "Fatima", Family = "Rao" });
    }

    private async Task<ContactRow> Row(string id) => (await _store.GetContactAsync(Me, id))!;
    private async Task Edit(string id, Action<ContactData> change)
    {
        var r = await Row(id);
        var d = r.Current.Clone();
        change(d);
        await _sync.SaveDraftsAsync(Me, [(id, d)]);
    }
    private static void Title(JsonObject p, string t) => p["organizations"]![0]!["title"] = t;

    [Fact]
    public async Task First_check_imports_everyone_without_marking_them_new()
    {
        var r = await _sync.CheckAsync(Me, _google);
        Assert.Equal(0, r.Added);
        Assert.True(r.FullPull);
        var rows = await _store.ListContactsAsync(Me);
        Assert.Equal(3, rows.Count);
        Assert.All(rows, x => Assert.False(x.Fresh));
        Assert.Single(await _store.ListGroupsAsync(Me));
        Assert.NotNull((await _store.GetAccountAsync(Me)).SyncToken);
    }

    [Fact]
    public async Task Later_check_brings_only_changes()
    {
        await _sync.CheckAsync(Me, _google);
        var asha = _google.AddPerson(new ContactData { Given = "Asha" });
        _google.EditOutside(_sofia, p => Title(p, "Senior Partner"));

        var r = await _sync.CheckAsync(Me, _google);

        Assert.Equal(1, r.Added);
        Assert.Equal(1, r.Updated);
        Assert.False(r.FullPull);
        Assert.True((await Row(asha)).Fresh);
        Assert.Equal("Senior Partner", (await Row(_sofia)).Base.Title);
    }

    [Fact]
    public async Task Push_sends_only_changed_fields_and_clears_the_list()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => { d.Title = "Founder"; d.Groups = [_clients]; });

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Contacts);
        Assert.Empty(r.Failed);
        var g = PersonMapper.FromPerson(_google.Peek(_sofia), new HashSet<string> { _clients }).Data;
        Assert.Equal("Founder", g.Title);
        Assert.Equal("Halden", g.Company);
        Assert.Equal([_clients], g.Groups);
        // My Contacts membership survives the push.
        Assert.Contains("contactGroups/myContacts", _google.Peek(_sofia)["memberships"]!.ToJsonString());
        var row = await Row(_sofia);
        Assert.Null(row.Draft);
        Assert.False(row.HasEdits);
    }

    [Fact]
    public async Task Conflicted_contacts_are_held_back_and_others_still_push()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Title = "Founder");
        await Edit(_fatima, d => d.Company = "Rao & Co");
        _google.EditOutside(_sofia, p => Title(p, "Creative Director"));

        var check = await _sync.CheckAsync(Me, _google);
        Assert.Equal(1, check.Conflicts);

        var r = await _sync.PushAsync(Me, _google);
        Assert.Equal(1, r.Contacts);
        Assert.Equal(1, r.Held);
        Assert.Equal("Creative Director", (string)_google.Peek(_sofia)["organizations"]![0]!["title"]!);
        Assert.Equal("Rao & Co", (string)_google.Peek(_fatima)["organizations"]![0]!["name"]!);

        await _sync.ResolveAsync(Me, _sofia, "title", "mine");
        r = await _sync.PushAsync(Me, _google);
        Assert.Equal(1, r.Contacts);
        Assert.Equal("Founder", (string)_google.Peek(_sofia)["organizations"]![0]!["title"]!);
    }

    [Fact]
    public async Task Change_in_google_after_the_check_is_caught_at_push()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Title = "Founder");
        _google.EditOutside(_sofia, p => Title(p, "Creative Director"));   // no check in between

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(0, r.Contacts);
        Assert.Equal(1, r.NewConflicts);
        Assert.Equal("Creative Director", (string)_google.Peek(_sofia)["organizations"]![0]!["title"]!);
        Assert.True((await Row(_sofia)).Held);
    }

    [Fact]
    public async Task Unrelated_google_change_after_the_check_merges_at_push()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_kiran, d => d.Company = "Cardamom Labs");
        _google.EditOutside(_kiran, p => p["phoneNumbers"] = new JsonArray(new JsonObject { ["value"] = "+91 90000 11111", ["type"] = "mobile" }));

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Contacts);
        var p = _google.Peek(_kiran);
        Assert.Equal("Cardamom Labs", (string)p["organizations"]![0]!["name"]!);
        Assert.Equal("+91 90000 11111", (string)p["phoneNumbers"]![0]!["value"]!);   // Google's phone wasn't overwritten
    }

    [Fact]
    public async Task Deleted_in_google_goes_unless_you_had_edits()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_fatima, d => d.Notes = "Call back in Jan");
        _google.DeleteOutside(_fatima);
        _google.DeleteOutside(_kiran);

        var r = await _sync.CheckAsync(Me, _google);

        Assert.Equal(1, r.Removed);
        Assert.Equal(1, r.Conflicts);
        Assert.Null(await Row(_kiran));
        Assert.NotNull((await Row(_fatima)).GoneAt);

        await _sync.ResolveAsync(Me, _fatima, null, "recreate");
        var push = await _sync.PushAsync(Me, _google);
        Assert.Equal(1, push.Contacts);
        var rows = await _store.ListContactsAsync(Me);
        var back = Assert.Single(rows, x => x.Base.Given == "Fatima");
        Assert.NotEqual(_fatima, back.Id);
        Assert.Equal("Call back in Jan", back.Base.Notes);
        Assert.False(back.HasEdits);
    }

    [Fact]
    public async Task New_group_is_created_in_google_before_members_are_pushed()
    {
        await _sync.CheckAsync(Me, _google);
        await _store.SaveGroupsAsync(Me, [new GroupRow { Id = "new-abc", Name = "Kochi meetup 2026" }]);
        await Edit(_kiran, d => d.Groups = ["new-abc"]);

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Groups);
        Assert.Equal(1, r.Contacts);
        var groups = await _store.ListGroupsAsync(Me);
        var made = Assert.Single(groups, g => g.Name == "Kochi meetup 2026");
        Assert.False(made.Created);
        Assert.Equal([made.Id], (await Row(_kiran)).Base.Groups);
        Assert.Contains("contactGroups/" + made.Id, _google.Peek(_kiran)["memberships"]!.ToJsonString());
    }

    [Fact]
    public async Task Expired_sync_token_falls_back_to_a_full_pull()
    {
        await _sync.CheckAsync(Me, _google);
        var acct = await _store.GetAccountAsync(Me);
        acct.SyncToken = "expired";
        await _store.SaveAccountAsync(Me, acct);
        _google.DeleteOutside(_kiran);

        var r = await _sync.CheckAsync(Me, _google);

        Assert.True(r.FullPull);
        Assert.Equal(1, r.Removed);
        Assert.Null(await Row(_kiran));
    }

    [Fact]
    public async Task Discard_puts_everything_back_to_googles_copy()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Title = "Founder");
        await Edit(_kiran, d => d.Title = "CTO");
        _google.EditOutside(_kiran, p => p["organizations"] = new JsonArray(new JsonObject { ["title"] = "CEO" }));
        await _sync.CheckAsync(Me, _google);
        Assert.True((await Row(_kiran)).Held);

        await _sync.DiscardAllAsync(Me);

        Assert.False((await Row(_sofia)).HasEdits);
        var kiran = await Row(_kiran);
        Assert.False(kiran.Held);
        Assert.Equal("CEO", kiran.Base.Title);
    }

    [Fact]
    public async Task Label_changes_go_in_one_call_per_label()
    {
        var more = Enumerable.Range(0, 150).Select(i => _google.AddPerson(new ContactData { Given = "P" + i })).ToList();
        await _sync.CheckAsync(Me, _google);
        foreach (var id in more) await Edit(id, d => d.Groups = [_clients]);
        var writes = _google.Writes;

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(150, r.Contacts);
        Assert.Empty(r.Failed);
        Assert.Equal(1, _google.Writes - writes);                     // one members:modify, no per-person updates
        Assert.All(more, id => Assert.Contains("contactGroups/" + _clients, _google.Peek(id)["memberships"]!.ToJsonString()));
        Assert.All(await _store.ListContactsAsync(Me), x => Assert.False(x.HasEdits));

        // The next check sees Google's new etags but nothing to merge or decide.
        var check = await _sync.CheckAsync(Me, _google);
        Assert.Equal(0, check.Updated);
        Assert.Equal(0, check.Conflicts);
    }

    [Fact]
    public async Task More_than_a_thousand_go_in_chunks()
    {
        var many = Enumerable.Range(0, 1200).Select(i => _google.AddPerson(new ContactData { Given = "P" + i })).ToList();
        await _sync.CheckAsync(Me, _google);
        await _sync.SaveDraftsAsync(Me, (await _store.ListContactsAsync(Me)).Where(x => many.Contains(x.Id))
            .Select(x => { var d = x.Base.Clone(); d.Groups = [_clients]; return (x.Id, d); }));
        var calls = _google.GroupCalls;

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1200, r.Contacts);
        Assert.Equal(2, _google.GroupCalls - calls);
    }

    [Fact]
    public async Task Label_and_field_edits_on_one_contact_both_reach_google()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => { d.Title = "Founder"; d.Groups = [_clients]; });

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Contacts);
        var p = _google.Peek(_sofia);
        Assert.Equal("Founder", (string)p["organizations"]![0]!["title"]!);
        Assert.Contains("contactGroups/" + _clients, p["memberships"]!.ToJsonString());
        var row = await Row(_sofia);
        Assert.False(row.HasEdits);
        Assert.Empty(row.Merged);                                       // our own label change isn't reported as Google's
    }

    [Fact]
    public async Task Removing_from_a_label_goes_in_bulk_too()
    {
        var kochi = _google.AddGroup("Kochi meetup");
        var ids = Enumerable.Range(0, 5).Select(i => _google.AddPerson(new ContactData { Given = "K" + i, Groups = [kochi] })).ToList();
        await _sync.CheckAsync(Me, _google);
        foreach (var id in ids) await Edit(id, d => d.Groups = []);
        var calls = _google.GroupCalls;

        await _sync.PushAsync(Me, _google);

        Assert.Equal(1, _google.GroupCalls - calls);
        Assert.All(ids, id => Assert.DoesNotContain("contactGroups/" + kochi, _google.Peek(id)["memberships"]!.ToJsonString()));
        Assert.All(ids, id => Assert.Contains("contactGroups/myContacts", _google.Peek(id)["memberships"]!.ToJsonString()));
    }

    [Fact]
    public async Task Contact_deleted_in_google_fails_alone_and_the_rest_of_the_label_goes()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_kiran, d => d.Groups = [_clients]);
        await Edit(_fatima, d => d.Groups = [_clients]);
        _google.DeleteOutside(_kiran);

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Contacts);
        var f = Assert.Single(r.Failed);
        Assert.Equal(_kiran, f.Id);
        Assert.True((await Row(_kiran)).HasEdits);                     // still in the push list
        Assert.False((await Row(_fatima)).HasEdits);
    }

    [Fact]
    public async Task Bulk_company_edit_goes_200_at_a_time()
    {
        var many = Enumerable.Range(0, 450).Select(i => _google.AddPerson(new ContactData { Given = "P" + i, Company = "Old Co" })).ToList();
        await _sync.CheckAsync(Me, _google);
        await _sync.SaveDraftsAsync(Me, (await _store.ListContactsAsync(Me)).Where(x => many.Contains(x.Id))
            .Select(x => { var d = x.Base.Clone(); d.Company = "Halden Logistics"; return (x.Id, d); }));
        int reads = _google.Reads, writes = _google.Writes;

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(450, r.Contacts);
        Assert.Empty(r.Failed);
        Assert.Equal(3, _google.Reads - reads);                         // 200 + 200 + 50
        Assert.Equal(3, _google.Writes - writes);
        Assert.All(many, id => Assert.Equal("Halden Logistics", (string)_google.Peek(id)["organizations"]![0]!["name"]!));
        Assert.All(await _store.ListContactsAsync(Me), x => Assert.False(x.HasEdits));
    }

    [Fact]
    public async Task Different_fields_go_in_separate_updates_so_nothing_else_is_rewritten()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Company = "Halden Ltd");
        await Edit(_fatima, d => d.Company = "Rao & Co");
        await Edit(_kiran, d => d.Notes = "Met in Kochi");
        var writes = _google.Writes;

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(3, r.Contacts);
        Assert.Equal(2, _google.Writes - writes);                       // organizations, then biographies
        Assert.Equal("+91 98450 12345", (string)_google.Peek(_kiran)["phoneNumbers"]![0]!["value"]!);
    }

    [Fact]
    public async Task Contact_changed_in_google_mid_push_fails_alone()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Company = "Halden Ltd");
        await Edit(_fatima, d => d.Company = "Rao & Co");
        _google.BeforeUpdate = () => _google.EditOutside(_sofia, p => Title(p, "Changed meanwhile"));

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Contacts);
        var f = Assert.Single(r.Failed);
        Assert.Equal(_sofia, f.Id);
        Assert.Equal("Changed meanwhile", (string)_google.Peek(_sofia)["organizations"]![0]!["title"]!);   // not overwritten
        Assert.True((await Row(_sofia)).HasEdits);
        Assert.Equal("Rao & Co", (string)_google.Peek(_fatima)["organizations"]![0]!["name"]!);
    }

    [Fact]
    public async Task Delete_goes_to_google_on_push()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_kiran, d => d.Title = "Ignored");                   // other edits don't matter once it's deleted
        await _sync.MarkDeleteAsync(Me, [_kiran, _fatima], true);
        Assert.True((await Row(_kiran)).HasEdits);
        Assert.True(_google.Exists(_kiran));                             // nothing happens in Google before push

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(2, r.Contacts);
        Assert.Empty(r.Failed);
        Assert.False(_google.Exists(_kiran));
        Assert.False(_google.Exists(_fatima));
        Assert.Null(await _store.GetContactAsync(Me, _kiran));
        Assert.NotNull(await _store.GetContactAsync(Me, _sofia));

        var check = await _sync.CheckAsync(Me, _google);                // Google reports them deleted: nothing to ask
        Assert.Equal(0, check.Conflicts);
    }

    [Fact]
    public async Task Undoing_a_delete_restores_your_edits()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_kiran, d => d.Title = "Keep me");
        await _sync.MarkDeleteAsync(Me, [_kiran], true);
        await _sync.MarkDeleteAsync(Me, [_kiran], false);

        await _sync.PushAsync(Me, _google);

        Assert.True(_google.Exists(_kiran));
        Assert.Equal("Keep me", (string)_google.Peek(_kiran)["organizations"]![0]!["title"]!);
    }

    [Fact]
    public async Task Contact_changed_in_google_is_not_deleted_until_you_look()
    {
        await _sync.CheckAsync(Me, _google);
        await _sync.MarkDeleteAsync(Me, [_sofia], true);
        _google.EditOutside(_sofia, p => Title(p, "Changed meanwhile"));

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(0, r.Contacts);
        Assert.Equal(1, r.NewConflicts);
        Assert.True(_google.Exists(_sofia));
        var row = await Row(_sofia);
        Assert.NotNull(row.ChangedBeforeDelete);
        Assert.Equal("Changed meanwhile", row.Base.Title);              // you see what changed

        await _sync.ResolveAsync(Me, _sofia, null, "delete");
        await _sync.PushAsync(Me, _google);
        Assert.False(_google.Exists(_sofia));
    }

    [Fact]
    public async Task Check_flags_a_contact_changed_in_google_that_you_are_deleting()
    {
        await _sync.CheckAsync(Me, _google);
        await _sync.MarkDeleteAsync(Me, [_sofia], true);
        _google.EditOutside(_sofia, p => Title(p, "Changed meanwhile"));

        var check = await _sync.CheckAsync(Me, _google);

        Assert.Equal(1, check.Conflicts);
        Assert.NotNull((await Row(_sofia)).ChangedBeforeDelete);
        await _sync.ResolveAsync(Me, _sofia, null, "keep");
        var row = await Row(_sofia);
        Assert.False(row.Delete);
        Assert.False(row.HasEdits);
    }

    [Fact]
    public async Task Contact_deleted_in_google_while_marked_just_goes()
    {
        await _sync.CheckAsync(Me, _google);
        await _sync.MarkDeleteAsync(Me, [_kiran], true);
        _google.DeleteOutside(_kiran);

        var check = await _sync.CheckAsync(Me, _google);

        Assert.Equal(0, check.Conflicts);
        Assert.Null(await _store.GetContactAsync(Me, _kiran));
    }

    [Fact]
    public async Task Discard_takes_delete_marks_off()
    {
        await _sync.CheckAsync(Me, _google);
        await _sync.MarkDeleteAsync(Me, [_kiran], true);
        await _sync.DiscardAllAsync(Me);
        Assert.False((await Row(_kiran)).HasEdits);
    }

    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3, 0xFF, 0xD9];

    [Fact]
    public async Task New_photo_waits_then_goes_to_google()
    {
        await _sync.CheckAsync(Me, _google);
        await _sync.SetPhotoAsync(Me, _kiran, Jpeg);
        Assert.True((await Row(_kiran)).HasEdits);
        Assert.Null(_google.Photo(_kiran));

        var r = await _sync.PushAsync(Me, _google);

        Assert.Equal(1, r.Contacts);
        Assert.Equal(Jpeg, _google.Photo(_kiran));
        var row = await Row(_kiran);
        Assert.False(row.HasEdits);
        Assert.NotNull(row.Photo);
        Assert.Null(await _store.GetPhotoAsync(Me, _kiran));            // stored copy cleared once pushed

        var check = await _sync.CheckAsync(Me, _google);                // our own photo change isn't reported back
        Assert.Equal(0, check.Updated);
        Assert.Equal(0, check.Conflicts);
    }

    [Fact]
    public async Task Photo_and_field_edits_on_one_contact_both_go()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Title = "Founder");
        await _sync.SetPhotoAsync(Me, _sofia, Jpeg);

        var r = await _sync.PushAsync(Me, _google);

        Assert.Empty(r.Failed);
        Assert.Equal("Founder", (string)_google.Peek(_sofia)["organizations"]![0]!["title"]!);
        Assert.Equal(Jpeg, _google.Photo(_sofia));
    }

    [Fact]
    public async Task Removing_a_photo_and_undo()
    {
        await _sync.CheckAsync(Me, _google);
        await _sync.SetPhotoAsync(Me, _kiran, Jpeg);
        await _sync.PushAsync(Me, _google);

        await _sync.ChangePhotoAsync(Me, _kiran, "remove");
        await _sync.ChangePhotoAsync(Me, _kiran, "undo");
        Assert.False((await Row(_kiran)).HasEdits);

        await _sync.ChangePhotoAsync(Me, _kiran, "remove");
        await _sync.PushAsync(Me, _google);
        Assert.Null(_google.Photo(_kiran));
        Assert.Null((await Row(_kiran)).Photo);
    }

    [Fact]
    public async Task Not_a_jpeg_is_refused()
    {
        await _sync.CheckAsync(Me, _google);
        await Assert.ThrowsAsync<ArgumentException>(() => _sync.SetPhotoAsync(Me, _kiran, [1, 2, 3, 4]));
    }

    [Fact]
    public async Task Merge_updates_the_one_that_stays_then_deletes_the_copy()
    {
        var copy = _google.AddPerson(new ContactData { Given = "Kiran", Family = "Rao", Phones = [new() { Value = "+91 90000 11111", Type = "work" }], Groups = [_clients] });
        await _sync.CheckAsync(Me, _google);
        var keep = (await Row(_kiran)).Base.Clone();
        keep.Phones.Add(new() { Value = "+91 90000 11111", Type = "work" });
        keep.Groups = [.. keep.Groups.Union([_clients])];

        await _sync.MergeAsync(Me, _kiran, copy, keep);
        Assert.Equal(_kiran, (await Row(copy)).MergedInto);

        var r = await _sync.PushAsync(Me, _google);

        Assert.Empty(r.Failed);
        Assert.False(_google.Exists(copy));
        Assert.Contains("+91 90000 11111", _google.Peek(_kiran)["phoneNumbers"]!.AsArray().Select(x => (string?)x!["value"]));
        Assert.Contains("contactGroups/" + _clients, _google.Peek(_kiran)["memberships"]!.ToJsonString());
        Assert.Null(await _store.GetContactAsync(Me, copy));
    }

    [Fact]
    public async Task Merged_copy_stays_if_the_one_that_stays_did_not_reach_google()
    {
        var copy = _google.AddPerson(new ContactData { Given = "Sofia", Family = "Copy" });
        await _sync.CheckAsync(Me, _google);
        var keep = (await Row(_sofia)).Base.Clone();
        keep.Title = "Merged title";
        await _sync.MergeAsync(Me, _sofia, copy, keep);
        _google.BeforeUpdate = () => _google.EditOutside(_sofia, p => Title(p, "Changed meanwhile"));

        var r = await _sync.PushAsync(Me, _google);

        Assert.True(_google.Exists(copy));                               // not deleted: the merge didn't land
        Assert.Contains(r.Failed, f => f.Id == copy);
        Assert.True((await Row(copy)).Delete);
    }

    [Fact]
    public async Task Undoing_a_merge_keeps_the_copy()
    {
        var copy = _google.AddPerson(new ContactData { Given = "Kiran", Family = "Rao" });
        await _sync.CheckAsync(Me, _google);
        await _sync.MergeAsync(Me, _kiran, copy, (await Row(_kiran)).Base.Clone());
        await _sync.MarkDeleteAsync(Me, [copy], false);

        await _sync.PushAsync(Me, _google);

        Assert.True(_google.Exists(copy));
        Assert.Null((await Row(copy)).MergedInto);
    }

    [Fact]
    public async Task Not_the_same_person_is_remembered()
    {
        var list = await _sync.NotDuplicatesAsync(Me, "b", "a", same: false);
        Assert.Equal(["a|b"], list);
        Assert.Equal(["a|b"], (await _store.GetAccountAsync(Me)).NotDupes);
        Assert.Empty(await _sync.NotDuplicatesAsync(Me, "a", "b", same: true));
    }

    [Fact]
    public async Task Saving_a_draft_equal_to_google_clears_it()
    {
        await _sync.CheckAsync(Me, _google);
        await Edit(_sofia, d => d.Title = "Founder");
        await Edit(_sofia, d => d.Title = "Partner");
        Assert.Null((await Row(_sofia)).Draft);
    }
}
