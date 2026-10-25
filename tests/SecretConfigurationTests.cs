using System.Text;
using ImageChat;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace ImageChat.Tests;

public sealed class SecretConfigurationTests
{
    private const string SecretUri = "https://fixture.vault.azure.net/secrets/foundryconfig";
    private const string PrivateMarker = "private-secret-never-log";

    [Theory]
    [InlineData("")]
    [InlineData("/0123456789abcdef0123456789abcdef")]
    public async Task LoadsJsonInMemoryWithoutListingSecretsAndPreservesPrecedence(string suffix)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["Foundry:ApiKey"] = "old", ["AppBuild:MaxOutputTokens"] = "32768" });
        var calls = 0;
        await SecretConfiguration.AddKeyVaultAsync(config, SecretUri + suffix, (vault, name, version, token) =>
        {
            calls++;
            Assert.Equal("https://fixture.vault.azure.net/", vault.AbsoluteUri);
            Assert.Equal("foundryconfig", name);
            Assert.Equal(suffix.Length == 0 ? null : suffix[1..], version);
            Assert.True(token.CanBeCanceled);
            return Task.FromResult("{\"Foundry\":{\"ApiKey\":\"" + PrivateMarker + "\"},\"AppBuild\":{\"ModelConnections\":{\"gpt-6-astra\":{\"ApiKey\":\"astra-test\"}}}}");
        });
        Assert.Equal(1, calls);
        Assert.Equal(PrivateMarker, config["Foundry:ApiKey"]);
        Assert.Equal("astra-test", config["AppBuild:ModelConnections:gpt-6-astra:ApiKey"]);
        Assert.Equal("32768", config["AppBuild:MaxOutputTokens"]);
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["Foundry:ApiKey"] = "final-override" });
        Assert.Equal("final-override", config["Foundry:ApiKey"]);
    }

    [Theory]
    [InlineData("http://fixture.vault.azure.net/secrets/config")]
    [InlineData("https://fixture.example/secrets/config")]
    [InlineData("https://fixture.vault.azure.net.evil.test/secrets/config")]
    [InlineData("https://user:password@fixture.vault.azure.net/secrets/config")]
    [InlineData("https://fixture.vault.azure.net/secrets/config?key=private")]
    [InlineData("https://fixture.vault.azure.net/secrets/config#private")]
    [InlineData("https://fixture.vault.azure.net:8443/secrets/config")]
    [InlineData("https://fixture.vault.azure.net/secrets/../config")]
    [InlineData("https://fixture.vault.azure.net/secrets/config/bad-version")]
    [InlineData("https://fixture.vault.azure.net/")]
    public async Task InvalidUriFailsBeforeCredentialsOrNetwork(string uri)
    {
        var calls = 0;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SecretConfiguration.AddKeyVaultAsync(new(), uri, (_, _, _, _) =>
        {
            calls++;
            return Task.FromResult("{}");
        }));
        Assert.Equal(0, calls);
        Assert.DoesNotContain(uri, error.ToString());
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("")]
    [InlineData("{\"Foundry\":{\"ApiKey\":\"private-secret-never-log\"},\"bad\":}")]
    public async Task MalformedSecretFailsClosedAndDoesNotLeakParseErrors(string value)
    {
        var config = new ConfigurationManager();
        config.AddInMemoryCollection(new Dictionary<string, string?> { ["Foundry:ApiKey"] = "old" });
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SecretConfiguration.AddKeyVaultAsync(config, SecretUri, (_, _, _, _) => Task.FromResult(value)));
        Assert.DoesNotContain(PrivateMarker, error.ToString());
        Assert.Null(error.InnerException);
        Assert.Equal("old", config["Foundry:ApiKey"]);
    }

    [Fact]
    public async Task OversizedSecretIsRejected()
    {
        var value = "{\"value\":\"" + new string('x', 26 * 1024) + "\"}";
        await Assert.ThrowsAsync<InvalidOperationException>(() => SecretConfiguration.AddKeyVaultAsync(new(), SecretUri, (_, _, _, _) => Task.FromResult(value)));
    }

    [Fact]
    public async Task ProviderAndCancellationErrorsAreRedacted()
    {
        foreach (var failure in new Exception[] { new Azure.RequestFailedException(403, PrivateMarker), new OperationCanceledException(PrivateMarker) })
        {
            var error = await Assert.ThrowsAsync<InvalidOperationException>(() => SecretConfiguration.AddKeyVaultAsync(new(), SecretUri, (_, _, _, _) => Task.FromException<string>(failure)));
            Assert.DoesNotContain(PrivateMarker, error.ToString());
            Assert.Null(error.InnerException);
        }
    }
}