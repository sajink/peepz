using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;

namespace Peepz.Web;

/// <summary>
/// Development only, when no Google client is configured: a one-button sign-in as a local developer
/// account, backed by <see cref="Peepz.Core.FakePeopleApi"/> instead of Google.
/// </summary>
public static class DevSignIn
{
    public const string Account = "dev";

    public static void MapDevSignIn(this WebApplication app)
    {
        app.MapGet("/signin", () => Results.Content("""
            <!DOCTYPE html><html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Development sign-in</title>
            <style>body{font:15px system-ui;margin:0;display:grid;place-items:center;min-height:100vh;background:#E6EAF0;color:#1A2232}
            form{background:#fff;padding:28px;border-radius:12px;display:grid;gap:12px;width:min(360px,90vw)}
            h1{font-size:20px;margin:0}p{margin:0;color:#4B5568;font-size:13px;line-height:1.5}
            button{font:inherit;padding:10px;border-radius:6px;background:#1A2232;color:#fff;border:0;cursor:pointer}</style></head><body>
            <form method="post" action="/signin">
              <h1>Development sign-in</h1>
              <p>Google isn't configured, so peepz is using a made-up Google with a few hundred sample contacts. It only runs in Development.</p>
              <button autofocus>Sign in as developer</button>
            </form></body></html>
            """, "text/html"));

        app.MapPost("/signin", async (HttpContext http) =>
        {
            var identity = new ClaimsIdentity([
                new Claim(ClaimTypes.NameIdentifier, Account),
                new Claim(ClaimTypes.Name, "Developer"),
                new Claim(ClaimTypes.Email, "developer@example.com"),
            ], CookieAuthenticationDefaults.AuthenticationScheme);
            await http.SignInAsync(new ClaimsPrincipal(identity));
            return Results.Redirect("/");
        }).DisableAntiforgery();
    }
}
