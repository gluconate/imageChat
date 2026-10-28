using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace ImageChat;

internal static class BuildArtifacts
{
    internal static AndroidSigningInfo? SigningInfo(byte[] bytes, List<ProjectFile> source)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes));
        var entry = archive.GetEntry("android-build.json");
        if (entry == null) return null;
        if (entry.Length > 4096) throw new AppException(400, "Invalid signing metadata.");
        using var stream = entry.Open();
        var info = JsonSerializer.Deserialize<AndroidSigningInfo>(stream, AppBuildRules.Json);
        if (info == null || info.VersionCode is < 1 or > 2100000000 || info.CertificateSha256 is not { Length: 64 } ||
            info.CertificateSha256.Any(character => !char.IsAsciiHexDigit(character)) || info.ApplicationId != AndroidAppIdentity.Read(source).ApplicationId)
            throw new AppException(400, "Invalid signing metadata.");
        return info;
    }
    internal static void Validate(byte[] bytes, string target, List<ProjectFile>? source = null)
    {
        AppBuildRules.Target(target);
        if (bytes.Length > AppBuildRules.ArtifactLimit(target)) throw new AppException(413, "Artifact exceeds the limit.");
        using var archive = new ZipArchive(new MemoryStream(bytes));
        if (archive.Entries.Count > 256 || archive.Entries.Sum(entry => entry.Length) > (target == "windows" ? 384L : 128L) * 1024 * 1024) throw new AppException(413, "Archive exceeds the limit.");
        foreach (var entry in archive.Entries)
            if (entry.FullName.StartsWith('/') || entry.FullName.Contains('\\') || entry.FullName.Contains(':') || entry.FullName.Split('/').Any(segment => segment is ".." or ".") || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new AppException(400, "Unsafe artifact path.");
        var output = target switch { "web" => "site/index.html", "windows" => "app/Software.exe", _ => AndroidAppIdentity.Read(source ?? []).ApkFileName };
        if (!archive.Entries.Any(entry => entry.FullName == output && entry.Length > 0)) throw new AppException(400, "Missing build output.");
        if (target == "windows")
        {
            if (archive.Entries.Select(entry => entry.FullName).Distinct(StringComparer.OrdinalIgnoreCase).Count() != archive.Entries.Count)
                throw new AppException(400, "Duplicate software archive paths.");
            foreach (var required in new[] { "source/src/Program.cs", "source/Software.csproj", "source/NuGet.Config", "source/app.manifest", "source/BUILD.txt" })
                if (archive.GetEntry(required) is not { Length: > 0 }) throw new AppException(400, "Incomplete software source archive.");
            using var executable = archive.GetEntry(output)!.Open();
            if (executable.ReadByte() != 'M' || executable.ReadByte() != 'Z') throw new AppException(400, "Invalid Windows executable.");
        }
    }
}

public sealed class NativeBuildSandbox(AppBuildOptions options, AppProjectStore store) : IAppBuildSandbox
{
    public async Task<SandboxResult> BuildAsync(string projectId, string buildId, int attempt, string target, List<ProjectFile> files, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsLinux()) throw new AppException(503, "Native builds require the configured Linux VM.");
        var start = new ProcessStartInfo("/usr/bin/sudo") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        start.ArgumentList.Add("-n"); start.ArgumentList.Add(options.RunnerPath); start.ArgumentList.Add("run"); start.ArgumentList.Add(buildId); start.ArgumentList.Add(attempt.ToString());
        start.Environment.Clear(); start.Environment["PATH"] = "/usr/bin:/bin";
        using var process = Process.Start(start) ?? throw new AppException(503, "Build runner did not start.");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); deadline.CancelAfter(TimeSpan.FromMinutes(7));
        try
        {
            var output = ReadBounded(process.StandardOutput.BaseStream, (target == "windows" ? 180 : 90) * 1024 * 1024, deadline.Token);
            var errors = ReadBounded(process.StandardError.BaseStream, 64 * 1024, deadline.Token);
            var signing = target == "android" ? store.SigningState(projectId) : (Certificate: (string?)null, VersionCode: 0);
            await process.StandardInput.WriteAsync(JsonSerializer.Serialize(new { target, files, projectId, expectedCertificate = signing.Certificate, minimumVersion = signing.VersionCode }, AppBuildRules.Json).AsMemory(), deadline.Token);
            process.StandardInput.Close();
            await Task.WhenAll(process.WaitForExitAsync(deadline.Token), output, errors);
            if (process.ExitCode != 0) throw new AppException(503, "Native build runner failed. Check its setup.");
            var result = JsonSerializer.Deserialize<SandboxResult>(await output, AppBuildRules.Json) ?? throw new AppException(502, "Invalid build result.");
            if (result.Success)
            {
                BuildArtifacts.Validate(result.Archive ?? [], target, files);
                if (target == "android" && BuildArtifacts.SigningInfo(result.Archive!, files) == null) throw new AppException(502, "Missing project signing metadata.");
            }
            return result;
        }
        finally
        {
            if (!process.HasExited)
            {
                var stop = new ProcessStartInfo("/usr/bin/sudo") { UseShellExecute = false };
                foreach (var argument in new[] { "-n", options.RunnerPath, "stop", buildId, attempt.ToString() }) stop.ArgumentList.Add(argument);
                using var stopper = Process.Start(stop);
                using var stopTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                if (stopper != null) await stopper.WaitForExitAsync(stopTimeout.Token);
                await process.WaitForExitAsync(stopTimeout.Token);
            }
        }
    }
    private static async Task<byte[]> ReadBounded(Stream stream, int maximum, CancellationToken token)
    {
        using var bytes = new MemoryStream(); var buffer = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(buffer, token)) != 0)
        {
            if (bytes.Length + count > maximum) throw new AppException(413, "Builder output exceeds the limit.");
            bytes.Write(buffer, 0, count);
        }
        return bytes.ToArray();
    }
}