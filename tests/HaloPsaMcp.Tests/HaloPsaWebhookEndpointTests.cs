using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HaloPsaWebhookEndpointTests {
    [Theory]
    [InlineData("""{"ticket_id":42}""", new[] { 42 })]
    [InlineData("""{"ticket_id":"42","client_id":70}""", new[] { 42 })]
    [InlineData("""[{"ticket_id":1},{"faultid":2},{"ticket_id":1}]""", new[] { 1, 2 })]
    [InlineData("""{"client_id":70}""", new int[0])]
    [InlineData("""{"ticket_id":"abc"}""", new int[0])]
    [InlineData("""{"ticket_id":-3}""", new int[0])]
    [InlineData("not json", new int[0])]
    [InlineData("""{"event":"ticket updated by agent","object_id":24211,"content":{"ticket_id":24211}}""", new[] { 24211 })]
    [InlineData("""{"event":"closed","object_id":77,"content":{}}""", new[] { 77 })]
    [InlineData("""{"event":"client updated","object_id":70,"content":{}}""", new int[0])]
    public void Ticket_ids_are_read_from_the_payload(string json, int[] expected) {
        Assert.Equal(expected, HaloPsaWebhookEndpoint.TicketIds(Encoding.UTF8.GetBytes(json)));
    }

    [Theory]
    [InlineData(null, null, "halopsa-mcp:s3cret", false)]
    [InlineData("s3cret", null, "halopsa-mcp:s3cret", true)]
    [InlineData("s3cret", null, "halopsa-mcp:wrong", false)]
    [InlineData("s3cret", null, "someone:s3cret", false)]
    [InlineData("s3cret", "halo", "halo:s3cret", true)]
    [InlineData("s3cret", null, "no-colon", false)]
    public void Basic_credentials_must_match(string? secret, string? username, string credentials, bool expected) {
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, secret);
        Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.UsernameEnv, username);
        try {
            var header = "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(credentials));
            Assert.Equal(expected, HaloPsaWebhookEndpoint.IsAuthorized(header));
            Assert.False(HaloPsaWebhookEndpoint.IsAuthorized("Bearer s3cret"));
            Assert.False(HaloPsaWebhookEndpoint.IsAuthorized("Basic !!!"));
        } finally {
            Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.WebhookSecretEnv, null);
            Environment.SetEnvironmentVariable(HaloPsaWebhookEndpoint.UsernameEnv, null);
        }
    }
}
