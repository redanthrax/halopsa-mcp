using System.Text;
using HaloPsaMcp.Modules.HaloPsa.Endpoints;
using Xunit;

namespace HaloPsaMcp.Tests;

[Collection("ProcessState")]
public class HaloPsaWebhookEndpointTests {
    [Theory]
    [InlineData("""{"ticket_id":42}""", "ticket:42")]
    [InlineData("""{"ticket_id":"42","client_id":70}""", "ticket:42")]
    [InlineData("""[{"ticket_id":1},{"faultid":2},{"ticket_id":1}]""", "ticket:1,ticket:2")]
    [InlineData("""{"client_id":70}""", "unknown")]
    [InlineData("""{"ticket_id":"abc"}""", "unknown")]
    [InlineData("""{"ticket_id":-3}""", "unknown")]
    [InlineData("not json", "")]
    [InlineData("""{"id":"x","webhook_id":"y","notification_id":72,"event":"ticket updated by agent","message":"Request ID:0024211 has been updated.","object_id":24211,"agent_id":5,"timestamp":"2026-12-08T10:00:00Z","content":{"ticket_id":24211}}""", "ticket:24211")]
    [InlineData("""{"event":"closed","object_id":77,"content":{}}""", "ticket:77")]
    [InlineData("""{"event":"new ticket logged","object_id":78,"content":{"ticket_id":78}}""", "ticket:78")]
    [InlineData("""{"event":"request status changed","object_id":79,"content":{}}""", "ticket:79")]
    [InlineData("""{"event":"ticket updated by user","object_id":80,"content":{"ticket_id":80}}""", "ticket:80")]
    [InlineData("""{"event":"action added by agent","object_id":555,"content":{"ticket_id":81}}""", "ticket:81")]
    [InlineData("""{"event":"action added by agent","object_id":555,"content":{}}""", "ticket")]
    [InlineData("""{"event":"job changed","object_id":82,"content":{"ticket_id":82}}""", "ticket:82")]
    [InlineData("""{"event":"ticket deleted","object_id":83,"content":{}}""", "ticket:83")]
    [InlineData("""{"event":"client updated","object_id":70,"content":{}}""", "client:70")]
    [InlineData("""{"event":"client updated","object_id":70,"content":{"ticket_id":[]}}""", "client:70")]
    [InlineData("""{"event":"new ticket logged","object_id":24212,"content":{"ticket_id":24212}}""", "ticket:24212")]
    [InlineData("""{"event":"customer   Updated","object_id":71,"content":{}}""", "client:71")]
    [InlineData("""{"event":"client deleted","content":{}}""", "client")]
    [InlineData("""{"event":"site created","object_id":5,"content":{}}""", "site")]
    [InlineData("""{"event":"end user updated","object_id":6,"content":{}}""", "user")]
    [InlineData("""{"event":"user deleted","object_id":6,"content":{}}""", "user")]
    [InlineData("""{"event":"asset updated","object_id":7,"content":{}}""", "asset:7")]
    [InlineData("""{"event":"device updated","object_id":8,"content":{}}""", "asset:8")]
    [InlineData("""{"event":"configuration item deleted","object_id":9,"content":{}}""", "asset:9")]
    [InlineData("""{"event":"ticket type created","object_id":10,"content":{}}""", "tickettype")]
    [InlineData("""{"event":"request type updated","object_id":11,"content":{}}""", "tickettype")]
    [InlineData("""{"event":"invoice paid","object_id":12,"content":{}}""", "unknown")]
    public void Deliveries_are_classified_by_record_type(string json, string expected) {
        Assert.Equal(expected, string.Join(",", HaloPsaWebhookEvents.Parse(Encoding.UTF8.GetBytes(json))));
    }

    [Theory]
    [InlineData("Ticket Updated by User - All", "Ticket")]
    [InlineData("ticket   type  created", "TicketType")]
    [InlineData("user updated by agent", "User")]
    [InlineData("website updated", "Unknown")]
    [InlineData("", "Unknown")]
    [InlineData(null, "Unknown")]
    public void Event_names_are_normalized_before_classifying(string? name, string expected) =>
        Assert.Equal(expected, HaloPsaWebhookEvents.Classify(name).ToString());

    [Theory]
    [InlineData("""{"event":"client updated","object_id":70}""", false)]
    [InlineData("""{"event":"client updated"}""", true)]
    [InlineData("""{"event":"site updated"}""", false)]
    [InlineData("""{"event":"invoice paid","object_id":1}""", true)]
    public void Only_records_without_tags_need_tenant_wide_eviction(string json, bool tenantWide) =>
        Assert.Equal(tenantWide, Assert.Single(HaloPsaWebhookEvents.Parse(Encoding.UTF8.GetBytes(json))).Tags is null);

    [Theory]
    [InlineData("{}", 1)]
    [InlineData("[{},{},{}]", 3)]
    [InlineData("[]", 0)]
    [InlineData("not json", 1)]
    public void Item_count_reads_top_level_entries(string json, int expected) =>
        Assert.Equal(expected, HaloPsaWebhookEndpoint.ItemCount(Encoding.UTF8.GetBytes(json)));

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
