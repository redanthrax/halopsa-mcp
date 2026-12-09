using HaloPsaMcp.Modules.HaloPsa.Catalog;
using Xunit;

namespace HaloPsaMcp.Tests;

internal static class ApiCatalogFixture {
    internal const string InstanceUrl = "https://fixture-instance.example.test";

    internal static readonly string SpecPath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "openapi-fixture.json");

    internal static byte[] Spec => File.ReadAllBytes(SpecPath);

    internal static ApiCatalogOverlay Overlay => ApiCatalogOverlay.LoadEmbedded();

    internal static ApiCatalogData Build(ApiCatalogOverlay? overlay = null, int maxFields = ApiCatalogBuilder.MaxSchemaFields) =>
        new ApiCatalogBuilder(overlay ?? Overlay, InstanceUrl, maxFields).Build(Spec, DateTimeOffset.UtcNow);

    internal static ApiCatalog Catalog() {
        var overlay = Overlay;
        return new ApiCatalog(Build(overlay), overlay.CommonFields);
    }

    internal static ApiCatalogOverlay ParseOverlay(string json) => ApiCatalogOverlay.Parse(System.Text.Encoding.UTF8.GetBytes(json));
}

public sealed class ApiCatalogTests {
    private readonly ApiCatalog _catalog = ApiCatalogFixture.Catalog();

    private ApiOperation Op(string id) => _catalog.Get(id) ?? throw new Xunit.Sdk.XunitException($"{id} missing");

    [Fact]
    public void Builds_one_operation_per_method_and_path() {
        Assert.Equal(21, _catalog.Operations.Count);
        Assert.DoesNotContain(_catalog.Operations, o => o.OffSpec);
        Assert.Contains(_catalog.Operations, o => o.Id == "GET /Tickets/{id}");
        Assert.Contains(_catalog.Operations, o => o.Id == "DELETE /TicketApproval/{id}&{seq}");
        Assert.Equal("9.8.7.6", _catalog.Data.ApiVersion);
    }

    [Fact]
    public void Reads_body_kinds_and_flattens_referenced_schemas() {
        var create = Op("POST /Tickets");
        Assert.Equal(ApiBodyKind.ArrayOfObject, create.Body.Kind);
        Assert.Equal("Faults", create.Body.Schema);
        Assert.Equal(ApiBodyKind.Object, Op("POST /Control").Body.Kind);
        Assert.Equal(ApiBodyKind.None, Op("POST /Tickets/View").Body.Kind);
        Assert.Equal(ApiBodyKind.None, Op("GET /Tickets").Body.Kind);

        var fields = _catalog.Data.Schemas["Faults"].Fields.ToDictionary(f => f.Name, f => f.Type);
        Assert.Equal("integer", fields["id"]);
        Assert.Equal("string(date-time)", fields["dateoccurred"]);
        Assert.Equal("array<object<CustomField>>", fields["customfields"]);
        Assert.Equal("string", fields["customfields[].value"]);
        Assert.Equal("object<Users>", fields["user"]);
        Assert.Equal("string", fields["user.name"]);
    }

    [Fact]
    public void Ref_cycles_stop_instead_of_recursing() {
        var names = _catalog.Data.Schemas["Node"].Fields.Select(f => f.Name).ToList();

        Assert.Equal(["id", "name", "parent", "children"], names);
    }

    [Fact]
    public void Huge_schemas_cap_nested_fields_and_keep_every_top_level_property() {
        var data = ApiCatalogFixture.Build(maxFields: 9);

        var faults = data.Schemas["Faults"];
        Assert.Equal(9, faults.Fields.Count);
        Assert.True(faults.Truncated);
        Assert.Equal(8, faults.Fields.Count(f => !f.Name.Contains('.', StringComparison.Ordinal)));
        Assert.Equal(62, data.Schemas["Wide"].Fields.Count);
        Assert.False(data.Schemas["Wide"].Truncated);
        Assert.False(ApiCatalogFixture.Build().Schemas["Faults"].Truncated);
    }

    [Fact]
    public void Reads_parameters_once_with_descriptions_and_required_path_ids() {
        var list = Op("GET /Tickets");
        Assert.Single(list.Parameters, p => p.Name == "debug");

        var byId = Op("GET /Tickets/{id}");
        var id = Assert.Single(byId.Parameters, p => p.In == "path");
        Assert.True(id.Required);
        Assert.Equal("integer", id.Type);
        Assert.StartsWith("(bool) Include extra objects", byId.Parameters.Single(p => p.Name == "includedetails").Description);
    }

    [Fact]
    public void Detects_paging_from_spec_and_overlay() {
        Assert.Equal(ApiPagingStyle.Pageinate, Op("GET /Tickets").Paging);
        Assert.Equal(ApiPagingStyle.Pageinate, Op("GET /Actions").Paging);
        Assert.Equal(ApiPagingStyle.None, Op("GET /Control").Paging);
    }

    [Fact]
    public void Wrapper_key_comes_from_the_response_schema_without_the_overlay() {
        var data = ApiCatalogFixture.Build(ApiCatalogFixture.ParseOverlay("{}"));
        var catalog = new ApiCatalog(data);

        Assert.Equal("tickets", catalog.Get("GET /Tickets")!.WrapperKey);
        Assert.Null(catalog.Get("GET /Actions")!.WrapperKey);
        Assert.Equal("actions", Op("GET /Actions").WrapperKey);
    }

    [Fact]
    public void Areas_resolve_db_table_tags_to_resource_names() {
        Assert.Equal("Tickets", Op("GET /Tickets").Area);
        Assert.Equal("Faults", Op("GET /Tickets").Tag);
        Assert.Equal("Asset", Op("GET /Asset").Area);
        Assert.Equal("Client", Op("GET /Client").Area);
        Assert.Equal("Invoice", Op("POST /Invoice/{id}/void").Area);

        var tickets = Assert.Single(_catalog.Areas(), a => a.Name == "Tickets");
        Assert.Equal((2, 2, 1), (tickets.Get, tickets.Post, tickets.Delete));
        Assert.Contains("Faults", tickets.Aliases);
    }

    [Fact]
    public void Overlay_tag_alias_wins_over_the_path_segment() {
        var data = ApiCatalogFixture.Build(ApiCatalogFixture.ParseOverlay("""{ "tag_aliases": { "Faults": "Requests" } }"""));

        Assert.All(data.Operations.Where(o => o.Tag == "Faults"), o => Assert.Equal("Requests", o.Area));
        Assert.Contains("Faults", data.Areas.Single(a => a.Name == "Requests").Aliases);
    }

    [Fact]
    public void Overlay_adds_missing_parameters_and_fills_empty_descriptions() {
        var actions = Op("GET /Actions");

        Assert.True(actions.Parameters.Single(p => p.Name == "pageinate").FromOverlay);
        var ticketId = Assert.Single(actions.Parameters, p => p.Name == "ticket_id");
        Assert.False(ticketId.FromOverlay);
        Assert.Equal("Actions on this ticket.", ticketId.Description);
        Assert.Single(Op("GET /Tickets").Parameters, p => p.Name == "pageinate");
    }

    [Fact]
    public void Overlay_tier_override_and_block_apply() {
        var overlay = ApiCatalogFixture.ParseOverlay("""
            {
              "tier_overrides": [ { "pattern": "POST /Node", "tier": "admin" } ],
              "blocked": [ { "pattern": "* /Wide*", "reason": "test block" } ]
            }
            """);
        var catalog = new ApiCatalog(ApiCatalogFixture.Build(overlay));

        Assert.Equal(ApiRiskTier.Admin, catalog.Get("POST /Node")!.Tier);
        Assert.Equal(ApiRiskTier.Blocked, catalog.Get("POST /Wide")!.Tier);
        Assert.Equal("Blocked: test block", catalog.Get("POST /Wide")!.Note);
    }

    [Fact]
    public void Off_spec_endpoints_from_the_overlay_are_cataloged() {
        var overlay = ApiCatalogFixture.ParseOverlay("""
            {
              "off_spec": [
                {
                  "method": "GET", "path": "/Hidden", "area": "Hidden", "summary": "List hidden things",
                  "parameters": [
                    { "name": "pageinate", "type": "boolean" },
                    { "name": "page_no", "type": "integer" },
                    { "name": "page_size", "type": "integer" }
                  ]
                }
              ]
            }
            """);
        var hidden = new ApiCatalog(ApiCatalogFixture.Build(overlay)).Get("GET /Hidden")!;

        Assert.True(hidden.OffSpec);
        Assert.Equal(ApiRiskTier.Read, hidden.Tier);
        Assert.Equal(ApiPagingStyle.Pageinate, hidden.Paging);
    }

    [Fact]
    public void Endpoints_HaloPsa_does_not_serve_are_not_cataloged() {
        Assert.Null(_catalog.Get("GET /CustomerSatisfaction"));
        Assert.Null(_catalog.Get("POST /Report/run"));
        Assert.Empty(ApiCatalogFixture.Overlay.OffSpec);
    }

    [Theory]
    [InlineData("GET /Tickets", nameof(ApiRiskTier.Read))]
    [InlineData("GET /Control", nameof(ApiRiskTier.ReadSensitive))]
    [InlineData("POST /Tickets", nameof(ApiRiskTier.Write))]
    [InlineData("POST /Invoice/{id}/void", nameof(ApiRiskTier.SideEffect))]
    [InlineData("POST /Control", nameof(ApiRiskTier.Admin))]
    [InlineData("DELETE /Tickets/{id}", nameof(ApiRiskTier.Destructive))]
    [InlineData("GET /KeyVault", nameof(ApiRiskTier.Blocked))]
    public void Fixture_operations_get_the_expected_tier(string id, string tier) {
        Assert.Equal(Enum.Parse<ApiRiskTier>(tier), Op(id).Tier);
    }

    [Theory]
    [InlineData("POST", "/Tickets/processchildren", "Tickets", nameof(ApiRiskTier.SideEffect))]
    [InlineData("POST", "/Invoice/PDF/{id}", "Invoice", nameof(ApiRiskTier.SideEffect))]
    [InlineData("POST", "/Appointment/Booking", "Appointment", nameof(ApiRiskTier.SideEffect))]
    [InlineData("POST", "/Mail/ProcessMail", "Mail", nameof(ApiRiskTier.SideEffect))]
    [InlineData("POST", "/Automation/{runbookId}", "Automation", nameof(ApiRiskTier.SideEffect))]
    [InlineData("POST", "/Automation", "Automation", nameof(ApiRiskTier.Admin))]
    [InlineData("POST", "/Description", "Description", nameof(ApiRiskTier.Write))]
    [InlineData("POST", "/Webhook", "Webhook", nameof(ApiRiskTier.Admin))]
    [InlineData("POST", "/AWSDetails", "AWSDetails", nameof(ApiRiskTier.Admin))]
    [InlineData("GET", "/AWSDetails/{id}", "AWSDetails", nameof(ApiRiskTier.ReadSensitive))]
    [InlineData("GET", "/Users/me", "Users", nameof(ApiRiskTier.Read))]
    [InlineData("DELETE", "/Webhook/{id}", "Webhook", nameof(ApiRiskTier.Destructive))]
    [InlineData("POST", "/Test1", "Test1", nameof(ApiRiskTier.Blocked))]
    [InlineData("GET", "/mcp", "mcp", nameof(ApiRiskTier.Blocked))]
    [InlineData("GET", "/MCPConnection", "MCPConnection", nameof(ApiRiskTier.Read))]
    [InlineData("POST", "/Application", "Application", nameof(ApiRiskTier.Blocked))]
    [InlineData("GET", "/Application", "Application", nameof(ApiRiskTier.Blocked))]
    [InlineData("GET", "/Application/{id}", "Application", nameof(ApiRiskTier.Blocked))]
    [InlineData("GET", "/SingleSignOnApplication", "SingleSignOnApplication", nameof(ApiRiskTier.ReadSensitive))]
    [InlineData("POST", "/Report", "Report", nameof(ApiRiskTier.Blocked))]
    [InlineData("GET", "/Report", "Report", nameof(ApiRiskTier.Read))]
    public void Tier_heuristics(string method, string path, string area, string tier) {
        Assert.Equal(Enum.Parse<ApiRiskTier>(tier), new ApiRiskClassifier(ApiCatalogFixture.Overlay).Classify(method, path, area));
    }

    [Fact]
    public void Get_accepts_api_prefix_and_any_casing() {
        Assert.Equal("GET /Tickets/{id}", _catalog.Get("get /api/tickets/{id}")?.Id);
        Assert.Null(_catalog.Get("GET /Nope"));
        Assert.Null(_catalog.Get("/Tickets"));
    }

    [Fact]
    public void Matches_concrete_paths_with_numeric_ids() {
        var match = _catalog.Match("/api/Tickets/123?includedetails=true", "GET")[0];

        Assert.Equal("GET /Tickets/{id}", match.Operation.Id);
        Assert.Equal("123", match.PathValues["id"]);
        Assert.Equal(["GET /Tickets/{id}", "DELETE /Tickets/{id}"], _catalog.Match("/tickets/123").Select(m => m.Operation.Id));
    }

    [Fact]
    public void Literal_segments_beat_templates() {
        Assert.Equal("POST /Tickets/View", _catalog.Match("/api/Tickets/View")[0].Operation.Id);
    }

    [Fact]
    public void Matches_the_odd_composite_template() {
        var matches = _catalog.Match("/api/TicketApproval/42&3");
        var match = matches[0];

        Assert.Equal(["DELETE /TicketApproval/{id}&{seq}", "GET /TicketApproval/{id}"], matches.Select(m => m.Operation.Id));
        Assert.Equal("42", match.PathValues["id"]);
        Assert.Equal("3", match.PathValues["seq"]);
    }

    [Fact]
    public void Unknown_paths_do_not_match() {
        Assert.Empty(_catalog.Match("/api/Nothing/1"));
        Assert.Empty(_catalog.Match("/api/Tickets/1", "POST"));
        Assert.Empty(_catalog.Match(""));
    }

    [Theory]
    [InlineData("faults", "Tickets")]
    [InlineData("device", "Asset")]
    [InlineData("customer", "Client")]
    [InlineData("tickets", "Tickets")]
    public void Search_finds_areas_by_alias(string query, string area) {
        Assert.Equal(area, _catalog.Search(query)[0].Operation.Area);
    }

    [Fact]
    public void Search_ranks_the_most_specific_operation_first() {
        Assert.Equal("POST /Invoice/{id}/void", _catalog.Search("void invoice")[0].Operation.Id);
        Assert.Equal("DELETE /Tickets/{id}", _catalog.Search("delete ticket")[0].Operation.Id);
        Assert.Equal("GET /Tickets", _catalog.Search("list tickets")[0].Operation.Id);
    }

    [Fact]
    public void Search_filters_by_area_method_and_tier() {
        var reads = _catalog.Search("tickets", new ApiSearchFilter { MaxTier = ApiRiskTier.Read }, limit: 50);
        Assert.NotEmpty(reads);
        Assert.All(reads, h => Assert.Equal(ApiRiskTier.Read, h.Operation.Tier));

        var posts = _catalog.Search("tickets", new ApiSearchFilter { Method = "post", Area = "tickets" }, limit: 50);
        Assert.Equal(["POST /Tickets", "POST /Tickets/View"], posts.Select(h => h.Operation.Id).Order());
        Assert.Empty(_catalog.Search("   "));
    }

    [Fact]
    public void Describe_puts_common_fields_first_and_reports_totals() {
        var description = _catalog.Describe("POST /Wide", limit: 5)!;

        Assert.Equal(62, description.TotalFieldCount);
        Assert.Equal(["id", "name", "f001", "f002", "f003"], description.Fields.Select(f => f.Name));
        Assert.Equal(ApiBodyKind.ArrayOfObject, description.Operation.Body.Kind);
    }

    [Fact]
    public void Describe_filters_fields_and_parameters_by_substring() {
        var wide = _catalog.Describe("POST /Wide", "f00")!;
        Assert.Equal(9, wide.MatchingFieldCount);
        Assert.Equal(9, wide.Fields.Count);
        Assert.All(wide.Fields, f => Assert.Contains("f00", f.Name, StringComparison.Ordinal));

        var tickets = _catalog.Describe("POST /Tickets", "NAME")!;
        Assert.Equal(["user.name"], tickets.Fields.Select(f => f.Name));
    }

    [Fact]
    public void Describe_trims_parameters_with_path_parameters_first() {
        var byId = _catalog.Describe("GET /Tickets/{id}")!;
        Assert.Equal("id", byId.Parameters[0].Name);

        var list = _catalog.Describe("GET /Tickets", limit: 3)!;
        Assert.Equal(3, list.Parameters.Count);
        Assert.True(list.TotalParameterCount > 3);
        Assert.Null(_catalog.Describe("GET /Nope"));
    }

    [Fact]
    public void Embedded_overlay_parses_with_every_documented_section() {
        var overlay = ApiCatalogFixture.Overlay;

        Assert.Equal("Tickets", overlay.TagAliases["faults"]);
        Assert.NotEmpty(overlay.Blocked);
        Assert.NotEmpty(overlay.SideEffectKeywords);
        Assert.Equal(64, overlay.Hash.Length);
        foreach (var op in new[] { "GET /Tickets", "GET /Actions", "GET /Client", "GET /Users", "GET /Site", "GET /Asset" }) {
            Assert.Contains(overlay.ExtraParameters, g => g.Ops.Contains(op) && g.Parameters.Exists(p => p.Name == "pageinate"));
        }
    }

    [Theory]
    [InlineData("* /Test*", "GET", "/TestError", true)]
    [InlineData("POST /Report*", "GET", "/Report", false)]
    [InlineData("POST /Report*", "post", "/report/run", true)]
    [InlineData("/*Details", "GET", "/AWSDetails", true)]
    [InlineData("/*Details", "GET", "/AWSDetails/{id}", false)]
    [InlineData("* /mcp", "GET", "/mcpconnection", false)]
    public void Op_patterns_match_method_and_path_globs(string pattern, string method, string path, bool expected) {
        Assert.Equal(expected, ApiText.OpPatternMatch(pattern, method, path));
    }

    [Fact]
    public void Words_split_camel_case_acronyms_and_separators() {
        Assert.Equal(["csv", "template"], ApiText.Words("CSVTemplate"));
        Assert.Equal(["process", "mail"], ApiText.Words("ProcessMail"));
        Assert.Equal(["ticket", "approval", "id", "seq"], ApiText.Words("TicketApproval/{id}&{seq}"));
    }
}
