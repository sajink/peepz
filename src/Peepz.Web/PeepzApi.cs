using System.Collections.Concurrent;
using System.Security.Claims;
using Peepz.Core;

namespace Peepz.Web;

/// <summary>One write at a time per account, so a check, a push and an edit can't interleave.</summary>
public sealed class AccountLocks
{
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    public async Task<IDisposable> TakeAsync(string account, CancellationToken ct)
    {
        var s = _locks.GetOrAdd(account, _ => new SemaphoreSlim(1, 1));
        await s.WaitAsync(ct);
        return new Release(s);
    }

    private sealed class Release(SemaphoreSlim s) : IDisposable
    {
        private int _done;
        public void Dispose() { if (Interlocked.Exchange(ref _done, 1) == 0) s.Release(); }
    }
}

public sealed record DraftIn(string Id, ContactData Draft);
public sealed record DeleteIn(string[] Ids, bool Delete);
public sealed record PhotoIn(string Change);
public sealed record MergeIn(string Keep, string Drop, ContactData Draft);
public sealed record DupeIn(string A, string B, bool Same);
public sealed record GroupIn(string Name);
public sealed record ResolveIn(string? Field, string Pick);

/// <summary>The JSON API the page calls. Everything is scoped to the signed-in Google account.</summary>
public static class PeepzApi
{
    public static void MapPeepzApi(this WebApplication app)
    {
        var api = app.MapGroup("/api").RequireAuthorization();

        api.MapGet("/me", async (ClaimsPrincipal user, IPeepzStore store, IPeopleApiFactory people, CancellationToken ct) =>
        {
            var acct = await store.GetAccountAsync(Account(user), ct);
            return new
            {
                name = user.FindFirstValue(ClaimTypes.Name),
                email = user.FindFirstValue(ClaimTypes.Email),
                fake = people.IsFake,
                lastCheck = acct.LastCheck,
                imported = acct.SyncToken is not null,
            };
        });

        api.MapGet("/state", async (ClaimsPrincipal user, IPeepzStore store, CancellationToken ct) =>
            await State(store, Account(user), ct));

        // Saves edited copies. A draft that matches Google's copy again clears the change.
        api.MapPut("/contacts", async (DraftIn[] drafts, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            if (drafts.Length > 5000) return Results.Problem("Save at most 5000 contacts at a time.", statusCode: 400);
            using var _ = await locks.TakeAsync(Account(user), ct);
            try
            {
                var rows = await sync.SaveDraftsAsync(Account(user), drafts.Select(d => (d.Id, Clean(d.Draft))), ct);
                return Results.Ok(rows.Select(ContactOut));
            }
            catch (KeyNotFoundException) { return Results.Problem("That contact no longer exists. Refresh to see the latest.", statusCode: 404); }
        });

        // Marks contacts to be deleted in Google on the next push (delete: false takes the mark off).
        api.MapPost("/contacts/delete", async (DeleteIn input, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            if (input.Ids.Length > 5000) return Results.Problem("Mark at most 5000 contacts at a time.", statusCode: 400);
            using var _ = await locks.TakeAsync(Account(user), ct);
            try
            {
                var rows = await sync.MarkDeleteAsync(Account(user), input.Ids, input.Delete, ct);
                return Results.Ok(rows.Select(ContactOut));
            }
            catch (KeyNotFoundException) { return Results.Problem("That contact no longer exists. Refresh to see the latest.", statusCode: 404); }
        });

        // A new photo, already cropped to a square JPEG in the browser. Waits here until the next push.
        api.MapPut("/contacts/{id}/photo", async (string id, HttpRequest req, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            if (req.ContentLength is > 1024 * 1024) return Results.Problem("That photo is too large. Try a smaller image.", statusCode: 413);
            using var buffer = new MemoryStream();
            await req.Body.CopyToAsync(buffer, ct);
            if (buffer.Length > 1024 * 1024) return Results.Problem("That photo is too large. Try a smaller image.", statusCode: 413);
            using var _ = await locks.TakeAsync(Account(user), ct);
            try { return Results.Ok(ContactOut(await sync.SetPhotoAsync(Account(user), id, buffer.ToArray(), ct))); }
            catch (KeyNotFoundException) { return Results.Problem("That contact no longer exists. Refresh to see the latest.", statusCode: 404); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return Results.Problem(ex.Message, statusCode: 400); }
        });

        api.MapGet("/contacts/{id}/photo", async (string id, ClaimsPrincipal user, IPeepzStore store, HttpResponse res, CancellationToken ct) =>
        {
            var jpeg = await store.GetPhotoAsync(Account(user), id, ct);
            res.Headers.CacheControl = "no-store";
            return jpeg is null ? Results.NotFound() : Results.File(jpeg, "image/jpeg");
        });

        // change: "remove" takes the photo off in Google on the next push; "undo" keeps Google's photo.
        api.MapPost("/contacts/{id}/photo", async (string id, PhotoIn input, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            using var _ = await locks.TakeAsync(Account(user), ct);
            try { return Results.Ok(ContactOut(await sync.ChangePhotoAsync(Account(user), id, input.Change, ct))); }
            catch (KeyNotFoundException) { return Results.Problem("That contact no longer exists. Refresh to see the latest.", statusCode: 404); }
            catch (ArgumentException ex) { return Results.Problem(ex.Message, statusCode: 400); }
        });

        // Merges two contacts: Keep takes Draft, Drop is deleted in Google once Keep has been pushed.
        api.MapPost("/contacts/merge", async (MergeIn input, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            using var _ = await locks.TakeAsync(Account(user), ct);
            try { return Results.Ok((await sync.MergeAsync(Account(user), input.Keep, input.Drop, Clean(input.Draft), ct)).Select(ContactOut)); }
            catch (KeyNotFoundException) { return Results.Problem("That contact no longer exists. Refresh to see the latest.", statusCode: 404); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return Results.Problem(ex.Message, statusCode: 400); }
        });

        // "Not the same person" (same: false), or undoing that (same: true).
        api.MapPost("/dupes", async (DupeIn input, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            using var _ = await locks.TakeAsync(Account(user), ct);
            return Results.Ok(await sync.NotDuplicatesAsync(Account(user), input.A, input.B, input.Same, ct));
        });

        api.MapPost("/groups", async (GroupIn input, ClaimsPrincipal user, IPeepzStore store, AccountLocks locks, CancellationToken ct) =>
        {
            var name = input.Name.Trim();
            if (name.Length is 0 or > 100) return Results.Problem("Give the group a name of up to 100 characters.", statusCode: 400);
            using var _ = await locks.TakeAsync(Account(user), ct);
            var groups = await store.ListGroupsAsync(Account(user), ct);
            if (groups.Any(g => string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                return Results.Problem($"There's already a group called {name}.", statusCode: 400);
            var id = GroupRow.NewPrefix + Guid.NewGuid().ToString("N")[..10];
            var row = new GroupRow { Id = id, Name = name, BaseName = "", Hue = SyncService.HueFor(groups.Count) };
            await store.SaveGroupsAsync(Account(user), [row], ct);
            return Results.Ok(GroupOut(row));
        });

        api.MapPatch("/groups/{id}", async (string id, GroupIn input, ClaimsPrincipal user, IPeepzStore store, AccountLocks locks, CancellationToken ct) =>
        {
            var name = input.Name.Trim();
            if (name.Length is 0 or > 100) return Results.Problem("Give the group a name of up to 100 characters.", statusCode: 400);
            using var _ = await locks.TakeAsync(Account(user), ct);
            var groups = await store.ListGroupsAsync(Account(user), ct);
            var row = groups.FirstOrDefault(g => g.Id == id);
            if (row is null) return Results.Problem("That group no longer exists. Refresh to see the latest.", statusCode: 404);
            if (groups.Any(g => g.Id != id && string.Equals(g.Name, name, StringComparison.OrdinalIgnoreCase)))
                return Results.Problem($"There's already a group called {name}.", statusCode: 400);
            row.Name = name;
            await store.SaveGroupsAsync(Account(user), [row], ct);
            return Results.Ok(GroupOut(row));
        });

        api.MapDelete("/groups/{id}", async (string id, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            using var _ = await locks.TakeAsync(Account(user), ct);
            return await sync.RemoveCreatedGroupAsync(Account(user), id, ct)
                ? Results.NoContent()
                : Results.Problem("Only a group made here and not pushed yet can be removed.", statusCode: 400);
        });

        api.MapPost("/check", async (ClaimsPrincipal user, IPeepzStore store, SyncService sync, IPeopleApiFactory people, AccountLocks locks, CancellationToken ct) =>
        {
            var account = Account(user);
            using var _ = await locks.TakeAsync(account, ct);
            return await Google(async () =>
            {
                var result = await sync.CheckAsync(account, people.For(account), ct);
                return Results.Ok(new { result, state = await State(store, account, ct) });
            });
        });

        api.MapPost("/push", async (ClaimsPrincipal user, IPeepzStore store, SyncService sync, IPeopleApiFactory people, AccountLocks locks, CancellationToken ct) =>
        {
            var account = Account(user);
            using var _ = await locks.TakeAsync(account, ct);
            return await Google(async () =>
            {
                var result = await sync.PushAsync(account, people.For(account), ct);
                return Results.Ok(new { result, state = await State(store, account, ct) });
            });
        });

        api.MapPost("/contacts/{id}/resolve", async (string id, ResolveIn input, ClaimsPrincipal user, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            using var _ = await locks.TakeAsync(Account(user), ct);
            try
            {
                var row = await sync.ResolveAsync(Account(user), id, input.Field, input.Pick, ct);
                return Results.Ok(row is null ? null : ContactOut(row));
            }
            catch (KeyNotFoundException) { return Results.Problem("That contact no longer exists. Refresh to see the latest.", statusCode: 404); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return Results.Problem(ex.Message, statusCode: 400); }
        });

        api.MapPost("/discard", async (ClaimsPrincipal user, IPeepzStore store, SyncService sync, AccountLocks locks, CancellationToken ct) =>
        {
            var account = Account(user);
            using var _ = await locks.TakeAsync(account, ct);
            await sync.DiscardAllAsync(account, ct);
            return Results.Ok(await State(store, account, ct));
        });

        // Development with the made-up Google: pretend someone edited contacts in Google.
        api.MapPost("/dev/outside-edits", (IPeopleApiFactory people) =>
            people is FakePeopleApiFactory fake ? Results.Ok(new { message = fake.Api.SimulateOutsideChanges() }) : Results.NotFound());

        // Photos pushed to the made-up Google live in memory; this stands in for Google's photo URLs.
        api.MapGet("/dev/fake-photo/{id}", (string id, IPeopleApiFactory people) =>
            people is FakePeopleApiFactory fake && fake.Api.Photo(id) is { } jpeg ? Results.File(jpeg, "image/jpeg") : Results.NotFound());
    }

    private static string Account(ClaimsPrincipal user) =>
        user.FindFirstValue(ClaimTypes.NameIdentifier) ?? throw new InvalidOperationException("Signed in without an account id.");

    private static async Task<IResult> Google(Func<Task<IResult>> work)
    {
        try { return await work(); }
        catch (GoogleReauthException ex) { return Results.Problem(ex.Message, statusCode: 409, title: ex.Message, extensions: new Dictionary<string, object?> { ["reauth"] = true }); }
        catch (HttpRequestException ex) { return Results.Problem(ex.Message, statusCode: 502, title: "Google didn't answer as expected. Try again in a minute."); }
    }

    private static async Task<object> State(IPeepzStore store, string account, CancellationToken ct)
    {
        var acct = await store.GetAccountAsync(account, ct);
        var groups = await store.ListGroupsAsync(account, ct);
        var contacts = await store.ListContactsAsync(account, ct);
        return new
        {
            lastCheck = acct.LastCheck,
            imported = acct.SyncToken is not null,
            notDupes = acct.NotDupes,
            groups = groups.OrderBy(g => g.Name, StringComparer.CurrentCultureIgnoreCase).Select(GroupOut),
            contacts = contacts.Select(ContactOut),
        };
    }

    private static object GroupOut(GroupRow g) => new { id = g.Id, name = g.Name, baseName = g.Created ? null : g.BaseName, hue = g.Hue, created = g.Created };

    private static object ContactOut(ContactRow r) => new
    {
        id = r.Id,
        @base = r.Base,
        draft = r.Draft,
        conflicts = r.Conflicts.Count == 0 ? null : r.Conflicts,
        goneAt = r.GoneAt,
        recreate = r.Recreate,
        delete = r.Delete,
        mergedInto = r.MergedInto,
        photoChange = r.PhotoChange,
        changedBeforeDelete = r.ChangedBeforeDelete,
        fresh = r.Fresh,
        merged = r.Merged.Count == 0 ? null : r.Merged,
        photo = r.Photo,
    };

    private static ContactData Clean(ContactData d)
    {
        static string T(string? s, int max) => (s ?? "").Trim() is var t && t.Length > max ? t[..max] : (s ?? "").Trim();
        return new ContactData
        {
            Given = T(d.Given, 200), Family = T(d.Family, 200), Company = T(d.Company, 200), Title = T(d.Title, 200),
            Address = T(d.Address, 1000), Birthday = T(d.Birthday, 20), Notes = (d.Notes ?? "").Length > 8000 ? d.Notes![..8000] : d.Notes ?? "",
            Emails = (d.Emails ?? []).Select(e => new Labeled { Value = T(e.Value, 320), Type = T(e.Type, 40) }).Where(e => e.Value.Length > 0).Take(20).ToList(),
            Phones = (d.Phones ?? []).Select(e => new Labeled { Value = T(e.Value, 60), Type = T(e.Type, 40) }).Where(e => e.Value.Length > 0).Take(20).ToList(),
            Groups = (d.Groups ?? []).Distinct().Take(200).ToList(),
        };
    }
}
