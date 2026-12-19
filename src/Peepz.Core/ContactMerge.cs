using System.Text.Json;

namespace Peepz.Core;

public sealed record MergeOutcome(IReadOnlyList<string> Merged, IReadOnlyList<string> Conflicts);

/// <summary>
/// Three-way merge of Google's latest copy into a contact: old Google (Base), new Google (theirs) and
/// yours (Draft). Only a field that both sides changed, to different values, becomes a conflict.
/// </summary>
public static class ContactMerge
{
    public static MergeOutcome Merge(ContactRow row, ContactData theirs, string theirsEtag, DateTimeOffset changedAt)
    {
        var merged = new List<string>();
        var conflicts = new List<string>();
        foreach (var f in ContactFields.All)
        {
            var b = ContactFields.Get(row.Base, f);
            var t = ContactFields.Get(theirs, f);
            if (ContactFields.Same(b, t))
            {
                row.Conflicts.Remove(f);            // Google went back to what it had: nothing to decide
                continue;
            }
            var m = row.Draft is null ? b : ContactFields.Get(row.Draft, f);
            if (row.Draft is null || ContactFields.Same(m, b))
            {
                ContactFields.Set(row.Base, f, t);   // only Google changed it
                if (row.Draft is not null) ContactFields.Set(row.Draft, f, t);
                row.Conflicts.Remove(f);
                merged.Add(f);
            }
            else if (ContactFields.Same(m, t))
            {
                ContactFields.Set(row.Base, f, t);   // both made the same change
                row.Conflicts.Remove(f);
                merged.Add(f);
            }
            else if (f == "groups")
            {
                // Sets merge cleanly: keep Google's, plus what you added, minus what you removed.
                var baseSet = row.Base.Groups.ToHashSet();
                var mine = row.Draft!.Groups;
                var result = theirs.Groups.Union(mine.Where(g => !baseSet.Contains(g)))
                    .Except(baseSet.Where(g => !mine.Contains(g))).ToList();
                row.Base.Groups = [.. theirs.Groups];
                row.Draft.Groups = result;
                merged.Add(f);
            }
            else
            {
                row.Conflicts[f] = new FieldConflict { Theirs = t?.DeepClone(), At = changedAt };
                conflicts.Add(f);
            }
        }
        row.Etag = theirsEtag;
        row.Tidy();
        return new MergeOutcome(merged, conflicts);
    }

    /// <summary>"theirs": take Google's value. "mine": keep yours, which then pushes against Google's value.</summary>
    public static void Resolve(ContactRow row, string field, string pick)
    {
        if (pick is not ("mine" or "theirs")) throw new ArgumentException("Pick 'mine' or 'theirs'.", nameof(pick));
        if (!row.Conflicts.Remove(field, out var c))
            throw new InvalidOperationException($"No conflict on {field}.");
        ContactFields.Set(row.Base, field, c.Theirs?.DeepClone());
        if (pick == "theirs" && row.Draft is not null) ContactFields.Set(row.Draft, field, c.Theirs?.DeepClone());
        row.Tidy();
    }
}
