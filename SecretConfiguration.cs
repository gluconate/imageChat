using System.Text;
using System.Text.RegularExpressions;
using Azure.Core;
using Azure.Security.KeyVault.Secrets;

namespace ImageChat;

public static class SecretConfiguration
{
    private const int MaxSecretBytes = 25 * 1024;

    public static Task AddKeyVaultAsync(ConfigurationManager configuration, string secretUri, TokenCredential credential,
        CancellationToken cancellationToken = default) => AddKeyVaultAsync(configuration, secretUri, async (vault, name, version, token) =>
        {
            var options = new SecretClientOptions();
            options.Diagnostics.IsLoggingContentEnabled = false;
            options.Retry.MaxRetries = 2;
            options.Retry.NetworkTimeout = TimeSpan.FromSeconds(10);
            var secret = await new SecretClient(vault, credential, options).GetSecretAsync(name, version, token);
            return secret.Value.Value;
        }, cancellationToken);

    internal static async Task AddKeyVaultAsync(ConfigurationManager configuration, string secretUri,
        Func<Uri, string, string?, CancellationToken, Task<string>> readSecret, CancellationToken cancellationToken = default)
    {
        if (!Uri.TryCreate(secretUri, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            !Regex.IsMatch(secretUri, @"^https://[a-zA-Z0-9-]+\.vault\.(azure\.net|usgovcloudapi\.net|azure\.cn)/secrets/[a-zA-Z0-9-]{1,127}(/[a-fA-F0-9]{32})?$"))
            throw new InvalidOperationException("Set a valid HTTPS Key Vault secret URI, optionally pinned to a version. Credentials, query strings and fragments are not allowed.");
        var parts = uri.AbsolutePath.Split('/');
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(30));
            var value = await readSecret(new Uri(uri.GetLeftPart(UriPartial.Authority)), parts[2], parts.Length == 4 ? parts[3] : null, deadline.Token);
            if (string.IsNullOrWhiteSpace(value) || Encoding.UTF8.GetByteCount(value) > MaxSecretBytes)
                throw new InvalidDataException();
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes(value));
            var secrets = new ConfigurationBuilder().AddJsonStream(stream).Build();
            configuration.AddInMemoryCollection(secrets.AsEnumerable());
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            throw new InvalidOperationException("Key Vault configuration could not be loaded. Check Azure sign-in, secret-read permission, network access and the secret's JSON format. Secret values and provider errors are not logged.");
        }
    }
}