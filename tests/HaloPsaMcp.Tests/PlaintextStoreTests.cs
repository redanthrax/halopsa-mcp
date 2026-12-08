using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public sealed class PlaintextStoreTests : IDisposable {
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "halopsa-mcp-plaintext-" + Guid.NewGuid().ToString("N"));

    public PlaintextStoreTests() => Directory.CreateDirectory(_dir);

    [Fact]
    public async Task A_planted_plaintext_token_file_is_not_loaded() {
        var path = Path.Combine(_dir, "tokens.json");
        await File.WriteAllTextAsync(path,
            """{"mcp_planted":{"access_token":"halo","refresh_token":"r","expires_at":99999999999999,"mcp_refresh_token":"mcr_planted"}}""");

        using var store = new FileTokenStore(
            new AppConfig { AuthBaseUrl = "http://localhost", HaloPsa = new HaloPsaSettings { TokenStorePath = path } },
            DataProtectionProvider.Create(new DirectoryInfo(Path.Combine(_dir, "keys"))),
            NullLogger<FileTokenStore>.Instance);

        Assert.Null(await store.GetTokenAsync("mcp_planted"));
        Assert.Equal(0, await store.GetSessionCountAsync());
    }

    public void Dispose() {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }
}
