using System.Text;
using System.Text.Json;

namespace ImageChat;

public sealed record ProjectFile(string Path, string Content);
public sealed record ProjectPatch(string Summary, List<ProjectFile> Files, List<string>? Delete = null);
public sealed record BuildAsset(string Id, string Name, long Bytes, string ContentType);
public sealed record AppBuildView(string Id, string Prompt, string Status, string CreatedAt, string? Summary,
    string? Error, List<BuildAsset> Assets, string? Model = null, string? RetryOf = null, string? RetriedBy = null, string? ImageUrl = null);
public sealed record AppProjectView(string Id, string Title, string Target, string UpdatedAt, string? ActiveBuild,
    List<AppBuildView> Builds);
public sealed record AppBuildInput(string Prompt, string? ExpectedBuild = null, string? Model = null);
public sealed record AppBuildRetryInput(string? ExpectedBuild = null, string? Model = null);
public sealed record AppProjectInput(string Title, string Target);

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
    public const int MaxArtifactBytes = 64 * 1024 * 1024;
    public const string AndroidPackage = "com.frame.generated";
    public const string ImageOnlyPrompt = "Build an app based on this reference image, matching its layout and visual design.";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static void Target(string target)
    {
        if (target is not ("web" or "android")) throw new AppException(400, "Choose Website or Android.");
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
        var allowed = target == "web"
            ? path == "index.html" || ((path.StartsWith("src/", StringComparison.Ordinal) || path.StartsWith("public/", StringComparison.Ordinal)) &&
                new[] { ".js", ".css", ".html", ".json", ".svg" }.Contains(System.IO.Path.GetExtension(path), StringComparer.Ordinal))
            : (path.StartsWith("app/src/main/java/com/frame/generated/", StringComparison.Ordinal) && path.EndsWith(".java", StringComparison.Ordinal)) ||
                (path.StartsWith("app/src/main/res/", StringComparison.Ordinal) && path.EndsWith(".xml", StringComparison.Ordinal));
        if (!allowed) throw new AppException(400, "Generated code cannot change build scripts, dependencies, or platform permissions.");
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
        var entry = target == "web" ? "index.html" : "app/src/main/java/com/frame/generated/MainActivity.java";
        if (!files.ContainsKey(entry)) throw new AppException(400, "The generated project is missing its entry point.");
        return files.Values.OrderBy(file => file.Path, StringComparer.Ordinal).ToList();
    }
}