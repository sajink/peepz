using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using Azure.Identity;

namespace Peepz.Core;

/// <summary>Where peepz keeps contacts, groups and the account's sync state. See DATA_MODEL.md.</summary>
public interface IPeepzStore
{
    Task<List<ContactRow>> ListContactsAsync(string account, CancellationToken ct = default);
    Task<ContactRow?> GetContactAsync(string account, string id, CancellationToken ct = default);
    Task SaveContactsAsync(string account, IEnumerable<ContactRow> rows, CancellationToken ct = default);
    Task DeleteContactsAsync(string account, IEnumerable<string> ids, CancellationToken ct = default);

    Task<List<GroupRow>> ListGroupsAsync(string account, CancellationToken ct = default);
    Task SaveGroupsAsync(string account, IEnumerable<GroupRow> rows, CancellationToken ct = default);
    Task DeleteGroupsAsync(string account, IEnumerable<string> ids, CancellationToken ct = default);

    Task<AccountRow> GetAccountAsync(string account, CancellationToken ct = default);
    Task SaveAccountAsync(string account, AccountRow row, CancellationToken ct = default);

    /// <summary>A new photo waiting to be pushed (JPEG bytes).</summary>
    Task<byte[]?> GetPhotoAsync(string account, string id, CancellationToken ct = default);
    Task SavePhotoAsync(string account, string id, byte[] jpeg, CancellationToken ct = default);
    Task DeletePhotoAsync(string account, string id, CancellationToken ct = default);
}

/// <summary>
/// Azure Table Storage. Every table is partitioned by account (the Google user id), so one account's
/// rows are one partition and batch writes go 100 at a time.
/// <list type="bullet">
/// <item>PeepzContacts: RowKey = Google person id. Base/Draft/Conflicts/Merged are JSON strings.</item>
/// <item>PeepzGroups: RowKey = Google contact group id, or "new-…" before its first push.</item>
/// <item>PeepzAccounts: RowKey = "account": email, sync token, last check, protected refresh token.</item>
/// <item>PeepzPhotos: RowKey = person id. A new photo before it's pushed, split into 60 KB binary columns.</item>
/// </list>
/// </summary>
public sealed class PeepzStore(TableServiceClient service) : IPeepzStore
{
    public const string ContactsTable = "PeepzContacts";
    public const string GroupsTable = "PeepzGroups";
    public const string AccountsTable = "PeepzAccounts";
    public const string PhotosTable = "PeepzPhotos";
    private const int PhotoChunk = 60 * 1024;
    private const string AccountRowKey = "account";

    private readonly TableClient _contacts = service.GetTableClient(ContactsTable);
    private readonly TableClient _groups = service.GetTableClient(GroupsTable);
    private readonly TableClient _accounts = service.GetTableClient(AccountsTable);
    private readonly TableClient _photos = service.GetTableClient(PhotosTable);

    public async Task EnsureTablesAsync(CancellationToken ct = default)
    {
        await _contacts.CreateIfNotExistsAsync(ct);
        await _groups.CreateIfNotExistsAsync(ct);
        await _accounts.CreateIfNotExistsAsync(ct);
        await _photos.CreateIfNotExistsAsync(ct);
    }

    // ------------------------------------------------------------------ contacts

    public async Task<List<ContactRow>> ListContactsAsync(string account, CancellationToken ct = default)
    {
        var list = new List<ContactRow>();
        await foreach (var e in _contacts.QueryAsync<TableEntity>(e => e.PartitionKey == account, cancellationToken: ct))
            list.Add(ToContact(e));
        return list;
    }

    public async Task<ContactRow?> GetContactAsync(string account, string id, CancellationToken ct = default)
    {
        var e = await _contacts.GetEntityIfExistsAsync<TableEntity>(account, id, cancellationToken: ct);
        return e.HasValue ? ToContact(e.Value!) : null;
    }

    public Task SaveContactsAsync(string account, IEnumerable<ContactRow> rows, CancellationToken ct = default) =>
        Batch(_contacts, rows.Select(r => FromContact(account, r)), TableTransactionActionType.UpsertReplace, ct);

    public Task DeleteContactsAsync(string account, IEnumerable<string> ids, CancellationToken ct = default) =>
        Batch(_contacts, ids.Select(id => new TableEntity(account, id)), TableTransactionActionType.Delete, ct);

    private static ContactRow ToContact(TableEntity e) => new()
    {
        Id = e.RowKey,
        Etag = e.GetString("GoogleEtag") ?? "",
        Base = Read<ContactData>(e, "Base") ?? new(),
        Draft = Read<ContactData>(e, "Draft"),
        Conflicts = Read<Dictionary<string, FieldConflict>>(e, "Conflicts") ?? [],
        GoneAt = e.GetDateTimeOffset("GoneAt"),
        Recreate = e.GetBoolean("Recreate") ?? false,
        Delete = e.GetBoolean("Delete") ?? false,
        MergedInto = e.GetString("MergedInto"),
        PhotoChange = e.GetString("PhotoChange"),
        ChangedBeforeDelete = e.GetDateTimeOffset("ChangedBeforeDelete"),
        Fresh = e.GetBoolean("Fresh") ?? false,
        Merged = Read<List<string>>(e, "Merged") ?? [],
        Photo = e.GetString("Photo"),
    };

    private static TableEntity FromContact(string account, ContactRow r) => new(account, r.Id)
    {
        ["GoogleEtag"] = r.Etag,
        ["Base"] = Write(r.Base),
        ["Draft"] = r.Draft is null ? null : Write(r.Draft),
        ["Conflicts"] = r.Conflicts.Count == 0 ? null : Write(r.Conflicts),
        ["GoneAt"] = r.GoneAt,
        ["Recreate"] = r.Recreate,
        ["Delete"] = r.Delete,
        ["MergedInto"] = r.MergedInto,
        ["PhotoChange"] = r.PhotoChange,
        ["ChangedBeforeDelete"] = r.ChangedBeforeDelete,
        ["Fresh"] = r.Fresh,
        ["Merged"] = r.Merged.Count == 0 ? null : Write(r.Merged),
        ["Photo"] = r.Photo,
        // Flags kept as columns so they can be queried without reading the JSON.
        ["HasEdits"] = r.HasEdits,
        ["Held"] = r.Held,
    };

    // ------------------------------------------------------------------ groups

    public async Task<List<GroupRow>> ListGroupsAsync(string account, CancellationToken ct = default)
    {
        var list = new List<GroupRow>();
        await foreach (var e in _groups.QueryAsync<TableEntity>(e => e.PartitionKey == account, cancellationToken: ct))
            list.Add(new GroupRow
            {
                Id = e.RowKey,
                Name = e.GetString("Name") ?? "",
                BaseName = e.GetString("BaseName") ?? "",
                Etag = e.GetString("GoogleEtag") ?? "",
                Hue = e.GetInt32("Hue") ?? 0,
            });
        return list;
    }

    public Task SaveGroupsAsync(string account, IEnumerable<GroupRow> rows, CancellationToken ct = default) =>
        Batch(_groups, rows.Select(g => new TableEntity(account, g.Id)
        {
            ["Name"] = g.Name, ["BaseName"] = g.BaseName, ["GoogleEtag"] = g.Etag, ["Hue"] = g.Hue,
        }), TableTransactionActionType.UpsertReplace, ct);

    public Task DeleteGroupsAsync(string account, IEnumerable<string> ids, CancellationToken ct = default) =>
        Batch(_groups, ids.Select(id => new TableEntity(account, id)), TableTransactionActionType.Delete, ct);

    // ------------------------------------------------------------------ account

    public async Task<AccountRow> GetAccountAsync(string account, CancellationToken ct = default)
    {
        var e = await _accounts.GetEntityIfExistsAsync<TableEntity>(account, AccountRowKey, cancellationToken: ct);
        if (!e.HasValue) return new AccountRow();
        var v = e.Value!;
        return new AccountRow
        {
            Email = v.GetString("Email"),
            SyncToken = v.GetString("SyncToken"),
            LastCheck = v.GetDateTimeOffset("LastCheck"),
            RefreshToken = v.GetString("RefreshToken"),
            NotDupes = Read<List<string>>(v, "NotDupes") ?? [],
        };
    }

    public Task SaveAccountAsync(string account, AccountRow row, CancellationToken ct = default) =>
        _accounts.UpsertEntityAsync(new TableEntity(account, AccountRowKey)
        {
            ["Email"] = row.Email, ["SyncToken"] = row.SyncToken, ["LastCheck"] = row.LastCheck, ["RefreshToken"] = row.RefreshToken,
            ["NotDupes"] = row.NotDupes.Count == 0 ? null : Write(row.NotDupes),
        }, TableUpdateMode.Replace, ct);

    // ------------------------------------------------------------------ photos

    public async Task<byte[]?> GetPhotoAsync(string account, string id, CancellationToken ct = default)
    {
        var e = await _photos.GetEntityIfExistsAsync<TableEntity>(account, id, cancellationToken: ct);
        if (!e.HasValue) return null;
        var parts = e.Value!.GetInt32("Parts") ?? 0;
        return [.. Enumerable.Range(0, parts).SelectMany(i => e.Value.GetBinary("P" + i) ?? [])];
    }

    public Task SavePhotoAsync(string account, string id, byte[] jpeg, CancellationToken ct = default)
    {
        // A table property holds at most 64 KB and an entity 1 MB, so a photo is split across columns.
        if (jpeg.Length > 15 * PhotoChunk) throw new ArgumentException("Photo too large to store.", nameof(jpeg));
        var e = new TableEntity(account, id) { ["Parts"] = (jpeg.Length + PhotoChunk - 1) / PhotoChunk };
        for (var i = 0; i * PhotoChunk < jpeg.Length; i++) e["P" + i] = jpeg[(i * PhotoChunk)..Math.Min(jpeg.Length, (i + 1) * PhotoChunk)];
        return _photos.UpsertEntityAsync(e, TableUpdateMode.Replace, ct);
    }

    public async Task DeletePhotoAsync(string account, string id, CancellationToken ct = default)
    {
        try { await _photos.DeleteEntityAsync(account, id, ETag.All, ct); }
        catch (RequestFailedException ex) when (ex.Status == 404) { }
    }

    // ------------------------------------------------------------------ helpers

    private static async Task Batch(TableClient table, IEnumerable<TableEntity> entities, TableTransactionActionType type, CancellationToken ct)
    {
        // A transaction holds at most 100 entities, all in one partition.
        foreach (var partition in entities.GroupBy(e => e.PartitionKey))
            foreach (var chunk in partition.Chunk(100))
            {
                try
                {
                    await table.SubmitTransactionAsync(chunk.Select(e => new TableTransactionAction(type, e, ETag.All)), ct);
                }
                catch (TableTransactionFailedException ex) when (type == TableTransactionActionType.Delete && ex.Status == 404)
                {
                    // Something in the chunk was already gone; delete the rest one by one.
                    foreach (var e in chunk)
                        await table.DeleteEntityAsync(e.PartitionKey, e.RowKey, ETag.All, ct);
                }
            }
    }

    private static string Write<T>(T value) => JsonSerializer.Serialize(value, Json.Options);
    private static T? Read<T>(TableEntity e, string key) where T : class =>
        e.GetString(key) is { Length: > 0 } s ? JsonSerializer.Deserialize<T>(s, Json.Options) : null;
}

/// <summary>
/// Either the MyToolsStore connection string ("UseDevelopmentStorage=true" for Azurite), or Storage:TableEndpoint
/// signed in with managed identity / DefaultAzureCredential. Same pattern as Recur.
/// </summary>
public static class StorageFactory
{
    public static TableServiceClient Tables(string? tableEndpoint, string? connectionString) =>
        !string.IsNullOrWhiteSpace(tableEndpoint) ? new TableServiceClient(new Uri(tableEndpoint), new DefaultAzureCredential())
        : !string.IsNullOrWhiteSpace(connectionString) ? new TableServiceClient(connectionString)
        : throw new InvalidOperationException("Set the MyToolsStore connection string, or Storage:TableEndpoint for managed identity.");
}
