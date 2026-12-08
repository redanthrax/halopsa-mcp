using HaloPsaMcp.Modules.Authentication.Services;
using HaloPsaMcp.Modules.Common.Security;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace HaloPsaMcp.Tests;

public class ToolAuditUserHintTests {
    [Fact]
    public void Audit_user_stays_the_same_across_access_token_rotation() {
        string? HintFor(string bearer) {
            var ctx = new DefaultHttpContext();
            ctx.Request.Headers.Authorization = "Bearer " + bearer;
            ctx.Items[McpAuthenticationService.McpSessionIdContextKey] = "0123456789abcdef0123456789abcdef";
            return ToolAuditHelper.ResolveUserHint(ctx, null!);
        }

        var first = HintFor("mcp_first_access_token_value");

        Assert.StartsWith("session:", first, StringComparison.Ordinal);
        Assert.Equal(first, HintFor("mcp_second_access_token_value"));
    }
}
