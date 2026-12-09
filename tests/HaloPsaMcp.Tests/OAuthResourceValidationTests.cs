using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Models;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class OAuthResourceValidationTests {
    private static AppConfig MakeConfig() => new() {
        AuthBaseUrl = "https://halopsa-mcp.example.com",
        PublicBaseUrl = "https://halopsa-mcp.example.com",
        HttpPort = 3000,
        HaloPsa = new HaloPsaSettings {
            Url = "https://tenant.halopsa.com",
            ClientId = "test",
            TokenStorePath = "./data/tokens.json"
        }
    };

    [Fact]
    public void ExpectedResource_uses_mcp_endpoint_path() {
        Assert.Equal(
            "https://halopsa-mcp.example.com/mcp",
            OAuthResourceValidation.ExpectedResource(MakeConfig()));
    }

    [Fact]
    public void IsValid_accepts_matching_resource_with_or_without_trailing_slash() {
        var config = MakeConfig();
        Assert.True(OAuthResourceValidation.IsValid(config, "https://halopsa-mcp.example.com/mcp"));
        Assert.True(OAuthResourceValidation.IsValid(config, "https://halopsa-mcp.example.com/mcp/"));
    }

    [Fact]
    public void IsValid_accepts_missing_resource() {
        Assert.True(OAuthResourceValidation.IsValid(MakeConfig(), null));
        Assert.True(OAuthResourceValidation.IsValid(MakeConfig(), ""));
    }

    [Fact]
    public void IsValid_rejects_wrong_resource() {
        Assert.False(OAuthResourceValidation.IsValid(
            MakeConfig(), "https://halopsa-mcp.example.com/other"));
    }

    [Fact]
    public void Equal_urls_accept_only_the_canonical_resource() {
        Assert.Equal(["https://halopsa-mcp.example.com/mcp"], OAuthResourceValidation.AcceptedResources(MakeConfig()));
    }

    [Fact]
    public void Separate_public_url_keeps_the_auth_base_resource_canonical_and_accepts_the_public_alias() {
        var config = new AppConfig {
            AuthBaseUrl = "http://localhost:3010",
            PublicBaseUrl = "https://tunnel.example.com/",
            HaloPsa = new HaloPsaSettings { Url = "https://tenant.halopsa.com", ClientId = "test" }
        };

        Assert.Equal("http://localhost:3010/mcp", OAuthResourceValidation.ExpectedResource(config));
        Assert.True(OAuthResourceValidation.IsValid(config, "http://localhost:3010/mcp"));
        Assert.True(OAuthResourceValidation.IsValid(config, "https://tunnel.example.com/mcp"));
        Assert.False(OAuthResourceValidation.IsValid(config, "https://tunnel.example.com/other"));
        Assert.False(OAuthResourceValidation.IsValid(config, "https://evil.example.com/mcp"));
        Assert.Equal("http://localhost:3010/mcp", OAuthResourceValidation.BindResource(config, null));
    }

    [Fact]
    public void BindResource_defaults_to_expected_when_unspecified() {
        Assert.Equal(
            OAuthResourceValidation.ExpectedResource(MakeConfig()),
            OAuthResourceValidation.BindResource(MakeConfig(), null));
    }
}
