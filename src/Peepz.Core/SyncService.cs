using System.Text.Json.Nodes;
using System.Net;

namespace Peepz.Core;

public sealed record CheckResult(int Added, int Updated, int Removed, int Conflicts, bool FullPull);
public sealed record PushFailure(string Id, string Name, string Message);
public sealed record PushResult(int Contacts, int Groups, int Held, List<PushFailure> Failed, int NewConflicts);

/// <summary>
/// Moves changes between peepz and Google. Nothing here runs on a timer: <see cref="CheckAsync"/> and
/// <see cref="PushAsync"/> run only when the person asks.
/// </summary>
public sealed class SyncService(IPeepzStore store, TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    // ------------------------------------------------------------------ check Google

    /// <summary>
    /// Pulls what changed in Google since the last check (all of it on the first check, or when the sync
    /// token has expired) and merges it three ways. Fields only Google changed update silently.
    /// </summary>
    public async Task<CheckResult> CheckAsync(string account, IPeopleApi api, CancellationToken ct = default)
    {
        var acct = await store.GetAccountAsync(account, ct);
        var groups = await SyncGroupsAsync(account, api, ct);
        var userGroupIds = groups.Select(g => g.Id).ToHashSet();

        var full = acct.SyncToken is null;
        ConnectionsPage page;
        try { page = await api.ListConnectionsAsync(acct.SyncToken, ct); }
        catch (SyncTokenExpiredException) { full = true; page = await api.ListConnectionsAsync(null, ct); }

        var rows = (await store.ListContactsAsync(account, ct)).ToDictionary(r => r.Id);
        var firstImport = rows.Count == 0;
        var save = new Dictionary<string, ContactRow>();
        var delete = new List<string>();
        int added = 0, updated = 0, removed = 0, conflicts = 0;

        // "New" and "merged" describe the latest check only.
        foreach (var r in rows.Values.Where(r => r.Fresh || r.Merged.Count > 0))
        {
            r.Fresh = false; r.Merged = [];
            save[r.Id] = r;
        }

        var seen = new HashSet<string>();
        foreach (var person in page.People)
        {
            var m = PersonMapper.FromPerson(person, userGroupIds);
            seen.Add(m.Id);
            rows.TryGetValue(m.Id, out var row);
            if (m.Deleted)
            {
                if (row is null) continue;
                if (Gone(row, m.UpdatedAt)) { save[row.Id] = row; conflicts++; }
                else { delete.Add(row.Id); save.Remove(row.Id); removed++; }
                continue;
            }
            if (row is null)
            {
                save[m.Id] = new ContactRow { Id = m.Id, Etag = m.Etag, Base = m.Data, Photo = m.Photo, Fresh = !firstImport };
                added++;
                continue;
            }
            row.Photo = m.Photo;
            if (row.Etag == m.Etag && row.GoneAt is null) { continue; }
            row.GoneAt = null;
            var outcome = ContactMerge.Merge(row, m.Data, m.Etag, m.UpdatedAt);
            row.Merged = [.. outcome.Merged];
            if (row.Delete && outcome.Merged.Count + outcome.Conflicts.Count > 0) { row.ChangedBeforeDelete = m.UpdatedAt; conflicts++; }
            if (outcome.Merged.Count > 0) updated++;
            conflicts += outcome.Conflicts.Count;
            save[row.Id] = row;
        }

        // A full pull lists everyone who still exists, so anyone missing was deleted in Google.
        if (full && !firstImport)
            foreach (var row in rows.Values.Where(r => !seen.Contains(r.Id) && !r.Recreate))
            {
                if (Gone(row, _clock.GetUtcNow())) { save[row.Id] = row; conflicts++; }
                else { delete.Add(row.Id); save.Remove(row.Id); removed++; }
            }

        await store.SaveContactsAsync(account, save.Values, ct);
        if (delete.Count > 0) await store.DeleteContactsAsync(account, delete, ct);
        acct.SyncToken = page.NextSyncToken;
        acct.LastCheck = _clock.GetUtcNow();
        await store.SaveAccountAsync(account, acct, ct);
        return new CheckResult(firstImport ? 0 : added, updated, removed, conflicts, full);
    }

    // Deleted in Google: a conflict when you have edits waiting, otherwise it just goes.
    private static bool Gone(ContactRow row, DateTimeOffset at)
    {
        if (!row.HasEdits || row.Delete) return false;     // nothing to keep, or you were deleting it anyway
        row.GoneAt = at;
        row.Recreate = false;
        return true;
    }

    private async Task<List<GroupRow>> SyncGroupsAsync(string account, IPeopleApi api, CancellationToken ct)
    {
        var local = (await store.ListGroupsAsync(account, ct)).ToDictionary(g => g.Id);
        var remote = await api.ListGroupsAsync(ct);
        var save = new List<GroupRow>();
        foreach (var g in remote)
        {
            if (local.TryGetValue(g.Id, out var row))
            {
                if (row.BaseName == g.Name && row.Etag == g.Etag) continue;
                if (row.Name == row.BaseName) row.Name = g.Name;   // not renamed here: follow Google
                row.BaseName = g.Name; row.Etag = g.Etag;
            }
            else
            {
                row = new GroupRow { Id = g.Id, Name = g.Name, BaseName = g.Name, Etag = g.Etag, Hue = HueFor(local.Count) };
                local[g.Id] = row;
            }
            save.Add(row);
        }
        var gone = local.Values.Where(g => !g.Created && remote.All(r => r.Id != g.Id)).Select(g => g.Id).ToList();
        if (save.Count > 0) await store.SaveGroupsAsync(account, save, ct);
        if (gone.Count > 0)
        {
            await store.DeleteGroupsAsync(account, gone, ct);
            foreach (var id in gone) local.Remove(id);
            await StripGroupsAsync(account, gone.ToHashSet(), ct);
        }
        return [.. local.Values];
    }

    private async Task StripGroupsAsync(string account, HashSet<string> ids, CancellationToken ct)
    {
        var touched = new List<ContactRow>();
        foreach (var r in await store.ListContactsAsync(account, ct))
        {
            var before = r.Base.Groups.Count + (r.Draft?.Groups.Count ?? 0);
            r.Base.Groups.RemoveAll(ids.Contains);
            r.Draft?.Groups.RemoveAll(ids.Contains);
            if (r.Base.Groups.Count + (r.Draft?.Groups.Count ?? 0) != before) { r.Tidy(); touched.Add(r); }
        }
        if (touched.Count > 0) await store.SaveContactsAsync(account, touched, ct);
    }

    /// <summary>Drops a group made here that hasn't been pushed, and takes it out of every draft.</summary>
    public async Task<bool> RemoveCreatedGroupAsync(string account, string id, CancellationToken ct = default)
    {
        var g = (await store.ListGroupsAsync(account, ct)).FirstOrDefault(x => x.Id == id);
        if (g is null || !g.Created) return false;
        await store.DeleteGroupsAsync(account, [id], ct);
        await StripGroupsAsync(account, [id], ct);
        return true;
    }

    /// <summary>Colour for the n-th group: golden-angle steps keep neighbours far apart on the colour wheel.</summary>
    public static int HueFor(int n) => (n * 137 + 15) % 360;

    // ------------------------------------------------------------------ push

    /// <summary>
    /// Sends every waiting change, one contact at a time. Each contact is re-read first: if Google changed it
    /// since the last check, it goes through the same merge, and a new conflict holds it back.
    /// </summary>
    public async Task<PushResult> PushAsync(string account, IPeopleApi api, CancellationToken ct = default)
    {
        var failed = new List<PushFailure>();
        var groups = await PushGroupsAsync(account, api, failed, ct);
        var userGroupIds = groups.Where(g => !g.Created).Select(g => g.Id).ToHashSet();
        string Resource(string g) => "contactGroups/" + g;

        var rows = await store.ListContactsAsync(account, ct);
        int newConflicts = 0;
        var pushed = new HashSet<string>();
        var held = rows.Count(r => r.Held && r.HasEdits);
        var waiting = rows.Where(r => r.HasEdits && !r.Held).ToList();
        // A draft can't point at a group whose creation failed.
        foreach (var r in waiting) r.Draft?.Groups.RemoveAll(g => !userGroupIds.Contains(g));

        // Deletes first: other changes to these contacts don't need to go. A copy merged into another
        // contact waits until the end, so it's only deleted once the one that stays has reached Google.
        var deleting = waiting.Where(r => r.Delete && r.MergedInto is null).ToList();
        var mergedAway = waiting.Where(r => r.Delete && r.MergedInto is not null).ToList();
        (held, newConflicts) = await PushDeletesAsync(account, api, deleting, userGroupIds, pushed, failed, held, newConflicts, ct);
        waiting = waiting.Where(r => !r.Delete).ToList();

        // Label changes next, in bulk: one call per label instead of one per person.
        var skip = await PushMembershipsAsync(account, api, waiting.Where(r => !r.Recreate && r.Draft is not null).ToList(), pushed, failed, ct);

        var rest = waiting.Where(r => !skip.Contains(r.Id) && r.HasEdits).ToList();

        // Contacts Google deleted that you chose to recreate: one create each (rare).
        foreach (var row in rest.Where(r => r.Recreate))
        {
            try
            {
                var created = await api.CreatePersonAsync(PersonMapper.NewPerson(row.Current, userGroupIds, Resource), ct);
                var m = PersonMapper.FromPerson(created, userGroupIds);
                await store.DeleteContactsAsync(account, [row.Id], ct);
                await store.SaveContactsAsync(account, [new ContactRow { Id = m.Id, Etag = m.Etag, Base = m.Data, Photo = m.Photo }], ct);
                pushed.Add(row.Id);
            }
            catch (HttpRequestException ex) { failed.Add(new(row.Id, DisplayName(row.Current), ex.Message)); }
        }

        // Field edits, 200 at a time: one read of Google's latest copies, then one update per field mask.
        foreach (var chunk in rest.Where(r => !r.Recreate).Chunk(IPeopleApi.MaxBatch))
        {
            var save = new List<ContactRow>();
            void Fail(ContactRow r, string message)
            {
                pushed.Remove(r.Id);
                failed.Add(new(r.Id, DisplayName(r.Current), message));
                save.Add(r);
            }

            Dictionary<string, JsonObject?> fresh;
            try { fresh = await api.GetPeopleAsync(chunk.Select(r => r.ResourceName).ToList(), ct); }
            catch (HttpRequestException ex) { foreach (var r in chunk) Fail(r, ex.Message); await store.SaveContactsAsync(account, save, ct); continue; }

            var ready = new List<(ContactRow Row, JsonObject Body, string Mask)>();
            foreach (var row in chunk)
            {
                if (fresh.GetValueOrDefault(row.ResourceName) is not { } person)
                {
                    // Deleted in Google since the last check: the same choice as a check would give.
                    pushed.Remove(row.Id);
                    row.GoneAt = _clock.GetUtcNow();
                    held++; newConflicts++;
                    save.Add(row);
                    continue;
                }
                var latest = PersonMapper.FromPerson(person, userGroupIds);
                if (latest.Etag != row.Etag)
                {
                    // Also true after this push's own label changes, which then merge as no change.
                    var outcome = ContactMerge.Merge(row, latest.Data, latest.Etag, latest.UpdatedAt);
                    row.Merged = [.. outcome.Merged.Except(pushed.Contains(row.Id) ? ["groups"] : [])];
                    if (row.Held) { newConflicts += outcome.Conflicts.Count; held++; pushed.Remove(row.Id); save.Add(row); continue; }
                }
                var fields = row.Draft is null ? [] : ContactFields.Changed(row.Base, row.Draft).ToList();
                if (fields.Count == 0) { row.Tidy(); save.Add(row); continue; }
                var (body, mask) = PersonMapper.ApplyTo(person, row.Draft!, fields, userGroupIds, Resource);
                ready.Add((row, body, mask));
            }

            // One update per mask, so a call never rewrites a field that didn't change.
            foreach (var batch in ready.GroupBy(x => x.Mask))
            {
                Dictionary<string, PersonUpdate> results;
                try { results = await api.UpdatePeopleAsync(batch.ToDictionary(x => x.Row.ResourceName, x => x.Body), batch.Key, ct); }
                catch (HttpRequestException ex) { foreach (var x in batch) Fail(x.Row, ex.Message); continue; }
                foreach (var (row, _, _) in batch)
                {
                    var r = results.GetValueOrDefault(row.ResourceName);
                    if (r?.Person is null) { Fail(row, r?.Error ?? "Google didn't say what went wrong."); continue; }
                    var updated = PersonMapper.FromPerson(r.Person, userGroupIds);
                    row.Base = updated.Data; row.Draft = null; row.Etag = updated.Etag; row.Photo = updated.Photo; row.Merged = [];
                    save.Add(row);
                    pushed.Add(row.Id);
                }
            }
            await store.SaveContactsAsync(account, save, ct);
        }

        // Photos last: Google's photo calls take no etag, so they go once the checked changes are in.
        var failedIds = failed.Select(f => f.Id).ToHashSet();
        foreach (var row in waiting.Where(r => r.PhotoChange is not null && !r.Recreate && !r.Held && !failedIds.Contains(r.Id)))
        {
            try
            {
                JsonObject person;
                if (row.PhotoChange == "set")
                {
                    var jpeg = await store.GetPhotoAsync(account, row.Id, ct);
                    if (jpeg is null) { row.PhotoChange = null; await store.SaveContactsAsync(account, [row], ct); continue; }
                    person = await api.UpdatePhotoAsync(row.ResourceName, jpeg, ct);
                }
                else person = await api.DeletePhotoAsync(row.ResourceName, ct);
                var m = PersonMapper.FromPerson(person, userGroupIds);
                row.Photo = m.Photo; row.Etag = m.Etag; row.PhotoChange = null;
                await store.SaveContactsAsync(account, [row], ct);
                await store.DeletePhotoAsync(account, row.Id, ct);
                pushed.Add(row.Id);
            }
            catch (HttpRequestException ex)
            {
                pushed.Remove(row.Id);
                failed.Add(new(row.Id, DisplayName(row.Current), "Photo: " + ex.Message));
                failedIds.Add(row.Id);
            }
        }

        // Merged copies go once the contact they were merged into is fully in Google.
        var byId = rows.ToDictionary(r => r.Id);
        var mergeReady = new List<ContactRow>();
        foreach (var row in mergedAway)
        {
            var keep = byId.GetValueOrDefault(row.MergedInto!);
            if (keep is null || keep.Delete || (!keep.Held && !keep.HasEdits && !failedIds.Contains(keep.Id))) mergeReady.Add(row);
            else failed.Add(new(row.Id, DisplayName(row.Current), $"Waits until {DisplayName(keep.Current)} reaches Google, so nothing from the merge is lost."));
        }
        (held, newConflicts) = await PushDeletesAsync(account, api, mergeReady, userGroupIds, pushed, failed, held, newConflicts, ct);

        return new PushResult(pushed.Count, groups.Count(g => g.Pushed), held, failed, newConflicts);
    }

    /// <summary>
    /// Deletes contacts in Google, 200 at a time: one read of Google's latest copies, then a delete each
    /// (Google has no bulk delete). One changed in Google since your last check is held back, so you can
    /// see what changed before it goes. One Google no longer has is simply removed here.
    /// </summary>
    private async Task<(int Held, int NewConflicts)> PushDeletesAsync(string account, IPeopleApi api, List<ContactRow> rows, HashSet<string> userGroupIds,
        HashSet<string> pushed, List<PushFailure> failed, int held, int newConflicts, CancellationToken ct)
    {
        foreach (var chunk in rows.Chunk(IPeopleApi.MaxBatch))
        {
            Dictionary<string, JsonObject?> fresh;
            try { fresh = await api.GetPeopleAsync(chunk.Select(r => r.ResourceName).ToList(), ct); }
            catch (HttpRequestException ex) { foreach (var r in chunk) failed.Add(new(r.Id, DisplayName(r.Current), ex.Message)); continue; }

            var gone = new List<string>();
            var save = new List<ContactRow>();
            foreach (var row in chunk)
            {
                if (fresh.GetValueOrDefault(row.ResourceName) is not { } person) { gone.Add(row.Id); pushed.Add(row.Id); continue; }
                var latest = PersonMapper.FromPerson(person, userGroupIds);
                if (latest.Etag != row.Etag)
                {
                    var outcome = ContactMerge.Merge(row, latest.Data, latest.Etag, latest.UpdatedAt);
                    row.Merged = [.. outcome.Merged];
                    row.ChangedBeforeDelete = latest.UpdatedAt;
                    held++; newConflicts++;
                    save.Add(row);
                    continue;
                }
                try
                {
                    await api.DeletePersonAsync(row.ResourceName, ct);
                    gone.Add(row.Id); pushed.Add(row.Id);
                }
                catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound) { gone.Add(row.Id); pushed.Add(row.Id); }
                catch (HttpRequestException ex) { failed.Add(new(row.Id, DisplayName(row.Current), ex.Message)); }
            }
            if (save.Count > 0) await store.SaveContactsAsync(account, save, ct);
            if (gone.Count > 0) await store.DeleteContactsAsync(account, gone, ct);
        }
        return (held, newConflicts);
    }

    /// <summary>Marks contacts to be deleted in Google on the next push, or takes the mark off.</summary>
    public async Task<List<ContactRow>> MarkDeleteAsync(string account, IEnumerable<string> ids, bool delete, CancellationToken ct = default)
    {
        var rows = new List<ContactRow>();
        foreach (var id in ids.Distinct())
        {
            var row = await store.GetContactAsync(account, id, ct) ?? throw new KeyNotFoundException(id);
            // Deleted in Google already, or not in Google yet: those have their own choices.
            if (row.GoneAt is not null || row.Recreate) continue;
            row.Delete = delete;
            row.MergedInto = null;
            row.ChangedBeforeDelete = null;
            rows.Add(row);
        }
        await store.SaveContactsAsync(account, rows, ct);
        return rows;
    }

    /// <summary>
    /// Merges <paramref name="dropId"/> into <paramref name="keepId"/>: the one that stays takes
    /// <paramref name="merged"/> as its draft, and the other is marked for deletion on the next push.
    /// </summary>
    public async Task<List<ContactRow>> MergeAsync(string account, string keepId, string dropId, ContactData merged, CancellationToken ct = default)
    {
        if (keepId == dropId) throw new ArgumentException("Pick two different contacts.");
        var keep = await store.GetContactAsync(account, keepId, ct) ?? throw new KeyNotFoundException(keepId);
        var drop = await store.GetContactAsync(account, dropId, ct) ?? throw new KeyNotFoundException(dropId);
        foreach (var r in new[] { keep, drop })
        {
            if (r.Held) throw new InvalidOperationException($"{DisplayName(r.Current)} has a conflict with Google. Resolve it first.");
            if (r.Recreate || r.Delete) throw new InvalidOperationException($"{DisplayName(r.Current)} is already being deleted or recreated.");
        }
        keep.Draft = merged;
        keep.Tidy();
        drop.Delete = true;
        drop.MergedInto = keep.Id;
        drop.ChangedBeforeDelete = null;
        await store.SaveContactsAsync(account, [keep, drop], ct);
        return [keep, drop];
    }

    /// <summary>Remembers that two contacts aren't the same person, so they stop showing as duplicates.</summary>
    public async Task<List<string>> NotDuplicatesAsync(string account, string a, string b, bool same, CancellationToken ct = default)
    {
        var acct = await store.GetAccountAsync(account, ct);
        var key = string.CompareOrdinal(a, b) < 0 ? $"{a}|{b}" : $"{b}|{a}";
        acct.NotDupes.Remove(key);
        if (!same) acct.NotDupes.Add(key);
        await store.SaveAccountAsync(account, acct, ct);
        return acct.NotDupes;
    }

    /// <summary>Stores a new photo (JPEG) for the next push.</summary>
    public async Task<ContactRow> SetPhotoAsync(string account, string id, byte[] jpeg, CancellationToken ct = default)
    {
        if (jpeg.Length < 4 || jpeg[0] != 0xFF || jpeg[1] != 0xD8) throw new ArgumentException("Send the photo as a JPEG.");
        if (jpeg.Length > 800 * 1024) throw new ArgumentException("That photo is over 800 KB after cropping. Try a smaller image.");
        var row = await store.GetContactAsync(account, id, ct) ?? throw new KeyNotFoundException(id);
        if (row.GoneAt is not null || row.Recreate) throw new InvalidOperationException("This contact isn't in Google right now. Resolve that first.");
        await store.SavePhotoAsync(account, id, jpeg, ct);
        row.PhotoChange = "set";
        await store.SaveContactsAsync(account, [row], ct);
        return row;
    }

    /// <summary>"remove" takes the photo off in Google on the next push; "undo" goes back to Google's photo.</summary>
    public async Task<ContactRow> ChangePhotoAsync(string account, string id, string change, CancellationToken ct = default)
    {
        var row = await store.GetContactAsync(account, id, ct) ?? throw new KeyNotFoundException(id);
        row.PhotoChange = change switch
        {
            "remove" => row.Photo is null ? null : "remove",
            "undo" => null,
            _ => throw new ArgumentException("Pick 'remove' or 'undo'.", nameof(change)),
        };
        await store.DeletePhotoAsync(account, id, ct);
        await store.SaveContactsAsync(account, [row], ct);
        return row;
    }

    /// <summary>
    /// Sends every label added or removed in <paramref name="rows"/> with members:modify, up to 1000 people
    /// per call. Membership is a set, so there's nothing in Google to overwrite and no etag check is needed.
    /// Returns the contacts that failed, which the one-by-one pass then leaves alone.
    /// </summary>
    private async Task<HashSet<string>> PushMembershipsAsync(string account, IPeopleApi api, List<ContactRow> rows, HashSet<string> pushed, List<PushFailure> failed, CancellationToken ct)
    {
        var adds = new Dictionary<string, List<ContactRow>>();
        var removes = new Dictionary<string, List<ContactRow>>();
        foreach (var r in rows)
        {
            foreach (var g in r.Draft!.Groups.Except(r.Base.Groups)) (adds.TryGetValue(g, out var l) ? l : adds[g] = []).Add(r);
            foreach (var g in r.Base.Groups.Except(r.Draft.Groups)) (removes.TryGetValue(g, out var l) ? l : removes[g] = []).Add(r);
        }

        var bad = new Dictionary<string, (ContactRow Row, string Message)>();
        var touched = new Dictionary<string, ContactRow>();
        foreach (var g in adds.Keys.Union(removes.Keys))
        {
            var toAdd = adds.GetValueOrDefault(g) ?? [];
            var toRemove = removes.GetValueOrDefault(g) ?? [];
            for (var i = 0; i < Math.Max(toAdd.Count, toRemove.Count); i += IPeopleApi.MaxGroupModify)
            {
                var a = toAdd.Skip(i).Take(IPeopleApi.MaxGroupModify).ToList();
                var d = toRemove.Skip(i).Take(IPeopleApi.MaxGroupModify).ToList();
                try
                {
                    var res = await api.ModifyGroupMembersAsync("contactGroups/" + g, a.Select(r => r.ResourceName).ToList(), d.Select(r => r.ResourceName).ToList(), ct);
                    var notFound = res.NotFound.ToHashSet();
                    var stuck = res.CannotRemove.ToHashSet();
                    foreach (var r in a)
                    {
                        if (notFound.Contains(r.ResourceName)) { bad[r.Id] = (r, "Not found in Google. Check Google to see what happened."); continue; }
                        if (!r.Base.Groups.Contains(g)) r.Base.Groups.Add(g);
                        touched[r.Id] = r;
                    }
                    foreach (var r in d)
                    {
                        if (notFound.Contains(r.ResourceName)) { bad[r.Id] = (r, "Not found in Google. Check Google to see what happened."); continue; }
                        if (stuck.Contains(r.ResourceName)) { bad[r.Id] = (r, "Google won't take a contact out of its last group."); continue; }
                        r.Base.Groups.Remove(g);
                        touched[r.Id] = r;
                    }
                }
                catch (HttpRequestException ex)
                {
                    foreach (var r in a.Concat(d)) bad[r.Id] = (r, ex.Message);
                }
            }
        }

        // Google's copy now has these labels; a contact with nothing else changed drops off the push list.
        foreach (var r in touched.Values) r.Tidy();
        await store.SaveContactsAsync(account, touched.Values, ct);
        foreach (var r in touched.Values) if (!bad.ContainsKey(r.Id)) pushed.Add(r.Id);
        foreach (var (id, (r, message)) in bad) failed.Add(new(id, DisplayName(r.Current), message));
        return [.. bad.Keys];
    }

    private sealed record PushedGroup(string Id, bool Created, bool Pushed);

    private async Task<List<PushedGroup>> PushGroupsAsync(string account, IPeopleApi api, List<PushFailure> failed, CancellationToken ct)
    {
        var result = new List<PushedGroup>();
        foreach (var g in await store.ListGroupsAsync(account, ct))
        {
            try
            {
                if (g.Created)
                {
                    var made = await api.CreateGroupAsync(g.Name, ct);
                    await store.SaveGroupsAsync(account, [new GroupRow { Id = made.Id, Name = made.Name, BaseName = made.Name, Etag = made.Etag, Hue = g.Hue }], ct);
                    await store.DeleteGroupsAsync(account, [g.Id], ct);
                    await RenameGroupIdAsync(account, g.Id, made.Id, ct);
                    result.Add(new(made.Id, false, true));
                }
                else if (g.Name != g.BaseName)
                {
                    var renamed = await api.RenameGroupAsync(g.ResourceName, g.Etag, g.Name, ct);
                    g.BaseName = g.Name = renamed.Name; g.Etag = renamed.Etag;
                    await store.SaveGroupsAsync(account, [g], ct);
                    result.Add(new(g.Id, false, true));
                }
                else result.Add(new(g.Id, false, false));
            }
            catch (Exception ex) when (ex is HttpRequestException or EtagMismatchException)
            {
                failed.Add(new(g.Id, g.Name, ex is EtagMismatchException ? "Group changed in Google. Check Google, then push again." : ex.Message));
                result.Add(new(g.Id, g.Created, false));
            }
        }
        return result;
    }

    private async Task RenameGroupIdAsync(string account, string from, string to, CancellationToken ct)
    {
        var touched = new List<ContactRow>();
        foreach (var r in await store.ListContactsAsync(account, ct))
        {
            if (r.Draft?.Groups.Contains(from) != true) continue;
            r.Draft.Groups = r.Draft.Groups.Select(g => g == from ? to : g).ToList();
            touched.Add(r);
        }
        if (touched.Count > 0) await store.SaveContactsAsync(account, touched, ct);
    }

    // ------------------------------------------------------------------ edits from the browser

    /// <summary>Stores drafts sent by the browser. A draft equal to Google's copy is dropped.</summary>
    public async Task<List<ContactRow>> SaveDraftsAsync(string account, IEnumerable<(string Id, ContactData Draft)> drafts, CancellationToken ct = default)
    {
        var rows = new List<ContactRow>();
        foreach (var (id, draft) in drafts)
        {
            var row = await store.GetContactAsync(account, id, ct) ?? throw new KeyNotFoundException(id);
            row.Draft = draft;
            row.Tidy();
            rows.Add(row);
        }
        await store.SaveContactsAsync(account, rows, ct);
        return rows;
    }

    public async Task<ContactRow?> ResolveAsync(string account, string id, string? field, string pick, CancellationToken ct = default)
    {
        var row = await store.GetContactAsync(account, id, ct) ?? throw new KeyNotFoundException(id);
        if (field is null && row.ChangedBeforeDelete is not null)
        {
            // Google changed a contact you're deleting: delete it anyway, or keep it.
            if (pick is not ("delete" or "keep")) throw new ArgumentException("Pick 'delete' or 'keep'.", nameof(pick));
            row.ChangedBeforeDelete = null;
            row.Delete = pick == "delete";
            row.Tidy();
        }
        else if (field is null)
        {
            if (row.GoneAt is null) throw new InvalidOperationException("This contact wasn't deleted in Google.");
            if (pick == "drop") { await store.DeleteContactsAsync(account, [id], ct); return null; }
            if (pick != "recreate") throw new ArgumentException("Pick 'recreate' or 'drop'.", nameof(pick));
            row.GoneAt = null; row.Recreate = true; row.Draft ??= row.Base.Clone();
        }
        else ContactMerge.Resolve(row, field, pick);
        await store.SaveContactsAsync(account, [row], ct);
        return row;
    }

    public async Task DiscardAllAsync(string account, CancellationToken ct = default)
    {
        var rows = (await store.ListContactsAsync(account, ct)).Where(r => r.Draft is not null || r.Recreate || r.Delete || r.PhotoChange is not null).ToList();
        // A contact you were going to recreate no longer exists in Google, so discarding it removes it.
        // So does one Google deleted while you had edits. A conflict without your edits is just Google's value.
        await store.DeleteContactsAsync(account, rows.Where(r => r.Recreate || r.GoneAt is not null).Select(r => r.Id), ct);
        var keep = rows.Where(r => !r.Recreate && r.GoneAt is null).ToList();
        foreach (var r in keep)
        {
            foreach (var f in r.Conflicts.Keys.ToList()) ContactMerge.Resolve(r, f, "theirs");
            r.Draft = null;
            r.Delete = false;
            r.MergedInto = null;
            r.ChangedBeforeDelete = null;
            if (r.PhotoChange == "set") await store.DeletePhotoAsync(account, r.Id, ct);
            r.PhotoChange = null;
        }
        await store.SaveContactsAsync(account, keep, ct);
        var groups = await store.ListGroupsAsync(account, ct);
        await store.DeleteGroupsAsync(account, groups.Where(g => g.Created).Select(g => g.Id), ct);
        var renamed = groups.Where(g => !g.Created && g.Name != g.BaseName).ToList();
        foreach (var g in renamed) g.Name = g.BaseName;
        await store.SaveGroupsAsync(account, renamed, ct);
    }

    public static string DisplayName(ContactData d) => string.Join(' ', new[] { d.Given, d.Family }.Where(s => s.Length > 0)) is { Length: > 0 } n ? n : "No name";
}
