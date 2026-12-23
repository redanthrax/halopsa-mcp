using HaloPsaMcp.Modules.HaloPsa.Services;
using Xunit;

namespace HaloPsaMcp.Tests;

public class SqlGuardTests {
    [Theory]
    [InlineData("SELECT TOP 10 id FROM tickets")]
    [InlineData("  select id from tickets where status = 1")]
    [InlineData("WITH cte AS (SELECT id FROM tickets) SELECT * FROM cte")]
    public void Allows_simple_read_only_queries(string sql) {
        var r = SqlGuard.Inspect(sql);
        Assert.True(r.Ok, r.Reason);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void Rejects_empty(string? sql) {
        Assert.False(SqlGuard.Inspect(sql).Ok);
    }

    [Theory]
    [InlineData("UPDATE tickets SET status=2")]
    [InlineData("DELETE FROM tickets")]
    [InlineData("INSERT INTO tickets (id) VALUES (1)")]
    [InlineData("MERGE tickets USING staging ON 1=1 WHEN MATCHED THEN UPDATE SET status=1")]
    [InlineData("DROP TABLE tickets")]
    [InlineData("CREATE TABLE foo (id int)")]
    [InlineData("ALTER TABLE tickets ADD col int")]
    [InlineData("TRUNCATE TABLE tickets")]
    [InlineData("GRANT SELECT ON tickets TO PUBLIC")]
    [InlineData("EXEC sp_who")]
    [InlineData("EXECUTE xp_cmdshell 'dir'")]
    [InlineData("SELECT * FROM OPENROWSET('SQLNCLI','x','SELECT 1')")]
    [InlineData("SELECT * INTO newtbl FROM tickets")]
    [InlineData("BACKUP DATABASE foo TO DISK='x'")]
    [InlineData("SHUTDOWN")]
    public void Rejects_dangerous_keywords(string sql) {
        var r = SqlGuard.Inspect(sql);
        Assert.False(r.Ok);
        Assert.NotNull(r.Reason);
    }

    [Theory]
    [InlineData("SELECT 1; DROP TABLE tickets")]
    [InlineData("SELECT 1 -- comment")]
    [InlineData("SELECT /* hidden */ 1")]
    public void Rejects_comments_and_semicolons(string sql) {
        Assert.False(SqlGuard.Inspect(sql).Ok);
    }

    [Fact]
    public void Rejects_non_select_start() {
        Assert.False(SqlGuard.Inspect("DECLARE @x int; SELECT @x").Ok);
    }

    [Fact]
    public void Rejects_oversize() {
        var sql = "SELECT '" + new string('a', 9000) + "'";
        Assert.False(SqlGuard.Inspect(sql).Ok);
    }

    [Theory]
    [InlineData("SELECT 1 WAITFOR DELAY '00:05:00'")]
    [InlineData("SELECT CAST(1 AS int) AS c INTO dbo.leak FROM faults")]
    [InlineData("SELECT TOP (100000) * INTO #t FROM faults")]
    [InlineData("SELECT 1 DISABLE TRIGGER ALL ON faults")]
    [InlineData("SELECT 1 DECLARE @p varbinary(16) SELECT @p=TEXTPTR(symptom) FROM faults WHERE faultid=1 WRITETEXT faults.symptom @p 'x'")]
    [InlineData("SELECT 1 DBCC FREEPROCCACHE")]
    [InlineData("SELECT 1 KILL 55")]
    [InlineData("SELECT 1 SELECT 2")]
    [InlineData("SELECT * FROM OPENDATASOURCE('SQLNCLI', 'Data Source=x').db.dbo.t")]
    [InlineData("SELECT FROM WHERE")]
    public void Rejects_stacked_statements_and_side_effects_the_text_checks_miss(string sql) {
        var r = SqlGuard.Inspect(sql);
        Assert.False(r.Ok, sql);
        Assert.NotNull(r.Reason);
    }

    [Theory]
    [InlineData("SELECT TOP 5 f.Faultid, (SELECT COUNT(*) FROM ACTIONS a WHERE a.Faultid = f.Faultid) AS n FROM FAULTS f WHERE f.Status IN (1, 2) ORDER BY f.Faultid DESC")]
    [InlineData("WITH a AS (SELECT Faultid FROM FAULTS), b AS (SELECT Faultid FROM a) SELECT TOP 10 * FROM b UNION ALL SELECT TOP 10 Faultid FROM FAULTS")]
    [InlineData("SELECT TOP 10 [Status], COUNT(*) AS n FROM FAULTS GROUP BY [Status] HAVING COUNT(*) > 1")]
    public void Allows_realistic_reporting_queries(string sql) {
        var r = SqlGuard.Inspect(sql);
        Assert.True(r.Ok, r.Reason);
    }

    public static TheoryData<string> DeeplyNestedQueries() => [
        "SELECT " + Repeat("(", 1100) + "1" + Repeat(")", 1100),
        "SELECT " + Repeat("ABS(", 700) + "1" + Repeat(")", 700),
        "SELECT 1 WHERE " + Repeat("(", 3900) + "1=1" + Repeat(")", 3900),
        "SELECT " + Repeat("(", 7900)
    ];

    [Theory]
    [MemberData(nameof(DeeplyNestedQueries))]
    public void Deep_nesting_is_refused_instead_of_overflowing_the_stack(string sql) {
        Assert.Contains("deep", SqlGuard.Inspect(sql).Reason, StringComparison.Ordinal);
    }

    public static TheoryData<string> LongChains() => [
        "SELECT 1 WHERE " + Repeat("NOT ", 1900) + "1=1",
        "SELECT " + Repeat("- ", 3900) + "1",
        "SELECT " + Repeat("~", 7900) + "1",
        "SELECT 1" + Repeat("+1", 3900),
        "SELECT 1 WHERE 1=1" + Repeat(" OR 1=1", 1100),
        "SELECT " + Repeat("CASE WHEN 1=1 THEN ", 330) + "1" + Repeat(" END", 330),
        "SELECT 1" + Repeat(" UNION SELECT 1", 530)
    ];

    [Theory]
    [MemberData(nameof(LongChains))]
    public void Long_chains_without_parentheses_are_inspected_safely(string sql) {
        var r = SqlGuard.Inspect(sql);
        Assert.True(r.Ok, r.Reason);
    }

    [Fact]
    public void Parentheses_inside_text_do_not_count_as_nesting() {
        Assert.True(SqlGuard.Inspect("SELECT '" + Repeat("(", 500) + "'").Ok);
    }

    [Theory]
    [InlineData("SELECT TOP 5 ACApplicationSecret AS x FROM AzureADConnection")]
    [InlineData("SELECT TOP 5 [ATeamviewerPassword] FROM AREA")]
    [InlineData("SELECT TOP 5 a.\"AAzureAccessToken\" FROM AREA a")]
    [InlineData("SELECT Uname FROM UNAME WHERE upassword LIKE 'a%'")]
    [InlineData("SELECT TOP 5 * FROM AREA FOR JSON AUTO")]
    [InlineData("WITH t(a, b) AS (SELECT * FROM AccessToken) SELECT TOP 5 * FROM t")]
    [InlineData("SELECT TOP 5 a FROM (SELECT * FROM AccessToken) AS t(a, b)")]
    [InlineData("SELECT TOP 5 1 AS a UNION ALL SELECT * FROM AccessToken")]
    public void Secret_columns_are_refused(string sql) {
        Assert.False(SqlGuard.Inspect(sql).Ok, sql);
    }

    [Theory]
    [InlineData("SELECT TOP 5 * FROM AREA")]
    [InlineData("SELECT TOP 5 MBAddress, MBAccessTokenExpiryDate FROM MAILBOX")]
    [InlineData("SELECT COUNT(*) AS password_resets FROM FAULTS WHERE Symptom LIKE '%password%'")]
    [InlineData("SELECT TOP 5 Faultid FROM FAULTS FOR JSON AUTO")]
    public void Queries_that_only_mention_secrets_are_allowed(string sql) {
        var r = SqlGuard.Inspect(sql);
        Assert.True(r.Ok, r.Reason);
    }

    private static string Repeat(string text, int count) => string.Concat(Enumerable.Repeat(text, count));
}
