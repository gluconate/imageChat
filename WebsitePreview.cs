using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace ImageChat;

public sealed class WebsitePreview(AppProjectStore store, IDataProtectionProvider protection)
{
    internal sealed record PublicAccess;
    private sealed record Ticket(string ProjectId, string BuildId, string AssetId, string Owner);
    public sealed record Link(string Url, DateTimeOffset ExpiresAt);
    private readonly ITimeLimitedDataProtector protector = protection.CreateProtector("ImageChat.WebsitePreview.v1").ToTimeLimitedDataProtector();
    private const int MaxFileBytes = 8 * 1024 * 1024;
    private static readonly Dictionary<string, string> Types = new(StringComparer.OrdinalIgnoreCase)
    {
        [".html"] = "text/html; charset=utf-8", [".js"] = "text/javascript; charset=utf-8",
        [".css"] = "text/css; charset=utf-8", [".json"] = "application/json",
        [".svg"] = "image/svg+xml", [".png"] = "image/png", [".jpg"] = "image/jpeg",
        [".jpeg"] = "image/jpeg", [".webp"] = "image/webp", [".gif"] = "image/gif",
        [".ico"] = "image/x-icon", [".woff"] = "font/woff", [".woff2"] = "font/woff2"
    };

    public async Task<Link> Create(string projectId, string buildId, string assetId, string owner, CancellationToken cancellationToken)
    {
        var ticket = new Ticket(projectId, buildId, assetId, owner);
        await Read(ticket, "index.html", cancellationToken);
        var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var encoded = protector.Protect(JsonSerializer.Serialize(ticket), expires);
        return new($"/preview/{encoded}/index.html", expires);
    }

    public async Task<IResult> File(string encoded, string? path, HttpContext context)
    {
        Ticket ticket;
        try
        {
            if (encoded.Length > 2048) throw new CryptographicException();
            ticket = JsonSerializer.Deserialize<Ticket>(protector.Unprotect(encoded, out _)) ?? throw new CryptographicException();
        }
        catch (Exception error) when (error is CryptographicException or JsonException or FormatException)
        {
            throw new AppException(404, "Preview expired or unavailable. Open a new preview from Assets.");
        }
        var result = await Read(ticket, path ?? "index.html", context.RequestAborted);
        var root = $"{context.Request.Scheme}://{context.Request.Host}{context.Request.PathBase}/preview/{encoded}/";
        context.Response.Headers.ContentSecurityPolicy = $"sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline' {root}; style-src 'unsafe-inline' {root}; img-src {root} data: blob:; font-src {root} data:; media-src {root} data: blob:; connect-src {root}; frame-src 'none'; worker-src 'none'; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'self'";
        context.Response.Headers.AccessControlAllowOrigin = "*";
        context.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=(), clipboard-read=(), clipboard-write=()";
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        context.Response.Headers["X-Content-Type-Options"] = "nosniff";
        return Results.Bytes(result.Bytes, result.ContentType);
    }

    private async Task<(byte[] Bytes, string ContentType)> Read(Ticket ticket, string path, CancellationToken cancellationToken)
    {
        if (path.Length is < 1 or > 300 || path.Split('/').Any(part => part.Length == 0 || part.StartsWith('.')) ||
            path.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '/' or '.' or '-' or '_')) ||
            !Types.TryGetValue(Path.GetExtension(path), out var contentType))
            throw new AppException(404, "Preview file not found.");
        if (store.Project(ticket.ProjectId, ticket.Owner).GetString("Target") != "web")
            throw new AppException(400, "Only website builds can be previewed.");
        var download = store.Download(ticket.ProjectId, ticket.BuildId, ticket.AssetId, ticket.Owner);
        using var content = download.Content;
        if (download.Asset.ContentType != "application/zip" || content.Length > AppBuildRules.MaxArtifactBytes)
            throw new AppException(400, "This asset is not a website archive.");
        try
        {
            using var archive = new ZipArchive(content, ZipArchiveMode.Read);
            if (archive.Entries.Count > 256 || archive.Entries.Sum(entry => entry.Length) > 128 * 1024 * 1024)
                throw new AppException(413, "Website archive exceeds the preview limit.");
            var entries = archive.Entries.Where(entry => entry.FullName == "site/" + path).ToArray();
            if (entries.Length != 1) throw new AppException(404, "Preview file not found.");
            var entry = entries[0];
            if (entry.Length > MaxFileBytes || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new AppException(413, "Website file exceeds the preview limit or is not a regular file.");
            using var file = entry.Open();
            var bytes = new byte[(int)entry.Length];
            await file.ReadExactlyAsync(bytes, cancellationToken);
            return (bytes, contentType);
        }
        catch (InvalidDataException) { throw new AppException(400, "Website archive cannot be previewed."); }
    }
}