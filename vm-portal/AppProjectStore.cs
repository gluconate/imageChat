using System.IO.Compression;
using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace ImageChat;

public sealed record AppBuildQuota(int DailyLimit, int Used, int Remaining, DateTimeOffset ResetsAt, int QuestionDailyLimit = 50, int QuestionsUsed = 0, int QuestionsRemaining = 50);
public sealed record AssetShareLink(string Url, DateTimeOffset ExpiresAt);
public sealed record AssetShareStatus(DateTimeOffset? ExpiresAt);

public sealed class AppProjectStore
{
    public const int DefaultDailyLimit = 10;
    public const int MaximumDailyLimit = 1000;
    private readonly string connectionString;
    private readonly object gate = new();
    private readonly TimeProvider timeProvider;
    internal sealed class ProjectState
    {
        public string Id { get; set; } = "";
        public string Owner { get; set; } = "";
        public string Title { get; set; } = "";
        public string Target { get; set; } = "";
        public string UpdatedAt { get; set; } = "";
        public string Latest { get; set; } = "";
        public string? AndroidCertificate { get; set; }
        public int AndroidVersionCode { get; set; }
        public List<BuildState> Builds { get; set; } = [];
        public List<ReferenceSource> References { get; set; } = [];
    }
    internal sealed record ReferenceSource(string ProjectId, string BuildId, string Title, string Target, List<ProjectFile> Files);
    internal sealed class BuildState
    {
        public string Id { get; set; } = "";
        public string Prompt { get; set; } = "";
        public string Model { get; set; } = AppBuildModelCatalog.DefaultModel;
        public string Mode { get; set; } = "build";
        public string Status { get; set; } = "queued";
        public string CreatedAt { get; set; } = "";
        public string? Summary { get; set; }
        public string? Error { get; set; }
        public string? RetryOf { get; set; }
        public string? RetriedBy { get; set; }
        public bool HasImage { get; set; }
        public List<ProjectFile> Source { get; set; } = [];
        public List<BuildAsset> Assets { get; set; } = [];
        public AndroidSigningInfo? AndroidSigning { get; set; }
        public List<ReferenceSource>? References { get; set; }
    }
    internal sealed record Work(string ProjectId, string Target, string BuildId, string Prompt, string Model, List<ProjectFile> Source, string History, ImageData? Image, List<ReferenceSource> References, string Mode = "build");
    public AppProjectStore(AppPaths paths, TimeProvider? timeProvider = null)
    {
        this.timeProvider = timeProvider ?? TimeProvider.System;
        Directory.CreateDirectory(paths.DataDirectory);
        connectionString = new SqliteConnectionStringBuilder { DataSource = Path.Combine(paths.DataDirectory, "projects.db"), ForeignKeys = true }.ToString();
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE IF NOT EXISTS projects(id TEXT PRIMARY KEY, owner TEXT NOT NULL, state TEXT NOT NULL); CREATE TABLE IF NOT EXISTS files(id TEXT PRIMARY KEY, project TEXT NOT NULL REFERENCES projects(id) ON DELETE CASCADE, content BLOB NOT NULL, type TEXT NOT NULL); CREATE TABLE IF NOT EXISTS quota(owner TEXT NOT NULL, day TEXT NOT NULL, count INTEGER NOT NULL, PRIMARY KEY(owner,day)); CREATE TABLE IF NOT EXISTS rate(owner TEXT PRIMARY KEY, started INTEGER NOT NULL, count INTEGER NOT NULL); CREATE TABLE IF NOT EXISTS app_limits(owner TEXT PRIMARY KEY, daily_limit INTEGER NOT NULL CHECK(daily_limit BETWEEN 0 AND 1000));";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE IF NOT EXISTS question_quota(owner TEXT NOT NULL, day TEXT NOT NULL, count INTEGER NOT NULL, PRIMARY KEY(owner,day));";
        command.ExecuteNonQuery();
        command.CommandText = "CREATE TABLE IF NOT EXISTS asset_shares(token_hash TEXT PRIMARY KEY, asset TEXT NOT NULL UNIQUE REFERENCES files(id) ON DELETE CASCADE, project TEXT NOT NULL, build TEXT NOT NULL, owner TEXT NOT NULL, expires INTEGER NOT NULL);";
        command.ExecuteNonQuery();
    }
    private SqliteConnection Open() { var db = new SqliteConnection(connectionString); db.Open(); return db; }
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");
    private static SqliteCommand Command(SqliteConnection db, SqliteTransaction tx, string sql, params (string, object?)[] parameters)
    {
        var command = db.CreateCommand(); command.Transaction = tx; command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }
    private T Transaction<T>(Func<SqliteConnection, SqliteTransaction, T> action)
    {
        lock (gate) { using var db = Open(); using var tx = db.BeginTransaction(); var value = action(db, tx); tx.Commit(); return value; }
    }
    private static ProjectState Read(SqliteConnection db, SqliteTransaction tx, string id, string? owner)
    {
        using var command = Command(db, tx, "SELECT state FROM projects WHERE id=$id AND ($owner IS NULL OR owner=$owner)", ("$id", id), ("$owner", owner));
        return command.ExecuteScalar() is string json ? JsonSerializer.Deserialize<ProjectState>(json, AppBuildRules.Json)! : throw new AppException(404, "Project not found.");
    }
    private static void Save(SqliteConnection db, SqliteTransaction tx, ProjectState project)
    {
        project.UpdatedAt = Now();
        using var command = Command(db, tx, "UPDATE projects SET state=$state WHERE id=$id", ("$state", JsonSerializer.Serialize(project, AppBuildRules.Json)), ("$id", project.Id)); command.ExecuteNonQuery();
    }
    private static bool Active(BuildState build) => build.Status is "queued" or "generating" or "building" or "cancelling";
    private static AppBuildView View(BuildState build, string projectId) => new(build.Id, build.Prompt, build.Status, build.CreatedAt, build.Summary, build.Error, build.Assets, build.Model, build.RetryOf, build.RetriedBy, build.HasImage ? $"/api/projects/{projectId}/builds/{build.Id}/image" : null, build.Mode, build.AndroidSigning,
        build.References?.Select(reference => new ProjectReferenceView(reference.ProjectId, reference.BuildId, reference.Title, reference.Target)).ToList());
    private static AppProjectView View(ProjectState project, bool history = true) => new(project.Id, project.Title, project.Target, project.UpdatedAt, project.Builds.FirstOrDefault(Active)?.Id,
        history ? project.Builds.AsEnumerable().Reverse().Select(build => View(build, project.Id)).ToList() : [],
        project.Builds.Any(build => build.Id == project.Latest && build.Status == "completed" && build.Source.Count > 0),
        project.References.Select(reference => new ProjectReferenceView(reference.ProjectId, reference.BuildId, reference.Title, reference.Target)).ToList());
    private static BuildState Build(ProjectState project, string id) => project.Builds.SingleOrDefault(build => build.Id == id) ?? throw new AppException(404, "Build not found.");
    public List<AppProjectView> List(string owner) => Transaction((db, tx) =>
    {
        using var command = Command(db, tx, "SELECT state FROM projects WHERE owner=$owner", ("$owner", owner)); using var reader = command.ExecuteReader(); var projects = new List<AppProjectView>();
        while (reader.Read()) projects.Add(View(JsonSerializer.Deserialize<ProjectState>(reader.GetString(0), AppBuildRules.Json)!, false));
        return projects.OrderByDescending(project => project.UpdatedAt).ToList();
    });
    public AppProjectView Get(string id, string owner) => Transaction((db, tx) => View(Read(db, tx, id, owner)));
    internal (string? Certificate, int VersionCode) SigningState(string id) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, id, null);
        return (project.AndroidCertificate, project.AndroidVersionCode);
    });
    public AppProjectView Project(string id, string? owner = null) => Transaction((db, tx) => View(Read(db, tx, id, owner), false));
    public AppProjectView Create(string owner, AppProjectInput input) => Transaction((db, tx) =>
    {
        AppBuildRules.Target(input.Target);
        if (string.IsNullOrWhiteSpace(input.Title) || input.Title.Length > 100) throw new AppException(400, "Use a title of 1 to 100 characters.");
        using var count = Command(db, tx, "SELECT COUNT(*) FROM projects WHERE owner=$owner", ("$owner", owner));
        if (Convert.ToInt64(count.ExecuteScalar()) >= 20) throw new AppException(409, "Project limit reached.");
        var project = new ProjectState { Id = Guid.NewGuid().ToString("N"), Owner = owner, Title = input.Title.Trim(), Target = input.Target, UpdatedAt = Now() };
        project.References = CaptureReferences(db, tx, owner, input.ReferenceProjectIds ?? []);
        using var insert = Command(db, tx, "INSERT INTO projects VALUES($id,$owner,$state)", ("$id", project.Id), ("$owner", owner), ("$state", JsonSerializer.Serialize(project, AppBuildRules.Json))); insert.ExecuteNonQuery(); return View(project);
    });
    private static List<ReferenceSource> CaptureReferences(SqliteConnection db, SqliteTransaction tx, string owner, List<string> references, string? currentId = null)
    {
        var captured = new List<ReferenceSource>();
        if (references.Count > AppBuildRules.MaxReferenceProjects || references.Any(id => !Guid.TryParseExact(id, "N", out _)) || references.Distinct(StringComparer.OrdinalIgnoreCase).Count() != references.Count)
            throw new AppException(400, "Choose up to two distinct reference projects.");
        foreach (var id in references)
        {
            if (id == currentId) throw new AppException(400, "The current project's source is already included; mention a different project.");
            var original = Read(db, tx, id, owner);
            var successful = original.Builds.SingleOrDefault(build => build.Id == original.Latest && build.Status == "completed" && build.Source.Count > 0)
                ?? throw new AppException(409, "A reference project needs a successful build with source code.");
            captured.Add(new(original.Id, successful.Id, original.Title, original.Target, successful.Source.ToList()));
        }
        if (JsonSerializer.Serialize(captured, AppBuildRules.Json).Length > AppBuildRules.MaxReferenceCharacters)
            throw new AppException(413, "Reference source exceeds the 96,000-character context limit. Choose smaller reference projects.");
        return captured;
    }
    private static List<ReferenceSource> ResolveReferences(SqliteConnection db, SqliteTransaction tx, ProjectState project, string prompt)
    {
        using var query = Command(db, tx, "SELECT id,json_extract(state,'$.title') FROM projects WHERE owner=$owner", ("$owner", project.Owner));
        var names = new List<(string Id, string Title)>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) names.Add((reader.GetString(0), reader.GetString(1)));
        var ids = ProjectMentions.Resolve(prompt, names);
        return ids.Count == 0 ? project.References.ToList() : CaptureReferences(db, tx, project.Owner, ids, project.Id);
    }
    private static AppBuildQuota ReadQuota(SqliteConnection db, SqliteTransaction tx, string owner, DateTimeOffset now)
    {
        var day = now.UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        using var policy = Command(db, tx, "SELECT daily_limit FROM app_limits WHERE owner=$owner", ("$owner", owner));
        var limit = Convert.ToInt32(policy.ExecuteScalar() ?? DefaultDailyLimit);
        using var quota = Command(db, tx, "SELECT count FROM quota WHERE owner=$owner AND day=$day", ("$owner", owner), ("$day", day));
        var used = Convert.ToInt32(quota.ExecuteScalar() ?? 0);
        using var questions = Command(db, tx, "SELECT count FROM question_quota WHERE owner=$owner AND day=$day", ("$owner", owner), ("$day", day));
        var questionsUsed = Convert.ToInt32(questions.ExecuteScalar() ?? 0);
        return new(limit, used, Math.Max(0, limit - used), new DateTimeOffset(now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero), 50, questionsUsed, Math.Max(0, 50 - questionsUsed));
    }
    public AppBuildQuota GetQuota(string owner) => Transaction((db, tx) => ReadQuota(db, tx, owner, timeProvider.GetUtcNow()));
    public AppBuildQuota SetDailyLimit(string owner, int dailyLimit) => Transaction((db, tx) =>
    {
        if (dailyLimit is < 0 or > MaximumDailyLimit) throw new AppException(400, "Daily app-build limit must be an integer from 0 to 1000.");
        using var update = Command(db, tx, "INSERT INTO app_limits VALUES($owner,$limit) ON CONFLICT(owner) DO UPDATE SET daily_limit=$limit", ("$owner", owner), ("$limit", dailyLimit));
        update.ExecuteNonQuery();
        return ReadQuota(db, tx, owner, timeProvider.GetUtcNow());
    });
    private void Charge(SqliteConnection db, SqliteTransaction tx, string owner, string mode)
    {
        var instant = timeProvider.GetUtcNow();
        var quota = ReadQuota(db, tx, owner, instant);
        if (mode == "question" && quota.QuestionsRemaining == 0) throw new AppException(429, "Daily project-question limit reached (50 per UTC day).");
        if (mode == "build" && quota.Remaining == 0) throw new AppException(429, $"Daily app-build limit reached ({quota.DailyLimit} per UTC day). Ask an administrator to adjust your quota or wait until the next UTC day.");
        var day = instant.UtcDateTime.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture);
        var now = instant.ToUnixTimeSeconds();
        using var rate = Command(db, tx, "SELECT count FROM rate WHERE owner=$owner AND started>$since", ("$owner", owner), ("$since", now - 60));
        if (Convert.ToInt64(rate.ExecuteScalar() ?? 0L) >= 2) throw new AppException(429, "Wait before submitting again: two project requests per minute.");
        var table = mode == "question" ? "question_quota" : "quota";
        using var bump = Command(db, tx, $"INSERT INTO {table} VALUES($owner,$day,1) ON CONFLICT(owner,day) DO UPDATE SET count=count+1; INSERT INTO rate VALUES($owner,$now,1) ON CONFLICT(owner) DO UPDATE SET count=CASE WHEN started<=$since THEN 1 ELSE count+1 END, started=CASE WHEN started<=$since THEN $now ELSE started END;", ("$owner", owner), ("$day", day), ("$now", now), ("$since", now - 60)); bump.ExecuteNonQuery();
    }
    public AppBuildView Submit(string id, string owner, AppBuildInput input, ImageData? image = null) => Transaction((db, tx) => Add(db, tx, Read(db, tx, id, owner), input, image));
    private AppBuildView Add(SqliteConnection db, SqliteTransaction tx, ProjectState project, AppBuildInput input, ImageData? image, BuildState? retry = null)
    {
        if (input.Mode is not ("build" or "question")) throw new AppException(400, "Choose Build assets or Ask AI.");
        if (image != null) image = InputRules.ValidateImage(image.Bytes);
        var prompt = AppBuildRules.Prompt(image != null && string.IsNullOrWhiteSpace(input.Prompt) ? input.Mode == "question" ? "Explain this reference image in the context of this project." : AppBuildRules.ImageOnlyPrompt : input.Prompt);
        var references = retry == null ? ResolveReferences(db, tx, project, prompt) : (retry.References ?? project.References).ToList();
        if (!project.Builds.Any(Active) && project.Latest != (input.ExpectedBuild ?? "")) throw new AppException(409, "Project changed. Refresh before submitting.");
        if (project.Builds.Count(build => build.Mode == input.Mode) >= (input.Mode == "question" ? 100 : 30)) throw new AppException(409, input.Mode == "question" ? "Project question limit reached (100)." : "Project build limit reached.");
        Charge(db, tx, project.Owner, input.Mode);
        var build = new BuildState { Id = Guid.NewGuid().ToString("N"), Prompt = prompt, Model = input.Model ?? AppBuildModelCatalog.DefaultModel, Mode = input.Mode, CreatedAt = Now(), HasImage = image != null, RetryOf = retry?.Id };
        build.References = references;
        foreach (var existing in project.Builds.Where(item => item.References == null)) existing.References = project.References.ToList();
        if (retry == null) project.References = references;
        if (image != null) PutFile(db, tx, project.Id, "image-" + build.Id, image.Bytes, image.ContentType);
        if (retry != null) retry.RetriedBy = build.Id;
        project.Builds.Add(build); Save(db, tx, project); return View(build, project.Id);
    }
    public AppBuildView Retry(string id, string buildId, string owner, AppBuildRetryInput input, bool supportsImages = true) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, id, owner); var original = Build(project, buildId);
        if (original.Status != "failed") throw new AppException(409, "Only failed builds can be retried.");
        if (original.RetriedBy != null) return View(Build(project, original.RetriedBy), id);
        if (original.HasImage && !supportsImages) throw new AppException(400, "Choose an image-capable model.");
        var image = original.HasImage ? ReadFile(db, tx, "image-" + original.Id) : null;
        return Add(db, tx, project, new(original.Prompt, input.ExpectedBuild, input.Model, original.Mode), image, original);
    });
    public AppBuildView Cancel(string id, string buildId, string owner) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, id, owner); var build = Build(project, buildId);
        if (build.Status is "cancelled" or "cancelling") return View(build, id);
        if (!Active(build)) throw new AppException(409, "Only queued or running builds can be cancelled.");
        build.Status = build.Status == "queued" ? "cancelled" : "cancelling";
        build.Error = "Cancellation requested. Previous outputs are unchanged; incurred usage is not refunded.";
        Save(db, tx, project); return View(build, id);
    });
    internal Work? ClaimNext() => Transaction((db, tx) =>
    {
        using var query = Command(db, tx, "SELECT state FROM projects"); var states = new List<ProjectState>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) states.Add(JsonSerializer.Deserialize<ProjectState>(reader.GetString(0), AppBuildRules.Json)!);
        if (states.Any(project => project.Builds.Any(build => build.Status is "generating" or "building" or "cancelling"))) return null;
        var next = states.Select(project => new { Project = project, Build = project.Builds.FirstOrDefault(build => build.Status == "queued") }).Where(item => item.Build != null).OrderBy(item => item.Build!.CreatedAt).FirstOrDefault();
        if (next == null) return null;
        var head = next.Project; var build = next.Build!;
        var source = head.Builds.SingleOrDefault(item => item.Id == head.Latest)?.Source ?? [];
        var historyItems = head.Builds.Where(item => item.Id != build.Id && !Active(item)).TakeLast(6).Select(item => new { item.Mode, item.Status, item.Prompt, item.Summary, item.Error }).ToList();
        while (historyItems.Count > 1 && JsonSerializer.Serialize(historyItems).Length > 40000) historyItems.RemoveAt(0);
        var history = JsonSerializer.Serialize(historyItems);
        build.Status = "generating"; Save(db, tx, head);
        return new Work(head.Id, head.Target, build.Id, build.Prompt, build.Model, source, history, build.HasImage ? ReadFile(db, tx, "image-" + build.Id) : null, build.References ?? head.References, build.Mode);
    });
    internal string State(string id, string buildId) => Transaction((db, tx) => Build(Read(db, tx, id, null), buildId).Status);
    internal void Stage(string id, string buildId, string status) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, id, null); var build = Build(project, buildId);
        if (build.Status == "cancelling") throw new OperationCanceledException();
        if (!Active(build)) throw new AppException(409, "Build already finished.");
        build.Status = status; Save(db, tx, project); return 0;
    });
    internal void CompleteQuestion(Work work, string answer) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, work.ProjectId, null); var turn = Build(project, work.BuildId);
        if (turn.Mode != "question") throw new InvalidOperationException("Not a question request.");
        if (!Active(turn)) return 0;
        if (turn.Status == "cancelling") { turn.Status = "cancelled"; turn.Error = "Question cancelled; model usage may have been charged."; }
        else
        {
            if (string.IsNullOrWhiteSpace(answer) || answer.Length > 12000) throw new AppException(502, "The model returned an empty or oversized answer.");
            turn.Status = "completed"; turn.Summary = answer; turn.Error = null;
        }
        Save(db, tx, project); return 0;
    });
    internal void Complete(Work work, ProjectPatch? patch, List<ProjectFile> source, byte[]? archive, string? error) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, work.ProjectId, null); var build = Build(project, work.BuildId);
        if (!Active(build)) return 0;
        var cancelled = build.Status == "cancelling";
        build.Status = cancelled ? "cancelled" : error != null ? "failed" : "completed";
        build.Error = cancelled ? "Cancelled. Previous outputs are unchanged; usage may have been charged." : error;
        if (build.Status == "completed")
        {
            if (build.Mode == "question") throw new InvalidOperationException("Question requests cannot publish files or assets.");
            if (archive == null || patch == null) throw new InvalidOperationException("Missing build output.");
            BuildArtifacts.Validate(archive, work.Target, source);
            if (work.Target == "android")
            {
                var signing = BuildArtifacts.SigningInfo(archive, source);
                if (signing == null && project.AndroidCertificate != null) throw new AppException(409, "Missing project signing identity; no APK published.");
                if (signing != null)
                {
                    if (project.AndroidCertificate != null && !string.Equals(project.AndroidCertificate, signing.CertificateSha256, StringComparison.OrdinalIgnoreCase))
                        throw new AppException(409, "Project signing certificate changed; no APK published. Restore the original signing key.");
                    if (signing.VersionCode <= project.AndroidVersionCode) throw new AppException(409, "Android version code must increase; no APK published.");
                    project.AndroidCertificate = signing.CertificateSha256;
                    project.AndroidVersionCode = signing.VersionCode;
                    build.AndroidSigning = signing;
                }
            }
            build.Source = source; build.Summary = patch.Summary; project.Latest = build.Id;
            BuildAsset SaveAsset(string name, byte[] bytes, string type)
            {
                var assetId = Guid.NewGuid().ToString("N"); PutFile(db, tx, project.Id, assetId, bytes, type); return new(assetId, name, bytes.Length, type);
            }
            var archiveName = work.Target switch { "web" => "website-and-source.zip", "windows" => "windows-software-and-source.zip", _ => "android-apk-and-source.zip" };
            build.Assets.Add(SaveAsset(archiveName, archive, "application/zip"));
            if (work.Target == "windows")
            {
                using var package = new ZipArchive(new MemoryStream(archive));
                using var bytes = new MemoryStream();
                using (var sources = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
                    foreach (var entry in package.Entries.Where(entry => entry.FullName.StartsWith("source/", StringComparison.Ordinal) && !entry.FullName.EndsWith('/')))
                    {
                        using var input = entry.Open(); using var output = sources.CreateEntry(entry.FullName["source/".Length..]).Open(); input.CopyTo(output);
                    }
                build.Assets.Add(SaveAsset("windows-source.zip", bytes.ToArray(), "application/zip"));
            }
            if (work.Target == "android")
            {
                var apkName = AndroidAppIdentity.Read(source).ApkFileName;
                using var zip = new ZipArchive(new MemoryStream(archive)); using var apk = zip.GetEntry(apkName)!.Open(); using var bytes = new MemoryStream(); apk.CopyTo(bytes);
                build.Assets.Add(SaveAsset(apkName, bytes.ToArray(), "application/vnd.android.package-archive"));
            }
        }
        Save(db, tx, project); return 0;
    });
    internal void RecoverOnStartup() => Transaction((db, tx) =>
    {
        using var query = Command(db, tx, "SELECT state FROM projects"); var states = new List<ProjectState>();
        using (var reader = query.ExecuteReader()) while (reader.Read()) states.Add(JsonSerializer.Deserialize<ProjectState>(reader.GetString(0), AppBuildRules.Json)!);
        foreach (var project in states)
        {
            foreach (var build in project.Builds.Where(build => build.Status is "generating" or "building" or "cancelling"))
            { build.Status = build.Status == "cancelling" ? "cancelled" : "failed"; build.Error = "The VM service restarted during this build. Review before retrying; usage may have been charged."; }
            Save(db, tx, project);
        }
        return 0;
    });
    private static void PutFile(SqliteConnection db, SqliteTransaction tx, string project, string id, byte[] bytes, string type)
    {
        using var insert = Command(db, tx, "INSERT INTO files VALUES($id,$project,$content,$type)", ("$id", id), ("$project", project), ("$content", bytes), ("$type", type)); insert.ExecuteNonQuery();
    }
    private static ImageData ReadFile(SqliteConnection db, SqliteTransaction tx, string id)
    {
        using var command = Command(db, tx, "SELECT content,type FROM files WHERE id=$id", ("$id", id)); using var reader = command.ExecuteReader();
        if (!reader.Read()) throw new AppException(404, "File not found."); return new((byte[])reader[0], reader.GetString(1));
    }
    internal ImageData? Reference(string id, string buildId, string? owner = null) => Transaction((db, tx) => Build(Read(db, tx, id, owner), buildId).HasImage ? ReadFile(db, tx, "image-" + buildId) : null);
    public (BuildAsset Asset, Stream Content) Download(string id, string buildId, string assetId, string owner) => Transaction((db, tx) =>
    {
        var build = Build(Read(db, tx, id, owner), buildId);
        var asset = build.Assets.SingleOrDefault(item => item.Id == assetId) ?? throw new AppException(404, "Asset not found.");
        return (asset, (Stream)new MemoryStream(ReadFile(db, tx, assetId).Bytes, writable: false));
    });
    private static BuildAsset ShareableAsset(SqliteConnection db, SqliteTransaction tx, string projectId, string buildId, string assetId, string owner)
    {
        var build = Build(Read(db, tx, projectId, owner), buildId);
        if (build.Status != "completed") throw new AppException(404, "Asset not found.");
        return build.Assets.SingleOrDefault(asset => asset.Id == assetId) ?? throw new AppException(404, "Asset not found.");
    }
    public AssetShareLink ShareAsset(string projectId, string buildId, string assetId, string owner) => Transaction((db, tx) =>
    {
        ShareableAsset(db, tx, projectId, buildId, assetId, owner);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        var expires = timeProvider.GetUtcNow().AddDays(7).ToUnixTimeSeconds();
        using var save = Command(db, tx, "INSERT INTO asset_shares VALUES($hash,$asset,$project,$build,$owner,$expires) ON CONFLICT(asset) DO UPDATE SET token_hash=$hash, expires=$expires", ("$hash", hash), ("$asset", assetId), ("$project", projectId), ("$build", buildId), ("$owner", owner), ("$expires", expires));
        save.ExecuteNonQuery();
        return new AssetShareLink("/share/" + token, DateTimeOffset.FromUnixTimeSeconds(expires));
    });
    public AssetShareStatus ShareStatus(string projectId, string buildId, string assetId, string owner) => Transaction((db, tx) =>
    {
        ShareableAsset(db, tx, projectId, buildId, assetId, owner);
        using var query = Command(db, tx, "SELECT expires FROM asset_shares WHERE asset=$asset AND expires>$now", ("$asset", assetId), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds()));
        var expires = query.ExecuteScalar();
        return new AssetShareStatus(expires == null ? null : DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(expires)));
    });
    public void RevokeShare(string projectId, string buildId, string assetId, string owner) => Transaction((db, tx) =>
    {
        ShareableAsset(db, tx, projectId, buildId, assetId, owner);
        using var remove = Command(db, tx, "DELETE FROM asset_shares WHERE asset=$asset", ("$asset", assetId));
        return remove.ExecuteNonQuery();
    });
    internal sealed record SharedAsset(BuildAsset Asset, string Owner, DateTimeOffset ExpiresAt, byte[]? Bytes);
    internal SharedAsset ReadSharedAsset(string token, bool download = false) => Transaction((db, tx) =>
    {
        if (token.Length != 64 || token.Any(character => !char.IsAsciiHexDigit(character))) throw new AppException(404, "Share link expired or unavailable.");
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(token)));
        using var query = Command(db, tx, "SELECT project,build,asset,owner,expires FROM asset_shares WHERE token_hash=$hash AND expires>$now", ("$hash", hash), ("$now", timeProvider.GetUtcNow().ToUnixTimeSeconds()));
        using var reader = query.ExecuteReader();
        if (!reader.Read()) throw new AppException(404, "Share link expired or unavailable.");
        var project = reader.GetString(0); var build = reader.GetString(1); var assetId = reader.GetString(2); var owner = reader.GetString(3); var expires = reader.GetInt64(4);
        reader.Close();
        var asset = ShareableAsset(db, tx, project, build, assetId, owner);
        return new SharedAsset(asset, owner, DateTimeOffset.FromUnixTimeSeconds(expires), download ? ReadFile(db, tx, assetId).Bytes : null);
    });
    public void DeleteAsset(string id, string buildId, string assetId, string owner) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, id, owner);
        if (project.Builds.Any(Active)) throw new AppException(409, "Cancel active builds first.");
        var build = Build(project, buildId); if (build.Assets.RemoveAll(item => item.Id == assetId) != 1) throw new AppException(404, "Asset not found.");
        using var command = Command(db, tx, "DELETE FROM files WHERE id=$id", ("$id", assetId)); command.ExecuteNonQuery(); Save(db, tx, project); return 0;
    });
    public void Delete(string id, string owner) => Transaction((db, tx) =>
    {
        var project = Read(db, tx, id, owner); if (project.Builds.Any(Active)) throw new AppException(409, "Cancel active builds first.");
        using var command = Command(db, tx, "DELETE FROM projects WHERE id=$id", ("$id", id)); command.ExecuteNonQuery(); return 0;
    });
}