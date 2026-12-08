using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace HaloPsaMcp.Modules.HaloPsa.Services;

/// <summary>
/// Defence-in-depth allowlist for SQL forwarded to HaloPSA's reporting endpoint.
/// HaloPSA itself enforces tenant scoping and read-only on the report role, but
/// this MCP server should refuse anything that isn't a single SELECT/CTE+SELECT
/// before the request crosses the wire. Rejects multiple statements,
/// stored-procedure execution, file/extended procs, INSERT/UPDATE/DELETE/MERGE,
/// schema mutation, and bulk export.
/// </summary>
internal static class SqlGuard {
    private const int MaxLength = 8000;

    private static readonly Regex DangerousTokens = new(
        @"(?ix)
          \b(?:
              EXEC | EXECUTE | xp_\w+ | sp_\w+
            | INSERT | UPDATE | DELETE | MERGE | TRUNCATE
            | DROP   | CREATE | ALTER  | GRANT | REVOKE | DENY
            | BACKUP | RESTORE | SHUTDOWN | RECONFIGURE
            | OPENROWSET | OPENQUERY | OPENDATASOURCE | BULK
            | INTO\s+(?:OUTFILE|DUMPFILE)
            | SELECT\s+[^\(;]*\bINTO\b
          )\b",
        RegexOptions.Compiled);

    private static readonly Regex CommentOrSemi = new(@"--|/\*|\*/|;", RegexOptions.Compiled);

    private static readonly Regex StartingKeyword = new(
        @"^\s*(?:WITH\b|SELECT\b)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    internal sealed record GuardResult(bool Ok, string? Reason);

    public static GuardResult Inspect(string? sql) {
        if (string.IsNullOrWhiteSpace(sql)) {
            return new(false, "SQL is empty.");
        }
        if (sql.Length > MaxLength) {
            return new(false, $"SQL exceeds {MaxLength} characters.");
        }
        if (!StartingKeyword.IsMatch(sql)) {
            return new(false, "Only single SELECT (or WITH … SELECT) statements are allowed.");
        }
        if (CommentOrSemi.IsMatch(sql)) {
            return new(false, "SQL must not contain comments (-- /* */) or statement terminators (;).");
        }
        var bad = DangerousTokens.Match(sql);
        if (bad.Success) {
            return new(false, $"SQL contains disallowed token '{bad.Value.Trim()}'. Only read-only SELECT queries are permitted.");
        }
        return InspectParsed(sql);
    }

    // T-SQL needs no ';' between statements ("SELECT 1 WAITFOR DELAY ..."), so the text checks above can't see a second statement.
    private static GuardResult InspectParsed(string sql) {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out var errors);
        if (errors.Count > 0) {
            return new(false, $"SQL could not be parsed (line {errors[0].Line}, column {errors[0].Column}): {errors[0].Message}");
        }
        if (fragment is not TSqlScript { Batches: [{ Statements: [SelectStatement] }] }) {
            return new(false, "Only single SELECT (or WITH … SELECT) statements are allowed.");
        }
        var visitor = new SideEffectVisitor();
        fragment.Accept(visitor);
        return visitor.Reason is { } reason ? new(false, reason) : new(true, null);
    }

    private sealed class SideEffectVisitor : TSqlFragmentVisitor {
        internal string? Reason { get; private set; }

        public override void Visit(SelectStatement node) {
            if (node.Into is not null) {
                Reason ??= "SELECT … INTO is not allowed. Only read-only SELECT queries are permitted.";
            }
        }

        public override void Visit(OpenRowsetTableReference node) => Reason ??= "OPENROWSET is not allowed.";
        public override void Visit(BulkOpenRowset node) => Reason ??= "OPENROWSET(BULK …) is not allowed.";
        public override void Visit(OpenQueryTableReference node) => Reason ??= "OPENQUERY is not allowed.";
        public override void Visit(AdHocTableReference node) => Reason ??= "OPENDATASOURCE is not allowed.";
    }
}
