using System.Globalization;
using System.Security.Claims;
using System.Text.Encodings.Web;

namespace ImageChat;

public static class AssetSharing
{
    internal sealed record PublicAccess;

    public static void MapAssetSharing(this WebApplication app)
    {
        const string assetPath = "/api/projects/{projectId}/builds/{buildId}/assets/{assetId}/share";
        static string Owner(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        app.MapGet(assetPath, (string projectId, string buildId, string assetId, ClaimsPrincipal user, AppProjectStore store) =>
            store.ShareStatus(projectId, buildId, assetId, Owner(user))).RequireAuthorization();
        app.MapPost(assetPath, (string projectId, string buildId, string assetId, ClaimsPrincipal user, AppProjectStore store) =>
            store.ShareAsset(projectId, buildId, assetId, Owner(user))).RequireAuthorization();
        app.MapDelete(assetPath, (string projectId, string buildId, string assetId, ClaimsPrincipal user, AppProjectStore store) =>
        {
            store.RevokeShare(projectId, buildId, assetId, Owner(user));
            return Results.NoContent();
        }).RequireAuthorization();
        app.MapGet("/share/{token}", (string token, AppProjectStore store, UserStore users, HttpContext context) =>
        {
            Headers(context.Response);
            var shared = store.ReadSharedAsset(token);
            if (users.Find(shared.Owner) is not { Enabled: true }) throw new AppException(404, "Share link expired or unavailable.");
            var name = HtmlEncoder.Default.Encode(shared.Asset.Name);
            var expiry = HtmlEncoder.Default.Encode(shared.ExpiresAt.ToString("u", CultureInfo.InvariantCulture));
            var size = (shared.Asset.Bytes / 1024d).ToString("N1", CultureInfo.InvariantCulture);
            return Results.Content($$"""
                <!doctype html>
                <html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"><meta name="robots" content="noindex,nofollow,noarchive"><title>Shared asset / Frame</title>
                <style>body{margin:0;background:#f6f7f5;color:#252723;font-family:'Segoe UI',sans-serif;line-height:1.6}header{padding:20px 24px;border-bottom:1px solid #d5dad1;background:white;font-size:24px}main{max-width:640px;margin:48px auto;padding:0 24px}h1{font-size:26px;line-height:1.3;overflow-wrap:anywhere}p{overflow-wrap:anywhere}.meta{color:#536154;font-size:14px}a{display:inline-block;padding:12px 20px;background:#235b4b;color:white;border-radius:5px;text-decoration:none}a:focus-visible{outline:3px solid #bd5b28;outline-offset:4px}</style></head>
                <body><header>Frame / Shared asset</header><main><h1>{{name}}</h1><p class="meta">{{size}} KB · Link expires {{expiry}}</p><p><a href="/share/{{token}}/download">Download asset</a></p><p class="meta">Shared by link. Generated downloads may contain executable code or source files. Only open files from people you trust.</p></main></body></html>
                """, "text/html; charset=utf-8");
        }).AllowAnonymous().RequireRateLimiting("asset-share").WithMetadata(new PublicAccess());
        app.MapGet("/share/{token}/download", (string token, AppProjectStore store, UserStore users, HttpContext context) =>
        {
            Headers(context.Response);
            var shared = store.ReadSharedAsset(token);
            if (users.Find(shared.Owner) is not { Enabled: true }) throw new AppException(404, "Share link expired or unavailable.");
            shared = store.ReadSharedAsset(token, download: true);
            context.Response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'; frame-ancestors 'none'";
            return Results.File(shared.Bytes!, "application/octet-stream", shared.Asset.Name, enableRangeProcessing: false);
        }).AllowAnonymous().RequireRateLimiting("asset-share").WithMetadata(new PublicAccess());
    }

    private static void Headers(HttpResponse response)
    {
        response.Headers.CacheControl = "no-store";
        response.Headers["Referrer-Policy"] = "no-referrer";
        response.Headers["X-Robots-Tag"] = "noindex, nofollow, noarchive";
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";
    }
}