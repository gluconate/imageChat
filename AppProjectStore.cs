using Azure;
using Azure.Data.Tables;
using Azure.Storage.Blobs.Models;
using System.Text.Json;

namespace ImageChat;

public sealed class AppProjectStore(AzureStorage storage)
{
    private const string Partition = "projects";
    internal static readonly TimeSpan BuildLease = TimeSpan.FromMinutes(20);
    internal TableEntity? Row(string key) => storage.Find(key, Partition);
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static AppException Conflict() => new(409, "This project changed or the operation conflicts with an active build. Refresh before retrying.");

    internal TableEntity Project(string id, string? owner = null)
    {
        var row = Row("p" + id);
        if (row == null || row.GetBoolean("Deleted") == true || (owner != null && row.GetString("Owner") != owner))
            throw new AppException(404, "Project not found.");
        return row;
    }

    public AppProjectView Create(string owner, AppProjectInput input)
    {
        AppBuildRules.Target(input.Target);
        if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 100) throw new AppException(400, "Use a project title of 1 to 100 characters.");
        if (List(owner).Count >= 20) throw new AppException(409, "Project limit reached. Delete an unused project first.");
        var id = Guid.NewGuid().ToString("N");
        storage.Table.AddEntity(new TableEntity(Partition, "p" + id)
        {
            ["Id"] = id, ["Owner"] = owner, ["Title"] = input.Title.Trim(), ["Target"] = input.Target,
            ["UpdatedAt"] = Now(), ["Active"] = "", ["Latest"] = "", ["Count"] = 0
        });
        return Get(id, owner);
    }

    public List<AppProjectView> List(string owner) => storage.Rows("p", Partition)
        .Where(row => row.GetString("Owner") == owner && row.GetBoolean("Deleted") != true)
        .OrderByDescending(row => row.GetString("UpdatedAt")).Select(row => View(row, [])).ToList();

    private static AppProjectView View(TableEntity row, List<AppBuildView> builds) => new(row.GetString("Id")!,
        row.GetString("Title")!, row.GetString("Target")!, row.GetString("UpdatedAt")!,
        string.IsNullOrEmpty(row.GetString("Active")) ? null : row.GetString("Active"), builds);

    public AppProjectView Get(string id, string owner)
    {
        var head = Project(id, owner);
        return View(head, storage.Rows("b", Partition).Where(row => row.GetString("ProjectId") == id)
            .OrderByDescending(row => row.GetString("CreatedAt")).Select(BuildView).ToList());
    }

    private static AppBuildView BuildView(TableEntity row) => new(row.RowKey[1..], row.GetString("Prompt")!,
        row.GetString("State")!, row.GetString("CreatedAt")!, row.GetString("Summary"), row.GetString("Error"),
        JsonSerializer.Deserialize<List<BuildAsset>>(row.GetString("Assets") ?? "[]", AppBuildRules.Json)!,
        row.GetString("Model"), row.GetString("RetryOf"), row.GetString("RetriedBy"),
        row.GetBoolean("HasImage") == true ? $"/api/projects/{row.GetString("ProjectId")}/builds/{row.RowKey[1..]}/image" : null);

    public AppBuildView Submit(string id, string owner, AppBuildInput input, ImageData? image = null) => Submit(id, owner, input, null, image);

    public AppBuildView Retry(string id, string buildId, string owner, AppBuildRetryInput input, bool supportsImages = true)
    {
        Project(id, owner);
        var original = Row("b" + buildId);
        if (original == null || original.GetString("ProjectId") != id) throw new AppException(404, "Build not found.");
        if (original.GetString("State") != "failed") throw new AppException(409, "Only failed builds can be retried.");
        if (original.GetString("RetriedBy") is { } retried)
            return BuildView(Row("b" + retried) ?? throw AzureStorage.Unavailable());
        if (original.GetBoolean("HasImage") == true && !supportsImages) throw new AppException(400, "The selected model does not support image input. Choose an image-capable model to retry this build.");
        return Submit(id, owner, new(original.GetString("Prompt")!, input.ExpectedBuild, input.Model), original, Reference(id, buildId, owner));
    }

    private AppBuildView Submit(string id, string owner, AppBuildInput input, TableEntity? original, ImageData? image)
    {
        if (image != null) image = InputRules.ValidateImage(image.Bytes);
        var prompt = AppBuildRules.Prompt(image != null && string.IsNullOrWhiteSpace(input.Prompt) ? AppBuildRules.ImageOnlyPrompt : input.Prompt);
        var model = input.Model ?? AppBuildModelCatalog.DefaultModel;
        if (model.Length is < 1 or > 100 || model.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')))
            throw new AppException(400, "Invalid app-building model.");
        var head = Project(id, owner);
        if (string.IsNullOrEmpty(head.GetString("Active")) && (head.GetString("Latest") ?? "") != (input.ExpectedBuild ?? "")) throw Conflict();
        if (head.GetInt32("Count") >= 30) throw new AppException(409, "This project has reached its 30-build limit.");
        new AzureChatStore(storage).CheckRateLimit("appbuild:" + owner, 2);
        var quotaKey = "quota" + owner + DateTimeOffset.UtcNow.ToString("yyyyMMdd");
        var quota = Row(quotaKey);
        if ((quota?.GetInt32("Count") ?? 0) >= 10) throw new AppException(429, "Daily limit reached: 10 app builds per account.");
        var newQuota = quota == null;
        quota ??= new TableEntity(Partition, quotaKey);
        quota["Count"] = (quota.GetInt32("Count") ?? 0) + 1;
        var buildId = Guid.NewGuid().ToString("N");
        var build = new TableEntity(Partition, "b" + buildId)
        {
            ["ProjectId"] = id, ["Prompt"] = prompt, ["State"] = "queued", ["CreatedAt"] = Now(),
            ["Parent"] = head.GetString("Latest") ?? "", ["Assets"] = "[]", ["Model"] = model,
            ["Sequence"] = (head.GetInt32("Count") ?? 0) + 1, ["HasImage"] = image != null
        };
        if (string.IsNullOrEmpty(head.GetString("Active"))) head["Active"] = buildId;
        head["UpdatedAt"] = Now();
        head["Count"] = (head.GetInt32("Count") ?? 0) + 1;
        var changes = new List<TableTransactionAction> { AzureStorage.Replace(head), new(TableTransactionActionType.Add, build),
            newQuota ? new(TableTransactionActionType.Add, quota) : AzureStorage.Replace(quota) };
        if (original != null)
        {
            build["RetryOf"] = original.RowKey[1..];
            original["RetriedBy"] = buildId;
            changes.Add(AzureStorage.Replace(original));
        }
        if (image != null)
        {
            storage.Table.AddEntity(new TableEntity(Partition, "inputupload" + buildId)
            {
                ["ProjectId"] = id, ["BuildId"] = buildId, ["Expires"] = DateTimeOffset.UtcNow.AddDays(1)
            });
            storage.Work.GetBlobClient(BlobName(id, buildId, "reference")).Upload(new BinaryData(image.Bytes), new BlobUploadOptions
            {
                HttpHeaders = new() { ContentType = image.ContentType }, Conditions = new() { IfNoneMatch = ETag.All }
            });
        }
        try { storage.Table.SubmitTransaction(changes); }
        catch (RequestFailedException error) when (error.Status is 409 or 412) { throw Conflict(); }
        Publish(buildId);
        return BuildView(build);
    }

    private void Publish(string id)
    {
        try
        {
            var row = Row("b" + id)!;
            if (row.GetString("State") != "queued" || Project(row.GetString("ProjectId")!).GetString("Active") != id) return;
            storage.BuildQueue.SendMessage(id, timeToLive: TimeSpan.FromDays(7));
            row["PublishedAt"] = DateTimeOffset.UtcNow;
            storage.Table.UpdateEntity(row, row.ETag, TableUpdateMode.Replace);
        }
        catch (RequestFailedException) { }
    }

    public void Recover()
    {
        foreach (var row in storage.Rows("b", Partition))
        {
            if (row.GetString("State") == "queued" && (row.GetDateTimeOffset("PublishedAt") == null || row.GetDateTimeOffset("PublishedAt") < DateTimeOffset.UtcNow.AddMinutes(-5)))
                Publish(row.RowKey[1..]);
            else if (row.GetString("State") is "generating" or "building" or "cancelling" && row.GetDateTimeOffset("StartedAt") < DateTimeOffset.UtcNow - BuildLease)
                Complete(row.RowKey[1..], null, [], "The build was interrupted. Previous outputs are preserved. Review before retrying; model usage may have been charged.");
            else if (row.GetString("State") == "cancelled" && row.GetBoolean("CleanupPending") == true)
                CleanupCancelled(row.RowKey[1..], row.GetString("ProjectId")!);
        }
        foreach (var project in storage.Rows("p", Partition).Where(row => row.GetBoolean("Deleted") == true))
            Cleanup(project.GetString("Id")!);
        foreach (var deletion in storage.Rows("assetdelete", Partition))
            CleanupAsset(deletion);
        foreach (var upload in storage.Rows("inputupload", Partition).Where(row => row.GetDateTimeOffset("Expires") < DateTimeOffset.UtcNow))
        {
            var buildId = upload.GetString("BuildId")!;
            if (Row("b" + buildId) == null)
                storage.Work.DeleteBlobIfExists(BlobName(upload.GetString("ProjectId")!, buildId, "reference"));
            storage.Table.DeleteEntity(Partition, upload.RowKey, upload.ETag);
        }
        foreach (var row in storage.Rows("quota", Partition).Where(row => row.Timestamp < DateTimeOffset.UtcNow.AddDays(-2)))
            storage.Table.DeleteEntity(Partition, row.RowKey, row.ETag);
    }

    public AppBuildView Cancel(string projectId, string buildId, string owner)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var head = Project(projectId, owner);
            var row = Row("b" + buildId);
            if (row?.GetString("ProjectId") != projectId) throw new AppException(404, "Build not found.");
            var state = row.GetString("State");
            if (state is "cancelled" or "cancelling") return BuildView(row);
            if (state is not ("queued" or "generating" or "building")) throw new AppException(409, "Only queued or running builds can be cancelled.");
            row["State"] = state == "queued" ? "cancelled" : "cancelling";
            row["CancelRequestedAt"] = Now();
            if (state == "queued")
            {
                row["CompletedAt"] = Now();
                row["Error"] = "Cancelled before execution. Previous outputs are unchanged.";
                if (head.GetString("Active") == buildId) head["Active"] = NextQueued(projectId, buildId);
            }
            head["UpdatedAt"] = Now();
            try { storage.Table.SubmitTransaction([AzureStorage.Replace(head), AzureStorage.Replace(row)]); }
            catch (RequestFailedException error) when (error.Status is 409 or 412) { continue; }
            if (state == "queued" && head.GetString("Active") is { Length: > 0 } next) Publish(next);
            return BuildView(row);
        }
        throw Conflict();
    }

    internal TableEntity? Start(string id)
    {
        var row = Row("b" + id);
        if (row?.GetString("State") != "queued") return null;
        var head = Project(row.GetString("ProjectId")!);
        if (head.GetString("Active") != id) return null;
        row["Parent"] = head.GetString("Latest") ?? "";
        row["State"] = "generating";
        row["StartedAt"] = DateTimeOffset.UtcNow;
        try { storage.Table.SubmitTransaction([AzureStorage.Replace(head), AzureStorage.Replace(row)]); }
        catch (RequestFailedException error) when (error.Status is 409 or 412) { return null; }
        return row;
    }

    private string NextQueued(string projectId, string finishedId) => storage.Rows("b", Partition)
        .Where(row => row.GetString("ProjectId") == projectId && row.RowKey != "b" + finishedId && row.GetString("State") == "queued")
        .OrderBy(row => row.GetInt32("Sequence") ?? 0).ThenBy(row => row.GetString("CreatedAt"))
        .Select(row => row.RowKey[1..]).FirstOrDefault() ?? "";

    internal void Stage(string id, string state)
    {
        var row = Row("b" + id) ?? throw AzureStorage.Unavailable();
        if (row.GetString("State") is "cancelling" or "cancelled") throw new OperationCanceledException();
        if (row.GetString("State") is "completed" or "failed") throw Conflict();
        row["State"] = state;
        storage.Table.UpdateEntity(row, row.ETag, TableUpdateMode.Replace);
    }

    internal bool Complete(string id, string? summary, List<BuildAsset> assets, string? error, BuildFailureDiagnostics? diagnostic = null)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            var row = Row("b" + id) ?? throw AzureStorage.Unavailable();
            if (row.GetString("State") is "completed" or "failed" or "cancelled") return row.GetString("State") == "completed";
            var project = Project(row.GetString("ProjectId")!);
            if (project.GetString("Active") != id) throw Conflict();
            var cancelled = row.GetString("State") == "cancelling";
            row["State"] = cancelled ? "cancelled" : error == null ? "completed" : "failed";
            row["Summary"] = cancelled ? "" : summary ?? "";
            row["Error"] = cancelled ? "Cancelled. Previous outputs are unchanged; model or build usage may have been charged." : error ?? "";
            row["Assets"] = JsonSerializer.Serialize(cancelled ? [] : assets, AppBuildRules.Json);
            if (cancelled) row["CleanupPending"] = true;
            row["CompletedAt"] = Now();
            if (diagnostic != null && !cancelled)
            {
                row["FailureStage"] = diagnostic.Stage;
                row["FailureCode"] = diagnostic.Code;
                row["ExceptionType"] = diagnostic.ExceptionType;
                row["Attempt"] = diagnostic.Attempt;
                row["ElapsedMs"] = diagnostic.ElapsedMs;
                if (diagnostic.UpstreamStatus is { } status) row["UpstreamStatus"] = status;
                if (diagnostic.OutputCharacters is { } count) row["OutputCharacters"] = count;
            }
            project["Active"] = NextQueued(project.GetString("Id")!, id);
            project["UpdatedAt"] = Now();
            if (error == null && !cancelled) project["Latest"] = id;
            try
            {
                storage.Table.SubmitTransaction([AzureStorage.Replace(project), AzureStorage.Replace(row)]);
                if (project.GetString("Active") is { Length: > 0 } next) Publish(next);
                if (cancelled) CleanupCancelled(id, project.GetString("Id")!);
                return error == null && !cancelled;
            }
            catch (RequestFailedException exception) when (exception.Status == 412) { }
        }
        throw Conflict();
    }

    internal string BlobName(string projectId, string buildId, string name) => $"projects/{projectId}/{buildId}/{name}";

    private void CleanupCancelled(string buildId, string projectId)
    {
        try
        {
            foreach (var blob in storage.Work.GetBlobs(BlobTraits.None, BlobStates.None, $"projects/{projectId}/{buildId}/", default))
                if (blob.Name != BlobName(projectId, buildId, "reference")) storage.Work.DeleteBlobIfExists(blob.Name, DeleteSnapshotsOption.IncludeSnapshots);
            storage.Table.UpdateEntity(new TableEntity(Partition, "b" + buildId) { ["CleanupPending"] = false }, ETag.All, TableUpdateMode.Merge);
        }
        catch (RequestFailedException) { }
    }

    internal ImageData? Reference(string projectId, string buildId, string? owner = null)
    {
        Project(projectId, owner);
        var row = Row("b" + buildId);
        if (row?.GetString("ProjectId") != projectId) throw new AppException(404, "Build not found.");
        if (row.GetBoolean("HasImage") != true) return null;
        var blob = storage.Work.GetBlobClient(BlobName(projectId, buildId, "reference"));
        if (blob.GetProperties().Value.ContentLength > InputRules.MaxImageBytes) throw new AppException(413, "Reference image exceeds the size limit.");
        return InputRules.ValidateImage(blob.DownloadContent().Value.Content.ToArray());
    }

    internal List<ProjectFile> Source(string projectId, string buildId) => string.IsNullOrEmpty(buildId) ? [] :
        storage.Work.GetBlobClient(BlobName(projectId, buildId, "source.json")).DownloadContent().Value.Content.ToObjectFromJson<List<ProjectFile>>(AppBuildRules.Json)!;

    internal void SaveSource(string projectId, string buildId, List<ProjectFile> files) =>
        storage.Work.GetBlobClient(BlobName(projectId, buildId, "source.json")).Upload(BinaryData.FromObjectAsJson(files, AppBuildRules.Json), overwrite: false);

    internal BuildAsset SaveAsset(string projectId, string buildId, string name, byte[] bytes, string type)
    {
        if (bytes.Length > AppBuildRules.MaxArtifactBytes) throw new AppException(413, "Build artifact exceeds the download limit.");
        var id = Guid.NewGuid().ToString("N");
        storage.Work.GetBlobClient(BlobName(projectId, buildId, id)).Upload(new BinaryData(bytes), new BlobUploadOptions
        {
            HttpHeaders = new() { ContentType = "application/octet-stream" }, Conditions = new() { IfNoneMatch = ETag.All }
        });
        return new(id, name, bytes.LongLength, type);
    }

    public (BuildAsset Asset, Stream Content) Download(string projectId, string buildId, string assetId, string owner)
    {
        Project(projectId, owner);
        var build = Row("b" + buildId);
        if (build?.GetString("ProjectId") != projectId || build.GetString("State") != "completed") throw new AppException(404, "Asset not found.");
        var asset = BuildView(build).Assets.SingleOrDefault(asset => asset.Id == assetId) ?? throw new AppException(404, "Asset not found.");
        return (asset, storage.Work.GetBlobClient(BlobName(projectId, buildId, asset.Id)).OpenRead());
    }

    public void DeleteAsset(string projectId, string buildId, string assetId, string owner)
    {
        var head = Project(projectId, owner);
        if (!string.IsNullOrEmpty(head.GetString("Active"))) throw Conflict();
        var build = Row("b" + buildId);
        if (build?.GetString("ProjectId") != projectId || build.GetString("State") != "completed") throw new AppException(404, "Asset not found.");
        var assets = BuildView(build).Assets;
        var asset = assets.SingleOrDefault(asset => asset.Id == assetId) ?? throw new AppException(404, "Asset not found.");
        assets.Remove(asset);
        build["Assets"] = JsonSerializer.Serialize(assets, AppBuildRules.Json);
        head["UpdatedAt"] = Now();
        var deletion = new TableEntity(Partition, "assetdelete" + asset.Id)
        {
            ["ProjectId"] = projectId, ["BuildId"] = buildId, ["AssetId"] = asset.Id
        };
        try
        {
            storage.Table.SubmitTransaction([AzureStorage.Replace(head), AzureStorage.Replace(build), new(TableTransactionActionType.Add, deletion)]);
        }
        catch (RequestFailedException error) when (error.Status is 409 or 412) { throw Conflict(); }
        CleanupAsset(deletion);
    }

    private void CleanupAsset(TableEntity deletion)
    {
        try
        {
            storage.Work.DeleteBlobIfExists(BlobName(deletion.GetString("ProjectId")!, deletion.GetString("BuildId")!, deletion.GetString("AssetId")!),
                DeleteSnapshotsOption.IncludeSnapshots);
            storage.Table.DeleteEntity(Partition, deletion.RowKey);
        }
        catch (RequestFailedException) { }
    }

    public void Delete(string projectId, string owner)
    {
        var head = Project(projectId, owner);
        if (!string.IsNullOrEmpty(head.GetString("Active"))) throw Conflict();
        head["Deleted"] = true;
        try { storage.Table.UpdateEntity(head, head.ETag, TableUpdateMode.Replace); }
        catch (RequestFailedException error) when (error.Status == 412) { throw Conflict(); }
        Cleanup(projectId);
    }

    private void Cleanup(string projectId)
    {
        foreach (var blob in storage.Work.GetBlobs(BlobTraits.None, BlobStates.None, $"projects/{projectId}/", default)) storage.Work.DeleteBlobIfExists(blob.Name);
        foreach (var row in storage.Rows("b", Partition).Where(row => row.GetString("ProjectId") == projectId)) storage.Table.DeleteEntity(Partition, row.RowKey, row.ETag);
    }
}