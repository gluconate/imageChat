using ImageChat;
using System.IO.Compression;
using Microsoft.Data.Sqlite;
using Xunit;

namespace VmPortal.Tests;

public sealed class ProjectTests : IDisposable
{
    private readonly string directory = Path.Combine(Path.GetTempPath(), "frame-vm-tests-" + Guid.NewGuid().ToString("N"));
    private readonly AppProjectStore store;
    public ProjectTests() => store = new(new AppPaths(directory));
    private static byte[] Archive()
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        using (var writer = new StreamWriter(zip.CreateEntry("site/index.html").Open())) writer.Write("<h1>App</h1>");
        return bytes.ToArray();
    }
    [Fact]
    public void LocalQueueSurvivesReopenAndFollowupUsesCompletedSource()
    {
        var project = store.Create("owner", new("Local app", "web"));
        var first = store.Submit(project.Id, "owner", new("First"));
        var next = store.Submit(project.Id, "owner", new("Next"));
        var reopened = new AppProjectStore(new AppPaths(directory));
        var work = reopened.ClaimNext()!;
        Assert.Equal(first.Id, work.BuildId);
        Assert.Null(store.ClaimNext());
        var source = new List<ProjectFile> { new("index.html", "first source") };
        reopened.Complete(work, new("Done", source), source, Archive(), null);
        work = store.ClaimNext()!;
        Assert.Equal(next.Id, work.BuildId);
        Assert.Equal(source, work.Source);
        Assert.Contains("First", work.History);
    }
    [Fact]
    public void CancellationPreservesHistoryAndNeverPublishesPartialArtifacts()
    {
        var project = store.Create("owner", new("Cancel", "web"));
        var first = store.Submit(project.Id, "owner", new("First"));
        var next = store.Submit(project.Id, "owner", new("Next"));
        Assert.Equal("cancelled", store.Cancel(project.Id, next.Id, "owner").Status);
        Assert.Equal("cancelled", store.Cancel(project.Id, next.Id, "owner").Status);
        var work = store.ClaimNext()!;
        Assert.Equal("cancelling", store.Cancel(project.Id, first.Id, "owner").Status);
        store.Complete(work, new("Discard", []), [], Archive(), null);
        Assert.All(store.Get(project.Id, "owner").Builds, build => { Assert.Equal("cancelled", build.Status); Assert.Empty(build.Assets); });
        Assert.Null(store.Get(project.Id, "owner").ActiveBuild);
    }
    [Fact]
    public void AccountsAndArtifactsAreIndependentAndOwnerScoped()
    {
        var project = store.Create("owner", new("Private", "web"));
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Get(project.Id, "other")).StatusCode);
        var build = store.Submit(project.Id, "owner", new("Build"));
        var work = store.ClaimNext()!;
        store.Complete(work, new("Done", []), [], Archive(), null);
        var asset = Assert.Single(store.Get(project.Id, "owner").Builds[0].Assets);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, build.Id, asset.Id, "other")).StatusCode);
        using (var download = store.Download(project.Id, build.Id, asset.Id, "owner").Content) Assert.True(download.Length > 0);
        store.DeleteAsset(project.Id, build.Id, asset.Id, "owner");
        Assert.Empty(store.Get(project.Id, "owner").Builds[0].Assets);
        Assert.Equal("completed", store.Get(project.Id, "owner").Builds[0].Status);
        store.Delete(project.Id, "owner");
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Get(project.Id, "owner")).StatusCode);
    }
    [Fact]
    public void RetryIsIdempotentAndPreservesImage()
    {
        var project = store.Create("owner", new("Retry", "web"));
        byte[] jpeg = [255, 216, 255, 224];
        var first = store.Submit(project.Id, "owner", new(""), new(jpeg, "image/jpeg"));
        var work = store.ClaimNext()!;
        store.Complete(work, null, [], null, "Failed");
        var retry = store.Retry(project.Id, first.Id, "owner", new());
        Assert.Equal(retry.Id, store.Retry(project.Id, first.Id, "owner", new()).Id);
        Assert.Equal(jpeg, store.Reference(project.Id, retry.Id, "owner")!.Bytes);
        Assert.Equal(first.Id, retry.RetryOf);
    }
    [Fact]
    public void StartupRecoveryDoesNotRepeatBillableWork()
    {
        var project = store.Create("owner", new("Recover", "web"));
        var first = store.Submit(project.Id, "owner", new("First"));
        var next = store.Submit(project.Id, "owner", new("Next"));
        store.ClaimNext(); store.RecoverOnStartup();
        Assert.Equal("failed", store.Get(project.Id, "owner").Builds.Single(build => build.Id == first.Id).Status);
        Assert.Equal(next.Id, store.ClaimNext()!.BuildId);
    }
    [Fact]
    public void UnsafeSourceAndArchivesCannotEscapeWorkspace()
    {
        Assert.Throws<AppException>(() => AppBuildRules.Path("../users.json", "web"));
        Assert.Throws<AppException>(() => AppBuildRules.Path("package.json", "web"));
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true)) zip.CreateEntry("../escape");
        Assert.Throws<AppException>(() => BuildArtifacts.Validate(bytes.ToArray(), "web"));
    }
    [Fact]
    public void AndroidBrandingSurvivesFollowupWithoutAllowingManifestChanges()
    {
        var files = new List<ProjectFile>
        {
            new("app/src/main/java/com/frame/generated/MainActivity.java", "activity"),
            new("app/src/main/res/values/strings.xml", "<resources><string name=\"app_name\">Orbit &amp; Notes</string></resources>"),
            new("app/src/main/res/drawable/ic_launcher_foreground.xml", "<vector />"),
            new("app/src/main/res/mipmap-anydpi-v26/ic_launcher.xml", "<adaptive-icon />")
        };
        var updated = AppBuildRules.Apply("android", files, new("Update activity", [new(files[0].Path, "updated")]));
        Assert.All(files.Skip(1), file => Assert.Contains(file, updated));
        AppBuildRules.Path("app/src/main/AndroidManifest.xml", "android");
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/build.gradle", "android"));
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/src/main/res/drawable/icon.png", "android"));
    }
    [Fact]
    public void WindowsSourceSupportsFollowupsButCannotAlterToolchain()
    {
        var files = new List<ProjectFile> { new("src/Program.cs", "entry"), new("src/MainForm.cs", "window"), new("assets/example.json", "{}"), new("README.md", "Application notes") };
        var updated = AppBuildRules.Apply("windows", [], new("Create software", files));
        updated = AppBuildRules.Apply("windows", updated, new("Revise window", [new("src/MainForm.cs", "updated")]));
        Assert.Equal(4, updated.Count);
        Assert.Contains(files[0], updated);
        Assert.Contains(new ProjectFile("src/MainForm.cs", "updated"), updated);
        foreach (var path in new[] { "Software.csproj", "NuGet.Config", "src/Directory.Build.targets", "src/compiler.dll", "assets/run.ps1", "assets/program.exe", "../Program.cs" })
            Assert.Throws<AppException>(() => AppBuildRules.Path(path, "windows"));
        Assert.Throws<AppException>(() => AppBuildRules.Apply("windows", [], new("Missing entry", [new("src/MainForm.cs", "window")])));
        Assert.Throws<AppException>(() => AppBuildRules.Target("linux"));
    }
    internal static byte[] WindowsArchive(bool executable = true)
    {
        using var buffer = new MemoryStream();
        using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            foreach (var name in new[] { "app/Software.exe", "app/assets/data.json", "source/src/Program.cs", "source/Software.csproj", "source/NuGet.Config", "source/app.manifest", "source/BUILD.txt" })
            {
                using var writer = new StreamWriter(zip.CreateEntry(name).Open());
                writer.Write(name.EndsWith(".exe") ? executable ? "MZfixture" : "invalid" : "fixture");
            }
        return buffer.ToArray();
    }
    [Fact]
    public void SoftwarePublishesOwnedPackageAndStandaloneSourceZip()
    {
        var project = store.Create("owner", new("Desktop tool", "windows"));
        var build = store.Submit(project.Id, "owner", new("Create software"));
        var work = store.ClaimNext()!;
        var source = new List<ProjectFile> { new("src/Program.cs", "entry") };
        store.Complete(work, new("Built software", source), source, WindowsArchive(), null);
        var assets = Assert.Single(store.Get(project.Id, "owner").Builds).Assets;
        Assert.Equal(2, assets.Count);
        Assert.Contains(assets, asset => asset.Name == "windows-software-and-source.zip");
        var sources = Assert.Single(assets, asset => asset.Name == "windows-source.zip");
        using (var zip = new ZipArchive(store.Download(project.Id, build.Id, sources.Id, "owner").Content))
        {
            Assert.NotNull(zip.GetEntry("Software.csproj"));
            Assert.NotNull(zip.GetEntry("src/Program.cs"));
            Assert.NotNull(zip.GetEntry("BUILD.txt"));
            Assert.DoesNotContain(zip.Entries, entry => entry.FullName.StartsWith("app/") || entry.FullName.EndsWith(".exe"));
        }
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, build.Id, sources.Id, "other")).StatusCode);
        store.Submit(project.Id, "owner", new("Add a feature", build.Id));
        Assert.Equal(source, store.ClaimNext()!.Source);
    }
    [Fact]
    public void SoftwareRequiresCompleteSourceAndExecutable()
    {
        BuildArtifacts.Validate(WindowsArchive(), "windows");
        Assert.Throws<AppException>(() => BuildArtifacts.Validate(WindowsArchive(false), "windows"));
        Assert.Throws<AppException>(() => BuildArtifacts.Validate(Archive(), "windows"));
        Assert.Equal(128 * 1024 * 1024, AppBuildRules.ArtifactLimit("windows"));
        Assert.Equal(64 * 1024 * 1024, AppBuildRules.ArtifactLimit("web"));
    }
    [Fact]
    public void NewProjectSnapshotsOwnedSourceWithoutImportingItAsWorkingFiles()
    {
        var original = store.Create("owner", new("Reference website", "web"));
        var first = store.Submit(original.Id, "owner", new("Original request"));
        var source = new List<ProjectFile> { new("index.html", "<h1>Reference source</h1>") };
        store.Complete(store.ClaimNext()!, new("Original", source), source, Archive(), null);
        Assert.True(store.Get(original.Id, "owner").CanReference);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Create("other", new("Not allowed", "windows", [original.Id]))).StatusCode);
        Assert.Empty(store.List("other"));
        var child = store.Create("owner", new("Use website ideas in software", "windows", [original.Id]));
        var reference = Assert.Single(child.References!);
        Assert.Equal(first.Id, reference.BuildId);
        store.Delete(original.Id, "owner");
        var reopened = new AppProjectStore(new AppPaths(directory));
        reopened.Submit(child.Id, "owner", new("Adapt its logic"));
        var work = reopened.ClaimNext()!;
        Assert.Empty(work.Source);
        Assert.DoesNotContain("Original request", work.History);
        Assert.Equal(source, Assert.Single(work.References).Files);
        Assert.Equal("web", work.References[0].Target);
    }
    [Fact]
    public void ReferenceSelectionRejectsUnavailableDuplicateAndOversizedSources()
    {
        var original = store.Create("owner", new("Reference", "web"));
        Assert.Equal(409, Assert.Throws<AppException>(() => store.Create("owner", new("Empty", "web", [original.Id]))).StatusCode);
        Assert.Equal(400, Assert.Throws<AppException>(() => store.Create("owner", new("Duplicate", "web", [original.Id, original.Id]))).StatusCode);
        Assert.Equal(400, Assert.Throws<AppException>(() => store.Create("owner", new("Too many", "web", [original.Id, Guid.NewGuid().ToString("N"), Guid.NewGuid().ToString("N")]))).StatusCode);
        store.Submit(original.Id, "owner", new("Large reference"));
        var source = new List<ProjectFile> { new("index.html", new string('x', AppBuildRules.MaxReferenceCharacters)) };
        store.Complete(store.ClaimNext()!, new("Built", source), source, Archive(), null);
        Assert.Equal(413, Assert.Throws<AppException>(() => store.Create("owner", new("Oversized", "web", [original.Id]))).StatusCode);
        Assert.Single(store.List("owner"));
    }
    [Fact]
    public void AndroidIdentityChangesPersistAcrossFollowups()
    {
        var original = new List<ProjectFile> { new("app/src/main/java/com/frame/generated/MainActivity.java", "activity") };
        Assert.Equal(new AndroidAppIdentity(), AndroidAppIdentity.Read(original));
        var files = AppBuildRules.Apply("android", original, new("Rename package", [new("android-app.json", "{\"applicationId\":\"com.example.orbit\",\"apkFileName\":\"Orbit-Notes.apk\"}")]));
        Assert.Equal(new AndroidAppIdentity("com.example.orbit", "Orbit-Notes.apk"), AndroidAppIdentity.Read(files));
        files = AppBuildRules.Apply("android", files, new("Change activity", [new(original[0].Path, "updated")]));
        Assert.Equal("Orbit-Notes.apk", AndroidAppIdentity.Read(files).ApkFileName);
        Assert.Equal("com.example.orbit", AndroidAppIdentity.Read(files).ApplicationId);
        Assert.Equal("app-debug.apk", AndroidAppIdentity.Read([new("android-app.json", "{\"applicationId\":\"com.example.other\"}")]).ApkFileName);
    }
    [Fact]
    public void AndroidCustomManifestSupportsPermissionsComponentsAndHeadlessModules()
    {
        const string manifest = "<manifest xmlns:android=\"http://schemas.android.com/apk/res/android\"><uses-permission android:name=\"android.permission.CAMERA\"/><uses-permission android:name=\"android.permission.POST_NOTIFICATIONS\"/><application><service android:name=\"com.frame.generated.LocalService\" android:exported=\"false\"/><meta-data android:name=\"xposedmodule\" android:value=\"true\"/></application></manifest>";
        var files = new List<ProjectFile> { new(AppBuildRules.AndroidManifestPath, manifest), new("android-app.json", "{\"xposedApi\":true}"), new("app/src/main/assets/xposed_init", "com.frame.generated.ModuleEntry"), new("app/src/main/java/com/frame/generated/ModuleEntry.java", "module"), new("README.md", "Requires a compatible framework on your own test device.") };
        var result = AppBuildRules.Apply("android", [], new("Module", files));
        Assert.True(AndroidAppIdentity.Read(result).XposedApi);
        Assert.Contains(files[0], result);
        Assert.DoesNotContain(result, file => file.Path.EndsWith("MainActivity.java"));
        var followup = AppBuildRules.Apply("android", result, new("Revise module", [new(files[3].Path, "updated")]));
        Assert.Contains(files[0], followup);
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/build.gradle", "android"));
        Assert.Throws<AppException>(() => AppBuildRules.Path("libs/extra.jar", "android"));
        Assert.Throws<AppException>(() => AppBuildRules.Apply("android", [], new("Invalid XML", [new(AppBuildRules.AndroidManifestPath, "<manifest>")])));
        Assert.Throws<AppException>(() => AppBuildRules.Apply("android", [], new("External entity", [new(AppBuildRules.AndroidManifestPath, "<!DOCTYPE manifest [<!ENTITY file SYSTEM 'file:///etc/passwd'>]><manifest><application>&file;</application></manifest>")])));
        Assert.Throws<AppException>(() => AppBuildRules.Apply("android", [], new("Missing Xposed entry", [new(AppBuildRules.AndroidManifestPath, manifest), new("android-app.json", "{\"xposedApi\":true}")])));
    }
    [Theory]
    [InlineData("{\"applicationId\":\"com.example;exec\"}")]
    [InlineData("{\"applicationId\":\"com.1example.app\"}")]
    [InlineData("{\"applicationId\":null}")]
    [InlineData("{\"applicationId\":\"com.example.good\",\"applicationId\":\"com.example.other\"}")]
    [InlineData("{\"apkFileName\":\"../other.apk\"}")]
    [InlineData("{\"apkFileName\":\"CON.apk\"}")]
    [InlineData("{\"apkFileName\":\"name.apk.exe\"}")]
    [InlineData("{\"permissions\":[\"camera\"]}")]
    [InlineData("[]")]
    public void AndroidIdentityRejectsUnsafeOrUnexpectedMetadata(string json)
    {
        Assert.Equal(400, Assert.Throws<AppException>(() => AndroidAppIdentity.Read([new("android-app.json", json)])).StatusCode);
        Assert.Throws<AppException>(() => AppBuildRules.Path("app/build.gradle", "android"));
    }
    [Fact]
    public void AndroidDownloadsUseBuildIdentityAndPreserveHistoricalNames()
    {
        static byte[] ApkArchive(string name)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            using (var writer = new StreamWriter(zip.CreateEntry(name).Open())) writer.Write("apk fixture");
            return buffer.ToArray();
        }
        var project = store.Create("owner", new("Android identity", "android"));
        var first = store.Submit(project.Id, "owner", new("Set package and filename"));
        var source = new List<ProjectFile> { new("app/src/main/java/com/frame/generated/MainActivity.java", "activity"), new("android-app.json", "{\"applicationId\":\"com.example.orbit\",\"apkFileName\":\"Orbit-Notes.apk\"}") };
        Assert.Throws<AppException>(() => BuildArtifacts.Validate(ApkArchive("app-debug.apk"), "android", source));
        store.Complete(store.ClaimNext()!, new("Custom identity", source), source, ApkArchive("Orbit-Notes.apk"), null);
        var firstAssets = store.Get(project.Id, "owner").Builds.Single().Assets;
        var firstApk = Assert.Single(firstAssets, asset => asset.Name == "Orbit-Notes.apk");
        Assert.Equal("application/vnd.android.package-archive", firstApk.ContentType);
        Assert.Equal(404, Assert.Throws<AppException>(() => store.Download(project.Id, first.Id, firstApk.Id, "other")).StatusCode);
        var next = store.Submit(project.Id, "owner", new("Rename download", first.Id));
        var work = store.ClaimNext()!;
        Assert.Equal("com.example.orbit", AndroidAppIdentity.Read(work.Source).ApplicationId);
        source = AppBuildRules.Apply("android", work.Source, new("Rename", [new("android-app.json", "{\"applicationId\":\"com.example.orbit\",\"apkFileName\":\"Orbit-v2.apk\"}")]));
        store.Complete(work, new("Renamed", source), source, ApkArchive("Orbit-v2.apk"), null);
        Assert.Contains(store.Get(project.Id, "owner").Builds.Single(build => build.Id == next.Id).Assets, asset => asset.Name == "Orbit-v2.apk");
        Assert.Equal("Orbit-Notes.apk", store.Download(project.Id, first.Id, firstApk.Id, "owner").Asset.Name);
        BuildArtifacts.Validate(ApkArchive("app-debug.apk"), "android");
    }
    [Fact]
    public void DailyQuotaIsPerUserPersistentAndChangingItDoesNotResetUsage()
    {
        var clock = new QuotaClock();
        var quotas = new AppProjectStore(new AppPaths(directory), clock);
        var project = quotas.Create("owner", new("Quota", "web"));
        Assert.Equal(10, quotas.GetQuota("owner").DailyLimit);
        quotas.SetDailyLimit("owner", 1);
        quotas.Submit(project.Id, "owner", new("First"));
        Assert.Equal(429, Assert.Throws<AppException>(() => quotas.Submit(project.Id, "owner", new("Over quota"))).StatusCode);
        Assert.Equal(1, quotas.GetQuota("owner").Used);
        Assert.Single(quotas.Get(project.Id, "owner").Builds);
        var increased = quotas.SetDailyLimit("owner", 3);
        Assert.Equal(1, increased.Used);
        Assert.Equal(2, increased.Remaining);
        Assert.Equal(10, quotas.GetQuota("other").DailyLimit);
        var reopened = new AppProjectStore(new AppPaths(directory), clock);
        Assert.Equal(increased, reopened.GetQuota("owner"));
        reopened.SetDailyLimit("owner", 0);
        Assert.Equal(429, Assert.Throws<AppException>(() => reopened.Submit(project.Id, "owner", new("Blocked"))).StatusCode);
        Assert.Equal(1, reopened.GetQuota("owner").Used);
        Assert.Equal("queued", reopened.Get(project.Id, "owner").Builds.Single().Status);
        Assert.Throws<AppException>(() => reopened.SetDailyLimit("owner", -1));
        Assert.Throws<AppException>(() => reopened.SetDailyLimit("owner", 1001));
    }
    [Fact]
    public void DailyQuotaResetsAtUtcMidnightAndRetriesAreChargedOnce()
    {
        var clock = new QuotaClock();
        var quotas = new AppProjectStore(new AppPaths(directory), clock);
        quotas.SetDailyLimit("owner", 1);
        var project = quotas.Create("owner", new("Retry quota", "web"));
        var first = quotas.Submit(project.Id, "owner", new("Attempt"));
        quotas.Complete(quotas.ClaimNext()!, null, [], null, "Failed");
        Assert.Equal(429, Assert.Throws<AppException>(() => quotas.Retry(project.Id, first.Id, "owner", new())).StatusCode);
        clock.Now = quotas.GetQuota("owner").ResetsAt;
        Assert.Equal(0, quotas.GetQuota("owner").Used);
        var retry = quotas.Retry(project.Id, first.Id, "owner", new());
        Assert.Equal(retry.Id, quotas.Retry(project.Id, first.Id, "owner", new()).Id);
        Assert.Equal(1, quotas.GetQuota("owner").Used);
        quotas.Cancel(project.Id, retry.Id, "owner");
        Assert.Equal(1, quotas.GetQuota("owner").Used);
    }
    [Fact]
    public void QuestionsPreserveSourceAndAssetsAndHaveSeparateQuota()
    {
        var project = store.Create("owner", new("Discuss", "web"));
        var built = store.Submit(project.Id, "owner", new("Build"));
        var source = new List<ProjectFile> { new("index.html", "saved source") };
        store.Complete(store.ClaimNext()!, new("Built", source), source, Archive(), null);
        store.SetDailyLimit("owner", 0);
        var question = store.Submit(project.Id, "owner", new("How does it work?", built.Id, Mode: "question"));
        var work = store.ClaimNext()!;
        Assert.Equal("question", work.Mode);
        Assert.Equal(source, work.Source);
        Assert.Throws<InvalidOperationException>(() => store.Complete(work, new("Do not apply", source), source, Archive(), null));
        store.CompleteQuestion(work, "It uses the saved source.");
        var saved = store.Get(project.Id, "owner");
        var answer = saved.Builds.Single(build => build.Id == question.Id);
        Assert.Equal("question", answer.Mode); Assert.Empty(answer.Assets);
        Assert.Equal("It uses the saved source.", answer.Summary);
        Assert.Single(saved.Builds.Single(build => build.Id == built.Id).Assets);
        Assert.True(saved.CanReference);
        Assert.Equal(1, store.GetQuota("owner").Used);
        Assert.Equal(1, store.GetQuota("owner").QuestionsUsed);
        var child = store.Create("owner", new("Copy source reference", "web", [project.Id]));
        Assert.Equal(built.Id, Assert.Single(child.References!).BuildId);
    }
    [Fact]
    public void CancelledQuestionsDoNotPublishAnswersAndRetryKeepsMode()
    {
        var project = store.Create("owner", new("Discuss empty project", "web"));
        var question = store.Submit(project.Id, "owner", new("Plan this app", Mode: "question"));
        var work = store.ClaimNext()!;
        store.Complete(work, null, [], null, "Provider failure");
        var retry = store.Retry(project.Id, question.Id, "owner", new());
        Assert.Equal("question", retry.Mode);
        work = store.ClaimNext()!;
        store.Cancel(project.Id, retry.Id, "owner");
        store.CompleteQuestion(work, "Discard this answer");
        var cancelled = store.Get(project.Id, "owner").Builds.Single(build => build.Id == retry.Id);
        Assert.Equal("cancelled", cancelled.Status); Assert.Null(cancelled.Summary); Assert.Empty(cancelled.Assets);
        Assert.Equal(0, store.GetQuota("owner").Used);
        Assert.Equal(2, store.GetQuota("owner").QuestionsUsed);
        Assert.False(store.Get(project.Id, "owner").CanReference);
    }
    [Fact]
    public void AndroidSigningContinuityRejectsKeyChangesAndVersionReuse()
    {
        static byte[] SignedArchive(string certificate, int version)
        {
            using var buffer = new MemoryStream();
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, true))
            {
                using (var writer = new StreamWriter(zip.CreateEntry("app-debug.apk").Open())) writer.Write("APK fixture");
                using var metadata = zip.CreateEntry("android-build.json").Open();
                System.Text.Json.JsonSerializer.Serialize(metadata, new AndroidSigningInfo(version, certificate, "com.frame.generated"), AppBuildRules.Json);
            }
            return buffer.ToArray();
        }
        var certificate = new string('a', 64);
        var project = store.Create("owner", new("Updateable app", "android"));
        var first = store.Submit(project.Id, "owner", new("First build"));
        var source = new List<ProjectFile> { new("app/src/main/java/com/frame/generated/MainActivity.java", "activity") };
        store.Complete(store.ClaimNext()!, new("First", source), source, SignedArchive(certificate, 1), null);
        store.Submit(project.Id, "owner", new("Next version", first.Id));
        var work = store.ClaimNext()!;
        Assert.Throws<AppException>(() => store.Complete(work, new("Wrong key", source), source, SignedArchive(new string('b', 64), 2), null));
        Assert.Throws<AppException>(() => store.Complete(work, new("Same version", source), source, SignedArchive(certificate, 1), null));
        store.Complete(work, new("Upgrade", source), source, SignedArchive(certificate, 2), null);
        var reopened = new AppProjectStore(new AppPaths(directory));
        Assert.Equal((certificate, 2), reopened.SigningState(project.Id));
        Assert.Equal(2, reopened.Get(project.Id, "owner").Builds[0].AndroidSigning!.VersionCode);
        var copy = store.Create("owner", new("Reference only", "android", [project.Id]));
        Assert.Null(store.SigningState(copy.Id).Certificate);
    }
    [Fact]
    public void InlineMentionsResolveOwnedNamesAndDisambiguatedIds()
    {
        var first = Guid.NewGuid().ToString("N"); var second = Guid.NewGuid().ToString("N");
        (string Id, string Title)[] projects = [(first, "Inventory"), (second, "Inventory Manager")];
        Assert.Equal(new[] { second, first }, ProjectMentions.Resolve("Use @Inventory Manager and @\"Inventory\"; preserve both.", projects));
        Assert.Equal(new[] { second }, ProjectMentions.Resolve($"Use @{{{second}}} and @\"Inventory Manager\"", projects));
        Assert.Empty(ProjectMentions.Resolve("Email person@Inventory or explain @Override.", projects));
        Assert.Equal(404, Assert.Throws<AppException>(() => ProjectMentions.Resolve("Use @\"Not mine\"", projects)).StatusCode);
        Assert.Equal(409, Assert.Throws<AppException>(() => ProjectMentions.Resolve("Use @Inventory", [(first, "Inventory"), (second, "Inventory")])).StatusCode);
        Assert.Throws<AppException>(() => ProjectMentions.Resolve("Use @\"Unclosed", projects));
        Assert.Throws<AppException>(() => ProjectMentions.Resolve("Use @{invalid}", projects));
        Assert.Equal(new[] { first }, ProjectMentions.Resolve("Use @\"A \\\"quoted\\\" name\"", [(first, "A \"quoted\" name")]));
    }
    [Fact]
    public void InlineMentionsSnapshotAtSubmissionAndRetriesKeepTheirSource()
    {
        var clock = new QuotaClock();
        var repository = new AppProjectStore(new AppPaths(directory), clock);
        var sourceProject = repository.Create("owner", new("Inventory Manager", "web"));
        var sourceBuild = repository.Submit(sourceProject.Id, "owner", new("Create source"));
        var source = new List<ProjectFile> { new("index.html", "original reference") };
        repository.Complete(repository.ClaimNext()!, new("Built", source), source, Archive(), null);
        var target = repository.Create("owner", new("New session", "windows"));
        var turn = repository.Submit(target.Id, "owner", new("Explain @\"Inventory Manager\"", Mode: "question"));
        Assert.Equal(sourceBuild.Id, Assert.Single(turn.References!).BuildId);
        repository.Delete(sourceProject.Id, "owner");
        var work = repository.ClaimNext()!;
        Assert.Equal(source, Assert.Single(work.References).Files);
        repository.Complete(work, null, [], null, "Provider failed");
        clock.Now = clock.Now.AddMinutes(1);
        var retry = repository.Retry(target.Id, turn.Id, "owner", new());
        Assert.Equal(sourceBuild.Id, Assert.Single(retry.References!).BuildId);
        repository.CompleteQuestion(repository.ClaimNext()!, "Reference explanation");
        repository.Submit(target.Id, "owner", new("Continue explaining", Mode: "question"));
        Assert.Equal(source, Assert.Single(repository.ClaimNext()!.References).Files);
        var other = repository.Create("other", new("Other account", "web"));
        Assert.Equal(404, Assert.Throws<AppException>(() => repository.Submit(other.Id, "other", new($"Use @{{{target.Id}}}"))).StatusCode);
        Assert.Equal(0, repository.GetQuota("other").Used);
        Assert.Empty(repository.Get(other.Id, "other").Builds);
    }
    [Fact]
    public void QueuedMentionsAndRetriesKeepTheirOwnSnapshots()
    {
        var clock = new QuotaClock();
        var repository = new AppProjectStore(new AppPaths(directory), clock);
        foreach (var title in new[] { "Alpha", "Beta" })
        {
            var original = repository.Create("owner", new(title, "web"));
            repository.Submit(original.Id, "owner", new("Create reference"));
            var files = new List<ProjectFile> { new("index.html", title) };
            repository.Complete(repository.ClaimNext()!, new(title, files), files, Archive(), null);
        }
        clock.Now = clock.Now.AddMinutes(1);
        var project = repository.Create("owner", new("Conversation", "web"));
        var alpha = repository.Submit(project.Id, "owner", new("Explain @Alpha", Mode: "question"));
        repository.Submit(project.Id, "owner", new("Explain @Beta", Mode: "question"));
        var work = repository.ClaimNext()!;
        Assert.Equal("Alpha", Assert.Single(work.References).Title);
        repository.Complete(work, null, [], null, "Failed");
        work = repository.ClaimNext()!;
        Assert.Equal("Beta", Assert.Single(work.References).Title);
        repository.CompleteQuestion(work, "Beta answer");
        clock.Now = clock.Now.AddMinutes(1);
        repository.Retry(project.Id, alpha.Id, "owner", new());
        Assert.Equal("Alpha", Assert.Single(repository.ClaimNext()!.References).Title);
    }
    [Fact]
    public void LegacyTurnReferencesAreFrozenBeforeMentionsChangeConversationContext()
    {
        var clock = new QuotaClock();
        var repository = new AppProjectStore(new AppPaths(directory), clock);
        var references = new List<string>();
        foreach (var title in new[] { "OldReference", "NewReference" })
        {
            var original = repository.Create("owner", new(title, "web")); references.Add(original.Id);
            repository.Submit(original.Id, "owner", new("Build source"));
            var files = new List<ProjectFile> { new("index.html", title) };
            repository.Complete(repository.ClaimNext()!, new(title, files), files, Archive(), null);
        }
        clock.Now = clock.Now.AddMinutes(1);
        var project = repository.Create("owner", new("Legacy conversation", "web", [references[0]]));
        var originalTurn = repository.Submit(project.Id, "owner", new("Explain the reference", Mode: "question"));
        repository.Complete(repository.ClaimNext()!, null, [], null, "Failed");
        using (var database = new SqliteConnection($"Data Source={Path.Combine(directory, "projects.db")}"))
        {
            database.Open(); using var command = database.CreateCommand();
            command.CommandText = "UPDATE projects SET state=json_remove(state,'$.builds[0].references') WHERE id=$id";
            command.Parameters.AddWithValue("$id", project.Id); command.ExecuteNonQuery();
        }
        Assert.Null(repository.Get(project.Id, "owner").Builds.Single().References);
        var next = repository.Submit(project.Id, "owner", new("Use @NewReference", Mode: "question"));
        repository.Cancel(project.Id, next.Id, "owner");
        clock.Now = clock.Now.AddMinutes(1);
        var retry = repository.Retry(project.Id, originalTurn.Id, "owner", new());
        Assert.Equal(references[0], Assert.Single(retry.References!).ProjectId);
    }
    [Fact]
    public void AnonymousAssetSharesAreScopedExpiringRotatableAndRevocable()
    {
        var clock = new QuotaClock();
        var shares = new AppProjectStore(new AppPaths(directory), clock);
        var project = shares.Create("owner", new("Private conversation", "web"));
        var build = shares.Submit(project.Id, "owner", new("Private prompt"));
        shares.Complete(shares.ClaimNext()!, new("Built", []), [], Archive(), null);
        var asset = shares.Get(project.Id, "owner").Builds.Single().Assets.Single();
        Assert.Equal(404, Assert.Throws<AppException>(() => shares.ShareAsset(project.Id, build.Id, asset.Id, "other")).StatusCode);
        var first = shares.ShareAsset(project.Id, build.Id, asset.Id, "owner");
        var token = first.Url.Split('/').Last();
        Assert.Equal(asset, shares.ReadSharedAsset(token).Asset);
        Assert.Null(shares.ReadSharedAsset(token).Bytes);
        Assert.Equal(Archive(), shares.ReadSharedAsset(token, true).Bytes);
        var second = shares.ShareAsset(project.Id, build.Id, asset.Id, "owner");
        Assert.Throws<AppException>(() => shares.ReadSharedAsset(token));
        token = second.Url.Split('/').Last();
        clock.Now = second.ExpiresAt;
        Assert.Throws<AppException>(() => shares.ReadSharedAsset(token));
        var third = shares.ShareAsset(project.Id, build.Id, asset.Id, "owner");
        shares.RevokeShare(project.Id, build.Id, asset.Id, "owner");
        Assert.Null(shares.ShareStatus(project.Id, build.Id, asset.Id, "owner").ExpiresAt);
        Assert.Throws<AppException>(() => shares.ReadSharedAsset(third.Url.Split('/').Last()));
        var fourth = shares.ShareAsset(project.Id, build.Id, asset.Id, "owner");
        shares.DeleteAsset(project.Id, build.Id, asset.Id, "owner");
        Assert.Throws<AppException>(() => shares.ReadSharedAsset(fourth.Url.Split('/').Last()));
    }
    private sealed class QuotaClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
    [Fact]
    public async Task ConcurrentSubmissionsCannotExceedDailyQuota()
    {
        store.SetDailyLimit("owner", 1);
        var project = store.Create("owner", new("Concurrent quota", "web"));
        var stores = Enumerable.Range(0, 4).Select(index => new AppProjectStore(new AppPaths(directory))).ToArray();
        var results = await Task.WhenAll(stores.Select(peer => Task.Run(() =>
        {
            try { peer.Submit(project.Id, "owner", new("Attempt")); return 202; }
            catch (AppException error) { return error.StatusCode; }
        })));
        Assert.Single(results, status => status == 202);
        Assert.Equal(3, results.Count(status => status == 429));
        Assert.Equal(1, store.GetQuota("owner").Used);
        Assert.Single(store.Get(project.Id, "owner").Builds);
    }
    public void Dispose() { SqliteConnection.ClearAllPools(); if (Directory.Exists(directory)) Directory.Delete(directory, true); }
}