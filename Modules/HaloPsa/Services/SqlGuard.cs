using System.Text.RegularExpressions;
using HaloPsaMcp.Modules.HaloPsa.RawApi;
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
    private const int MaxParenthesisDepth = 100;
    private const int ParserStackBytes = 16 * 1024 * 1024;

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
        return OnLargeStack(() => InspectParsed(sql));
    }

    // ScriptDom parses recursively and a stack overflow kills the process.
    private static GuardResult OnLargeStack(Func<GuardResult> inspect) {
        using var inspection = new Task<GuardResult>(inspect);
        var thread = new Thread(() => inspection.RunSynchronously(TaskScheduler.Default), ParserStackBytes) { IsBackground = true };
        thread.Start();
        thread.Join();
        return inspection.GetAwaiter().GetResult();
    }

    private static bool IsTooDeep(TSqlParser parser, string sql) {
        using var reader = new StringReader(sql);
        var depth = 0;
        foreach (var token in parser.GetTokenStream(reader, out _)) {
            depth += token.TokenType switch {
                TSqlTokenType.LeftParenthesis => 1,
                TSqlTokenType.RightParenthesis => -1,
                _ => 0
            };
            if (depth > MaxParenthesisDepth) {
                return true;
            }
        }
        return false;
    }

    // T-SQL needs no ';' between statements ("SELECT 1 WAITFOR DELAY ..."), so the text checks above can't see a second statement.
    private static GuardResult InspectParsed(string sql) {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        if (IsTooDeep(parser, sql)) {
            return new(false, $"SQL nests parentheses more than {MaxParenthesisDepth} deep.");
        }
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
        private const string RenamedStar =
            "SELECT * can't be combined with FOR JSON/XML, a column alias list or the second part of a UNION. List the columns instead.";

        private string? _reason;
        private bool _hasStar;
        private bool _renamesColumns;

        internal string? Reason {
            get => _reason ?? (_hasStar && _renamesColumns ? RenamedStar : null);
            private set => _reason = value;
        }

        public override void Visit(ColumnReferenceExpression node) {
            if (node.MultiPartIdentifier?.Identifiers is [.., var column] && ApiRedactor.IsSecretColumn(column.Value)) {
                Reason ??= $"Column '{column.Value}' looks like it holds a password, token or other secret, so it can't be queried.";
            }
        }

        // Results are masked by column name, so a star must keep the names of the columns it selects.
        public override void Visit(SelectStarExpression node) => _hasStar = true;
        public override void Visit(ForClause node) => _renamesColumns |= node is JsonForClause or XmlForClause;
        public override void Visit(CommonTableExpression node) => _renamesColumns |= node.Columns.Count > 0;
        public override void Visit(TableReferenceWithAliasAndColumns node) => _renamesColumns |= node.Columns.Count > 0;

        public override void Visit(BinaryQueryExpression node) {
            if (SelectsStar(node.SecondQueryExpression)) {
                Reason ??= RenamedStar;
            }
        }

        private static bool SelectsStar(QueryExpression query) =>
            query switch {
                QuerySpecification spec => spec.SelectElements.Any(e => e is SelectStarExpression),
                QueryParenthesisExpression nested => SelectsStar(nested.QueryExpression),
                BinaryQueryExpression binary => SelectsStar(binary.FirstQueryExpression) || SelectsStar(binary.SecondQueryExpression),
                _ => false
            };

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
