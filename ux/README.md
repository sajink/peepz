# peepz — UX prototype

A clickable prototype of a contact tool that sits on top of a Google Workspace
contacts list. It exists to settle the UX and decide whether the real build
(.NET 10 / C# API, Vue + Tailwind UI, Azure Tables) is worth doing.

Run it: `python -m http.server 5178 --directory ux`, then open http://localhost:5178.
Everything is mock data in `data.js`; nothing talks to Google.

## What the prototype shows

| Area | What you can do |
|---|---|
| List | Letter sections with an **A–Z rail** on the right edge (click or drag to jump; empty letters dimmed). Search (`/`), click to open, `↑`/`↓` (or `j`/`k`) to move, `x` / checkbox / shift-click to select |
| Adding mode | Hover a group → **Add people** (or the button in a group view; new groups open this way). The right panel shows the group; every row gets a **→** button. Optional "Hide people already in it". **Done** or `Esc` to finish |
| Keyboard-only labelling | `L` opens a label picker (type to filter, `↑`/`↓`, Enter; or create a new label). Then `↓`/`↑` highlight, `→` adds and moves on, `←` takes out. `/` jumps to search (old text selected), and `↓` or Enter drops back into the results |
| Grouping | Drag rows onto a group, bulk **Add to group**, **Remove from group** (inside a group), create a group (adds the current selection), double-click a group to rename it |
| Editing | Edit any field in the right panel; multiple emails/phones; toggle groups as chips |
| Photos | Click or drop an image on the photo circle, crop (drag, zoom slider, wheel, arrow keys), remove. Goes to Google via the outbox |
| Bulk edit | **Set company** on the selection |
| Tidy up | **Possible duplicates** (side-by-side, pick values, merge), **No email or phone** |
| Sync | **Check Google** (manual only) pulls new contacts and edits made in Google; **Review and push** shows every pending change and sends them in one batch |
| Conflicts | After a check, conflicts open in a **Conflicts** view, show as a red edge and tag on rows, a red count in the bottom bar, a section at the top of the push list, and a block in the editor. Pick **Google's** or **Yours** per field, or use "Use all Google's" / "Keep all mine". Contacts deleted in Google that still have your edits: **Let it go** or **Recreate in Google**. Try it: press Check Google once |

## The sync model (the core idea)

Google is the source of truth for *new* contacts; peepz is the only place edits happen.

- Every contact is stored twice: **base** (what Google has, as of the last pull/push) and
  **draft** (what you see). The outbox is simply `draft − base`, per field.
- Anything not yet in Google is marked with a **highlighter stroke**: the value, the row edge,
  the group dot, the chip. That one visual rule is the whole sync status UI.
- Each change can be undone individually (in the field, or in the outbox). Undoing to the
  original value removes it from the outbox automatically.
- Checking Google is **manual only**: no schedule, no automatic check before push. The
  "Check Google" button does a delta pull with the People API sync token and handles each
  changed contact like this:
  - new in Google → added, tagged *New*
  - changed in Google, no local edits → base updated silently
  - changed in Google on a field you also edited, to a different value → conflict
  - deleted in Google with local edits → conflict; deleted with no local edits → just goes
- Resolving is a three-way merge. Either choice makes Google's new value the base:
  **Google's** also sets your draft to it (nothing left to push); **Yours** keeps your draft,
  which then shows in the push list as a normal change against Google's new value.
- Conflicts don't block the push. Contacts with an open conflict are held back ("N held
  back"); everything else pushes. Red is used only for conflicts, yellow only for "not in
  Google yet".
  The sync token expires about 7 days after the last full pull, so an infrequent check will
  usually fall back to a full pull. At ~3,000 contacts that's ~3 requests of 1,000 each.
- The `etag` sent with each update is the safety net: if Google changed a contact since the
  last check, that one update is rejected and the contact goes through the same comparison.
- Push sends only changed fields (People API `updatePersonFields`), group membership via
  `contactGroups.members.modify`, merges as update-survivor + delete-copy.
- Photos push via `people.updateContactPhoto` (one image per contact, sent as JPEG; peepz
  crops to 512×512) and `people.deleteContactPhoto`.
- Calling cards (Android's full-screen caller image) are out of scope for now: the People
  API doesn't appear to expose them, so they couldn't reach phones.

## Design decisions

- **Palette:** cool desk grey `#E6EAF0`, white sheet `#FFFFFF`, slate ink `#1A2232`
  (+ `#4B5568`, `#8A93A4`), rule `#D6DCE5`, selection `#E3EBF7`, highlighter `#FFE34D`.
  Yellow is reserved for "not in Google yet" and used nowhere else.
- **Type:** Instrument Sans throughout, tabular figures for phone numbers; the condensed width
  only on the wordmark.
- **Layout:** groups rail · dense list · editor panel, with a sync strip along the bottom
  (pull on the left, push on the right — the direction data flows). Lists are rows, not cards.
- Google contact groups have no colour; the hues are peepz-only.

## Scale (~3,000 contacts)

- The prototype has ~290 mock contacts and draws every row. The real list needs virtual
  scrolling; the A–Z rail then jumps by index instead of by element position.
- Duplicate detection should group contacts by normalised email, phone and name and only
  compare within a group, rather than comparing every pair.
- The push list is a query on a "has edits" flag in Azure Tables, never a scan.

## Open questions before building

1. **Which contacts?** The signed-in user's own contacts (People API `people.connections`),
   or shared/domain contacts (Domain Shared Contacts API, admin-only)? This changes auth,
   who sees the changes and whether multiple people edit here.
2. **Who changed it in Google?** The People API gives an update time per source but not
   who made the change, so the conflict card says when, not who.
3. **Deletions in Google.** Pull currently only adds. Should a contact deleted in Google
   disappear here (sync token gives us that for free)?
4. **Drafts across devices/people.** Drafts live in Azure Tables, so they persist — is the
   outbox per user or shared?
5. **Image storage.** Azure Tables caps a property at 64 KB, so photos go to Blob
   Storage with the table row holding the blob name.
6. **Smart groups** (rule-based, e.g. "company is Halden") — useful or scope creep?

## Is it worth it? (what to judge from the prototype)

Google Contacts already does single edits and labels well. The case for peepz rests on:
fast multi-select grouping (drag, bulk), bulk field edits, a proper duplicate review,
and a reviewable batch instead of instant writes. If those four don't feel clearly better
than contacts.google.com after clicking through, it isn't worth building.
