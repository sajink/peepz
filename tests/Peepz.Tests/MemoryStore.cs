using System.Text.Json;
using Peepz.Core;

namespace Peepz.Tests;

/// <summary>IPeepzStore in memory. Rows round-trip through JSON, like they do through Table Storage.</summary>
internal sealed class MemoryStore : IPeepzStore
{
    private readonly Dictionary<(string, string), string> _contacts = [];
    private readonly Dictionary<(string, string), string> _groups = [];
    private readonly Dictionary<string, string> _accounts = [];

    private static string W<T>(T v) => JsonSerializer.Serialize(v, Json.Options);
    private static T R<T>(string s) => JsonSerializer.Deserialize<T>(s, Json.Options)!;

    public Task<List<ContactRow>> ListContactsAsync(string account, CancellationToken ct = default) =>
        Task.FromResult(_contacts.Where(kv => kv.Key.Item1 == account).Select(kv => R<ContactRow>(kv.Value)).ToList());
    public Task<ContactRow?> GetContactAsync(string account, string id, CancellationToken ct = default) =>
        Task.FromResult(_contacts.TryGetValue((account, id), out var s) ? R<ContactRow>(s) : null);
    public Task SaveContactsAsync(string account, IEnumerable<ContactRow> rows, CancellationToken ct = default)
    {
        foreach (var r in rows) _contacts[(account, r.Id)] = W(r);
        return Task.CompletedTask;
    }
    public Task DeleteContactsAsync(string account, IEnumerable<string> ids, CancellationToken ct = default)
    {
        foreach (var id in ids) _contacts.Remove((account, id));
        return Task.CompletedTask;
    }

    public Task<List<GroupRow>> ListGroupsAsync(string account, CancellationToken ct = default) =>
        Task.FromResult(_groups.Where(kv => kv.Key.Item1 == account).Select(kv => R<GroupRow>(kv.Value)).ToList());
    public Task SaveGroupsAsync(string account, IEnumerable<GroupRow> rows, CancellationToken ct = default)
    {
        foreach (var g in rows) _groups[(account, g.Id)] = W(g);
        return Task.CompletedTask;
    }
    public Task DeleteGroupsAsync(string account, IEnumerable<string> ids, CancellationToken ct = default)
    {
        foreach (var id in ids) _groups.Remove((account, id));
        return Task.CompletedTask;
    }

    public Task<AccountRow> GetAccountAsync(string account, CancellationToken ct = default) =>
        Task.FromResult(_accounts.TryGetValue(account, out var s) ? R<AccountRow>(s) : new AccountRow());
    public Task SaveAccountAsync(string account, AccountRow row, CancellationToken ct = default)
    {
        _accounts[account] = W(row);
        return Task.CompletedTask;
    }

    private readonly Dictionary<(string, string), byte[]> _photos = [];
    public Task<byte[]?> GetPhotoAsync(string account, string id, CancellationToken ct = default) =>
        Task.FromResult(_photos.TryGetValue((account, id), out var b) ? b : null);
    public Task SavePhotoAsync(string account, string id, byte[] jpeg, CancellationToken ct = default)
    {
        _photos[(account, id)] = jpeg;
        return Task.CompletedTask;
    }
    public Task DeletePhotoAsync(string account, string id, CancellationToken ct = default)
    {
        _photos.Remove((account, id));
        return Task.CompletedTask;
    }
}
