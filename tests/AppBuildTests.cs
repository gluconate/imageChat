using ImageChat;
using Azure;
using Azure.Identity;
using Microsoft.Extensions.Configuration;
using System.IO.Compression;
using System.Text.Json;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.DataProtection;
using Xunit;

namespace ImageChat.Tests;

public sealed class AppBuildTests
{
    [Fact]
    public void AppModelsDefaultToSolWithoutChangingChatOrLegacyWork()
    {
        var chat = new ChatModelOptions { ApiKey = "test-key", Deployment = "legacy-chat" };
        var models = new AppBuildModelCatalog(new(), chat);
        Assert.Equal("gpt-6.1-sol", models.Resolve(null).Deployment);
        Assert.Equal("gpt-6-astra", models.ResolveQueued("gpt-6-astra").Deployment);
        Assert.Throws<AppException>(() => models.Resolve("gpt-5.6-sol"));
        Assert.Equal(new[] { "gpt-6.1-sol", "gpt-6-astra" }, models.Statuses().Select(model => model.Id));
        Assert.Equal(ChatModelOptions.ModelId, models.Resolve(ChatModelOptions.ModelId).Deployment);
        Assert.Equal(chat.Deployment, models.ResolveQueued(null).Deployment);
        Assert.Equal(2048, chat.MaxOutputTokens);
        Assert.Equal(32768, models.Resolve(null).MaxOutputTokens);
        Assert.Equal(180, chat.TimeoutSeconds);
        Assert.Equal(480, new AppBuildOptions().ModelTimeoutSeconds);
        Assert.Throws<AppException>(() => models.Resolve("https://untrusted.example"));
        Assert.Equal(2, models.Statuses().Length);
    }

    [Fact]
    public void BoundModelConnectionsKeepAstraEndpointAndCredentialsIndependentFromDefaultSol()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Foundry:Chat:Endpoint"] = "https://sol.example/openai/v1/responses",
            ["Foundry:Chat:Deployment"] = "gpt-6.1-sol",
            ["Foundry:Chat:ApiKey"] = "sol-test-key",
            ["AppBuild:ModelConnections:gpt-6-astra:Endpoint"] = "https://new-astra.example/openai/v1/responses",
            ["AppBuild:ModelConnections:gpt-6-astra:Deployment"] = "astra-custom",
            ["AppBuild:ModelConnections:gpt-6-astra:ApiKey"] = "astra-test-key"
        }).Build();
        var chat = configuration.GetSection("Foundry:Chat").Get<ChatModelOptions>()!;
        var options = configuration.GetSection("AppBuild").Get<AppBuildOptions>()!;
        var catalog = new AppBuildModelCatalog(options, chat);
        var sol = catalog.Resolve(null);
        var astra = catalog.Resolve("gpt-6-astra");
        Assert.Equal("gpt-6.1-sol", sol.Deployment);
        Assert.Equal("https://sol.example/openai/v1/responses", sol.RequestUri().AbsoluteUri);
        Assert.Equal("sol-test-key", sol.ApiKey);
        Assert.Equal("astra-custom", astra.Deployment);
        Assert.Equal("https://new-astra.example/openai/v1/responses", astra.RequestUri().AbsoluteUri);
        Assert.Equal("astra-test-key", astra.ApiKey);
        Assert.All(catalog.Statuses(), status => Assert.True(status.Configured));
        Assert.Equal(1000000, astra.MaxContextCharacters);
        Assert.Equal(256000, sol.MaxContextCharacters);
        Assert.Equal(2048, chat.MaxOutputTokens);
    }

    [Fact]
    public void AstraBuildContextDefaultsToOneMillionCharactersWithoutChangingChatOrSol()
    {
        var chat = new ChatModelOptions { ApiKey = "chat-key" };
        var astra = new ChatModelOptions { ApiKey = "astra-key", Deployment = "custom-astra-deployment" };
        var options = new AppBuildOptions();
        options.ModelConnections["gpt-6-astra"] = astra;
        var catalog = new AppBuildModelCatalog(options, chat);
        var resolved = catalog.Resolve("gpt-6-astra");
        Assert.Equal(1000000, resolved.MaxPromptCharacters);
        Assert.Equal(1000000, resolved.MaxContextCharacters);
        Assert.Null(resolved.ConfigurationError());
        Assert.Equal(256000, catalog.Resolve(null).MaxPromptCharacters);
        Assert.Equal(256000, catalog.Resolve(null).MaxContextCharacters);
        Assert.Equal(64000, chat.MaxPromptCharacters);
        Assert.Equal(256000, chat.MaxContextCharacters);
        Assert.Equal(64000, astra.MaxPromptCharacters);
        Assert.Equal(256000, astra.MaxContextCharacters);
        options.AstraMaxContextCharacters = 500000;
        Assert.Equal(500000, catalog.Resolve("gpt-6-astra").MaxPromptCharacters);
        Assert.Equal(500000, catalog.Resolve("gpt-6-astra").MaxContextCharacters);
    }

    [Theory]
    [InlineData(255999)]
    [InlineData(1000001)]
    public void InvalidAstraContextIsRejectedBeforeModelUse(int characters)
    {
        var options = new AppBuildOptions { AstraMaxContextCharacters = characters };
        Assert.Equal(503, Assert.Throws<AppException>(() => new AppBuildModelCatalog(options, new() { ApiKey = "test" }).Resolve(null)).StatusCode);
    }

    [Theory]
    [InlineData(1024)]
    [InlineData(16384)]
    [InlineData(65536)]
    public void BuildOutputBudgetIsConfigurableWithoutMutatingConnections(int tokens)
    {
        var chat = new ChatModelOptions { ApiKey = "chat-key" };
        var astra = new ChatModelOptions { ApiKey = "astra-key", Deployment = "astra-custom", MaxOutputTokens = 2048 };
        var options = new AppBuildOptions { MaxOutputTokens = tokens };
        options.ModelConnections["gpt-6-astra"] = astra;
        var catalog = new AppBuildModelCatalog(options, chat);
        Assert.Equal(tokens, catalog.Resolve(null).MaxOutputTokens);
        Assert.Equal(tokens, catalog.Resolve("gpt-6-astra").MaxOutputTokens);
        Assert.Equal(tokens, catalog.ResolveQueued(null).MaxOutputTokens);
        Assert.Equal(2048, chat.MaxOutputTokens);
        Assert.Equal(2048, astra.MaxOutputTokens);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1023)]
    [InlineData(65537)]
    public void InvalidBuildOutputBudgetIsRejectedBeforeModelUse(int tokens)
    {
        var options = new AppBuildOptions { Enabled = true, SandboxJobId = "/test", SandboxImage = "test", MaxOutputTokens = tokens };
        Assert.Contains("output tokens", options.ConfigurationError());
        Assert.Equal(503, Assert.Throws<AppException>(() => new AppBuildModelCatalog(options, new() { ApiKey = "test" }).Resolve(null)).StatusCode);
    }

    [Theory]
    [InlineData(29)]
    [InlineData(601)]
    public void InvalidBuildModelTimeoutIsRejectedBeforeModelUse(int seconds)
    {
        var options = new AppBuildOptions { Enabled = true, SandboxJobId = "/test", SandboxImage = "test", ModelTimeoutSeconds = seconds };
        Assert.Contains("model timeout", options.ConfigurationError());
        Assert.Equal(503, Assert.Throws<AppException>(() => new AppBuildModelCatalog(options, new() { ApiKey = "test" }).Resolve(null)).StatusCode);
    }

    [Theory]
    [InlineData("gpt-6.1-sol")]
    public void UnavailableDefaultDoesNotFallBackAndCanUseIndependentConnection(string id)
    {
        var options = new AppBuildOptions { UnavailableModels = [id] };
        var chat = new ChatModelOptions { ApiKey = "test-key" };
        var catalog = new AppBuildModelCatalog(options, chat);
        Assert.False(catalog.Statuses().Single(model => model.Id == id).Configured);
        Assert.Equal(503, Assert.Throws<AppException>(() => catalog.Resolve(id)).StatusCode);
        Assert.Equal(503, Assert.Throws<AppException>(() => catalog.Resolve(null)).StatusCode);
        Assert.Equal("gpt-6-astra", catalog.Resolve("gpt-6-astra").Deployment);
        options.UnavailableModels = [];
        options.ModelConnections[id] = new ChatModelOptions { Deployment = "astra-custom", Endpoint = "https://astra.example", ApiKey = "separate-test-key" };
        Assert.Equal("astra-custom", catalog.Resolve(id).Deployment);
        Assert.Equal("https://astra.example", catalog.Resolve(id).Endpoint);
        Assert.Equal("test-key", chat.ApiKey);
    }

    [Theory]
    [InlineData("../secret")]
    [InlineData("/index.html")]
    [InlineData("src/../../index.html")]
    [InlineData("src\\index.js")]
    [InlineData("package.json")]
    [InlineData("vite.config.js")]
    [InlineData("src/.env")]
    [InlineData("src/main.js:stream")]
    public void ModelCannotEscapeSourceOrChangeBuildConfiguration(string path) =>
        Assert.Throws<AppException>(() => AppBuildRules.Path(path, "web"));

    [Fact]
    public void FollowupPreservesUnmodifiedFiles()
    {
        var files = AppBuildRules.Apply("web", [new("index.html", "old"), new("src/main.js", "kept")],
            new("Changed page", [new("index.html", "new")]));
        Assert.Equal("new", files.Single(file => file.Path == "index.html").Content);
        Assert.Equal("kept", files.Single(file => file.Path == "src/main.js").Content);
    }

    [Fact]
    public void MissingEntrypointAndCaseCollisionsAreRejected()
    {
        Assert.Throws<AppException>(() => AppBuildRules.Apply("web", [], new("No entry", [])));
        Assert.Throws<AppException>(() => AppBuildRules.Apply("web", [],
            new("Duplicate", [new("index.html", "one"), new("index.html", "two")])));
    }

    [Fact]
    public void AndroidCannotModifyPermissionsOrBuildScripts()
    {
        AppBuildRules.Path("app/src/main/java/com/frame/generated/MainActivity.java", "android");
        AppBuildRules.Path("app/src/main/res/values/strings.xml", "android");
        AppBuildRules.Path("app/src/main/res/drawable/ic_launcher_foreground.xml", "android");
        AppBuildRules.Path("app/src/main/res/mipmap-anydpi-v26/ic_launcher.xml", "android");
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/src/main/res/drawable/icon.png", "android"));
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/build.gradle", "android"));
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/src/main/AndroidManifest.xml", "android"));
    }

    [Fact]
    public void AndroidFollowupPreservesCustomNameAndIcon()
    {
        var branding = new List<ProjectFile>
        {
            new("app/src/main/java/com/frame/generated/MainActivity.java", "original"),
            new("app/src/main/res/values/strings.xml", "<resources><string name=\"app_name\">Orbit &amp; Notes</string></resources>"),
            new("app/src/main/res/drawable/ic_launcher_foreground.xml", "<vector />"),
            new("app/src/main/res/mipmap-anydpi-v26/ic_launcher.xml", "<adaptive-icon />")
        };
        var updated = AppBuildRules.Apply("android", branding, new("Update activity", [new(branding[0].Path, "updated")]));
        Assert.All(branding.Skip(1), file => Assert.Contains(file, updated));
        var renamed = AppBuildRules.Apply("android", updated, new("Rename app", [new(branding[1].Path, "<resources><string name=\"app_name\">My Notes</string></resources>")]));
        Assert.Equal(4, renamed.Count);
        Assert.Contains("My Notes", renamed.Single(file => file.Path == branding[1].Path).Content);
        Assert.Contains(branding[2], renamed);
    }

    [Theory]
    [InlineData("../outside.txt")]
    [InlineData("/absolute.txt")]
    [InlineData("site\\outside.txt")]
    [InlineData("site/file:stream")]
    public void UnsafeArtifactArchivesAreRejected(string path)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("site/index.html").Open())) writer.Write("<h1>App</h1>");
            using (var writer = new StreamWriter(archive.CreateEntry(path).Open())) writer.Write("Invalid entry");
        }
        Assert.Throws<AppException>(() => AzureBuildSandbox.ValidateArchive(buffer.ToArray(), "web"));
    }

    [Fact]
    public void OversizeSourceIsRejectedBeforeAnyBuild()
    {
        Assert.Throws<AppException>(() => AppBuildRules.Apply("web", [], new("Large project",
            [new("index.html", new string('a', AppBuildRules.MaxSourceBytes + 1))])));
    }
}

public sealed class CloudAppBuildTests : IDisposable
{
    private readonly AzureStorage storage;
    public CloudAppBuildTests()
    {
        storage = new AzureStorage(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Storage:ConnectionString"] = "UseDevelopmentStorage=true",
            ["Storage:ResourceSuffix"] = Guid.NewGuid().ToString("N")
        }).Build(), new DefaultAzureCredential());
        storage.Initialize();
    }

    [CloudFact]
    public async Task GenerationFailuresPersistDiagnosticsWithoutPrivateOutputOrAutomaticRetry()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Diagnostics", "web"));
        var build = store.Submit(project.Id, "owner", new("private-prompt-marker"));
        var generator = new FakeGenerator { Failure = new AppException(502, "private-provider-body-marker", "output_limit", outputCharacters: 12001) };
        var sandbox = new FakeSandbox();
        var logger = new BuildLogger();
        await new AppBuildWorker(storage, _ => generator, sandbox, new(), logger).ProcessOneAsync(default);
        var row = store.Row("b" + build.Id)!;
        Assert.Equal("generation", row.GetString("FailureStage"));
        Assert.Equal("output_limit", row.GetString("FailureCode"));
        Assert.Equal(12001, row.GetInt32("OutputCharacters"));
        Assert.Equal(1, row.GetInt32("Attempt"));
        Assert.NotNull(row.GetString("CompletedAt"));
        Assert.Equal(1, generator.Calls);
        Assert.Empty(sandbox.LastFiles);
        var saved = Assert.Single(store.Get(project.Id, "owner").Builds);
        Assert.Contains("[generation/output_limit]", saved.Error);
        Assert.DoesNotContain("private-provider-body-marker", saved.Error);
        var logs = string.Join("\n", logger.Messages);
        Assert.Contains(build.Id, logs);
        Assert.Contains("output_limit", logs);
        Assert.DoesNotContain("private-provider-body-marker", logs);
        Assert.DoesNotContain("private-prompt-marker", logs);
        Assert.False(await new AppBuildWorker(storage, generator, sandbox, new()).ProcessOneAsync(default));
    }

    [CloudFact]
    public async Task SandboxTimeoutIsDistinguishedFromModelFailures()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Sandbox timeout", "web"));
        var build = store.Submit(project.Id, "owner", new("Make a counter"));
        await new AppBuildWorker(storage, new FakeGenerator(), new FakeSandbox { Failure = new OperationCanceledException("private-sas-marker") }, new()).ProcessOneAsync(default);
        var row = store.Row("b" + build.Id)!;
        Assert.Equal("sandbox", row.GetString("FailureStage"));
        Assert.Equal("timeout", row.GetString("FailureCode"));
        var saved = Assert.Single(store.Get(project.Id, "owner").Builds);
        Assert.Contains("[sandbox/timeout]", saved.Error);
        Assert.DoesNotContain("private-sas-marker", saved.Error);
    }

    [CloudFact]
    public async Task ProviderRejectionRetainsOnlyStatusAndSafeMessage()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Provider failure", "web"));
        var build = store.Submit(project.Id, "owner", new("Make a counter"));
        await new AppBuildWorker(storage, new FakeGenerator { Failure = new AppException(502, "private-url-key-marker", "provider_http", 404) }, new FakeSandbox(), new()).ProcessOneAsync(default);
        var row = store.Row("b" + build.Id)!;
        Assert.Equal(404, row.GetInt32("UpstreamStatus"));
        Assert.Equal("provider_http", row.GetString("FailureCode"));
        Assert.Contains("deployment was not found", store.Get(project.Id, "owner").Builds[0].Error);
        Assert.DoesNotContain("private-url-key-marker", store.Get(project.Id, "owner").Builds[0].Error);
    }

    [CloudFact]
    public void DailyQuotaRejectsBeforeCreatingWork()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("quota-owner", new("Quota check", "web"));
        storage.Table.AddEntity(new Azure.Data.Tables.TableEntity("projects", "quotaquota-owner" + DateTimeOffset.UtcNow.ToString("yyyyMMdd"))
        {
            ["Count"] = 10
        });
        Assert.Equal(429, Assert.Throws<AppException>(() => store.Submit(project.Id, "quota-owner", new("Make a page"))).StatusCode);
        var saved = store.Get(project.Id, "quota-owner");
        Assert.Empty(saved.Builds);
        Assert.Null(saved.ActiveBuild);
    }

    [CloudFact]
    public async Task ProjectApiQueuesWorkAndEnforcesOwnershipAndAttachmentDownloads()
    {
        await using var local = new ApiTests.AppFactory();
        using var factory = local.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<AppBuildOptions>();
            services.AddSingleton(new AppBuildOptions { Enabled = true, SandboxJobId = "/test/job", SandboxImage = "test:local" });
            services.AddSingleton(new AppProjectStore(storage));
            services.RemoveAll<ChatModelOptions>();
            services.AddSingleton(new ChatModelOptions { ApiKey = "test-key" });
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/projects")).StatusCode);
        var users = factory.Services.GetRequiredService<UserStore>();
        users.Create("project-user", "Project-user-password-123!", "user");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "project-user", password = "Project-user-password-123!" })).EnsureSuccessStatusCode();
        var status = (await client.GetFromJsonAsync<JsonElement>("/api/projects/status"));
        Assert.Equal("gpt-6.1-sol", status.GetProperty("defaultModel").GetString());
        Assert.Equal(2, status.GetProperty("models").GetArrayLength());
        var created = await client.PostAsJsonAsync("/api/projects", new AppProjectInput("API project", "web"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await created.Content.ReadFromJsonAsync<AppProjectView>())!;
        var invalid = await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new AppBuildInput("Make a counter", Model: "unapproved-model"));
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var accepted = await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new AppBuildInput("Make a counter"));
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Equal("gpt-6.1-sol", (await accepted.Content.ReadFromJsonAsync<AppBuildView>())!.Model);
        string? workerModel = null;
        await new AppBuildWorker(storage, model => { workerModel = model; return new FakeGenerator(); }, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal("gpt-6.1-sol", workerModel);
        var saved = (await client.GetFromJsonAsync<AppProjectView>($"/api/projects/{project.Id}"))!;
        var build = Assert.Single(saved.Builds);
        var asset = Assert.Single(build.Assets);
        var download = await client.GetAsync($"/api/projects/{project.Id}/builds/{build.Id}/assets/{asset.Id}");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal("application/octet-stream", download.Content.Headers.ContentType!.MediaType);
        var foreign = new AppProjectStore(storage).Create("different-owner", new("Private", "web"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{foreign.Id}")).StatusCode);
        var assetPath = $"/api/projects/{project.Id}/builds/{build.Id}/assets/{asset.Id}";
        using var anonymous = factory.CreateClient();
        anonymous.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.DeleteAsync(assetPath)).StatusCode);
        client.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.DeleteAsync(assetPath)).StatusCode);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/projects/{foreign.Id}/builds/{build.Id}/assets/{asset.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(assetPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(assetPath)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync(assetPath)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<AppProjectView>($"/api/projects/{project.Id}"))!.Builds[0].Assets);
    }

    [CloudFact]
    public void AssetDeletionPreservesOtherDownloadsHistoryAndFollowupSource()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Asset deletion", "android"));
        var build = store.Submit(project.Id, "owner", new("Make an app"));
        var source = new List<ProjectFile> { new("app/src/main/java/com/frame/generated/MainActivity.java", "saved source") };
        store.SaveSource(project.Id, build.Id, source);
        var apk = store.SaveAsset(project.Id, build.Id, "app-debug.apk", [1, 2], "application/vnd.android.package-archive");
        var archive = store.SaveAsset(project.Id, build.Id, "android-apk-and-source.zip", [3, 4], "application/zip");
        store.Complete(build.Id, "Completed app", [apk, archive], null);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.DeleteAsset(project.Id, build.Id, apk.Id, "other")).StatusCode);
        var otherProject = store.Create("owner", new("Other", "android"));
        Assert.Equal(404, Assert.Throws<AppException>(() => store.DeleteAsset(otherProject.Id, build.Id, apk.Id, "owner")).StatusCode);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.DeleteAsset(project.Id, build.Id, "source.json", "owner")).StatusCode);
        store.DeleteAsset(project.Id, build.Id, apk.Id, "owner");
        Assert.False(storage.Work.GetBlobClient(store.BlobName(project.Id, build.Id, apk.Id)).Exists().Value);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, build.Id, apk.Id, "owner")).StatusCode);
        var saved = Assert.Single(store.Get(project.Id, "owner").Builds);
        Assert.Equal("completed", saved.Status);
        Assert.Equal("Completed app", saved.Summary);
        Assert.Equal(archive.Id, Assert.Single(saved.Assets).Id);
        using (var download = store.Download(project.Id, build.Id, archive.Id, "owner").Content)
            Assert.Equal(2, download.Length);
        store.DeleteAsset(project.Id, build.Id, archive.Id, "owner");
        Assert.Empty(store.Get(project.Id, "owner").Builds[0].Assets);
        Assert.Equal(source, store.Source(project.Id, build.Id));
        Assert.Equal(build.Id, store.Project(project.Id).GetString("Latest"));
        Assert.Empty(storage.Rows("assetdelete", "projects"));
        var followup = store.Submit(project.Id, "owner", new("Change the app", build.Id));
        Assert.Equal(build.Id, store.Row("b" + followup.Id)!.GetString("Parent"));
    }

    [CloudFact]
    public void AssetDeletionRejectsActiveBuilds()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Active build", "web"));
        var original = store.Submit(project.Id, "owner", new("Make a page"));
        var asset = store.SaveAsset(project.Id, original.Id, "website.zip", [1], "application/zip");
        store.Complete(original.Id, "Done", [asset], null);
        var active = store.Submit(project.Id, "owner", new("Change it", original.Id));
        foreach (var state in new[] { "queued", "generating", "building" })
        {
            store.Stage(active.Id, state);
            Assert.Equal(409, Assert.Throws<AppException>(() => store.DeleteAsset(project.Id, original.Id, asset.Id, "owner")).StatusCode);
        }
        Assert.True(storage.Work.GetBlobClient(store.BlobName(project.Id, original.Id, asset.Id)).Exists().Value);
    }

    [CloudFact]
    public void AssetDeletionRecoversBlobCleanupAfterStorageFailure()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Recover deletion", "web"));
        var build = store.Submit(project.Id, "owner", new("Make a page"));
        var asset = store.SaveAsset(project.Id, build.Id, "website.zip", [1], "application/zip");
        store.Complete(build.Id, "Done", [asset], null);
        var blob = storage.Work.GetBlobClient(store.BlobName(project.Id, build.Id, asset.Id));
        var lease = Azure.Storage.Blobs.Specialized.SpecializedBlobExtensions.GetBlobLeaseClient(blob);
        lease.Acquire(TimeSpan.FromSeconds(-1));
        store.DeleteAsset(project.Id, build.Id, asset.Id, "owner");
        Assert.Empty(store.Get(project.Id, "owner").Builds[0].Assets);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, build.Id, asset.Id, "owner")).StatusCode);
        Assert.True(blob.Exists().Value);
        Assert.Single(storage.Rows("assetdelete", "projects"));
        lease.Release();
        store.Recover();
        store.Recover();
        Assert.False(blob.Exists().Value);
        Assert.Empty(storage.Rows("assetdelete", "projects"));
    }

    [CloudFact]
    public async Task FailedBuildRetryPreservesHistoryAndSelectedModelAndIsIdempotent()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Retry project", "web"));
        var original = store.Submit(project.Id, "owner", new("Make a task list"));
        store.Complete(original.Id, null, [], "Interrupted before completion");
        var retry = store.Retry(project.Id, original.Id, "owner", new(Model: ChatModelOptions.ModelId));
        Assert.NotEqual(original.Id, retry.Id);
        Assert.Equal(original.Prompt, retry.Prompt);
        Assert.Equal(original.Id, retry.RetryOf);
        Assert.Equal(ChatModelOptions.ModelId, retry.Model);
        Assert.Equal(retry.Id, store.Retry(project.Id, original.Id, "owner", new(Model: ChatModelOptions.ModelId)).Id);
        Assert.Equal(2, store.Get(project.Id, "owner").Builds.Count);
        var failed = store.Get(project.Id, "owner").Builds.Single(build => build.Id == original.Id);
        Assert.Equal("failed", failed.Status);
        Assert.Equal(retry.Id, failed.RetriedBy);
        var quota = storage.Find("quotaowner" + DateTimeOffset.UtcNow.ToString("yyyyMMdd"), "projects")!;
        Assert.Equal(2, quota.GetInt32("Count"));
        string? usedModel = null;
        var worker = new AppBuildWorker(storage, model => { usedModel = model; return new FakeGenerator(); }, new FakeSandbox(), new());
        await worker.ProcessOneAsync(default);
        await worker.ProcessOneAsync(default);
        Assert.Equal(ChatModelOptions.ModelId, usedModel);
        Assert.Equal(retry.Id, store.Retry(project.Id, original.Id, "owner", new()).Id);
        Assert.Equal(2, store.Get(project.Id, "owner").Builds.Count);
    }

    [CloudFact]
    public void RetryRequiresOwnerFailedStateAndAvailableQuota()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Retry checks", "web"));
        var original = store.Submit(project.Id, "owner", new("Make a task list"));
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Retry(project.Id, original.Id, "other", new())).StatusCode);
        Assert.Equal(409, Assert.Throws<AppException>(() => store.Retry(project.Id, original.Id, "owner", new())).StatusCode);
        var otherProject = store.Create("owner", new("Other project", "web"));
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Retry(otherProject.Id, original.Id, "owner", new())).StatusCode);
        store.Complete(original.Id, null, [], "Failed");
        var quota = storage.Find("quotaowner" + DateTimeOffset.UtcNow.ToString("yyyyMMdd"), "projects")!;
        quota["Count"] = 10;
        storage.Table.UpdateEntity(quota, quota.ETag, Azure.Data.Tables.TableUpdateMode.Replace);
        Assert.Equal(429, Assert.Throws<AppException>(() => store.Retry(project.Id, original.Id, "owner", new())).StatusCode);
        Assert.Single(store.Get(project.Id, "owner").Builds);
        Assert.Null(store.Get(project.Id, "owner").Builds[0].RetriedBy);
    }

    [CloudFact]
    public async Task RetryApiRejectsUnknownModelsAndReturnsQueuedAttempt()
    {
        await using var local = new ApiTests.AppFactory();
        using var factory = local.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<AppBuildOptions>();
            services.AddSingleton(new AppBuildOptions { Enabled = true, SandboxJobId = "/test/job", SandboxImage = "test:local" });
            services.AddSingleton(new AppProjectStore(storage));
            services.RemoveAll<ChatModelOptions>();
            services.AddSingleton(new ChatModelOptions { ApiKey = "test-key" });
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var users = factory.Services.GetRequiredService<UserStore>();
        var user = users.Create("retry-user", "Project-retry-password-123!", "user");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = "Project-retry-password-123!" })).EnsureSuccessStatusCode();
        var store = new AppProjectStore(storage);
        var project = store.Create(user.Id, new("Retry API", "web"));
        var original = store.Submit(project.Id, user.Id, new("Create a timer"));
        store.Complete(original.Id, null, [], "Failed");
        var path = $"/api/projects/{project.Id}/builds/{original.Id}/retry";
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync(path, new AppBuildRetryInput(Model: "unapproved"))).StatusCode);
        var first = await client.PostAsJsonAsync(path, new AppBuildRetryInput());
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var retry = (await first.Content.ReadFromJsonAsync<AppBuildView>())!;
        Assert.Equal("gpt-6.1-sol", retry.Model);
        Assert.Equal(retry.Id, (await (await client.PostAsJsonAsync(path, new AppBuildRetryInput())).Content.ReadFromJsonAsync<AppBuildView>())!.Id);
        Assert.Equal("failed", store.Get(project.Id, user.Id).Builds.Single(build => build.Id == original.Id).Status);
    }

    [CloudFact]
    public async Task BuildsPersistAndFollowupsReuseSourceWithoutCrossUserDownloads()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Counter", "web"));
        var first = store.Submit(project.Id, "owner", new("Make a counter"));
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Get(project.Id, "other")).StatusCode);
        Assert.Equal(409, Assert.Throws<AppException>(() => store.Delete(project.Id, "owner")).StatusCode);
        var sandbox = new FakeSandbox();
        var generator = new FakeGenerator();
        var worker = new AppBuildWorker(storage, generator, sandbox, new());
        await worker.ProcessOneAsync(default);
        var saved = store.Get(project.Id, "owner");
        var build = Assert.Single(saved.Builds);
        Assert.Equal("completed", build.Status);
        var asset = Assert.Single(build.Assets);
        using (var download = store.Download(project.Id, first.Id, asset.Id, "owner").Content)
            Assert.True(download.Length > 0);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, first.Id, asset.Id, "other")).StatusCode);
        storage.BuildQueue.SendMessage(first.Id);
        await worker.ProcessOneAsync(default);
        Assert.Equal(1, generator.Calls);
        Assert.Equal(409, Assert.Throws<AppException>(() => store.Submit(project.Id, "owner", new("Stale request"))).StatusCode);
        generator.Followup = true;
        store.Submit(project.Id, "owner", new("Change the color", first.Id));
        await worker.ProcessOneAsync(default);
        Assert.Contains("index.html", generator.LastPrompt);
        Assert.Contains("Make a counter", generator.LastPrompt);
        Assert.Equal(2, sandbox.LastFiles.Count);
        Assert.Equal(2, store.Get(project.Id, "owner").Builds.Count);
        store.Delete(project.Id, "owner");
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, first.Id, asset.Id, "owner")).StatusCode);
    }

    [CloudFact]
    public async Task CompilerFailuresAreBoundedAndPreservePreviousOutputs()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Counter", "web"));
        var original = store.Submit(project.Id, "owner", new("Make a counter"));
        var sandbox = new FakeSandbox();
        await new AppBuildWorker(storage, new FakeGenerator(), sandbox, new()).ProcessOneAsync(default);
        store.Submit(project.Id, "owner", new("Change it", original.Id));
        var generator = new FakeGenerator();
        sandbox.Fail = true;
        await new AppBuildWorker(storage, generator, sandbox, new()).ProcessOneAsync(default);
        Assert.Equal(3, generator.Calls);
        var saved = store.Get(project.Id, "owner");
        Assert.Null(saved.ActiveBuild);
        Assert.Single(saved.Builds, build => build.Status == "completed");
        Assert.Single(saved.Builds, build => build.Status == "failed");
    }

    [CloudFact]
    public async Task DispatcherRecoversUnpublishedWorkAndDoesNotRetryStartedModelCalls()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Counter", "web"));
        var build = store.Submit(project.Id, "owner", new("Make a counter"));
        storage.BuildQueue.ClearMessages();
        var row = store.Row("b" + build.Id)!;
        row.Remove("PublishedAt");
        storage.Table.UpdateEntity(row, row.ETag, Azure.Data.Tables.TableUpdateMode.Replace);
        store.Recover();
        var generator = new FakeGenerator();
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal(1, generator.Calls);
        var next = store.Submit(project.Id, "owner", new("Change it", build.Id));
        row = store.Row("b" + next.Id)!;
        row["State"] = "generating";
        row["StartedAt"] = DateTimeOffset.UtcNow.AddHours(-1);
        storage.Table.UpdateEntity(row, row.ETag, Azure.Data.Tables.TableUpdateMode.Replace);
        store.Recover();
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal(1, generator.Calls);
        Assert.Equal("failed", store.Get(project.Id, "owner").Builds[0].Status);
    }

    [CloudFact]
    public async Task QueuedFollowupWaitsForHeadAndUsesItsSuccessfulSource()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Queued followups", "web"));
        var first = store.Submit(project.Id, "owner", new("Make a counter"));
        var next = store.Submit(project.Id, "owner", new("Change the color"));
        Assert.Equal(first.Id, store.Get(project.Id, "owner").ActiveBuild);
        Assert.Null(store.Start(next.Id));
        Assert.Equal(1, storage.BuildQueue.GetProperties().Value.ApproximateMessagesCount);
        var generator = new FakeGenerator();
        var sandbox = new FakeSandbox();
        var worker = new AppBuildWorker(storage, generator, sandbox, new());
        await worker.ProcessOneAsync(default);
        Assert.Equal(next.Id, store.Get(project.Id, "owner").ActiveBuild);
        generator.Followup = true;
        await worker.ProcessOneAsync(default);
        Assert.Equal(first.Id, store.Row("b" + next.Id)!.GetString("Parent"));
        Assert.Contains("Make a counter", generator.LastPrompt);
        Assert.Contains("index.html", generator.LastPrompt);
        Assert.Contains("32768 output tokens", generator.LastPrompt);
        Assert.DoesNotContain("6000 output tokens", generator.LastPrompt);
        Assert.Equal(2, sandbox.LastFiles.Count);
        Assert.All(store.Get(project.Id, "owner").Builds, build => Assert.Equal("completed", build.Status));
        Assert.Null(store.Get(project.Id, "owner").ActiveBuild);
    }

    [CloudFact]
    public async Task QueuedHeadOrFollowupCanBeCancelledWithoutStartingItsModel()
    {
        var store = new AppProjectStore(storage);
        foreach (var cancelHead in new[] { true, false })
        {
            var owner = "owner-" + cancelHead;
            var project = store.Create(owner, new("Cancel queue", "web"));
            var first = store.Submit(project.Id, owner, new("First request"));
            var second = store.Submit(project.Id, owner, new("Second request"));
            var cancelled = cancelHead ? first : second;
            var remaining = cancelHead ? second : first;
            Assert.Equal("cancelled", store.Cancel(project.Id, cancelled.Id, owner).Status);
            Assert.Equal("cancelled", store.Cancel(project.Id, cancelled.Id, owner).Status);
            Assert.Equal(remaining.Id, store.Get(project.Id, owner).ActiveBuild);
            var generator = new FakeGenerator();
            var worker = new AppBuildWorker(storage, generator, new FakeSandbox(), new());
            while (await worker.ProcessOneAsync(default)) { }
            Assert.Equal(1, generator.Calls);
            Assert.Equal("cancelled", store.Get(project.Id, owner).Builds.Single(build => build.Id == cancelled.Id).Status);
            Assert.Equal("completed", store.Get(project.Id, owner).Builds.Single(build => build.Id == remaining.Id).Status);
            Assert.Null(store.Get(project.Id, owner).ActiveBuild);
            Assert.Equal(2, store.Row("quota" + owner + DateTimeOffset.UtcNow.ToString("yyyyMMdd"))!.GetInt32("Count"));
        }
    }

    [CloudFact]
    public async Task RunningGenerationAndSandboxObserveCancellationBeforeQueueAdvances()
    {
        var store = new AppProjectStore(storage);
        foreach (var stage in new[] { "generation", "sandbox" })
        {
            var owner = "owner-" + stage;
            var project = store.Create(owner, new("Running cancellation", "web"));
            var build = store.Submit(project.Id, owner, new("Make a counter"));
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task Hold(CancellationToken token)
            {
                started.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
            }
            var generator = new FakeGenerator { BeforeResponse = stage == "generation" ? Hold : null };
            var sandbox = new FakeSandbox { BeforeResult = stage == "sandbox" ? Hold : null };
            var processing = new AppBuildWorker(storage, generator, sandbox, new()).ProcessOneAsync(default);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var next = store.Submit(project.Id, owner, new("Add a color"));
            Assert.Equal("cancelling", store.Cancel(project.Id, build.Id, owner).Status);
            Assert.Equal("cancelling", store.Cancel(project.Id, build.Id, owner).Status);
            Assert.Equal(build.Id, store.Get(project.Id, owner).ActiveBuild);
            Assert.Null(store.Start(next.Id));
            await processing.WaitAsync(TimeSpan.FromSeconds(15));
            Assert.True(cancelled.Task.IsCompletedSuccessfully);
            Assert.Equal("cancelled", store.Get(project.Id, owner).Builds.Single(item => item.Id == build.Id).Status);
            Assert.Empty(store.Get(project.Id, owner).Builds.Single(item => item.Id == build.Id).Assets);
            Assert.Equal(next.Id, store.Get(project.Id, owner).ActiveBuild);
            Assert.Equal("", store.Project(project.Id).GetString("Latest"));
            var followup = new FakeGenerator();
            await new AppBuildWorker(storage, followup, new FakeSandbox(), new()).ProcessOneAsync(default);
            Assert.Equal(1, followup.Calls);
            Assert.Equal("completed", store.Get(project.Id, owner).Builds.Single(item => item.Id == next.Id).Status);
        }
    }

    [CloudFact]
    public void CancellationWinsPublicationRaceAndRecoveryAdvancesInterruptedQueue()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Publication cancellation", "web"));
        var first = store.Submit(project.Id, "owner", new("Make a page"));
        Assert.NotNull(store.Start(first.Id));
        store.SaveSource(project.Id, first.Id, [new("index.html", "not published")]);
        var asset = store.SaveAsset(project.Id, first.Id, "site.zip", [1], "application/zip");
        Assert.Equal("cancelling", store.Cancel(project.Id, first.Id, "owner").Status);
        Assert.False(store.Complete(first.Id, "Must not publish", [asset], null));
        Assert.False(store.Complete(first.Id, "Late duplicate", [asset], null));
        Assert.Equal("", store.Project(project.Id).GetString("Latest"));
        Assert.Empty(storage.Work.GetBlobs(Azure.Storage.Blobs.Models.BlobTraits.None, Azure.Storage.Blobs.Models.BlobStates.None, $"projects/{project.Id}/{first.Id}/", default));
        var next = store.Submit(project.Id, "owner", new("Try a different page"));
        Assert.NotNull(store.Start(next.Id));
        store.Cancel(project.Id, next.Id, "owner");
        var row = store.Row("b" + next.Id)!;
        row["StartedAt"] = DateTimeOffset.UtcNow.AddHours(-1);
        storage.Table.UpdateEntity(row, row.ETag, Azure.Data.Tables.TableUpdateMode.Replace);
        store.Recover();
        Assert.Equal("cancelled", store.Get(project.Id, "owner").Builds.Single(build => build.Id == next.Id).Status);
        Assert.Null(store.Get(project.Id, "owner").ActiveBuild);
    }

    [CloudFact]
    public async Task FailedPredecessorKeepsLastSuccessfulSourceForQueuedFollowup()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Failed predecessor", "web"));
        var previousId = Guid.NewGuid().ToString("N");
        storage.Table.AddEntity(new Azure.Data.Tables.TableEntity("projects", "b" + previousId)
        {
            ["ProjectId"] = project.Id, ["State"] = "completed", ["Prompt"] = "Original request", ["Summary"] = "Original source",
            ["CreatedAt"] = DateTimeOffset.UtcNow.AddDays(-1).ToString("O"), ["Assets"] = "[]"
        });
        store.SaveSource(project.Id, previousId, [new("index.html", "original source")]);
        var head = store.Project(project.Id);
        head["Latest"] = previousId;
        head["Count"] = 1;
        storage.Table.UpdateEntity(head, head.ETag, Azure.Data.Tables.TableUpdateMode.Replace);
        var failed = store.Submit(project.Id, "owner", new("Broken request", previousId));
        var next = store.Submit(project.Id, "owner", new("Add a color", previousId));
        storage.BuildQueue.ClearMessages();
        store.Complete(failed.Id, null, [], "Failed");
        var generator = new FakeGenerator { Followup = true };
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal(previousId, store.Row("b" + next.Id)!.GetString("Parent"));
        Assert.Contains("original source", generator.LastPrompt);
        Assert.DoesNotContain("Broken request", generator.LastPrompt);
        Assert.Equal("completed", store.Get(project.Id, "owner").Builds.Single(build => build.Id == next.Id).Status);
    }

    [CloudFact]
    public async Task ConcurrentCompletionAndQueuedCancellationDoNotLoseProjectHead()
    {
        var store = new AppProjectStore(storage);
        for (var iteration = 0; iteration < 3; iteration++)
        {
            var owner = "owner-" + iteration;
            var project = store.Create(owner, new("Queue race", "web"));
            var first = store.Submit(project.Id, owner, new("First request"));
            var next = store.Submit(project.Id, owner, new("Next request"));
            Assert.NotNull(store.Start(first.Id));
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var completing = Task.Run(async () => { await start.Task; store.Complete(first.Id, "Done", [], null); });
            var cancelling = Task.Run(async () => { await start.Task; store.Cancel(project.Id, next.Id, owner); });
            start.SetResult();
            await Task.WhenAll(completing, cancelling);
            var saved = store.Get(project.Id, owner);
            Assert.Null(saved.ActiveBuild);
            Assert.Equal(first.Id, store.Project(project.Id).GetString("Latest"));
            Assert.Equal("completed", saved.Builds.Single(build => build.Id == first.Id).Status);
            Assert.Equal("cancelled", saved.Builds.Single(build => build.Id == next.Id).Status);
        }
    }

    [CloudFact]
    public async Task FollowupApiAcceptsNewWorkWhileExistingBuildIsRunning()
    {
        await using var local = new ApiTests.AppFactory();
        using var factory = local.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<AppBuildOptions>();
            services.AddSingleton(new AppBuildOptions { Enabled = true, SandboxJobId = "/test/job", SandboxImage = "test:local" });
            services.AddSingleton(new AppProjectStore(storage));
            services.RemoveAll<ChatModelOptions>();
            services.AddSingleton(new ChatModelOptions { ApiKey = "test-key" });
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var user = factory.Services.GetRequiredService<UserStore>().Create("queue-user", "Queue-user-password-123!", "user");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = "Queue-user-password-123!" })).EnsureSuccessStatusCode();
        var store = new AppProjectStore(storage);
        var project = store.Create(user.Id, new("Queue API", "web"));
        var first = store.Submit(project.Id, user.Id, new("Make a page"));
        Assert.NotNull(store.Start(first.Id));
        var response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new AppBuildInput("Change the color"));
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var followup = (await response.Content.ReadFromJsonAsync<AppBuildView>())!;
        Assert.Equal("queued", followup.Status);
        Assert.Equal("gpt-6.1-sol", followup.Model);
        Assert.Equal(first.Id, store.Get(project.Id, user.Id).ActiveBuild);
        Assert.Equal(429, Assert.Throws<AppException>(() => store.Submit(project.Id, user.Id, new("Excess request"))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds/{followup.Id}/cancel", new { })).StatusCode);
        Assert.Equal(first.Id, store.Get(project.Id, user.Id).ActiveBuild);
    }

    [CloudFact]
    public async Task CancelApiEnforcesOwnershipAndRequestHeaderForQueuedAndRunningBuilds()
    {
        await using var local = new ApiTests.AppFactory();
        using var factory = local.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(new AppProjectStore(storage))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var users = factory.Services.GetRequiredService<UserStore>();
        var user = users.Create("cancel-user", "Cancel-user-password-123!", "user");
        var store = new AppProjectStore(storage);
        var project = store.Create(user.Id, new("Cancel API", "web"));
        var first = store.Submit(project.Id, user.Id, new("Make a page"));
        var path = $"/api/projects/{project.Id}/builds/{first.Id}/cancel";
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        (await client.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = "Cancel-user-password-123!" })).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var foreign = store.Create("other-owner", new("Other project", "web"));
        var foreignBuild = store.Submit(foreign.Id, "other-owner", new("Private request"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/projects/{foreign.Id}/builds/{foreignBuild.Id}/cancel", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds/{foreignBuild.Id}/cancel", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        var running = store.Submit(project.Id, user.Id, new("Make another page"));
        Assert.NotNull(store.Start(running.Id));
        Assert.Equal(HttpStatusCode.Accepted, (await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds/{running.Id}/cancel", new { })).StatusCode);
        store.Complete(running.Id, null, [], null);
        store.Complete(foreignBuild.Id, "Done", [], null);
        Assert.Equal(409, Assert.Throws<AppException>(() => store.Cancel(foreign.Id, foreignBuild.Id, "other-owner")).StatusCode);
    }

    [CloudFact]
    public async Task WebsitePreviewUsesScopedExpiringAccessAndRevokesDeletedAssets()
    {
        await using var local = new ApiTests.AppFactory();
        using var factory = local.WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(new AppProjectStore(storage))));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var user = factory.Services.GetRequiredService<UserStore>().Create("preview-user", "Preview-user-password-123!", "user");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = "Preview-user-password-123!" })).EnsureSuccessStatusCode();
        var owner = user.Id;
        var store = new AppProjectStore(storage);
        var project = store.Create(owner, new("Preview", "web"));
        var build = store.Submit(project.Id, owner, new("Make a website"));
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            using (var writer = new StreamWriter(archive.CreateEntry("site/index.html").Open())) writer.Write("<script type=module src=./assets/main.js></script><h1>Website</h1>");
            using (var writer = new StreamWriter(archive.CreateEntry("site/assets/main.js").Open())) writer.Write("document.querySelector('h1').textContent='Interactive website';");
            using (var writer = new StreamWriter(archive.CreateEntry("source/private.json").Open())) writer.Write("private source");
            using (var writer = new StreamWriter(archive.CreateEntry("build.log").Open())) writer.Write("private log");
            using (var writer = new StreamWriter(archive.CreateEntry("site/huge.js").Open())) writer.Write(new string('x', 8 * 1024 * 1024 + 1));
            var symlink = archive.CreateEntry("site/link.js");
            symlink.ExternalAttributes = 0xa000 << 16;
            using (var writer = new StreamWriter(symlink.Open())) writer.Write("../source/private.json");
        }
        var asset = store.SaveAsset(project.Id, build.Id, "website-and-source.zip", buffer.ToArray(), "application/zip");
        store.Complete(build.Id, "Website", [asset], null);
        var path = $"/api/projects/{project.Id}/builds/{build.Id}/assets/{asset.Id}/preview";
        using var anonymous = factory.CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        anonymous.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsJsonAsync(path, new { })).StatusCode);
        client.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(path, new { })).StatusCode);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var other = store.Create("other-owner", new("Other", "web"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"/api/projects/{other.Id}/builds/{build.Id}/assets/{asset.Id}/preview", new { })).StatusCode);
        var response = await client.PostAsJsonAsync(path, new { });
        response.EnsureSuccessStatusCode();
        var link = (await response.Content.ReadFromJsonAsync<WebsitePreview.Link>())!;
        Assert.InRange(link.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(14), DateTimeOffset.UtcNow.AddMinutes(16));
        var page = await anonymous.GetAsync(link.Url);
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/html", page.Content.Headers.ContentType!.MediaType);
        var policy = Assert.Single(page.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("sandbox allow-scripts;", policy);
        Assert.DoesNotContain("allow-same-origin", policy);
        Assert.Contains("frame-ancestors 'self'", policy);
        Assert.Contains("form-action 'none'", policy);
        Assert.Equal("*", Assert.Single(page.Headers.GetValues("Access-Control-Allow-Origin")));
        Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        var root = link.Url[..^"index.html".Length];
        Assert.Equal(HttpStatusCode.OK, (await anonymous.GetAsync(root + "assets/main.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(root + "source/private.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(root + "build.log")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await anonymous.GetAsync(root + "huge.js")).StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await anonymous.GetAsync(root + "link.js")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(root + "assets%2f..%2f..%2fsource%2fprivate.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/preview/invalid/index.html")).StatusCode);
        var protector = factory.Services.GetRequiredService<Microsoft.AspNetCore.DataProtection.IDataProtectionProvider>()
            .CreateProtector("ImageChat.WebsitePreview.v1").ToTimeLimitedDataProtector();
        var expired = protector.Protect(JsonSerializer.Serialize(new { ProjectId = project.Id, BuildId = build.Id, AssetId = asset.Id, Owner = owner }), DateTimeOffset.UtcNow.AddSeconds(-1));
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/preview/{expired}/index.html")).StatusCode);
        store.DeleteAsset(project.Id, build.Id, asset.Id, owner);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Url)).StatusCode);
        var android = store.Create(owner, new("Android", "android"));
        var androidBuild = store.Submit(android.Id, owner, new("Make an app"));
        var androidAsset = store.SaveAsset(android.Id, androidBuild.Id, "android.zip", buffer.ToArray(), "application/zip");
        store.Complete(androidBuild.Id, "App", [androidAsset], null);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"/api/projects/{android.Id}/builds/{androidBuild.Id}/assets/{androidAsset.Id}/preview", new { })).StatusCode);
    }

    [CloudFact]
    public async Task ImageInputsPersistAcrossQueueAndRetriesWithoutCrossOwnerAccess()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Reference image", "web"));
        var build = store.Submit(project.Id, "owner", new(""), new(CoreTests.Png, "untrusted/type"));
        Assert.Equal(AppBuildRules.ImageOnlyPrompt, build.Prompt);
        Assert.NotNull(build.ImageUrl);
        Assert.Equal(CoreTests.Png, new AppProjectStore(storage).Reference(project.Id, build.Id, "owner")!.Bytes);
        Assert.Equal("image/png", store.Reference(project.Id, build.Id, "owner")!.ContentType);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Reference(project.Id, build.Id, "other")).StatusCode);
        var generator = new FakeGenerator { Failure = new AppException(502, "Test failure") };
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal(CoreTests.Png, Assert.Single(generator.LastImages).Bytes);
        Assert.Equal(400, Assert.Throws<AppException>(() => store.Retry(project.Id, build.Id, "owner", new(), supportsImages: false)).StatusCode);
        var retry = store.Retry(project.Id, build.Id, "owner", new());
        Assert.NotNull(retry.ImageUrl);
        Assert.NotEqual(build.ImageUrl, retry.ImageUrl);
        Assert.Equal(retry.Id, store.Retry(project.Id, build.Id, "owner", new()).Id);
        generator.Failure = null;
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal(CoreTests.Png, Assert.Single(generator.LastImages).Bytes);
        store.Delete(project.Id, "owner");
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Reference(project.Id, build.Id, "owner")).StatusCode);
        Assert.False(storage.Work.GetBlobClient(store.BlobName(project.Id, retry.Id, "reference")).Exists().Value);
    }

    [CloudFact]
    public async Task QueuedImagesStayWithTheirOwnRequestAndReachEveryRepairAttempt()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Queued references", "web"));
        var first = store.Submit(project.Id, "owner", new("First design"), new(CoreTests.Png, "image/png"));
        byte[] jpeg = [255, 216, 255, 224, 0];
        var next = store.Submit(project.Id, "owner", new("Different design"), new(jpeg, "image/jpeg"));
        var generator = new FakeGenerator();
        var sandbox = new FakeSandbox { Fail = true };
        var worker = new AppBuildWorker(storage, generator, sandbox, new());
        await worker.ProcessOneAsync(default);
        Assert.Equal(3, generator.ImageInputs.Count);
        Assert.All(generator.ImageInputs, images => Assert.Equal(CoreTests.Png, Assert.Single(images).Bytes));
        sandbox.Fail = false;
        await worker.ProcessOneAsync(default);
        Assert.Equal(jpeg, Assert.Single(generator.LastImages).Bytes);
        Assert.Equal("completed", store.Get(project.Id, "owner").Builds.Single(build => build.Id == next.Id).Status);
        Assert.Equal(CoreTests.Png, store.Reference(project.Id, first.Id, "owner")!.Bytes);
    }

    [CloudFact]
    public void CancelledBuildKeepsReferenceButCleansPartialOutputs()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Cancelled reference", "web"));
        var build = store.Submit(project.Id, "owner", new("Use this design"), new(CoreTests.Png, "image/png"));
        Assert.NotNull(store.Start(build.Id));
        store.SaveSource(project.Id, build.Id, [new("index.html", "partial")]);
        store.Cancel(project.Id, build.Id, "owner");
        store.Complete(build.Id, null, [], null);
        Assert.Equal(CoreTests.Png, store.Reference(project.Id, build.Id, "owner")!.Bytes);
        Assert.False(storage.Work.GetBlobClient(store.BlobName(project.Id, build.Id, "source.json")).Exists().Value);
        Assert.NotNull(store.Get(project.Id, "owner").Builds[0].ImageUrl);
    }

    [CloudFact]
    public async Task ImageBuildApiValidatesUploadsCapabilitiesAndPrivateImageRoute()
    {
        await using var local = new ApiTests.AppFactory();
        var options = new AppBuildOptions { Enabled = true, SandboxJobId = "/test/job", SandboxImage = "fixture" };
        options.ModelConnections["gpt-6.1-sol"] = new ChatModelOptions { ApiKey = "test-key", SupportsImages = false };
        using var factory = local.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.RemoveAll<AppBuildOptions>(); services.AddSingleton(options);
            services.AddSingleton(new AppProjectStore(storage));
            services.RemoveAll<ChatModelOptions>(); services.AddSingleton(new ChatModelOptions { ApiKey = "test-key" });
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var user = factory.Services.GetRequiredService<UserStore>().Create("image-user", "Image-user-password-123!", "user");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = user.Username, password = "Image-user-password-123!" })).EnsureSuccessStatusCode();
        var store = new AppProjectStore(storage);
        var project = store.Create(user.Id, new("Image API", "web"));
        var path = $"/api/projects/{project.Id}/builds";
        static MultipartFormDataContent Form(byte[] bytes, string model = "gpt-6-astra", int count = 1)
        {
            var form = new MultipartFormDataContent();
            form.Add(new StringContent(""), "prompt");
            form.Add(new StringContent(model), "model");
            for (var index = 0; index < count; index++) form.Add(new ByteArrayContent(bytes), "image", "untrusted.svg");
            return form;
        }
        using (var invalid = Form([1, 2, 3])) Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path, invalid)).StatusCode);
        using (var invalid = Form(CoreTests.Png, count: 2)) Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path, invalid)).StatusCode);
        using (var invalid = Form(new byte[InputRules.MaxImageBytes + 1])) Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path, invalid)).StatusCode);
        using (var unsupported = Form(CoreTests.Png, "gpt-6.1-sol")) Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(path, unsupported)).StatusCode);
        Assert.Empty(store.Get(project.Id, user.Id).Builds);
        Assert.Empty(storage.Rows("inputupload", "projects"));
        client.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        using (var guarded = Form(CoreTests.Png)) Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync(path, guarded)).StatusCode);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        using var upload = Form(CoreTests.Png);
        var response = await client.PostAsync(path, upload);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var build = (await response.Content.ReadFromJsonAsync<AppBuildView>())!;
        Assert.Equal(AppBuildRules.ImageOnlyPrompt, build.Prompt);
        var image = await client.GetAsync(build.ImageUrl);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType!.MediaType);
        Assert.Equal("no-store", image.Headers.CacheControl!.ToString());
        Assert.Equal(CoreTests.Png, await image.Content.ReadAsByteArrayAsync());
        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(build.ImageUrl)).StatusCode);
        var other = store.Create("other-owner", new("Other project", "web"));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/projects/{other.Id}/builds/{build.Id}/image")).StatusCode);
        var generator = new FakeGenerator();
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Equal(CoreTests.Png, Assert.Single(generator.LastImages).Bytes);
        var text = await client.PostAsJsonAsync(path, new AppBuildInput("Text follow-up", build.Id));
        Assert.Equal(HttpStatusCode.Accepted, text.StatusCode);
        await new AppBuildWorker(storage, generator, new FakeSandbox(), new()).ProcessOneAsync(default);
        Assert.Empty(generator.LastImages);
    }

    [CloudFact]
    public void InterruptedImageUploadCleanupPreservesCommittedBuildReferences()
    {
        var store = new AppProjectStore(storage);
        var project = store.Create("owner", new("Upload recovery", "web"));
        var build = store.Submit(project.Id, "owner", new("Use this image"), new(CoreTests.Png, "image/png"));
        var committed = store.Row("inputupload" + build.Id)!;
        committed["Expires"] = DateTimeOffset.UtcNow.AddMinutes(-1);
        storage.Table.UpdateEntity(committed, committed.ETag, Azure.Data.Tables.TableUpdateMode.Replace);
        var orphanId = Guid.NewGuid().ToString("N");
        var orphan = storage.Work.GetBlobClient(store.BlobName(project.Id, orphanId, "reference"));
        orphan.Upload(new BinaryData(CoreTests.Png));
        storage.Table.AddEntity(new Azure.Data.Tables.TableEntity("projects", "inputupload" + orphanId)
        {
            ["ProjectId"] = project.Id, ["BuildId"] = orphanId, ["Expires"] = DateTimeOffset.UtcNow.AddMinutes(-1)
        });
        store.Recover();
        store.Recover();
        Assert.False(orphan.Exists().Value);
        Assert.Equal(CoreTests.Png, store.Reference(project.Id, build.Id, "owner")!.Bytes);
        Assert.Empty(storage.Rows("inputupload", "projects"));
    }

    private sealed class FakeGenerator : ITextChatGenerator
    {
        public int Calls;
        public Exception? Failure;
        public bool Followup;
        public Func<CancellationToken, Task>? BeforeResponse;
        public string LastPrompt = "";
        public IReadOnlyList<ImageData> LastImages = [];
        public List<IReadOnlyList<ImageData>> ImageInputs = [];
        public async IAsyncEnumerable<TextChatEvent> GenerateAsync(TextChatInput input,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Calls++;
            LastImages = input.Messages[0].Images ?? [];
            ImageInputs.Add(LastImages);
            if (Failure != null) throw Failure;
            LastPrompt = input.Messages[0].Text;
            if (BeforeResponse != null) await BeforeResponse(cancellationToken);
            await Task.Yield();
            yield return new("completed", JsonSerializer.Serialize(new ProjectPatch("Built counter", Followup
                ? [new("src/style.css", "body { color: green; }")]
                : [new("index.html", "<h1>Counter</h1>")]), AppBuildRules.Json));
        }
    }

    private sealed class FakeSandbox : IAppBuildSandbox
    {
        public bool Fail;
        public Exception? Failure;
        public List<ProjectFile> LastFiles = [];
        public Func<CancellationToken, Task>? BeforeResult;
        public async Task<SandboxResult> BuildAsync(string projectId, string buildId, int attempt, string target, List<ProjectFile> files, CancellationToken cancellationToken)
        {
            LastFiles = files;
            if (Failure != null) throw Failure;
            if (BeforeResult != null) await BeforeResult(cancellationToken);
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            using (var writer = new StreamWriter(archive.CreateEntry("site/index.html").Open())) writer.Write("<h1>Counter</h1>");
            return new SandboxResult(!Fail, Fail ? "Syntax error in generated source" : "Build passed", Fail ? null : buffer.ToArray());
        }
    }

    private sealed class BuildLogger : ILogger<AppBuildWorker>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Assert.Null(exception);
            Messages.Add(formatter(state, exception));
        }
    }

    public void Dispose()
    {
        storage.BuildQueue.DeleteIfExists();
        storage.Queue.DeleteIfExists();
        storage.Images.DeleteIfExists();
        storage.Work.DeleteIfExists();
        storage.Keys.DeleteIfExists();
        storage.Table.Delete();
    }
}