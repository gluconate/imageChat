using System.Security.Claims;

namespace ImageChat;

public static class AppBuildEndpoints
{
    public static void MapAppBuilds(this WebApplication app)
    {
        app.MapAssetSharing();
        app.MapGet("/apps", (IWebHostEnvironment environment) => Results.File(Path.Combine(environment.WebRootPath, "apps.html"), "text/html; charset=utf-8"));
        app.MapGet("/api/projects/status", (AppBuildOptions options, AppBuildModelCatalog models) => new
        {
            configured = options.ConfigurationError() == null && models.Statuses().Any(model => model.Configured),
            message = options.ConfigurationError(), targets = new[] { "web", "android", "windows" },
            defaultModel = AppBuildModelCatalog.DefaultModel, models = models.Statuses(),
            maxIterations = options.MaxIterations, maxMinutes = 15, maxImageBytes = InputRules.MaxImageBytes,
            maxReferenceProjects = AppBuildRules.MaxReferenceProjects, maxReferenceCharacters = AppBuildRules.MaxReferenceCharacters,
            modes = new[] { "build", "question" }, questionDailyLimit = 50
        });
        AppProjectStore Store(IServiceProvider services) => services.GetRequiredService<AppProjectStore>();
        static string Owner(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;
        app.MapGet("/api/projects/quota", (AppProjectStore store, ClaimsPrincipal user) => store.GetQuota(Owner(user)));
        app.MapGet("/api/projects", (IServiceProvider services, ClaimsPrincipal user) => Store(services).List(Owner(user)));
        app.MapPost("/api/projects", (AppProjectInput input, IServiceProvider services, ClaimsPrincipal user, AppBuildOptions options) =>
        {
            if (options.ConfigurationError() is { } error) throw new AppException(503, error);
            return Results.Json(Store(services).Create(Owner(user), input), statusCode: 201);
        });
        app.MapGet("/api/projects/{id}", (string id, IServiceProvider services, ClaimsPrincipal user) => Store(services).Get(id, Owner(user)));
        app.MapDelete("/api/projects/{id}", (string id, IServiceProvider services, ClaimsPrincipal user) =>
        {
            Store(services).Delete(id, Owner(user));
            return Results.NoContent();
        });
        app.MapPost("/api/projects/{id}/builds", async (string id, HttpRequest request, IServiceProvider services, ClaimsPrincipal user,
            AppBuildOptions options, AppBuildModelCatalog models) =>
        {
            var store = Store(services);
            store.Project(id, Owner(user));
            var (input, image) = await ReadBuildInput(request);
            var model = models.Resolve(input.Model);
            if ((options.ConfigurationError() ?? model.ConfigurationError()) is { } error) throw new AppException(503, error);
            if (image != null && !model.SupportsImages) throw new AppException(400, "The selected model does not support image input. Remove the image or choose another model.");
            return Results.Json(store.Submit(id, Owner(user), input, image), statusCode: 202);
        });
        app.MapPost("/api/projects/{id}/builds/{buildId}/retry", (string id, string buildId, AppBuildRetryInput input,
            IServiceProvider services, ClaimsPrincipal user, AppBuildOptions options, AppBuildModelCatalog models) =>
        {
            var model = models.Resolve(input.Model);
            if ((options.ConfigurationError() ?? model.ConfigurationError()) is { } error) throw new AppException(503, error);
            return Results.Json(Store(services).Retry(id, buildId, Owner(user), input, model.SupportsImages), statusCode: 202);
        });
        app.MapGet("/api/projects/{id}/builds/{buildId}/image", (string id, string buildId, IServiceProvider services, ClaimsPrincipal user, HttpResponse response) =>
        {
            var image = Store(services).Reference(id, buildId, Owner(user)) ?? throw new AppException(404, "Reference image not found.");
            response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
            return Results.Bytes(image.Bytes, image.ContentType);
        });
        app.MapPost("/api/projects/{id}/builds/{buildId}/cancel", (string id, string buildId, IServiceProvider services, ClaimsPrincipal user) =>
        {
            var build = Store(services).Cancel(id, buildId, Owner(user));
            return Results.Json(build, statusCode: build.Status == "cancelling" ? 202 : 200);
        });
        app.MapPost("/api/projects/{projectId}/builds/{buildId}/assets/{assetId}/preview",
            (string projectId, string buildId, string assetId, IServiceProvider services, ClaimsPrincipal user,
                Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection, CancellationToken cancellationToken) =>
                new WebsitePreview(Store(services), protection).Create(projectId, buildId, assetId, Owner(user), cancellationToken));
        app.MapGet("/preview/{ticket}/{**path}",
            (string ticket, string? path, IServiceProvider services, Microsoft.AspNetCore.DataProtection.IDataProtectionProvider protection, HttpContext context) =>
                new WebsitePreview(Store(services), protection).File(ticket, path, context))
            .WithMetadata(new WebsitePreview.PublicAccess());
        app.MapGet("/api/projects/{projectId}/builds/{buildId}/assets/{assetId}",
            (string projectId, string buildId, string assetId, IServiceProvider services, ClaimsPrincipal user, HttpResponse response) =>
            {
                var result = Store(services).Download(projectId, buildId, assetId, Owner(user));
                response.Headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
                return Results.Stream(result.Content, "application/octet-stream", result.Asset.Name, enableRangeProcessing: false);
            });
        app.MapDelete("/api/projects/{projectId}/builds/{buildId}/assets/{assetId}",
            (string projectId, string buildId, string assetId, IServiceProvider services, ClaimsPrincipal user) =>
            {
                Store(services).DeleteAsset(projectId, buildId, assetId, Owner(user));
                return Results.NoContent();
            });
    }

    private static async Task<(AppBuildInput Input, ImageData? Image)> ReadBuildInput(HttpRequest request)
    {
        if (request.HasJsonContentType())
            return (await request.ReadFromJsonAsync<AppBuildInput>(request.HttpContext.RequestAborted)
                ?? throw new AppException(400, "Supply a build request."), null);
        if (!request.HasFormContentType) throw new AppException(400, "Use JSON for text or multipart form data for an image.");
        var form = await request.ReadFormAsync(request.HttpContext.RequestAborted);
        if (form.Files.Count > 1 || (form.Files.Count == 1 && form.Files[0].Name != "image"))
            throw new AppException(400, "Attach one PNG or JPEG per build request.");
        foreach (var field in new[] { "prompt", "model", "expectedBuild", "mode" })
            if (form[field].Count > 1) throw new AppException(400, "Supply each build field only once.");
        ImageData? image = null;
        if (form.Files.GetFile("image") is { } file)
        {
            if (file.Length > InputRules.MaxImageBytes) throw new AppException(400, "Images must be 20 MB or smaller.");
            using var bytes = new MemoryStream();
            await file.CopyToAsync(bytes, request.HttpContext.RequestAborted);
            image = InputRules.ValidateImage(bytes.ToArray());
        }
        return (new(form["prompt"].ToString(), string.IsNullOrEmpty(form["expectedBuild"]) ? null : form["expectedBuild"].ToString(),
            string.IsNullOrEmpty(form["model"]) ? null : form["model"].ToString(), string.IsNullOrEmpty(form["mode"]) ? "build" : form["mode"].ToString()), image);
    }
}