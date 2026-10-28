namespace ImageChat;

public sealed class AppBuildOptions
{
    public const int MaxResponseCharacters = 256000;
    public bool Enabled { get; set; } = true;
    public string RunnerPath { get; set; } = "/opt/frame-vm/ops/build.py";
    public int MaxIterations { get; set; } = 3;
    public int MaxOutputTokens { get; set; } = 32768;
    public int ModelTimeoutSeconds { get; set; } = 480;
    public int AstraMaxContextCharacters { get; set; } = 1000000;
    public string[] Models { get; set; } = [AppBuildModelCatalog.DefaultModel, ChatModelOptions.ModelId];
    public string[] UnavailableModels { get; set; } = [];
    public Dictionary<string, ChatModelOptions> ModelConnections { get; set; } = new(StringComparer.Ordinal);
    internal string? OutputConfigurationError() => MaxOutputTokens is < 1024 or > 65536 ? "Invalid output token budget." :
        ModelTimeoutSeconds is < 30 or > 600 ? "Invalid model timeout." : AstraMaxContextCharacters is < 256000 or > 1000000 ? "Invalid Astra context budget." : null;
    public string? ConfigurationError() => !Enabled ? "App generation is disabled." : OutputConfigurationError() ??
        (MaxIterations is < 1 or > 3 || !Path.IsPathFullyQualified(RunnerPath) ? "Native builder is not configured." : null);
}

public sealed record SandboxResult(bool Success, string Log, byte[]? Archive);
public interface IAppBuildSandbox
{
    Task<SandboxResult> BuildAsync(string projectId, string buildId, int attempt, string target, List<ProjectFile> files, CancellationToken cancellationToken);
}