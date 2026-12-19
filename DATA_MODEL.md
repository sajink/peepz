# peepz – data model and sync

Code: `src/Peepz.Core/PeepzStore.cs` (Azure.Data.Tables), `ContactMerge.cs`, `SyncService.cs`, `People.cs`.
Connection string in the `MyToolsStore` setting. The storage account is shared with other tools, so every peepz table starts with `Peepz`.

## Tables

Every table is partitioned by **account**, the signed-in Google user's id (the `sub` claim). One account's
rows are one partition, so writes batch 100 at a time.

| Table           | RowKey                                        | Holds                                   |
|-----------------|-----------------------------------------------|-----------------------------------------|
| `PeepzContacts` | Google person id (`c123…`, no `people/`)      | One contact: Google's copy and yours    |
| `PeepzGroups`   | Google group id, or `new-…` until first push  | User contact groups (labels)            |
| `PeepzAccounts` | `account`                                     | Email, sync token, last check, refresh token |

### PeepzContacts

| Column       | What                                                                                   |
|--------------|----------------------------------------------------------------------------------------|
| `Base`       | JSON: Google's copy as of the last check or push                                       |
| `Draft`      | JSON: your edited copy; empty when it matches `Base`                                   |
| `GoogleEtag` | Google's etag for `Base`; a push sends it, so Google refuses an update over newer data |
| `Conflicts`  | JSON: field → Google's newer value, for fields both sides changed                      |
| `GoneAt`     | Google deleted the contact while you had edits                                         |
| `Recreate`   | You chose to recreate it; the next push creates a new contact                          |
| `Delete`     | You marked it for deletion; the next push deletes it in Google (the draft stays for undo) |
| `ChangedBeforeDelete` | Google changed it after you marked it; it waits for Keep it or Delete anyway  |
| `Fresh`      | Arrived on the latest check (the "New from Google" view)                               |
| `Merged`     | JSON: fields Google changed that merged without asking, on the latest check            |
| `Photo`      | Google's photo URL (read-only in v1)                                                   |
| `HasEdits`, `Held` | Flags kept as columns for queries                                                |

`Base` and `Draft` hold the fields peepz shows: given and family name, company and job title (the first
organisation), emails, phones, groups (user groups only), address (the first, as one line), birthday,
notes. Anything else on the contact in Google is never read into peepz and never sent back, so it stays as it is.

The push list is not stored. It is `Draft` minus `Base`, worked out when needed.

### PeepzGroups

`Name` is the name here, `BaseName` the name in Google. They differ after a rename that hasn't been pushed.
A group made here has an id starting `new-` and an empty `BaseName` until the push creates it in Google.

### PeepzAccounts

`SyncToken` is the People API sync token from the last check. `RefreshToken` is Google's refresh token,
protected with ASP.NET Data Protection (purpose `Peepz.GoogleRefreshToken`).

## Check Google

Runs only when you choose Check Google. Nothing polls.

1. Groups are listed (user groups only) and names updated. A group deleted in Google is removed here and
   from every contact.
2. `people.connections.list` with the stored sync token returns only people changed since the last check.
   With no token, or when Google has expired it (about 7 days), everyone is listed. Anyone missing from that
   full list has been deleted in Google.
3. Each changed person goes through a three-way merge of Google's old copy (`Base`), Google's new copy and
   yours (`Draft`), field by field:

| Google changed it | You changed it | Result                                              |
|-------------------|----------------|-----------------------------------------------------|
| yes               | no             | Takes Google's value, silently                      |
| yes               | yes, same      | Nothing to do                                       |
| yes               | yes, different | **Conflict**: the contact is held back from pushes  |
| no                | yes            | Your change waits in the push list                  |

Groups merge as sets: Google's memberships, plus those you added, minus those you removed.
They never conflict.

A contact deleted in Google just goes when you had no edits. With edits, it's a conflict. Let it go
deletes it here; Recreate makes a new contact with your edits on the next push.

A contact you marked for deletion follows its own rules. If Google changed it, the change merges as usual,
and the contact waits for you to choose Keep it or Delete anyway, so nothing you haven't seen is deleted.
If Google deleted it too, it's simply removed here.

## Push

1. Groups made here are created in Google first, and drafts switch to the new ids. Renames follow.
2. **Deletes go next.** Contacts you marked are read from Google 200 at a time. One whose etag moved since
   the last check is held back as above. The rest are deleted one call each, since Google has no bulk
   delete and `deleteContact` takes no etag. One Google no longer has is just removed here. Other edits to
   a contact being deleted aren't sent. Google's docs don't say whether these deletes go to the Contacts
   trash, so peepz treats them as permanent and asks before a push that deletes anything.
3. **Label changes go in bulk.** Every label added or removed is sent with `contactGroups.members.modify`:
   one call per label, up to 1000 people to add and 1000 to remove per call. Membership is a set, so
   nothing in Google can be overwritten and no etag check is needed. Each contact's `Base` takes the new
   labels, and a contact with nothing else changed leaves the push list. Google's etag for these contacts
   moves; the next check sees that, finds nothing different, and asks nothing.
4. **Field edits go 200 contacts at a time:**
   - One `people:batchGet` reads Google's latest copies. Where a contact's etag moved since the last check,
     the same merge runs. A new conflict holds the contact back, an unrelated change merges, and a contact
     Google no longer has becomes a deleted-in-Google conflict.
   - The rest go in one `people:batchUpdateContacts` per field mask, each with its etag. Contacts are grouped
     by mask so that a call never rewrites a field that didn't change. A bulk company edit is one mask
     (`organizations`), so 200 contacts take one read and one update.
   - Entries peepz doesn't show are kept as they are, for example a second organisation or the My Contacts
     membership. Google's reply becomes the new `Base`, and the draft is cleared.
   - A contact changed in Google between the read and the update fails alone on its etag; the others go.
5. A failure leaves that contact in the push list with the reason, and everything else still goes. A failure
   could be an etag clash, Google refusing a value, or a contact Google no longer has when its label is sent.

Calls go one after another, never in parallel, because Google asks for one user's mutations to be sent in
sequence. A bulk edit of 2000 contacts takes about 20 calls; adding 1000 people to a label takes one.
