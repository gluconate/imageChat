using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ImageChat;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace VmPortal.Tests;

public sealed class ApiTests
{
    [Fact]
    public async Task GenerateAppIsHomeAndOnlyAdminsCanChangeChatImagesAccess()
    {
        await using var factory = new PortalFactory("web");
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var member = factory.CreateClient(new() { AllowAutoRedirect = false });
        var users = factory.Services.GetRequiredService<UserStore>();
        var password = Guid.NewGuid().ToString("N");
        users.Bootstrap("featureadmin", password);
        var account = users.Create("featuremember", password, "user");
        Assert.True(account.ChatImagesAllowed); // An account written without an override.
        Assert.Equal("/login", (await anonymous.GetAsync("/")).Headers.Location?.OriginalString);
        Assert.Equal("/login", (await anonymous.GetAsync("/chat")).Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/chats")).StatusCode);
        foreach (var (client, username) in new[] { (admin, "featureadmin"), (member, "featuremember") })
        {
            client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
            (await client.PostAsJsonAsync("/api/auth/login", new { username, password })).EnsureSuccessStatusCode();
            var home = await client.GetAsync("/");
            Assert.Equal(HttpStatusCode.Redirect, home.StatusCode);
            Assert.Equal("/apps", home.Headers.Location?.OriginalString);
            Assert.Contains("Generate app", await client.GetStringAsync("/apps"));
        }
        Assert.Contains("Chat &amp; Images", await member.GetStringAsync("/chat"));
        Assert.Equal("/chat", (await member.GetAsync("/index.html")).Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync("/Pages/chat.html")).StatusCode);
        var chat = await member.PostAsJsonAsync("/api/chats", new { });
        Assert.Equal(HttpStatusCode.Created, chat.StatusCode);
        var id = (await chat.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var accountPath = $"/api/admin/users/{account.Id}";
        var disabled = new { role = "user", enabled = true, chatImagesAllowed = false };
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync(accountPath, disabled)).StatusCode);
        Assert.False((await (await admin.PutAsJsonAsync(accountPath, disabled)).Content.ReadFromJsonAsync<UserView>())!.ChatImagesAllowed);
        var session = await member.GetFromJsonAsync<JsonElement>("/api/auth/session");
        Assert.True(session.GetProperty("authenticated").GetBoolean());
        Assert.False(session.GetProperty("user").GetProperty("chatImagesAllowed").GetBoolean());
        var deniedPage = await member.GetAsync("/CHAT/");
        Assert.Equal(HttpStatusCode.Redirect, deniedPage.StatusCode);
        Assert.Equal("/apps", deniedPage.Headers.Location?.OriginalString);
        Assert.Contains("id=\"chat-images-link\" href=\"/chat\" hidden", await member.GetStringAsync("/apps"));
        foreach (var path in new[] { "/api/chats", $"/api/chats/{id}", "/api/status", "/API/IMAGES/any" })
            Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync($"/api/chats/{id}/text-messages", new { prompt = "hello" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync($"/api/chats/{id}/messages", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.DeleteAsync($"/api/chats/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync("/api/projects/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await member.PostAsJsonAsync("/api/projects", new { title = "Apps only", target = "web" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/chat")).StatusCode);

        var unchanged = await admin.PutAsJsonAsync(accountPath, new { role = "user", enabled = true });
        Assert.False((await unchanged.Content.ReadFromJsonAsync<UserView>())!.ChatImagesAllowed);
        var newAccount = await admin.PostAsJsonAsync("/api/admin/users", new { username = "appsonlynew", password, role = "user", chatImagesAllowed = false });
        Assert.Equal(HttpStatusCode.Created, newAccount.StatusCode);
        Assert.False((await newAccount.Content.ReadFromJsonAsync<UserView>())!.ChatImagesAllowed);
        var restored = await admin.PutAsJsonAsync(accountPath, new { role = "user", enabled = true, chatImagesAllowed = true });
        Assert.True((await restored.Content.ReadFromJsonAsync<UserView>())!.ChatImagesAllowed);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync("/chat")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync($"/api/chats/{id}")).StatusCode);
    }

    [Fact]
    public async Task AssetShareLinksExposeOnlySelectedDownloadAndCanBeRevoked()
    {
        await using var factory = new PortalFactory("web");
        using var owner = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var other = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false });
        var users = factory.Services.GetRequiredService<UserStore>();
        var password = Guid.NewGuid().ToString("N");
        users.Bootstrap("shareadmin", password);
        var account = users.Create("shareowner", password, "user");
        users.Create("otherowner", password, "user");
        owner.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        other.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        (await owner.PostAsJsonAsync("/api/auth/login", new { username = "shareowner", password })).EnsureSuccessStatusCode();
        (await other.PostAsJsonAsync("/api/auth/login", new { username = "otherowner", password })).EnsureSuccessStatusCode();
        var store = factory.Services.GetRequiredService<AppProjectStore>();
        var project = store.Create(account.Id, new("Private project title", "web"));
        var build = store.Submit(project.Id, account.Id, new("Private build prompt"));
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("site/index.html").Open())) writer.Write("<h1>Shared app</h1>");
        store.Complete(store.ClaimNext()!, new("Private summary", []), [], bytes.ToArray(), null);
        var asset = store.Get(project.Id, account.Id).Builds.Single().Assets.Single();
        var assetPath = $"/api/projects/{project.Id}/builds/{build.Id}/assets/{asset.Id}";
        var path = assetPath + "/share";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(path, new { })).StatusCode);
        owner.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(path, new { })).StatusCode);
        owner.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        var result = await owner.PostAsJsonAsync(path, new { });
        result.EnsureSuccessStatusCode();
        var link = (await result.Content.ReadFromJsonAsync<AssetShareLink>())!;
        var page = await anonymous.GetAsync(link.Url);
        page.EnsureSuccessStatusCode();
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains(asset.Name, html);
        Assert.DoesNotContain("Private project title", html);
        Assert.DoesNotContain("Private build prompt", html);
        Assert.DoesNotContain(account.Id, html);
        Assert.Equal("no-store", page.Headers.CacheControl!.ToString());
        Assert.Contains("no-referrer", page.Headers.GetValues("Referrer-Policy"));
        Assert.Contains("noindex", page.Headers.GetValues("X-Robots-Tag").Single());
        var download = await anonymous.GetAsync(link.Url + "/download");
        download.EnsureSuccessStatusCode();
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        Assert.Equal(bytes.ToArray(), await download.Content.ReadAsByteArrayAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(assetPath)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync($"/api/projects/{project.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync("/share/not-a-token")).StatusCode);
        users.Update(account.Id, "user", false);
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Url)).StatusCode);
        users.Update(account.Id, "user", true);
        (await owner.PostAsJsonAsync("/api/auth/login", new { username = "shareowner", password })).EnsureSuccessStatusCode();
        (await owner.DeleteAsync(path)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Url + "/download")).StatusCode);
        link = (await (await owner.PostAsJsonAsync(path, new { })).Content.ReadFromJsonAsync<AssetShareLink>())!;
        factory.Clock.Now = link.ExpiresAt;
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Url)).StatusCode);
        (await owner.PostAsJsonAsync("/api/auth/login", new { username = "shareowner", password })).EnsureSuccessStatusCode();
        link = (await (await owner.PostAsJsonAsync(path, new { })).Content.ReadFromJsonAsync<AssetShareLink>())!;
        (await owner.DeleteAsync($"/api/projects/{project.Id}")).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Url)).StatusCode);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QuestionsAnswerWithoutCompilerCallsAndRemainInBuildContext(bool image)
    {
        await using var factory = new PortalFactory("web");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var users = factory.Services.GetRequiredService<UserStore>();
        var password = Guid.NewGuid().ToString("N");
        var account = users.Bootstrap("discussowner", password);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "discussowner", password })).EnsureSuccessStatusCode();
        var project = (await (await client.PostAsJsonAsync("/api/projects", new { title = "Discussion", target = "web" })).Content.ReadFromJsonAsync<AppProjectView>())!;
        async Task<AppBuildView> Complete(HttpResponseMessage response)
        {
            Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
            var turn = (await response.Content.ReadFromJsonAsync<AppBuildView>())!;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                var current = (await client.GetFromJsonAsync<AppProjectView>($"/api/projects/{project.Id}", deadline.Token))!.Builds.Single(item => item.Id == turn.Id);
                if (current.Status == "completed") return current;
                Assert.DoesNotContain(current.Status, new[] { "failed", "cancelled" });
                await Task.Delay(50, deadline.Token);
            }
        }
        var build = await Complete(await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Build an app" }));
        Assert.Equal(1, factory.Sandbox.Calls);
        factory.Services.GetRequiredService<AppProjectStore>().SetDailyLimit(account.Id, 0);
        HttpResponseMessage response;
        if (image)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("question"), "mode"); form.Add(new StringContent(build.Id), "expectedBuild");
            form.Add(new ByteArrayContent([255, 216, 255, 224]), "image", "reference.jpg");
            response = await client.PostAsync($"/api/projects/{project.Id}/builds", form);
        }
        else response = await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Explain it without edits", expectedBuild = build.Id, mode = "question" });
        var question = await Complete(response);
        Assert.Equal("question", question.Mode); Assert.Empty(question.Assets);
        Assert.Contains("Discussion answer", question.Summary);
        Assert.Equal(1, factory.Sandbox.Calls);
        Assert.Contains("reference-source-marker", factory.ModelRequests.Last());
        var quota = (await client.GetFromJsonAsync<AppBuildQuota>("/api/projects/quota"))!;
        Assert.Equal(1, quota.Used); Assert.Equal(1, quota.QuestionsUsed);
        factory.Clock.Now = factory.Clock.Now.AddMinutes(1);
        factory.Services.GetRequiredService<AppProjectStore>().SetDailyLimit(account.Id, 10);
        await Complete(await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Apply the discussed change", expectedBuild = build.Id, mode = "build" }));
        Assert.Equal(2, factory.Sandbox.Calls);
        Assert.Contains("Discussion answer", factory.ModelRequests.Last());
        Assert.Equal(3, (await client.GetFromJsonAsync<AppProjectView>($"/api/projects/{project.Id}"))!.Builds.Count);
    }
    [Fact]
    public async Task OnlyAdministratorsCanChangeQuotasAndLimitsApplyToUserSubmissions()
    {
        await using var factory = new PortalFactory("web");
        using var admin = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var user = factory.CreateClient(new() { AllowAutoRedirect = false });
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false });
        var users = factory.Services.GetRequiredService<UserStore>();
        var password = Guid.NewGuid().ToString("N");
        var administrator = users.Bootstrap("quotaadmin", password);
        var account = users.Create("quotauser", password, "user");
        var path = $"/api/admin/users/{account.Id}/app-quota";
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/projects/quota")).StatusCode);
        admin.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        user.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        (await admin.PostAsJsonAsync("/api/auth/login", new { username = "quotaadmin", password })).EnsureSuccessStatusCode();
        (await user.PostAsJsonAsync("/api/auth/login", new { username = "quotauser", password })).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.Forbidden, (await user.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PutAsJsonAsync(path, new { dailyLimit = 999 })).StatusCode);
        admin.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PutAsJsonAsync(path, new { dailyLimit = 1 })).StatusCode);
        admin.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { dailyLimit = -1 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { dailyLimit = 1001 })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { dailyLimit = "2" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(path, new { dailyLimit = 2, used = 0 })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"/api/admin/users/{Guid.NewGuid():N}/app-quota", new { dailyLimit = 1 })).StatusCode);
        var stamp = users.Find(account.Id)!.SecurityStamp;
        (await admin.PutAsJsonAsync(path, new { dailyLimit = 1 })).EnsureSuccessStatusCode();
        Assert.Equal(stamp, users.Find(account.Id)!.SecurityStamp);
        var ownQuota = (await user.GetFromJsonAsync<AppBuildQuota>($"/api/projects/quota?owner={administrator.Id}"))!;
        Assert.Equal(1, ownQuota.DailyLimit);
        Assert.Equal(10, (await admin.GetFromJsonAsync<AppBuildQuota>("/api/projects/quota"))!.DailyLimit);
        var project = (await (await user.PostAsJsonAsync("/api/projects", new { title = "Quota test", target = "web" })).Content.ReadFromJsonAsync<AppProjectView>())!;
        var submitted = await user.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "First build" });
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var build = (await submitted.Content.ReadFromJsonAsync<AppBuildView>())!;
        Assert.Equal(HttpStatusCode.TooManyRequests, (await user.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Over quota", expectedBuild = build.Id })).StatusCode);
        var increased = await admin.PutAsJsonAsync(path, new { dailyLimit = 2 });
        increased.EnsureSuccessStatusCode();
        var quota = (await increased.Content.ReadFromJsonAsync<AppBuildQuota>())!;
        Assert.Equal(1, quota.Used);
        Assert.Equal(1, quota.Remaining);
        (await user.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Second build", expectedBuild = build.Id })).EnsureSuccessStatusCode();
        (await admin.PutAsJsonAsync(path, new { dailyLimit = 0 })).EnsureSuccessStatusCode();
        Assert.Equal(2, (await user.GetFromJsonAsync<AppBuildQuota>("/api/projects/quota"))!.Used);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await user.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Blocked", expectedBuild = build.Id })).StatusCode);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReferencedSourceReachesModelWithoutLeakingThroughProjectViews(bool imageQuestion)
    {
        await using var factory = new PortalFactory("web");
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        var users = factory.Services.GetRequiredService<UserStore>();
        var password = Guid.NewGuid().ToString("N");
        users.Bootstrap("referenceowner", password);
        users.Create("otheruser", password, "user");
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "referenceowner", password })).EnsureSuccessStatusCode();
        async Task<AppProjectView> Completed(string id)
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            while (true)
            {
                var current = (await client.GetFromJsonAsync<AppProjectView>($"/api/projects/{id}", deadline.Token))!;
                var build = Assert.Single(current.Builds);
                if (build.Status == "completed") return current;
                Assert.DoesNotContain(build.Status, new[] { "failed", "cancelled" });
                await Task.Delay(50, deadline.Token);
            }
        }
        var original = (await (await client.PostAsJsonAsync("/api/projects", new { title = "Reference project", target = "web" })).Content.ReadFromJsonAsync<AppProjectView>())!;
        (await client.PostAsJsonAsync($"/api/projects/{original.Id}/builds", new { prompt = "Generate a source example" })).EnsureSuccessStatusCode();
        original = await Completed(original.Id);
        Assert.True(original.CanReference);
        using var other = factory.CreateClient(new() { AllowAutoRedirect = false });
        other.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        (await other.PostAsJsonAsync("/api/auth/login", new { username = "otheruser", password })).EnsureSuccessStatusCode();
        var foreign = (await (await other.PostAsJsonAsync("/api/projects", new { title = "Other account session", target = "web" })).Content.ReadFromJsonAsync<AppProjectView>())!;
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/projects/{foreign.Id}/builds", new { prompt = $"Use @{{{original.Id}}}", mode = "question" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync($"/api/projects/{foreign.Id}/builds", new { prompt = "Use @\"Reference project\"", mode = "question" })).StatusCode);
        Assert.Equal(0, (await other.GetFromJsonAsync<AppBuildQuota>("/api/projects/quota"))!.QuestionsUsed);
        var input = new { title = "New session", target = "web" };
        var created = await client.PostAsJsonAsync("/api/projects", input);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.DoesNotContain("reference-source-marker", await created.Content.ReadAsStringAsync());
        var child = (await created.Content.ReadFromJsonAsync<AppProjectView>())!;
        Assert.Empty(child.References!);
        Assert.DoesNotContain("reference-source-marker", await client.GetStringAsync("/api/projects"));
        HttpResponseMessage submitted;
        if (imageQuestion)
        {
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("Explain @\"Reference project\" with this image"), "prompt");
            form.Add(new StringContent("question"), "mode");
            form.Add(new ByteArrayContent([255, 216, 255, 224]), "image", "reference.jpg");
            submitted = await client.PostAsync($"/api/projects/{child.Id}/builds", form);
        }
        else submitted = await client.PostAsJsonAsync($"/api/projects/{child.Id}/builds", new { prompt = "Adapt @\"Reference project\" into a new app" });
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        Assert.DoesNotContain("reference-source-marker", await submitted.Content.ReadAsStringAsync());
        var turn = (await submitted.Content.ReadFromJsonAsync<AppBuildView>())!;
        Assert.Equal(original.Builds[0].Id, Assert.Single(turn.References!).BuildId);
        (await client.DeleteAsync($"/api/projects/{original.Id}")).EnsureSuccessStatusCode();
        await Completed(child.Id);
        Assert.Equal(2, factory.ModelRequests.Count);
        Assert.Contains("reference-source-marker", factory.ModelRequests.Last());
        Assert.Contains("snapshots", factory.ModelRequests.Last());
    }
    [Theory]
    [InlineData("web")]
    [InlineData("windows")]
    [InlineData("android")]
    public async Task NativeWorkflowRequiresLoginAndSupportsGeneratedAssetsAndIsolatedHosting(string target)
    {
        await using var factory = new PortalFactory(target);
        using var client = factory.CreateClient(new() { AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/projects")).StatusCode);
        var users = factory.Services.GetRequiredService<UserStore>();
        var password = Guid.NewGuid().ToString("N");
        users.Bootstrap("testadmin", password);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        (await client.PostAsJsonAsync("/api/auth/login", new { username = "testadmin", password })).EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Remove("X-ImageChat-Request");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync("/api/projects", new { title = "Test", target = "web" })).StatusCode);
        client.DefaultRequestHeaders.Add("X-ImageChat-Request", "1");
        using var status = JsonDocument.Parse(await client.GetStringAsync("/api/projects/status"));
        Assert.Contains("windows", status.RootElement.GetProperty("targets").EnumerateArray().Select(value => value.GetString()));
        var created = await client.PostAsJsonAsync("/api/projects", new { title = "Native roundtrip", target });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var project = (await created.Content.ReadFromJsonAsync<AppProjectView>())!;
        var submitted = await client.PostAsJsonAsync($"/api/projects/{project.Id}/builds", new { prompt = "Build a useful application" });
        Assert.Equal(HttpStatusCode.Accepted, submitted.StatusCode);
        var build = (await submitted.Content.ReadFromJsonAsync<AppBuildView>())!;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        while (true)
        {
            var current = (await client.GetFromJsonAsync<AppProjectView>($"/api/projects/{project.Id}", deadline.Token))!;
            build = Assert.Single(current.Builds);
            if (build.Status == "completed") break;
            Assert.DoesNotContain(build.Status, new[] { "failed", "cancelled" });
            await Task.Delay(50, deadline.Token);
        }
        Assert.Equal(target == "web" ? 1 : 2, build.Assets.Count);
        var asset = build.Assets[0];
        var assetUrl = $"/api/projects/{project.Id}/builds/{build.Id}/assets/{asset.Id}";
        var download = await client.GetAsync(assetUrl);
        Assert.Equal("attachment", download.Content.Headers.ContentDisposition!.DispositionType);
        using (var archive = new ZipArchive(await download.Content.ReadAsStreamAsync())) Assert.NotNull(archive.GetEntry(target switch { "windows" => "app/Software.exe", "android" => "Orbit-Notes.apk", _ => "site/index.html" }));
        var preview = await client.PostAsJsonAsync(assetUrl + "/preview", new { });
        using var anonymous = factory.CreateClient(new() { AllowAutoRedirect = false });
        WebsitePreview.Link? link = null;
        if (target == "web")
        {
            preview.EnsureSuccessStatusCode();
            link = (await preview.Content.ReadFromJsonAsync<WebsitePreview.Link>())!;
            var page = await anonymous.GetAsync(link.Url);
            page.EnsureSuccessStatusCode();
            Assert.Contains("sandbox allow-scripts", page.Headers.GetValues("Content-Security-Policy").Single());
            Assert.DoesNotContain("allow-same-origin", page.Headers.GetValues("Content-Security-Policy").Single());
        }
        else if (target == "windows")
        {
            Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
            var sources = Assert.Single(build.Assets, value => value.Name == "windows-source.zip");
            var sourceDownload = await client.GetAsync($"/api/projects/{project.Id}/builds/{build.Id}/assets/{sources.Id}");
            sourceDownload.EnsureSuccessStatusCode();
            using var zip = new ZipArchive(await sourceDownload.Content.ReadAsStreamAsync());
            Assert.NotNull(zip.GetEntry("src/Program.cs"));
            Assert.NotNull(zip.GetEntry("Software.csproj"));
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, preview.StatusCode);
            var apk = Assert.Single(build.Assets, asset => asset.Name == "Orbit-Notes.apk");
            var apkDownload = await client.GetAsync($"/api/projects/{project.Id}/builds/{build.Id}/assets/{apk.Id}");
            apkDownload.EnsureSuccessStatusCode();
            Assert.Contains("Orbit-Notes.apk", apkDownload.Content.Headers.ContentDisposition!.ToString());
        }
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(assetUrl)).StatusCode);
        (await client.DeleteAsync(assetUrl)).EnsureSuccessStatusCode();
        if (link != null) Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync(link.Url)).StatusCode);
        (await client.DeleteAsync($"/api/projects/{project.Id}")).EnsureSuccessStatusCode();
    }

    private sealed class PortalFactory(string target) : WebApplicationFactory<Program>
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> ModelRequests { get; } = new();
        public FakeSandbox Sandbox { get; } = new();
        public TestClock Clock { get; } = new();
        private readonly string directory = Path.Combine(Path.GetTempPath(), "vm-api-" + Guid.NewGuid().ToString("N"));
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            var root = new DirectoryInfo(AppContext.BaseDirectory);
            while (root != null && !File.Exists(Path.Combine(root.FullName, "VmPortal.csproj"))) root = root.Parent;
            builder.UseContentRoot(root!.FullName);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Storage:Directory"] = directory, ["Storage:Provider"] = "Local",
                ["ReverseProxy:Enabled"] = "false", ["Security:RequireHttps"] = "false"
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<AppPaths>(); services.AddSingleton(new AppPaths(directory));
                services.RemoveAll<AppBuildOptions>();
                services.AddSingleton(new AppBuildOptions { RunnerPath = Path.GetFullPath("test-runner") });
                services.RemoveAll<ChatModelOptions>();
                services.AddSingleton(new ChatModelOptions { Endpoint = "https://example.test", ApiKey = "test-only", Streaming = false });
                services.RemoveAll<IAppBuildSandbox>(); services.AddSingleton<IAppBuildSandbox>(Sandbox);
                services.AddSingleton<TimeProvider>(Clock);
                services.AddHttpClient("build-model").ConfigurePrimaryHttpMessageHandler(() => new FakeModel(target, ModelRequests.Enqueue));
            });
        }
        public override async ValueTask DisposeAsync()
        {
            await base.DisposeAsync();
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
    private sealed class FakeModel(string target, Action<string> record) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var requestBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            record(requestBody);
            if (requestBody.Contains("NOT building or editing it"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { status = "completed", output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = "Discussion answer with a code example, not an applied patch." } } } } }) };
            if (target == "windows") Assert.Contains("Windows 10/11 x64 desktop software", requestBody);
            List<ProjectFile> files = target == "android"
                ? [new("app/src/main/java/com/frame/generated/MainActivity.java", "activity"), new("android-app.json", "{\"applicationId\":\"com.example.orbit\",\"apkFileName\":\"Orbit-Notes.apk\"}")]
                : [new(target == "windows" ? "src/Program.cs" : "index.html", "reference-source-marker")];
            if (target == "android") Assert.Contains("android-app.json", requestBody);
            var patch = JsonSerializer.Serialize(new ProjectPatch("Built locally", files), AppBuildRules.Json);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new { status = "completed", output = new[] { new { type = "message", role = "assistant", content = new[] { new { type = "output_text", text = patch } } } } }) };
        }
    }
    private sealed class FakeSandbox : IAppBuildSandbox
    {
        public int Calls { get; private set; }
        public Task<SandboxResult> BuildAsync(string projectId, string buildId, int attempt, string target, List<ProjectFile> files, CancellationToken cancellationToken)
        {
            Calls++;
            if (target == "windows") return Task.FromResult(new SandboxResult(true, "Built", ProjectTests.WindowsArchive()));
            using var buffer = new MemoryStream();
            using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(archive.CreateEntry(target == "android" ? AndroidAppIdentity.Read(files).ApkFileName : "site/index.html").Open())) writer.Write(files[0].Content);
            return Task.FromResult(new SandboxResult(true, "Built", buffer.ToArray()));
        }
    }
    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}