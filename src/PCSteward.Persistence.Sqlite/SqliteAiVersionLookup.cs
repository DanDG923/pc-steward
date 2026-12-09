using System.Globalization;
using Microsoft.Data.Sqlite;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Persistence.Sqlite;

/// <summary>
/// FR-AIV-03 and FR-AIV-08: the AI version check's saved pages and findings. Additive tables, created if missing and deliberately
/// not numbered (as the CE tables are), so a V2 build can still open the database. Rows are untrusted on read.
/// </summary>
public sealed partial class SqliteDatabase : IAiVersionLookupStore
{
    /// <summary>The most findings kept; the oldest go first. A check of a few hundred apps a week stays within this for months.</summary>
    public const int MaximumAiVersionFindings = 5000;

    /// <summary>The most saved pages read back.</summary>
    public const int MaximumAiVersionOwnerUrls = 2000;

    private const int MaximumFindingTextLength = 1024;
    private const int MaximumProductKeyLength = 256;

    private static Task CreateAiVersionLookupSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        ExecuteAsync(connection,
            "CREATE TABLE IF NOT EXISTS ai_version_owner_urls (stable_product_key TEXT PRIMARY KEY, url TEXT NOT NULL, saved_at TEXT NOT NULL); " +
            "CREATE TABLE IF NOT EXISTS ai_version_findings (id INTEGER PRIMARY KEY AUTOINCREMENT, stable_product_key TEXT NOT NULL, verdict INTEGER NOT NULL, reason INTEGER NOT NULL, " +
            "installed_version TEXT, page_version TEXT, quote TEXT, source_origin INTEGER, requested_url TEXT, final_url TEXT, fetched_at TEXT, http_status INTEGER, page_sha256 TEXT, " +
            "model_id TEXT, checked_at TEXT NOT NULL, read_by INTEGER NOT NULL, output_tokens INTEGER); " +
            "CREATE INDEX IF NOT EXISTS ix_ai_version_findings_product ON ai_version_findings(stable_product_key, id);",
            cancellationToken, transaction);

    public async Task<AiVersionUrlProblem> SaveOwnerUrlAsync(string stableProductKey, string url, DateTimeOffset savedAtUtc, CancellationToken cancellationToken)
    {
        string key = ProductKey(stableProductKey);
        AiVersionUrlProblem problem = AiVersionSourcePolicy.Check(url, out Uri? admitted);
        if (problem != AiVersionUrlProblem.None || admitted is null) return problem == AiVersionUrlProblem.None ? AiVersionUrlProblem.NotAbsolute : problem;
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await CreateAiVersionLookupSchemaAsync(connection, transaction, cancellationToken);
        await ExecuteAsync(connection, "INSERT INTO ai_version_owner_urls(stable_product_key,url,saved_at) VALUES ($key,$url,$at) ON CONFLICT(stable_product_key) DO UPDATE SET url = excluded.url, saved_at = excluded.saved_at;",
            cancellationToken, transaction, ("$key", key), ("$url", admitted.AbsoluteUri), ("$at", savedAtUtc.ToUniversalTime()));
        await transaction.CommitAsync(cancellationToken);
        return AiVersionUrlProblem.None;
    }

    public async Task RemoveOwnerUrlAsync(string stableProductKey, CancellationToken cancellationToken)
    {
        string key = ProductKey(stableProductKey);
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await CreateAiVersionLookupSchemaAsync(connection, transaction, cancellationToken);
        await ExecuteAsync(connection, "DELETE FROM ai_version_owner_urls WHERE stable_product_key = $key;", cancellationToken, transaction, ("$key", key));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyDictionary<string, string>> GetOwnerUrlsAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAiVersionLookupAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT stable_product_key, url FROM ai_version_owner_urls ORDER BY stable_product_key LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", MaximumAiVersionOwnerUrls);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        Dictionary<string, string> urls = new(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (reader.IsDBNull(0) || reader.IsDBNull(1) || reader.GetFieldType(0) != typeof(string) || reader.GetFieldType(1) != typeof(string)) continue;
            string key = reader.GetString(0);
            if (!IsProductKey(key) || AiVersionSourcePolicy.Check(reader.GetString(1), out Uri? url) != AiVersionUrlProblem.None || url is null) continue;
            urls[key] = url.AbsoluteUri;
        }
        return urls;
    }

    public async Task SaveFindingsAsync(IReadOnlyList<AiVersionFinding> findings, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(findings);
        if (findings.Count == 0) return;
        foreach (AiVersionFinding finding in findings)
        {
            ProductKey(finding.StableProductKey);
            if (!AiVersionStoredFindings.IsConsistent(finding)) throw new ArgumentException("A finding must be consistent before it is saved.", nameof(findings));
        }
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await CreateAiVersionLookupSchemaAsync(connection, transaction, cancellationToken);
        foreach (AiVersionFinding finding in findings)
        {
            await ExecuteAsync(connection,
                "INSERT INTO ai_version_findings(stable_product_key,verdict,reason,installed_version,page_version,quote,source_origin,requested_url,final_url,fetched_at,http_status,page_sha256,model_id,checked_at,read_by,output_tokens) " +
                "VALUES ($key,$verdict,$reason,$installed,$page,$quote,$origin,$requested,$final,$fetched,$status,$sha,$model,$checked,$readBy,$tokens);",
                cancellationToken, transaction, ("$key", finding.StableProductKey), ("$verdict", (int)finding.Verdict), ("$reason", (int)finding.Reason),
                ("$installed", Bounded(finding.InstalledVersion)), ("$page", Bounded(finding.PageVersion)), ("$quote", Bounded(finding.Quote)),
                ("$origin", finding.SourceOrigin is { } origin ? (object)(int)origin : null), ("$requested", finding.RequestedUrl?.AbsoluteUri), ("$final", finding.FinalUrl?.AbsoluteUri),
                ("$fetched", finding.FetchedAtUtc?.ToUniversalTime()), ("$status", finding.HttpStatus), ("$sha", finding.PageSha256), ("$model", Bounded(finding.ModelId)),
                ("$checked", finding.CheckedAtUtc.ToUniversalTime()), ("$readBy", (int)finding.ReadBy), ("$tokens", finding.ModelOutputTokens));
        }
        await ExecuteAsync(connection, "DELETE FROM ai_version_findings WHERE id NOT IN (SELECT id FROM ai_version_findings ORDER BY id DESC LIMIT $limit);",
            cancellationToken, transaction, ("$limit", MaximumAiVersionFindings));
        await transaction.CommitAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<AiVersionFinding>> GetLatestFindingsAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAiVersionLookupAsync(cancellationToken);
        await using SqliteCommand command = connection.CreateCommand();
        command.CommandText = "SELECT stable_product_key,verdict,reason,installed_version,page_version,quote,source_origin,requested_url,final_url,fetched_at,http_status,page_sha256,model_id,checked_at,read_by,output_tokens " +
            "FROM ai_version_findings WHERE id IN (SELECT MAX(id) FROM ai_version_findings GROUP BY stable_product_key) ORDER BY stable_product_key LIMIT $limit;";
        command.Parameters.AddWithValue("$limit", MaximumAiVersionFindings);
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken);
        List<AiVersionFinding> findings = [];
        while (await reader.ReadAsync(cancellationToken))
        {
            if (ReadFinding(reader) is { } finding && AiVersionStoredFindings.IsConsistent(finding)) findings.Add(finding);
        }
        return findings;
    }

    public async Task ClearFindingsAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        await using SqliteTransaction transaction = connection.BeginTransaction();
        await CreateAiVersionLookupSchemaAsync(connection, transaction, cancellationToken);
        await ExecuteAsync(connection, "DELETE FROM ai_version_findings;", cancellationToken, transaction);
        await transaction.CommitAsync(cancellationToken);
    }

    private async Task<SqliteConnection> OpenAiVersionLookupAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using SqliteTransaction transaction = connection.BeginTransaction();
            await CreateAiVersionLookupSchemaAsync(connection, transaction, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    /// <summary>Reads one row field by field; any field of the wrong type or shape leaves the row out.</summary>
    private static AiVersionFinding? ReadFinding(SqliteDataReader reader)
    {
        if (StoredText(reader, 0) is not { } key || !IsProductKey(key)) return null;
        if (StoredInteger(reader, 1) is not { } verdict || StoredInteger(reader, 2) is not { } reason || StoredInteger(reader, 14) is not { } readBy) return null;
        if (StoredText(reader, 13) is not { } checkedText || Time(checkedText) is not { } checkedAt) return null;
        long? origin = StoredInteger(reader, 6);
        string? fetchedText = StoredText(reader, 9);
        DateTimeOffset? fetchedAt = fetchedText is null ? null : Time(fetchedText);
        if (fetchedText is not null && fetchedAt is null) return null;
        if (!TryUrl(StoredText(reader, 7), out Uri? requested) || !TryUrl(StoredText(reader, 8), out Uri? final)) return null;
        long? status = StoredInteger(reader, 10);
        if (status is < 100 or > 599) return null;
        string?[] texts = [StoredText(reader, 3), StoredText(reader, 4), StoredText(reader, 5), StoredText(reader, 11), StoredText(reader, 12)];
        if (texts.Any(text => text is { Length: > MaximumFindingTextLength })) return null;
        if (verdict is < int.MinValue or > int.MaxValue || reason is < int.MinValue or > int.MaxValue || readBy is < int.MinValue or > int.MaxValue || origin is < int.MinValue or > int.MaxValue) return null;
        long? tokens = StoredInteger(reader, 15);
        if (tokens is < 0) return null;
        return new AiVersionFinding(key, (AiVersionVerdict)verdict, (AiVersionReason)reason, texts[0], texts[1], texts[2], origin is { } o ? (AiVersionSourceOrigin)o : null,
            requested, final, fetchedAt, status is { } s ? (int)s : null, texts[3], texts[4], checkedAt)
        {
            ReadBy = (AiVersionReadMethod)readBy,
            ModelOutputTokens = tokens,
        };
    }

    private static string? StoredText(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(string) ? null : reader.GetString(ordinal);

    private static long? StoredInteger(SqliteDataReader reader, int ordinal) =>
        reader.IsDBNull(ordinal) || reader.GetFieldType(ordinal) != typeof(long) ? null : reader.GetInt64(ordinal);

    private static bool TryUrl(string? text, out Uri? url)
    {
        url = null;
        if (text is null) return true;
        if (text.Length > AiVersionSourcePolicy.MaximumUrlLength || !Uri.TryCreate(text, UriKind.Absolute, out Uri? parsed)) return false;
        url = parsed;
        return true;
    }

    private static string? Bounded(string? text) => text is null ? null : text[..Math.Min(text.Length, MaximumFindingTextLength)];

    private static bool IsProductKey(string key) => key.Length is > 0 and <= MaximumProductKeyLength && key.Trim().Length == key.Length;

    private static string ProductKey(string stableProductKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(stableProductKey);
        if (!IsProductKey(stableProductKey)) throw new ArgumentException("A product key is at most 256 characters, with no surrounding spaces.", nameof(stableProductKey));
        return stableProductKey;
    }
}
