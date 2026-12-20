# peepz

Group and tidy one Google Workspace account's contacts, then push the changes back to Google in one go.
Edits happen in peepz, not in Google Contacts. peepz checks Google only when you ask (Check Google). It
brings in new contacts and changes made in Google, and asks you to choose only where Google and you
changed the same thing.

v1 covers the core loop:
- the A–Z list (only the rows on screen are drawn, so 3000 contacts stay quick)
- the editor
- groups (labels), including the keyboard adding mode: press L, pick a label, then ↓ and →
- bulk add to group and set company
- the push list
- the manual Check Google, with conflicts
- contact photos: pick or drop an image, crop, remove
- possible duplicates: side by side, pick values, merge
- delete contacts

## Layout

| Path                | What                                                                       |
|---------------------|----------------------------------------------------------------------------|
| `src/Peepz.Core`    | Models, three-way merge, Azure Tables store, People API client, sync       |
| `src/Peepz.Web`     | ASP.NET Core (.NET 10) API + Vue page in `wwwroot`, Sign in with Google    |
| `tests/Peepz.Tests` | Merge, mapping and sync tests (against an in-memory Google)                |
| `ux/`               | The UX prototype on mock data                                              |

Storage design and sync rules: [DATA_MODEL.md](DATA_MODEL.md).

## Run locally (no Google needed)

[Azurite](https://learn.microsoft.com/azure/storage/common/storage-use-azurite) must be running (the made-up Google always uses it). Then:

```powershell
npm install --prefix src/Peepz.Web
```

```powershell
dotnet run --project src/Peepz.Web --launch-profile http
```

Open http://localhost:5180. With no Google client configured, Development uses a made-up Google holding
300 sample contacts (`--Peepz:FakeContacts=3000` for a realistic size) and a one-button developer sign-in.
The made-up Google starts afresh on every run, and so does the developer account. **Simulate edits in
Google** in the bottom bar changes a few contacts "in Google" so Check Google has conflicts to show.

The styles are Tailwind v4. `dotnet build` recompiles `wwwroot/app.css` when the markup changes. While
working on styles, `npm run css:watch` in `src/Peepz.Web` keeps it current.

## Connect a real Google account

Do this once, signed in to Google Cloud as an admin of the Workspace:

1. Create a project and enable the **People API**.
2. Set up the **OAuth consent screen** with user type **Internal**, so only accounts in your Workspace can
   sign in and Google doesn't need to verify the app. Add the scope `https://www.googleapis.com/auth/contacts`.
3. Create an **OAuth client ID** of type **Web application**. Add authorised redirect URIs:
   `http://localhost:5180/signin-google` for local use, and `https://<your host>/signin-google` once deployed.
4. Put the client and the account allowed to use peepz in user-secrets (kept outside the repo):

```powershell
dotnet user-secrets --project src/Peepz.Web set "Google:ClientId" "<client id>"
```

```powershell
dotnet user-secrets --project src/Peepz.Web set "Google:ClientSecret" "<client secret>"
```

```powershell
dotnet user-secrets --project src/Peepz.Web set "Peepz:AllowedEmails" "<you@yourdomain>"
```

Run as above and choose **Sign in with Google**. The first sign-in asks for access to contacts. peepz
keeps Google's refresh token, encrypted with ASP.NET Data Protection, so Check Google and push work
later without signing in again. Then **Bring in contacts** copies everything once.

`Peepz:AllowedEmails` takes a comma-separated list. It's required outside Development, so a stranger with
an account in the same Workspace can't sign in and read your contacts.

## Storage connection

The connection string is the `MyToolsStore` setting, kept in user-secrets. It's the same storage account
as production, shared with other tools; peepz's tables are all prefixed `Peepz`.

```powershell
dotnet user-secrets --project src/Peepz.Web set "MyToolsStore" "DefaultEndpointsProtocol=https;AccountName=...;AccountKey=...;EndpointSuffix=core.windows.net"
```

With the made-up Google (no Google client configured), peepz always uses Azurite, whatever `MyToolsStore`
says, so sample data never reaches the real store. With a Google client configured, it uses
`MyToolsStore`: a local run then reads and writes production data. To run against Azurite with real
Google, pass `-- --MyToolsStore=UseDevelopmentStorage=true`.

In Azure you can drop the connection string and use managed identity: set `Storage:TableEndpoint` and
grant **Storage Table Data Contributor**. Data Protection keys must survive restarts and be shared across
instances, or the stored refresh token can't be read and you have to sign in with Google again. App
Service keeps them in `%HOME%` by default, which is fine for one instance.

## Tests

```powershell
dotnet test Peepz.slnx
```
