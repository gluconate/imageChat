using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace ImageChat;

public sealed record ProjectFile(string Path, string Content);
public sealed record ProjectPatch(string Summary, List<ProjectFile> Files, List<string>? Delete = null);
public sealed record BuildAsset(string Id, string Name, long Bytes, string ContentType);
public sealed record AndroidSigningInfo(int VersionCode, string CertificateSha256, string ApplicationId);
public sealed record AppBuildView(string Id, string Prompt, string Status, string CreatedAt, string? Summary,
    string? Error, List<BuildAsset> Assets, string? Model = null, string? RetryOf = null, string? RetriedBy = null, string? ImageUrl = null, string Mode = "build", AndroidSigningInfo? AndroidSigning = null, List<ProjectReferenceView>? References = null);
public sealed record AppProjectView(string Id, string Title, string Target, string UpdatedAt, string? ActiveBuild,
    List<AppBuildView> Builds, bool CanReference = false, List<ProjectReferenceView>? References = null);
public sealed record ProjectReferenceView(string ProjectId, string BuildId, string Title, string Target);
public sealed record AppBuildInput(string Prompt, string? ExpectedBuild = null, string? Model = null, string Mode = "build");
public sealed record AppBuildRetryInput(string? ExpectedBuild = null, string? Model = null);
public sealed record AppProjectInput(string Title, string Target, List<string>? ReferenceProjectIds = null);

internal static class ProjectMentions
{
    internal static List<string> Resolve(string prompt, IReadOnlyList<(string Id, string Title)> projects)
    {
        var result = new List<string>();
        for (var index = 0; index < prompt.Length; index++)
        {
            if (prompt[index] != '@' || (index > 0 && !char.IsWhiteSpace(prompt[index - 1]) && prompt[index - 1] is not ('(' or '['))) continue;
            string? id = null;
            if (index + 1 < prompt.Length && prompt[index + 1] == '{')
            {
                var end = prompt.IndexOf('}', index + 2);
                if (end < 0 || !Guid.TryParseExact(prompt[(index + 2)..end], "N", out var parsed)) throw new AppException(400, "Invalid project mention. Choose a project suggestion.");
                id = parsed.ToString("N"); index = end;
            }
            else
            {
                string? title = null;
                if (index + 1 < prompt.Length && prompt[index + 1] == '"')
                {
                    var match = Regex.Match(prompt[index..], "^@(\"(?:\\\\.|[^\"\\\\])*\")", RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
                    if (!match.Success) throw new AppException(400, "Close the quoted project mention or choose a suggestion.");
                    try { title = JsonSerializer.Deserialize<string>(match.Groups[1].Value); }
                    catch (JsonException) { throw new AppException(400, "Invalid quoted project name."); }
                    index += match.Length - 1;
                }
                else
                {
                    title = projects.Select(project => project.Title).OrderByDescending(name => name.Length).FirstOrDefault(name =>
                        prompt.AsSpan(index + 1).StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                        (index + 1 + name.Length == prompt.Length || !char.IsLetterOrDigit(prompt[index + 1 + name.Length]) && prompt[index + 1 + name.Length] != '_'));
                    if (title == null) continue;
                    index += title.Length;
                }
                var matches = projects.Where(project => string.Equals(project.Title, title, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (matches.Length == 0) throw new AppException(404, "Referenced project is unavailable to this account.");
                if (matches.Length != 1) throw new AppException(409, "More than one of your projects has that name. Choose a project suggestion to identify it.");
                id = matches[0].Id;
            }
            if (!result.Contains(id)) result.Add(id);
            if (result.Count > AppBuildRules.MaxReferenceProjects) throw new AppException(400, "Reference up to two projects in one message.");
        }
        return result;
    }
}

public sealed record AndroidAppIdentity(string ApplicationId = "com.frame.generated", string ApkFileName = "app-debug.apk", bool XposedApi = false)
{
    public const string FileName = "android-app.json";
    public static AndroidAppIdentity Read(IEnumerable<ProjectFile> files)
    {
        var file = files.SingleOrDefault(file => file.Path == FileName);
        if (file == null) return new();
        try
        {
            if (file.Content.Length > 1024) throw new JsonException();
            using var document = JsonDocument.Parse(file.Content, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException();
            var properties = document.RootElement.EnumerateObject().ToArray();
            if (properties.Any(property => property.Name is not ("applicationId" or "apkFileName" or "xposedApi")) || properties.Select(property => property.Name).Distinct(StringComparer.Ordinal).Count() != properties.Length)
                throw new JsonException();
            var identity = JsonSerializer.Deserialize<AndroidAppIdentity>(file.Content, AppBuildRules.Json) ?? throw new JsonException();
            if (identity.ApplicationId is not { Length: >= 3 and <= 150 } ||
                !Regex.IsMatch(identity.ApplicationId, @"\A[a-z][a-z0-9_]*(\.[a-z][a-z0-9_]*)+\z", RegexOptions.CultureInvariant) ||
                identity.ApkFileName is not { Length: >= 5 and <= 68 } ||
                !Regex.IsMatch(identity.ApkFileName, @"\A[A-Za-z0-9][A-Za-z0-9_-]{0,63}\.apk\z", RegexOptions.CultureInvariant) ||
                Regex.IsMatch(identity.ApkFileName, @"\A(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\.apk\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
                throw new JsonException();
            return identity;
        }
        catch (JsonException)
        {
            throw new AppException(400, "android-app.json permits only a lowercase dotted applicationId, a safe .apk filename (no paths or reserved device names), and an optional boolean xposedApi.");
        }
    }
}

public sealed record AppBuildModelStatus(string Id, bool Configured, string? Message, bool SupportsImages = true);

public sealed class AppBuildModelCatalog(AppBuildOptions options, ChatModelOptions chat)
{
    public const string DefaultModel = ChatModelOptions.ModelId;

    public ChatModelOptions Resolve(string? model)
    {
        var selected = model ?? DefaultModel;
        if (!options.Models.Contains(selected, StringComparer.Ordinal))
            throw new AppException(400, "Choose an available app-building model.");
        if (options.UnavailableModels.Contains(selected, StringComparer.Ordinal))
            throw new AppException(503, "The selected model deployment is unavailable. Select another model or ask an operator to configure it.");
        return Connection(selected);
    }

    public ChatModelOptions ResolveQueued(string? model) => model == null ? Connection(chat.Deployment) : Resolve(model);

    public AppBuildModelStatus[] Statuses() => options.Models.Select(model =>
    {
        var error = options.UnavailableModels.Contains(model, StringComparer.Ordinal)
            ? "Deployment not available on the configured endpoint." : Connection(model).ConfigurationError();
        return new AppBuildModelStatus(model, error == null, error, Connection(model).SupportsImages);
    }).ToArray();

    private ChatModelOptions Connection(string deployment)
    {
        if (options.OutputConfigurationError() is { } error) throw new AppException(503, error);
        var overridden = options.ModelConnections.TryGetValue(deployment, out var configured);
        var connection = JsonSerializer.Deserialize<ChatModelOptions>(JsonSerializer.Serialize(overridden ? configured! : chat))!;
        if (!overridden) connection.Deployment = deployment;
        connection.MaxOutputTokens = options.MaxOutputTokens;
        var inputCharacters = deployment == "gpt-6-astra" ? options.AstraMaxContextCharacters : 256000;
        connection.MaxPromptCharacters = inputCharacters;
        connection.MaxContextCharacters = Math.Max(connection.MaxContextCharacters, inputCharacters);
        return connection;
    }
}

public static class AppBuildRules
{
    public const int MaxFiles = 64;
    public const int MaxSourceBytes = 128 * 1024;
    public const int MaxReferenceProjects = 2;
    public const int MaxReferenceCharacters = 96000;
    public const int MaxArtifactBytes = 64 * 1024 * 1024;
    public static int ArtifactLimit(string target) => target == "windows" ? 128 * 1024 * 1024 : MaxArtifactBytes;
    public const string AndroidPackage = "com.frame.generated";
    public const string AndroidManifestPath = "app/src/main/AndroidManifest.xml";
    public const string ImageOnlyPrompt = "Build an app based on this reference image, matching its layout and visual design.";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Target(string target)
    {
        if (target is not ("web" or "android" or "windows")) throw new AppException(400, "Choose Website, Android, or Windows desktop software.");
    }

    public static string Prompt(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt) || prompt.Length > 8000)
            throw new AppException(400, "Describe the app in 1 to 8,000 characters.");
        return prompt.Trim();
    }

    public static void Path(string path, string target)
    {
        Target(target);
        if (string.IsNullOrWhiteSpace(path) || path.Length > 160 || path.StartsWith('/') ||
            path.Split('/').Any(segment => segment.Length == 0 || segment is "." or ".." || segment.StartsWith('.')) ||
            path.Any(character => !(char.IsAsciiLetterOrDigit(character) || character is '/' or '-' or '_' or '.')))
            throw new AppException(400, "Generated source contains an unsafe file path.");
        var allowed = target switch
        {
            "web" => path == "index.html" || ((path.StartsWith("src/", StringComparison.Ordinal) || path.StartsWith("public/", StringComparison.Ordinal)) &&
                new[] { ".js", ".css", ".html", ".json", ".svg" }.Contains(System.IO.Path.GetExtension(path), StringComparer.Ordinal)),
            "windows" => path == "README.md" ||
                (path.StartsWith("src/", StringComparison.Ordinal) && path.EndsWith(".cs", StringComparison.Ordinal)) ||
                (path.StartsWith("assets/", StringComparison.Ordinal) && new[] { ".json", ".txt", ".csv", ".svg" }.Contains(System.IO.Path.GetExtension(path), StringComparer.Ordinal)),
            _ => path is AndroidAppIdentity.FileName or AndroidManifestPath or "README.md" or "app/src/main/assets/xposed_init" ||
                (path.StartsWith("app/src/main/java/com/frame/generated/", StringComparison.Ordinal) && path.EndsWith(".java", StringComparison.Ordinal)) ||
                (path.StartsWith("app/src/main/res/", StringComparison.Ordinal) && path.EndsWith(".xml", StringComparison.Ordinal)) ||
                (path.StartsWith("app/src/main/assets/", StringComparison.Ordinal) && new[] { ".txt", ".json", ".html", ".css", ".js", ".svg", ".sh" }.Contains(System.IO.Path.GetExtension(path), StringComparer.Ordinal))
        };
        if (!allowed) throw new AppException(400, "Generated source cannot change build scripts, toolchain dependencies, or unsupported file types.");
    }

    public static List<ProjectFile> Apply(string target, IReadOnlyList<ProjectFile> previous, ProjectPatch patch)
    {
        Target(target);
        if (patch.Files == null || patch.Files.Count > MaxFiles || patch.Delete?.Count > MaxFiles ||
            string.IsNullOrWhiteSpace(patch.Summary) || patch.Summary.Length > 2000)
            throw new AppException(400, "The model returned an invalid source patch.");
        var files = new Dictionary<string, ProjectFile>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in previous) { Path(file.Path, target); files.Add(file.Path, file); }
        foreach (var path in patch.Delete ?? []) { Path(path, target); files.Remove(path); }
        var changed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in patch.Files)
        {
            if (file == null || file.Content == null) throw new AppException(400, "Generated file content is missing.");
            Path(file.Path, target);
            if (!changed.Add(file.Path)) throw new AppException(400, "Generated file paths must be unique.");
            files[file.Path] = file;
        }
        if (files.Count > MaxFiles || files.Values.Sum(file => (long)Encoding.UTF8.GetByteCount(file.Content)) > MaxSourceBytes)
            throw new AppException(400, "This project exceeds the source size limit.");
        var entry = target switch { "web" => "index.html", "windows" => "src/Program.cs", _ => files.ContainsKey(AndroidManifestPath) ? AndroidManifestPath : "app/src/main/java/com/frame/generated/MainActivity.java" };
        if (!files.ContainsKey(entry)) throw new AppException(400, "The generated project is missing its entry point.");
        if (target == "android")
        {
            var identity = AndroidAppIdentity.Read(files.Values);
            if (files.TryGetValue(AndroidManifestPath, out var manifest))
            {
                try
                {
                    using var reader = XmlReader.Create(new StringReader(manifest.Content), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxSourceBytes });
                    var document = XDocument.Load(reader);
                    if (document.Root?.Name != "manifest" || document.Root.Elements("application").Count() != 1)
                        throw new XmlException();
                    XNamespace android = "http://schemas.android.com/apk/res/android";
                    if (new[] { "versionCode", "versionCodeMajor", "versionName" }.Any(name => document.Root.Attribute(android + name) != null))
                        throw new AppException(400, "Android versions are allocated by the framework. Remove versionCode, versionCodeMajor and versionName from the manifest.");
                }
                catch (XmlException) { throw new AppException(400, "Supply a valid Android manifest with one application element, no DTDs or external entities."); }
            }
            if (identity.XposedApi && (!files.ContainsKey(AndroidManifestPath) || !files.TryGetValue("app/src/main/assets/xposed_init", out var entries) || string.IsNullOrWhiteSpace(entries.Content)))
                throw new AppException(400, "Xposed builds require a custom manifest with module metadata and app/src/main/assets/xposed_init entry classes.");
        }
        return files.Values.OrderBy(file => file.Path, StringComparer.Ordinal).ToList();
    }
}