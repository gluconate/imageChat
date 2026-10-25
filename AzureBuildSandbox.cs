using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text.Json;
using Azure.Core;
using Azure.Storage.Blobs;
using Azure.Storage.Sas;

namespace ImageChat;

public sealed class AzureBuildSandbox(AzureStorage storage, TokenCredential credential, HttpClient http, AppBuildOptions options) : IAppBuildSandbox
{
    private const string ApiVersion = "2026-03-02-preview";

    public async Task<SandboxResult> BuildAsync(string projectId, string buildId, int attempt, string target,
        List<ProjectFile> files, CancellationToken cancellationToken)
    {
        if (options.ConfigurationError() is { } error) throw new AppException(503, error);
        if (!options.SandboxJobId.StartsWith("/subscriptions/", StringComparison.Ordinal) || options.SandboxJobId.Contains('?') || options.SandboxJobId.Contains('#'))
            throw new AppException(503, "Invalid sandbox resource identifier.");
        var path = $"projects/{projectId}/{buildId}/sandbox/{attempt}/";
        var input = storage.Work.GetBlobClient(path + "input.json");
        var output = storage.Work.GetBlobClient(path + "result.json");
        await input.UploadAsync(BinaryData.FromObjectAsJson(new { target, files }, AppBuildRules.Json), overwrite: true, cancellationToken);
        var service = new BlobServiceClient(new Uri(storage.Work.Uri.GetLeftPart(UriPartial.Authority)), credential);
        var key = (await service.GetUserDelegationKeyAsync(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(20), cancellationToken)).Value;
        string Signed(BlobClient blob, BlobSasPermissions permission)
        {
            var sas = new BlobSasBuilder { BlobContainerName = storage.Work.Name, BlobName = blob.Name, Resource = "b",
                Protocol = SasProtocol.Https, StartsOn = DateTimeOffset.UtcNow.AddMinutes(-1), ExpiresOn = DateTimeOffset.UtcNow.AddMinutes(15) };
            sas.SetPermissions(permission);
            return blob.Uri + "?" + sas.ToSasQueryParameters(key, service.AccountName);
        }
        string? execution = null;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromMinutes(8));
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            using var startTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            using var start = await Request(HttpMethod.Post, options.SandboxJobId + "/start", new
            {
                containers = new[] { new { name = "build", image = options.SandboxImage, resources = new { cpu = 1, memory = "2Gi" },
                    env = new[] { new { name = "BUILD_INPUT", value = Signed(input, BlobSasPermissions.Read) },
                        new { name = "BUILD_OUTPUT", value = Signed(output, BlobSasPermissions.Create | BlobSasPermissions.Write) } } } }
            }, startTimeout.Token);
            if (start.Content.Headers.ContentLength != 0)
            {
                var body = await start.Content.ReadAsStringAsync(startTimeout.Token);
                if (!string.IsNullOrWhiteSpace(body))
                {
                    using var document = JsonDocument.Parse(body);
                    if (document.RootElement.TryGetProperty("name", out var name)) execution = name.GetString();
                }
            }
            deadline.Token.ThrowIfCancellationRequested();
            using var ticker = new PeriodicTimer(TimeSpan.FromSeconds(5));
            do
            {
                if (await output.ExistsAsync(deadline.Token))
                {
                    var properties = (await output.GetPropertiesAsync(cancellationToken: deadline.Token)).Value;
                    if (properties.ContentLength > 90 * 1024 * 1024) throw new AppException(413, "Build output is too large.");
                    var data = (await output.DownloadContentAsync(deadline.Token)).Value.Content;
                    var result = data.ToObjectFromJson<SandboxResult>(AppBuildRules.Json) ?? throw AzureStorage.Unavailable();
                    if (result.Success)
                    {
                        if (result.Archive == null || result.Archive.Length > AppBuildRules.MaxArtifactBytes) throw AzureStorage.Unavailable();
                        ValidateArchive(result.Archive, target);
                    }
                    return result with { Log = (result.Log ?? "")[..Math.Min(result.Log?.Length ?? 0, 6000)] };
                }
            } while (await ticker.WaitForNextTickAsync(deadline.Token));
            throw new AppException(504, "Build execution timed out.");
        }
        finally
        {
            if (execution != null && execution.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'))
            {
                try
                {
                    using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    using var stopped = await Request(HttpMethod.Post, options.SandboxJobId + "/executions/" + execution + "/stop", null, stopTimeout.Token);
                }
                catch (Exception exception) when (exception is HttpRequestException or OperationCanceledException or AppException) { }
            }
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await input.DeleteIfExistsAsync(cancellationToken: cleanup.Token);
            await output.DeleteIfExistsAsync(cancellationToken: cleanup.Token);
        }
    }

    private async Task<HttpResponseMessage> Request(HttpMethod method, string path, object? body, CancellationToken token)
    {
        using var request = new HttpRequestMessage(method, "https://management.azure.com" + path + "?api-version=" + ApiVersion);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer",
            (await credential.GetTokenAsync(new TokenRequestContext(["https://management.azure.com/.default"]), token)).Token);
        if (body != null) request.Content = JsonContent.Create(body);
        var response = await http.SendAsync(request, token);
        if (response.IsSuccessStatusCode) return response;
        response.Dispose();
        throw new AppException(503, "Build container could not be started or stopped. Check the build service permissions.");
    }

    internal static void ValidateArchive(byte[] bytes, string target)
    {
        using var stream = new MemoryStream(bytes);
        using var archive = new ZipArchive(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count > 256 || archive.Entries.Sum(entry => entry.Length) > 128 * 1024 * 1024)
            throw new AppException(413, "Artifact archive exceeds the size limit.");
        foreach (var entry in archive.Entries)
            if (entry.FullName.StartsWith('/') || entry.FullName.Contains('\\') || entry.FullName.Contains(':') ||
                entry.FullName.Split('/').Any(segment => segment is ".." or ".") || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new AppException(400, "Artifact archive contains unsafe paths.");
        var output = target == "web" ? "site/index.html" : "app-debug.apk";
        if (!archive.Entries.Any(entry => entry.FullName == output && entry.Length > 0))
            throw new AppException(400, "Build did not produce the required output.");
    }
}