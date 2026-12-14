using System.ComponentModel;
using System.Globalization;
using System.Text.Json;
using HaloPsaMcp.Modules.Common.Models;
using HaloPsaMcp.Modules.HaloPsa.Queries.Contracts;
using HaloPsaMcp.Modules.HaloPsa.Queries.Tickets;
using HaloPsaMcp.Modules.HaloPsa.Services;
using HaloPsaMcp.Modules.HaloPsa.Typed;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Wolverine;

namespace HaloPsaMcp.Modules.Mcp;

/// <summary>
/// MCP tools that expose the offline HaloPSA database catalog
/// (schema/catalog.json) to the MCP client. The flow is meant to be cheap drill-down:
/// domains → tables → columns. Avoid asking for everything at once — the
/// catalog is 3 MB and FAULTS alone has 625 columns.
/// </summary>
internal partial class HaloPsaMcpTools {
    private const int DefaultTableLimit = 25;
    private const int DefaultSearchLimit = 30;
    private const int DefaultColumnLimit = 80;

    private static string SchemaUnavailable() =>
        JsonSerializer.Serialize(new {
            available = false,
            error = "Schema catalog not loaded. Confirm the schema/catalog.json file exists, " +
                    "or set HALOPSA_SCHEMA_PATH to its absolute path."
        }, HaloPsaMcpConstants.IndentedJsonOptions);

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Browse the offline HaloPSA reporting-database catalog before writing SQL. " +
                 "No arguments: the 15 domains with table counts. domain and/or search: tables (name, row count, primary key, FK targets), " +
                 "or with search alone also matching columns. table: one table's columns and foreign keys (column_search narrows wide tables; FAULTS has 625 columns).")]
    public static string HalopsaDbCatalog(
        SchemaCatalogService catalog,
        [Description("Domain: tickets, crm, billing, contracts, kb, projects, comms, email, auth, workflow, audit, integrations, system, assets, other")] string? domain = null,
        [Description("Substring of a table name, or with no domain also of a column name, e.g. satisfaction")] string? search = null,
        [Description("Table name for its column and FK detail, e.g. FAULTS")] string? table = null,
        [Description("With table: substring of column names")] string? column_search = null,
        [Description("Most results (default 25 tables, 30 search hits, 80 columns)")] int? limit = null) {
        if (!string.IsNullOrWhiteSpace(table)) {
            return DbColumns(catalog, table, column_search, limit ?? DefaultColumnLimit);
        }
        if (!string.IsNullOrWhiteSpace(search) && string.IsNullOrWhiteSpace(domain)) {
            return DbSearch(catalog, search, limit ?? DefaultSearchLimit);
        }
        return string.IsNullOrWhiteSpace(domain) && string.IsNullOrWhiteSpace(search)
            ? DbDomains(catalog)
            : DbTables(catalog, domain, search, limit ?? DefaultTableLimit);
    }

    private static string DbDomains(SchemaCatalogService catalog) {
        if (!catalog.IsLoaded) {
            return SchemaUnavailable();
        }

        return JsonSerializer.Serialize(new {
            source = catalog.Source,
            dumped_at = catalog.DumpedAt,
            table_count = catalog.TableCount,
            domains = catalog.Domains()
        }, HaloPsaMcpConstants.IndentedJsonOptions);
    }

    private static string DbTables(SchemaCatalogService catalog, string? domain, string? search, int limit) {
        if (!catalog.IsLoaded) {
            return SchemaUnavailable();
        }

        var tables = catalog.TablesIn(
            string.IsNullOrEmpty(domain) ? null : domain,
            string.IsNullOrEmpty(search) ? null : search,
            Math.Clamp(limit, 1, 200));

        return JsonSerializer.Serialize(new {
            count = tables.Count,
            tables = tables.Select(t => new {
                name = t.Name,
                domain = t.Domain,
                row_count = t.RowCount,
                column_count = t.ColumnCount,
                primary_key = t.PrimaryKey,
                fk_targets = t.ForeignKeys.Select(fk => fk.RefTable).Distinct().OrderBy(s => s).ToArray()
            })
        }, HaloPsaMcpConstants.IndentedJsonOptions);
    }

    private static string DbColumns(SchemaCatalogService catalog, string table, string? columnSearch, int limit) {
        if (!catalog.IsLoaded) {
            return SchemaUnavailable();
        }

        var t = catalog.GetTable(table);
        if (t == null) {
            return JsonSerializer.Serialize(new {
                found = false,
                error = $"Table '{table}' not found in catalog. Use halopsa_db_catalog with search to locate it."
            }, HaloPsaMcpConstants.IndentedJsonOptions);
        }

        IEnumerable<HaloPsa.Models.SchemaColumn> cols = t.Columns;
        if (!string.IsNullOrEmpty(columnSearch)) {
            cols = cols.Where(c => c.Name.Contains(columnSearch, StringComparison.OrdinalIgnoreCase));
        }
        var capped = Math.Clamp(limit, 1, 1000);
        var columnList = cols.Take(capped).ToList();

        return JsonSerializer.Serialize(new {
            found = true,
            name = t.Name,
            domain = t.Domain,
            row_count = t.RowCount,
            column_count = t.ColumnCount,
            primary_key = t.PrimaryKey,
            columns = columnList.Select(c => new {
                name = c.Name,
                type = c.Type,
                nullable = c.Nullable,
                identity = c.Identity,
                @default = c.Default
            }),
            columns_returned = columnList.Count,
            columns_truncated = t.ColumnCount > columnList.Count && string.IsNullOrEmpty(columnSearch),
            foreign_keys = t.ForeignKeys.Select(fk => new {
                column = fk.Column,
                ref_table = fk.RefTable,
                ref_column = fk.RefColumn,
                kind = fk.Kind
            })
        }, HaloPsaMcpConstants.IndentedJsonOptions);
    }

    private static string DbSearch(SchemaCatalogService catalog, string term, int limit) {
        if (!catalog.IsLoaded) {
            return SchemaUnavailable();
        }

        var hits = catalog.Search(term, Math.Clamp(limit, 1, 200));
        return JsonSerializer.Serialize(new {
            term,
            count = hits.Count,
            hits = hits.Select(h => new {
                table = h.Table,
                domain = h.Domain,
                row_count = h.RowCount,
                match_type = h.MatchType,
                matched_name = h.MatchedName
            })
        }, HaloPsaMcpConstants.IndentedJsonOptions);
    }

    internal static readonly string[] ValidErdDomains = [
        "tickets", "crm", "assets", "billing", "contracts", "kb", "projects",
        "comms", "email", "auth", "workflow", "audit", "integrations", "system", "other"
    ];

    internal static string? ReadSchemaReferenceText() =>
        ResolveSchemaFile("reference.md") is { } path ? File.ReadAllText(path) : null;

    internal static (string? Domain, string? Text, string? Error) ReadSchemaErdText(string domain) {
        var d = (domain ?? "").Trim().ToLowerInvariant();
        if (!ValidErdDomains.Contains(d)) {
            return (null, null, $"Unknown domain '{domain}'. Valid: {string.Join(", ", ValidErdDomains)}");
        }
        var path = ResolveSchemaFile(Path.Join("erd", $"{d}.md"));
        return path is null
            ? (d, null, $"schema/erd/{d}.md not found beside the binary.")
            : (d, File.ReadAllText(path), null);
    }

    internal static bool TryParseUtc(string? value, DateTime fallback, out DateTime utc) {
        if (string.IsNullOrWhiteSpace(value)) {
            utc = fallback;
            return true;
        }
        return DateTime.TryParse(
            value, CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out utc);
    }

    private static string? ResolveSchemaFile(string relative) {
        var candidates = new[] {
            Path.Join(AppContext.BaseDirectory, "schema", relative),
            Path.Join(Directory.GetCurrentDirectory(), "schema", relative)
        };
        return candidates.FirstOrDefault(File.Exists);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Read the canonical HaloPSA reference doc (schema/reference.md): key entities, common joins and per-domain table notes. " +
                 "Call this BEFORE writing complex SQL joining clients/sites/agents/tickets. With domain, returns that domain's Mermaid ERD (schema/erd/<domain>.md) instead.")]
    public static string HalopsaDbReference(
        [Description("Optional domain for its ERD: tickets, crm, assets, billing, contracts, kb, projects, comms, email, auth, workflow, audit, integrations, system, other")] string? domain = null) {
        if (!string.IsNullOrWhiteSpace(domain)) {
            return DbErd(domain);
        }
        var path = ResolveSchemaFile("reference.md");
        if (path == null) {
            return JsonSerializer.Serialize(new {
                available = false,
                error = "schema/reference.md not found beside the binary."
            }, HaloPsaMcpConstants.IndentedJsonOptions);
        }
        var text = File.ReadAllText(path);
        return JsonSerializer.Serialize(new {
            available = true,
            path = "schema/reference.md",
            length = text.Length,
            content = text
        }, HaloPsaMcpConstants.IndentedJsonOptions);
    }

    private static string DbErd(string domain) {
        var (d, text, error) = ReadSchemaErdText(domain);
        if (text is null) {
            return JsonSerializer.Serialize(new {
                available = false,
                error
            }, HaloPsaMcpConstants.IndentedJsonOptions);
        }
        return JsonSerializer.Serialize(new {
            available = true,
            domain = d,
            path = $"schema/erd/{d}.md",
            length = text.Length,
            content = text
        }, HaloPsaMcpConstants.IndentedJsonOptions);
    }

    [McpServerTool(ReadOnly = true, Idempotent = true, OpenWorld = true)]
    [Description("Per-client contract/agreement hours utilisation for a UTC date range. " +
                 "Aggregates ACTIONS.ActionChargeHours (the hours actually charged against an agreement) " +
                 "joined to FAULTS->AREA for client identity. Filters ActionContractID < 0 (HaloPSA stores the " +
                 "linked contract ID as a NEGATIVE integer; ABS(ActionContractID) gives the real contract id). " +
                 "Cross-references /api/ClientContract for entitlement (numberofunitsfree). " +
                 "Returns one row per (client, contract) with charge_hours, contracted_hours, overage_hours, over_budget. " +
                 "Defaults to the current UTC calendar month. " +
                 "DO NOT use FAULTS.Elapsedhrs for agreement utilisation — it includes Projects, Alerts, and non-billable T&M time " +
                 "and produces wildly inflated numbers vs. what is actually charged to the agreement.")]
    public static async Task<string> HalopsaGetContractUtilisation(
        AppConfig appConfig,
        IMessageBus bus,
        [Description("UTC ISO 8601 start (inclusive). Defaults to first of current UTC month.")] string? start_date = null,
        [Description("UTC ISO 8601 end (exclusive). Defaults to first of next UTC month.")] string? end_date = null,
        [Description("Optional client ID (omit for all clients with activity)")] int? client_id = null,
        [Description("Max client rows to return (1-500)")] int limit = 100,
        IProgress<ProgressNotificationValue>? progress = null,
        CancellationToken cancellationToken = default) {
        var startDate = start_date;
        var endDate = end_date;
        var clientId = client_id ?? 0;
        try {
            var nowUtc = DateTime.UtcNow;
            var defaultStart = new DateTime(nowUtc.Year, nowUtc.Month, 1, 0, 0, 0, DateTimeKind.Utc);
            var defaultEnd = defaultStart.AddMonths(1);
            if (!TryParseUtc(startDate, defaultStart, out var startUtc) || !TryParseUtc(endDate, defaultEnd, out var endUtc)) {
                return JsonSerializer.Serialize(new {
                    error = "start_date and end_date must be ISO 8601 dates, e.g. 2026-11-01 or 2026-11-01T00:00:00Z."
                }, HaloPsaMcpConstants.IndentedJsonOptions);
            }
            var start = startUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var end = endUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            var rowLimit = Math.Clamp(limit, 1, 500);
            var clientFilter = clientId > 0 ? $" AND f.Areaint = {clientId}" : "";

            var sql = $@"SELECT TOP {rowLimit}
    f.Areaint                       AS client_id,
    a.aareadesc                     AS client_name,
    ABS(ac.ActionContractID)        AS contract_id,
    ROUND(SUM(ac.ActionChargeHours), 2) AS charge_hours,
    COUNT(DISTINCT ac.Faultid)      AS ticket_count,
    COUNT(*)                        AS action_count
FROM ACTIONS ac
INNER JOIN FAULTS f ON ac.Faultid = f.Faultid
INNER JOIN AREA   a ON a.Aarea     = f.Areaint
WHERE ac.Whe_ >= '{start}'
  AND ac.Whe_ <  '{end}'
  AND ac.ActionContractID < 0
  AND ac.ActionChargeHours > 0
  AND f.FDeleted = 'False'{clientFilter}
GROUP BY f.Areaint, a.aareadesc, ac.ActionContractID
ORDER BY charge_hours DESC";

            McpInteractions.ReportProgress(progress, 0, 2, "Querying contract hours and entitlements...");
            var hoursTask = bus.InvokeAsync<ExecuteQueryResult>(new ExecuteQueryQuery(sql), cancellationToken);
            var contractsTask = bus.InvokeAsync<ListContractsResult>(
                new ListContractsQuery(HaloPsaPaging.MaxLimit, clientId > 0 ? clientId : null, null), cancellationToken);

            await Task.WhenAll(hoursTask, contractsTask).ConfigureAwait(false);
            McpInteractions.ReportProgress(progress, 1, 2, "Computing contract utilisation and overages...");

            var hoursResult = await hoursTask.ConfigureAwait(false);
            var contractsResult = await contractsTask.ConfigureAwait(false);

            // Build entitlement lookups: by contract_id (preferred) and by client_id (fallback).
            var entitlementByContract = new Dictionary<int, double>();
            var entitlementByClient = new Dictionary<int, double>();
            if (contractsResult is not null) {
                foreach (var c in contractsResult.Rows) {
                    var hrs = 0.0;
                    if (c.TryGetProperty("numberofunitsfree", out var u) && u.ValueKind == JsonValueKind.Number) {
                        hrs = u.GetDouble();
                    }
                    if (c.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.Number) {
                        entitlementByContract[idEl.GetInt32()] = hrs;
                    }
                    if (c.TryGetProperty("client_id", out var cid) && cid.ValueKind == JsonValueKind.Number) {
                        var id = cid.GetInt32();
                        entitlementByClient[id] = entitlementByClient.TryGetValue(id, out var prev) ? prev + hrs : hrs;
                    }
                }
            }

            var rows = new List<object>();
            if (hoursResult?.Rows != null) {
                foreach (var row in hoursResult.Rows) {
                    var cid = row.GetInt32("client_id");
                    var contractId = row.GetInt32("contract_id");
                    var name = row.GetString("client_name");
                    var charged = row.GetDouble("charge_hours");
                    var tickets = row.GetInt32("ticket_count");
                    var actions = row.GetInt32("action_count");

                    double? entitled = null;
                    if (entitlementByContract.TryGetValue(contractId, out var ec)) {
                        entitled = ec;
                    } else if (entitlementByClient.TryGetValue(cid, out var eb)) {
                        entitled = eb;
                    }

                    var overage = entitled.HasValue ? Math.Max(0, charged - entitled.Value) : (double?)null;
                    rows.Add(new {
                        client_id = cid,
                        client_name = name,
                        contract_id = contractId,
                        charge_hours = Math.Round(charged, 2),
                        contracted_hours = entitled.HasValue ? Math.Round(entitled.Value, 2) : (double?)null,
                        overage_hours = overage.HasValue ? Math.Round(overage.Value, 2) : (double?)null,
                        over_budget = overage.HasValue && overage.Value > 0,
                        ticket_count = tickets,
                        action_count = actions,
                        has_contract = entitled.HasValue
                    });
                }
            }

            McpInteractions.ReportProgress(progress, 2, 2, $"Computed utilisation for {rows.Count} contract rows");
            return JsonSerializer.Serialize(new {
                period_start_utc = start,
                period_end_utc = end,
                source = "ACTIONS.ActionChargeHours WHERE ActionContractID < 0 (negative = linked agreement)",
                row_count = rows.Count,
                over_budget_count = rows.Count(r => (bool)r.GetType().GetProperty("over_budget")!.GetValue(r)!),
                rows
            }, HaloPsaMcpConstants.IndentedJsonOptions);
        } catch (UnauthorizedAccessException) {
            return HaloPsaMcpConstants.AuthRequiredMessage(appConfig);
        } catch (Exception ex) {
            return JsonSerializer.Serialize(new {
                error = $"Contract utilisation failed: {ex.Message}",
                login_url = HaloPsaMcpConstants.GetLoginUrl(appConfig)
            }, HaloPsaMcpConstants.IndentedJsonOptions);
        }
    }
}
