using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace HaloPsaMcp.Modules.Patterns;

/// <summary>
/// Production PostgreSQL implementation of <see cref="IPatternStore"/> using <see cref="NpgsqlDataSource"/>,
/// parameterized SQL, full-text <c>tsvector</c> + GIN indexing, and atomic match-count increments.
/// </summary>
internal sealed class PostgresPatternStore : IPatternStore {
    private const string SchemaSql = """
        CREATE TABLE IF NOT EXISTS halopsa_patterns (
            id TEXT PRIMARY KEY,
            tenant TEXT NOT NULL,
            kind TEXT NOT NULL,
            fingerprint TEXT NOT NULL,
            client_scope INTEGER NOT NULL DEFAULT 0,
            title TEXT NOT NULL,
            problem_summary TEXT NOT NULL,
            guidance TEXT NOT NULL,
            category_1 TEXT NULL,
            ticket_type_id INTEGER NULL,
            team TEXT NULL,
            client_id INTEGER NULL,
            tags JSONB NOT NULL DEFAULT '[]'::jsonb,
            metadata JSONB NULL,
            match_count INTEGER NOT NULL DEFAULT 1,
            min_count INTEGER NULL,
            action_mode TEXT NOT NULL DEFAULT 'private_note',
            trigger_name TEXT NULL,
            status TEXT NOT NULL DEFAULT 'active',
            sample_ticket_ids JSONB NOT NULL DEFAULT '[]'::jsonb,
            created_at TIMESTAMPTZ NOT NULL,
            updated_at TIMESTAMPTZ NOT NULL,
            last_matched_at TIMESTAMPTZ NULL,
            search_vector TSVECTOR GENERATED ALWAYS AS (
                to_tsvector('english',
                    coalesce(title, '') || ' ' ||
                    coalesce(problem_summary, '') || ' ' ||
                    coalesce(guidance, '') || ' ' ||
                    coalesce(category_1, '') || ' ' ||
                    coalesce(team, '') || ' ' ||
                    coalesce(fingerprint, ''))
            ) STORED,
            CONSTRAINT uq_halopsa_patterns_key UNIQUE (tenant, kind, fingerprint, client_scope)
        );
        CREATE INDEX IF NOT EXISTS ix_halopsa_patterns_tenant_kind
            ON halopsa_patterns (tenant, kind, status, match_count DESC);
        CREATE INDEX IF NOT EXISTS ix_halopsa_patterns_search
            ON halopsa_patterns USING GIN (search_vector);

        CREATE TABLE IF NOT EXISTS halopsa_pattern_observations (
            tenant TEXT NOT NULL,
            kind TEXT NOT NULL,
            ticket_id INTEGER NOT NULL,
            observed_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant, kind, ticket_id)
        );

        CREATE TABLE IF NOT EXISTS halopsa_pattern_applications (
            tenant TEXT NOT NULL,
            pattern_id TEXT NOT NULL,
            ticket_id INTEGER NOT NULL,
            applied_at TIMESTAMPTZ NOT NULL,
            PRIMARY KEY (tenant, pattern_id, ticket_id)
        );

        CREATE TABLE IF NOT EXISTS halopsa_pattern_daily_runs (
            tenant TEXT NOT NULL,
            run_day DATE NOT NULL,
            run_count INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (tenant, run_day)
        );
        """;

    private readonly NpgsqlDataSource _dataSource;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _schemaGate = new(1, 1);
    private volatile bool _schemaReady;

    public PostgresPatternStore(string connectionString, TimeProvider clock) {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _dataSource = NpgsqlDataSource.Create(connectionString);
        _clock = clock;
    }

    public string Backend => "postgres";

    public async Task EnsureSchemaAsync(CancellationToken cancellationToken) {
        if (_schemaReady) {
            return;
        }
        await _schemaGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try {
            if (_schemaReady) {
                return;
            }
            var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false)) {
                var cmd = new NpgsqlCommand(SchemaSql, conn);
                await using (cmd.ConfigureAwait(false)) {
                    await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            _schemaReady = true;
        } finally {
            _schemaGate.Release();
        }
    }

    public async Task<bool> CheckHealthAsync(CancellationToken cancellationToken) {
        try {
            var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false)) {
                var cmd = new NpgsqlCommand("SELECT 1", conn);
                await using (cmd.ConfigureAwait(false)) {
                    return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
                }
            }
        } catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException) {
            return false;
        }
    }

    public async Task<PatternRecord?> GetAsync(string tenant, string id, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            SELECT id, tenant, kind, fingerprint, title, problem_summary, guidance,
                   category_1, ticket_type_id, team, client_id, tags, metadata,
                   match_count, min_count, action_mode, trigger_name, status,
                   sample_ticket_ids, created_at, updated_at, last_matched_at
            FROM halopsa_patterns
            WHERE tenant = @tenant AND id = @id
            """;
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("id", id);
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                        ? ReadRecord(reader)
                        : null;
                }
            }
        }
    }

    public async Task<IReadOnlyList<PatternRecord>> ListAsync(string tenant, PatternQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            SELECT id, tenant, kind, fingerprint, title, problem_summary, guidance,
                   category_1, ticket_type_id, team, client_id, tags, metadata,
                   match_count, min_count, action_mode, trigger_name, status,
                   sample_ticket_ids, created_at, updated_at, last_matched_at
            FROM halopsa_patterns
            WHERE tenant = @tenant
              AND (@kind::text IS NULL OR kind = @kind)
              AND (@status::text IS NULL OR status = @status)
              AND (@min_count::int IS NULL OR match_count >= @min_count)
              AND (@client_id::int IS NULL OR client_id = @client_id)
              AND (
                  @search::text IS NULL
                  OR search_vector @@ websearch_to_tsquery('english', @search)
                  OR title ILIKE @like
                  OR problem_summary ILIKE @like
                  OR fingerprint ILIKE @like
              )
            ORDER BY (status = 'pinned') DESC, match_count DESC, updated_at DESC
            LIMIT @limit
            """;
        var search = string.IsNullOrWhiteSpace(query.Search) ? null : query.Search.Trim();
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                AddNullable(cmd, "kind", NpgsqlDbType.Text, string.IsNullOrWhiteSpace(query.Kind) ? null : query.Kind.Trim());
                AddNullable(cmd, "status", NpgsqlDbType.Text, query.Status is { } st ? PatternIds.FormatStatus(st) : null);
                AddNullable(cmd, "min_count", NpgsqlDbType.Integer, query.MinCount);
                AddNullable(cmd, "client_id", NpgsqlDbType.Integer, query.ClientId);
                AddNullable(cmd, "search", NpgsqlDbType.Text, search);
                AddNullable(cmd, "like", NpgsqlDbType.Text, search is null ? null : $"%{EscapeLike(search)}%");
                cmd.Parameters.AddWithValue("limit", Math.Clamp(query.Limit, 1, 200));

                var list = new List<PatternRecord>();
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                        list.Add(ReadRecord(reader));
                    }
                }
                return list;
            }
        }
    }

    public async Task<IReadOnlyList<string>> ListActiveKindsAsync(
        string tenant, bool readyOnly, int defaultMinCount, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            SELECT DISTINCT kind
            FROM halopsa_patterns
            WHERE tenant = @tenant
              AND status <> 'disabled'
              AND (
                  NOT @ready_only
                  OR status = 'pinned'
                  OR match_count >= COALESCE(min_count, @default_min_count)
              )
            ORDER BY kind
            """;
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("ready_only", readyOnly);
                cmd.Parameters.AddWithValue("default_min_count", defaultMinCount);
                var kinds = new List<string>();
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                        kinds.Add(reader.GetString(0));
                    }
                }
                return kinds;
            }
        }
    }

    public async Task<IReadOnlyList<PatternRecord>> SearchCandidatesAsync(
        string tenant, PatternCandidateQuery query, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(query);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            WITH filtered AS (
                SELECT id, tenant, kind, fingerprint, title, problem_summary, guidance,
                       category_1, ticket_type_id, team, client_id, tags, metadata,
                       match_count, min_count, action_mode, trigger_name, status,
                       sample_ticket_ids, created_at, updated_at, last_matched_at, search_vector,
                       CASE WHEN @or_query::text IS NULL THEN 0 ELSE (
                           SELECT COUNT(*)::int FROM unnest(@tokens) AS tok
                           WHERE to_tsvector('english',
                                     coalesce(title, '') || ' ' ||
                                     coalesce(problem_summary, '') || ' ' ||
                                     coalesce(category_1, '') || ' ' ||
                                     coalesce(fingerprint, '')) @@ plainto_tsquery('english', tok)
                              OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(tags) t WHERE lower(t) = tok)
                       ) END AS matched_tokens,
                       CASE WHEN @or_query::text IS NULL THEN 0 ELSE (
                           SELECT COUNT(*)::int FROM unnest(@tokens) AS tok
                           WHERE to_tsvector('english',
                                     coalesce(title, '') || ' ' ||
                                     coalesce(fingerprint, '')) @@ plainto_tsquery('english', tok)
                              OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(tags) t WHERE lower(t) = tok)
                       ) END AS title_hits
                FROM halopsa_patterns
                WHERE tenant = @tenant
                  AND kind = @kind
                  AND status <> 'disabled'
                  AND (@include_all_clients OR client_id IS NULL OR client_id = @client_id)
                  AND (
                      NOT @ready_only
                      OR status = 'pinned'
                      OR match_count >= COALESCE(min_count, @default_min_count)
                  )
                  AND (
                      NOT @require_relevance
                      OR (@or_query::text IS NOT NULL AND (
                          search_vector @@ to_tsquery('english', @or_query)
                          OR EXISTS (SELECT 1 FROM jsonb_array_elements_text(tags) t WHERE lower(t) = ANY(@tokens))
                      ))
                      OR (@or_query::text IS NULL AND @category_1::text IS NOT NULL AND lower(coalesce(category_1, '')) = lower(@category_1))
                  )
            )
            SELECT id, tenant, kind, fingerprint, title, problem_summary, guidance,
                   category_1, ticket_type_id, team, client_id, tags, metadata,
                   match_count, min_count, action_mode, trigger_name, status,
                   sample_ticket_ids, created_at, updated_at, last_matched_at
            FROM filtered
            WHERE NOT @require_relevance
               OR (@or_query::text IS NOT NULL AND matched_tokens >= @min_token_hits)
               OR (@or_query::text IS NULL AND @category_1::text IS NOT NULL AND lower(coalesce(category_1, '')) = lower(@category_1))
            ORDER BY
                (matched_tokens * 10.0)
                + (title_hits * 8.0)
                + (CASE WHEN @or_query::text IS NOT NULL AND search_vector @@ to_tsquery('english', @or_query)
                        THEN ts_rank_cd(search_vector, to_tsquery('english', @or_query)) * 10.0 ELSE 0.0 END)
                + (CASE WHEN @client_id::int IS NOT NULL AND client_id = @client_id THEN 3.0 ELSE 0.0 END)
                + (CASE WHEN @category_1::text IS NOT NULL AND lower(coalesce(category_1, '')) = lower(@category_1) THEN 2.0 ELSE 0.0 END)
                + (CASE WHEN @ticket_type_id::int IS NOT NULL AND ticket_type_id = @ticket_type_id THEN 1.0 ELSE 0.0 END)
                + (CASE WHEN @team::text IS NOT NULL AND lower(coalesce(team, '')) = lower(@team) THEN 1.0 ELSE 0.0 END) DESC,
                (status = 'pinned') DESC,
                match_count DESC,
                updated_at DESC
            LIMIT @limit
            """;
        var tokens = PatternSearch.ExtractTokens(query.SearchText);
        var orQuery = PatternSearch.BuildOrTsQuery(tokens);
        var minTokenHits = PatternSearch.MinRequiredTokenHits(tokens.Length);
        if (query.RequireRelevance && orQuery is null && string.IsNullOrWhiteSpace(query.Category1)) {
            return [];
        }
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("kind", query.Kind);
                cmd.Parameters.AddWithValue("include_all_clients", query.IncludeAllClients);
                AddNullable(cmd, "client_id", NpgsqlDbType.Integer, query.ClientId);
                cmd.Parameters.AddWithValue("ready_only", query.ReadyOnly);
                cmd.Parameters.AddWithValue("default_min_count", query.DefaultMinCount);
                cmd.Parameters.AddWithValue("require_relevance", query.RequireRelevance);
                cmd.Parameters.AddWithValue("min_token_hits", minTokenHits);
                AddNullable(cmd, "or_query", NpgsqlDbType.Text, orQuery);
                cmd.Parameters.Add("tokens", NpgsqlDbType.Array | NpgsqlDbType.Text).Value = tokens;
                AddNullable(cmd, "category_1", NpgsqlDbType.Text, query.Category1);
                AddNullable(cmd, "ticket_type_id", NpgsqlDbType.Integer, query.TicketTypeId);
                AddNullable(cmd, "team", NpgsqlDbType.Text, query.Team);
                cmd.Parameters.AddWithValue("limit", Math.Clamp(query.Limit, 1, 50));

                var list = new List<PatternRecord>();
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                        list.Add(ReadRecord(reader));
                    }
                }
                return list;
            }
        }
    }

    public async Task<PatternRecord> UpsertAsync(string tenant, PatternRecord pattern, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(pattern);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var id = PatternIds.IsValid(pattern.Id) ? pattern.Id : PatternIds.NewId();
        var existingById = await GetAsync(tenant, id, cancellationToken).ConfigureAwait(false);

        if (existingById is not null) {
            const string updateSql = """
                UPDATE halopsa_patterns
                SET kind = @kind,
                    fingerprint = @fingerprint,
                    client_scope = @client_scope,
                    title = @title,
                    problem_summary = @problem_summary,
                    guidance = @guidance,
                    category_1 = @category_1,
                    ticket_type_id = @ticket_type_id,
                    team = @team,
                    client_id = @client_id,
                    tags = @tags,
                    metadata = @metadata,
                    match_count = @match_count,
                    min_count = @min_count,
                    action_mode = @action_mode,
                    trigger_name = @trigger_name,
                    status = @status,
                    sample_ticket_ids = @sample_ticket_ids,
                    updated_at = @updated_at
                WHERE tenant = @tenant AND id = @id
                RETURNING id, tenant, kind, fingerprint, title, problem_summary, guidance,
                          category_1, ticket_type_id, team, client_id, tags, metadata,
                          match_count, min_count, action_mode, trigger_name, status,
                          sample_ticket_ids, created_at, updated_at, last_matched_at
                """;
            var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using (conn.ConfigureAwait(false)) {
                var cmd = new NpgsqlCommand(updateSql, conn);
                await using (cmd.ConfigureAwait(false)) {
                    BindPatternParams(cmd, id, tenant, pattern, now, pattern.CreatedAt == default ? existingById.CreatedAt : pattern.CreatedAt, pattern.LastMatchedAt ?? existingById.LastMatchedAt);
                    var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                    await using (reader.ConfigureAwait(false)) {
                        if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                            return ReadRecord(reader);
                        }
                    }
                }
            }
        }

        const string insertSql = """
            INSERT INTO halopsa_patterns (
                id, tenant, kind, fingerprint, client_scope, title, problem_summary, guidance,
                category_1, ticket_type_id, team, client_id, tags, metadata,
                match_count, min_count, action_mode, trigger_name, status,
                sample_ticket_ids, created_at, updated_at, last_matched_at
            ) VALUES (
                @id, @tenant, @kind, @fingerprint, @client_scope, @title, @problem_summary, @guidance,
                @category_1, @ticket_type_id, @team, @client_id, @tags, @metadata,
                @match_count, @min_count, @action_mode, @trigger_name, @status,
                @sample_ticket_ids, @created_at, @updated_at, @last_matched_at
            )
            ON CONFLICT (tenant, kind, fingerprint, client_scope) DO UPDATE SET
                title = EXCLUDED.title,
                problem_summary = EXCLUDED.problem_summary,
                guidance = EXCLUDED.guidance,
                category_1 = EXCLUDED.category_1,
                ticket_type_id = EXCLUDED.ticket_type_id,
                team = EXCLUDED.team,
                tags = EXCLUDED.tags,
                metadata = EXCLUDED.metadata,
                match_count = GREATEST(halopsa_patterns.match_count, EXCLUDED.match_count),
                min_count = EXCLUDED.min_count,
                action_mode = EXCLUDED.action_mode,
                trigger_name = EXCLUDED.trigger_name,
                status = EXCLUDED.status,
                updated_at = EXCLUDED.updated_at
            RETURNING id, tenant, kind, fingerprint, title, problem_summary, guidance,
                      category_1, ticket_type_id, team, client_id, tags, metadata,
                      match_count, min_count, action_mode, trigger_name, status,
                      sample_ticket_ids, created_at, updated_at, last_matched_at
            """;
        var insertConn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (insertConn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(insertSql, insertConn);
            await using (cmd.ConfigureAwait(false)) {
                BindPatternParams(cmd, id, tenant, pattern, now, pattern.CreatedAt == default ? now : pattern.CreatedAt, pattern.LastMatchedAt);
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    return ReadRecord(reader);
                }
            }
        }
    }

    public async Task<(PatternRecord Pattern, bool Created)> RecordMatchAsync(
        string tenant, PatternRecord incoming, int? ticketId, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(incoming);
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        var now = _clock.GetUtcNow();
        var id = PatternIds.IsValid(incoming.Id) ? incoming.Id : PatternIds.NewId();
        var initialSamples = PatternIds.AppendSampleTicket(incoming.SampleTicketIds, ticketId);

        const string sql = """
            INSERT INTO halopsa_patterns (
                id, tenant, kind, fingerprint, client_scope, title, problem_summary, guidance,
                category_1, ticket_type_id, team, client_id, tags, metadata,
                match_count, min_count, action_mode, trigger_name, status,
                sample_ticket_ids, created_at, updated_at, last_matched_at
            ) VALUES (
                @id, @tenant, @kind, @fingerprint, @client_scope, @title, @problem_summary, @guidance,
                @category_1, @ticket_type_id, @team, @client_id, @tags, @metadata,
                @match_count, @min_count, @action_mode, @trigger_name, @status,
                @sample_ticket_ids, @created_at, @updated_at, @last_matched_at
            )
            ON CONFLICT (tenant, kind, fingerprint, client_scope) DO UPDATE SET
                match_count = halopsa_patterns.match_count + 1,
                guidance = CASE WHEN length(trim(EXCLUDED.guidance)) > 0 THEN EXCLUDED.guidance ELSE halopsa_patterns.guidance END,
                updated_at = EXCLUDED.updated_at,
                last_matched_at = EXCLUDED.last_matched_at
            RETURNING id, tenant, kind, fingerprint, title, problem_summary, guidance,
                      category_1, ticket_type_id, team, client_id, tags, metadata,
                      match_count, min_count, action_mode, trigger_name, status,
                      sample_ticket_ids, created_at, updated_at, last_matched_at,
                      (xmax = 0) AS was_inserted
            """;

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                BindPatternParams(cmd, id, tenant, incoming with { SampleTicketIds = initialSamples, MatchCount = Math.Max(1, incoming.MatchCount) }, now, now, now);
                PatternRecord record;
                bool created;
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
                    record = ReadRecord(reader);
                    created = reader.GetBoolean(22);
                }

                if (!created && (ticketId is > 0 || incoming.Tags.Count > 0)) {
                    var mergedTags = PatternIds.MergeTags(record.Tags, incoming.Tags);
                    var mergedSamples = PatternIds.AppendSampleTicket(record.SampleTicketIds, ticketId);
                    record = await UpdateSamplesAndTagsAsync(conn, tenant, record.Id, mergedSamples, mergedTags, now, cancellationToken).ConfigureAwait(false) ?? record;
                }
                return (record, created);
            }
        }
    }

    public async Task<PatternRecord?> IncrementMatchAsync(
        string tenant, string id, int? ticketId, string? refinedGuidance, IReadOnlyList<string>? extraTags, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        var existing = await GetAsync(tenant, id, cancellationToken).ConfigureAwait(false);
        if (existing is null) {
            return null;
        }
        var now = _clock.GetUtcNow();
        var mergedTags = PatternIds.MergeTags(existing.Tags, extraTags);
        var mergedSamples = PatternIds.AppendSampleTicket(existing.SampleTicketIds, ticketId);

        const string sql = """
            UPDATE halopsa_patterns
            SET match_count = match_count + 1,
                guidance = COALESCE(@refined_guidance, guidance),
                tags = @tags,
                sample_ticket_ids = @sample_ticket_ids,
                updated_at = @now,
                last_matched_at = @now
            WHERE tenant = @tenant AND id = @id
            RETURNING id, tenant, kind, fingerprint, title, problem_summary, guidance,
                      category_1, ticket_type_id, team, client_id, tags, metadata,
                      match_count, min_count, action_mode, trigger_name, status,
                      sample_ticket_ids, created_at, updated_at, last_matched_at
            """;

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("id", id);
                AddNullable(cmd, "refined_guidance", NpgsqlDbType.Text, string.IsNullOrWhiteSpace(refinedGuidance) ? null : refinedGuidance.Trim());
                cmd.Parameters.Add(new NpgsqlParameter("tags", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(mergedTags) });
                cmd.Parameters.Add(new NpgsqlParameter("sample_ticket_ids", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(mergedSamples) });
                cmd.Parameters.AddWithValue("now", now);

                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
                        ? ReadRecord(reader)
                        : null;
                }
            }
        }
    }

    public async Task<bool> DeleteAsync(string tenant, string id, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = "DELETE FROM halopsa_patterns WHERE tenant = @tenant AND id = @id";
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("id", id);
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            }
        }
    }

    public async Task<bool> TryRecordObservationAsync(string tenant, string kind, int ticketId, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            INSERT INTO halopsa_pattern_observations (tenant, kind, ticket_id, observed_at)
            VALUES (@tenant, @kind, @ticket_id, @now)
            ON CONFLICT (tenant, kind, ticket_id) DO NOTHING
            """;
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("kind", kind);
                cmd.Parameters.AddWithValue("ticket_id", ticketId);
                cmd.Parameters.AddWithValue("now", _clock.GetUtcNow());
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            }
        }
    }

    public async Task<HashSet<int>> GetObservedTicketIdsAsync(string tenant, string kind, IReadOnlyCollection<int> ticketIds, CancellationToken cancellationToken) {
        var observed = new HashSet<int>();
        if (ticketIds.Count == 0) {
            return observed;
        }
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            SELECT ticket_id
            FROM halopsa_pattern_observations
            WHERE tenant = @tenant AND kind = @kind AND ticket_id = ANY(@ticket_ids)
            """;
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("kind", kind);
                cmd.Parameters.AddWithValue("ticket_ids", ticketIds.ToArray());
                var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false)) {
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) {
                        observed.Add(reader.GetInt32(0));
                    }
                }
            }
        }
        return observed;
    }

    public async Task<bool> TryRecordApplicationAsync(string tenant, string patternId, int ticketId, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            INSERT INTO halopsa_pattern_applications (tenant, pattern_id, ticket_id, applied_at)
            VALUES (@tenant, @pattern_id, @ticket_id, @now)
            ON CONFLICT (tenant, pattern_id, ticket_id) DO NOTHING
            """;
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("pattern_id", patternId);
                cmd.Parameters.AddWithValue("ticket_id", ticketId);
                cmd.Parameters.AddWithValue("now", _clock.GetUtcNow());
                return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false) > 0;
            }
        }
    }

    public async Task<bool> TryConsumeDailyRunAsync(string tenant, DateOnly day, int max, CancellationToken cancellationToken) {
        await EnsureSchemaAsync(cancellationToken).ConfigureAwait(false);
        const string sql = """
            INSERT INTO halopsa_pattern_daily_runs (tenant, run_day, run_count)
            VALUES (@tenant, @day, 1)
            ON CONFLICT (tenant, run_day) DO UPDATE
                SET run_count = halopsa_pattern_daily_runs.run_count + 1
                WHERE halopsa_pattern_daily_runs.run_count < @max
            RETURNING run_count
            """;
        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using (conn.ConfigureAwait(false)) {
            var cmd = new NpgsqlCommand(sql, conn);
            await using (cmd.ConfigureAwait(false)) {
                cmd.Parameters.AddWithValue("tenant", tenant);
                cmd.Parameters.AddWithValue("day", day);
                cmd.Parameters.AddWithValue("max", max);
                return await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false) is not null;
            }
        }
    }

    public void Dispose() {
        _schemaGate.Dispose();
        _dataSource.Dispose();
    }

    private static async Task<PatternRecord?> UpdateSamplesAndTagsAsync(
        NpgsqlConnection conn, string tenant, string id, IReadOnlyList<int> samples, IReadOnlyList<string> tags,
        DateTimeOffset now, CancellationToken cancellationToken) {
        const string sql = """
            UPDATE halopsa_patterns
            SET tags = @tags, sample_ticket_ids = @sample_ticket_ids, updated_at = @now
            WHERE tenant = @tenant AND id = @id
            RETURNING id, tenant, kind, fingerprint, title, problem_summary, guidance,
                      category_1, ticket_type_id, team, client_id, tags, metadata,
                      match_count, min_count, action_mode, trigger_name, status,
                      sample_ticket_ids, created_at, updated_at, last_matched_at
            """;
        var cmd = new NpgsqlCommand(sql, conn);
        await using (cmd.ConfigureAwait(false)) {
            cmd.Parameters.AddWithValue("tenant", tenant);
            cmd.Parameters.AddWithValue("id", id);
            cmd.Parameters.Add(new NpgsqlParameter("tags", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(tags) });
            cmd.Parameters.Add(new NpgsqlParameter("sample_ticket_ids", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(samples) });
            cmd.Parameters.AddWithValue("now", now);
            var reader = await cmd.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false)) {
                return await reader.ReadAsync(cancellationToken).ConfigureAwait(false) ? ReadRecord(reader) : null;
            }
        }
    }

    private static void BindPatternParams(
        NpgsqlCommand cmd, string id, string tenant, PatternRecord p, DateTimeOffset updatedAt, DateTimeOffset createdAt, DateTimeOffset? lastMatchedAt) {
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("tenant", tenant);
        cmd.Parameters.AddWithValue("kind", p.Kind);
        cmd.Parameters.AddWithValue("fingerprint", p.Fingerprint);
        cmd.Parameters.AddWithValue("client_scope", p.ClientId ?? 0);
        cmd.Parameters.AddWithValue("title", p.Title);
        cmd.Parameters.AddWithValue("problem_summary", p.ProblemSummary);
        cmd.Parameters.AddWithValue("guidance", p.Guidance);
        AddNullable(cmd, "category_1", NpgsqlDbType.Text, p.Category1);
        AddNullable(cmd, "ticket_type_id", NpgsqlDbType.Integer, p.TicketTypeId);
        AddNullable(cmd, "team", NpgsqlDbType.Text, p.Team);
        AddNullable(cmd, "client_id", NpgsqlDbType.Integer, p.ClientId);
        cmd.Parameters.Add(new NpgsqlParameter("tags", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(p.Tags) });
        AddNullable(cmd, "metadata", NpgsqlDbType.Jsonb, p.Metadata?.ToJsonString());
        cmd.Parameters.AddWithValue("match_count", Math.Max(1, p.MatchCount));
        AddNullable(cmd, "min_count", NpgsqlDbType.Integer, p.MinCount);
        cmd.Parameters.AddWithValue("action_mode", PatternIds.FormatActionMode(p.ActionMode));
        AddNullable(cmd, "trigger_name", NpgsqlDbType.Text, p.TriggerName);
        cmd.Parameters.AddWithValue("status", PatternIds.FormatStatus(p.Status));
        cmd.Parameters.Add(new NpgsqlParameter("sample_ticket_ids", NpgsqlDbType.Jsonb) { Value = JsonSerializer.Serialize(p.SampleTicketIds) });
        cmd.Parameters.AddWithValue("created_at", createdAt);
        cmd.Parameters.AddWithValue("updated_at", updatedAt);
        AddNullable(cmd, "last_matched_at", NpgsqlDbType.TimestampTz, lastMatchedAt);
    }

    private static PatternRecord ReadRecord(NpgsqlDataReader r) {
        var tagsJson = r.IsDBNull(11) ? "[]" : r.GetString(11);
        var metaJson = r.IsDBNull(12) ? null : r.GetString(12);
        var samplesJson = r.IsDBNull(18) ? "[]" : r.GetString(18);
        var actionMode = PatternIds.TryParseActionMode(r.GetString(15), out var parsedMode)
            ? parsedMode
            : PatternActionMode.PrivateNote;
        var status = PatternIds.TryParseStatus(r.GetString(17), out var parsedStatus)
            ? parsedStatus
            : PatternStatus.Active;

        return new PatternRecord {
            Id = r.GetString(0),
            Tenant = r.GetString(1),
            Kind = r.GetString(2),
            Fingerprint = r.GetString(3),
            Title = r.GetString(4),
            ProblemSummary = r.GetString(5),
            Guidance = r.GetString(6),
            Category1 = r.IsDBNull(7) ? null : r.GetString(7),
            TicketTypeId = r.IsDBNull(8) ? null : r.GetInt32(8),
            Team = r.IsDBNull(9) ? null : r.GetString(9),
            ClientId = r.IsDBNull(10) ? null : r.GetInt32(10),
            Tags = JsonSerializer.Deserialize<List<string>>(tagsJson) ?? [],
            Metadata = metaJson is null ? null : JsonNode.Parse(metaJson) as JsonObject,
            MatchCount = r.GetInt32(13),
            MinCount = r.IsDBNull(14) ? null : r.GetInt32(14),
            ActionMode = actionMode,
            TriggerName = r.IsDBNull(16) ? null : r.GetString(16),
            Status = status,
            SampleTicketIds = JsonSerializer.Deserialize<List<int>>(samplesJson) ?? [],
            CreatedAt = r.GetFieldValue<DateTimeOffset>(19),
            UpdatedAt = r.GetFieldValue<DateTimeOffset>(20),
            LastMatchedAt = r.IsDBNull(21) ? null : r.GetFieldValue<DateTimeOffset>(21)
        };
    }

    private static void AddNullable(NpgsqlCommand cmd, string name, NpgsqlDbType dbType, object? value) =>
        cmd.Parameters.Add(new NpgsqlParameter(name, dbType) { Value = value ?? DBNull.Value });

    private static string EscapeLike(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
}
