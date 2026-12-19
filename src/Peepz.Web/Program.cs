using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.Google;
using Microsoft.AspNetCore.ResponseCompression;
using Peepz.Core;
using Peepz.Web;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---------------- storage
// MyToolsStore is the connection string (shared with other tools; peepz's tables are prefixed Peepz).
// With the made-up Google (no Google client, Development only) it's always Azurite, so sample data
// can never reach the real store.
var googleClientId = config["Google:ClientId"];
var useGoogle = !string.IsNullOrWhiteSpace(googleClientId);
builder.Services.AddSingleton(_ => new PeepzStore(useGoogle
    ? StorageFactory.Tables(config["Storage:TableEndpoint"], config["MyToolsStore"])
    : StorageFactory.Tables(null, "UseDevelopmentStorage=true")));
builder.Services.AddSingleton<IPeepzStore>(sp => sp.GetRequiredService<PeepzStore>());
builder.Services.AddSingleton<SyncService>();
builder.Services.AddSingleton<AccountLocks>();
builder.Services.AddHttpClient();
builder.Services.AddDataProtection();
builder.Services.AddResponseCompression(o => { o.EnableForHttps = true; o.Providers.Add<BrotliCompressionProvider>(); o.Providers.Add<GzipCompressionProvider>(); });

// ---------------- sign-in with Google (which is also the grant to read and write contacts)
// Google:ClientId + Google:ClientSecret from a Google Cloud OAuth client (Web application, user type Internal).
// Peepz:AllowedEmails: comma-separated addresses that may sign in.
var allowed = (config["Peepz:AllowedEmails"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .ToHashSet(StringComparer.OrdinalIgnoreCase);

var auth = builder.Services.AddAuthentication(o =>
    {
        o.DefaultScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        // Always the cookie: the API then answers 401 and pages go to /signin, which alone talks to Google.
        o.DefaultChallengeScheme = CookieAuthenticationDefaults.AuthenticationScheme;
    })
    .AddCookie(o =>
    {
        o.Cookie.Name = "peepz";
        o.Cookie.SameSite = SameSiteMode.Lax;
        o.ExpireTimeSpan = TimeSpan.FromDays(30);
        o.SlidingExpiration = true;
        o.LoginPath = "/signin";
        // The API answers 401 instead of redirecting; the page then shows its sign-in screen.
        o.Events.OnRedirectToLogin = ctx =>
        {
            if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.StatusCode = 401;
            else ctx.Response.Redirect(ctx.RedirectUri);
            return Task.CompletedTask;
        };
    });

if (useGoogle)
{
    if (allowed.Count == 0 && !builder.Environment.IsDevelopment())
        throw new InvalidOperationException("Set Peepz:AllowedEmails to the Google account(s) that may sign in.");
    auth.AddGoogle(o =>
    {
        o.ClientId = googleClientId!;
        o.ClientSecret = config["Google:ClientSecret"] ?? throw new InvalidOperationException("Set Google:ClientSecret.");
        o.Scope.Add("https://www.googleapis.com/auth/contacts");
        o.AccessType = "offline";        // gives a refresh token, so checks and pushes work after the access token expires
        o.SaveTokens = false;            // tokens go to the account row, not the cookie
        o.Events.OnCreatingTicket = async ctx =>
        {
            var email = ctx.Identity?.FindFirst(ClaimTypes.Email)?.Value;
            if (allowed.Count > 0 && (email is null || !allowed.Contains(email)))
            {
                ctx.Properties.Items["denied"] = "1";
                return;
            }
            var account = ctx.Identity!.FindFirst(ClaimTypes.NameIdentifier)!.Value;
            await ctx.HttpContext.RequestServices.GetRequiredService<GoogleTokens>()
                .SaveAsync(account, email, ctx.RefreshToken, ctx.AccessToken, ctx.ExpiresIn, ctx.HttpContext.RequestAborted);
        };
        o.Events.OnTicketReceived = ctx =>
        {
            if (ctx.Properties?.Items.ContainsKey("denied") == true)
            {
                ctx.Response.Redirect("/?denied=1");
                ctx.HandleResponse();
            }
            return Task.CompletedTask;
        };
    });
    builder.Services.AddSingleton<GoogleTokens>();
    builder.Services.AddSingleton<IPeopleApiFactory, GooglePeopleApiFactory>();
}
else if (builder.Environment.IsDevelopment())
{
    builder.Services.AddSingleton(new FakePeopleApiFactory(FakePeopleApi.Seeded(config.GetValue("Peepz:FakeContacts", 300))));
    builder.Services.AddSingleton<IPeopleApiFactory>(sp => sp.GetRequiredService<FakePeopleApiFactory>());
}
else
{
    throw new InvalidOperationException("Set Google:ClientId and Google:ClientSecret for Sign in with Google.");
}
builder.Services.AddAuthorization();
builder.Services.AddProblemDetails();

var app = builder.Build();

var peepzStore = app.Services.GetRequiredService<PeepzStore>();
await peepzStore.EnsureTablesAsync();
if (!useGoogle)
{
    // The made-up Google starts afresh on every run, so the developer account does too.
    await peepzStore.DeleteContactsAsync(DevSignIn.Account, (await peepzStore.ListContactsAsync(DevSignIn.Account)).Select(r => r.Id));
    await peepzStore.DeleteGroupsAsync(DevSignIn.Account, (await peepzStore.ListGroupsAsync(DevSignIn.Account)).Select(g => g.Id));
    await peepzStore.SaveAccountAsync(DevSignIn.Account, new AccountRow());
}

if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler();
    app.UseHsts();
}
app.UseResponseCompression();
app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Revalidate the app shell on every load so a deploy shows up straight away.
    OnPrepareResponse = ctx =>
    {
        var ext = Path.GetExtension(ctx.File.Name);
        if (ext is ".html" or ".js" or ".css") ctx.Context.Response.Headers.CacheControl = "no-cache";
    },
});
app.UseAuthentication();
app.UseAuthorization();

if (useGoogle)
    // prompt=consent: Google only hands out a refresh token when the consent screen is shown.
    app.MapGet("/signin", () => Results.Challenge(new GoogleChallengeProperties { RedirectUri = "/", Prompt = "consent" }, [GoogleDefaults.AuthenticationScheme]));
else
    app.MapDevSignIn();
app.MapGet("/signout", async (HttpContext ctx) =>
{
    await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    return Results.Redirect("/");
});
app.MapPeepzApi();

app.Run();
