using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using PCSteward.Application;
using PCSteward.Domain;

namespace PCSteward.Persistence.Sqlite;

/// <summary>
/// FR-AI-01/03/05, FR-BUD-01/02/03 (Task 68, migrations 14 and 15; ADR-015/027/028/029): AI settings, owner-confirmed tariffs, the request
/// ledger and saved explanations. Every ledger change is one immediate (write-locked) transaction, so a reservation's commitment
/// check and insert cannot interleave with another process. Ledger rows store only the ADR-029 minimal record: no prompt, evidence,
/// body hash, key or identity. Explanations have no foreign key to the ledger, so clearing or expiring one never touches spending.
/// Every value read back is validated; a row that fails is treated as a reason to block, never as authority to send.
/// </summary>
public sealed partial class SqliteDatabase : IAdvisoryAiSettingsStore, IAdvisoryAiLedger, IAdvisoryAiExplanationStore
{
    internal static readonly string[] AdvisoryAiTables = ["ai_explanations", "ai_request_extras", "ai_compacted_requests", "ai_monthly_totals", "ai_requests", "ai_tariffs", "ai_accounting_state", "ai_settings"];

    private static async Task CreateAdvisoryAiSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        await ExecuteAsync(connection, """
            CREATE TABLE ai_settings (
                id INTEGER NOT NULL PRIMARY KEY CHECK(id=1),
                connected INTEGER NOT NULL CHECK(connected IN (0,1)),
                settings_version INTEGER NOT NULL CHECK(settings_version >= 0),
                consent_version INTEGER NOT NULL CHECK(consent_version >= 0),
                credential_generation INTEGER NOT NULL CHECK(credential_generation >= 0),
                max_input_tokens INTEGER NOT NULL CHECK(max_input_tokens > 0),
                max_output_tokens INTEGER NOT NULL CHECK(max_output_tokens > 0),
                request_cap INTEGER NOT NULL CHECK(request_cap >= 0),
                monthly_budget INTEGER NOT NULL CHECK(monthly_budget >= 0),
                connection_changed_at TEXT CHECK(connection_changed_at IS NULL OR length(connection_changed_at)=28)
            );
            CREATE TABLE ai_accounting_state (
                id INTEGER NOT NULL PRIMARY KEY CHECK(id=1),
                continuity TEXT NOT NULL CHECK(continuity IN ('NotEstablished','DeclaredNoPriorUse','PriorUseUnknown','FreshPeriodConfirmed')),
                last_accepted_at TEXT CHECK(last_accepted_at IS NULL OR length(last_accepted_at)=28),
                unknown_since_period INTEGER CHECK(unknown_since_period IS NULL OR unknown_since_period BETWEEN 200001 AND 999912),
                review_block INTEGER NOT NULL CHECK(review_block IN (0,1))
            );
            CREATE TABLE ai_tariffs (
                version INTEGER NOT NULL PRIMARY KEY CHECK(version >= 1),
                model_id TEXT NOT NULL CHECK(length(model_id) BETWEEN 1 AND 128),
                service_tier TEXT NOT NULL CHECK(length(service_tier) BETWEEN 1 AND 64),
                input_rate INTEGER NOT NULL CHECK(input_rate > 0),
                cached_input_rate INTEGER NOT NULL CHECK(cached_input_rate > 0),
                output_rate INTEGER NOT NULL CHECK(output_rate > 0),
                confirmed_at TEXT NOT NULL CHECK(length(confirmed_at)=28)
            );
            CREATE TABLE ai_requests (
                request_id TEXT NOT NULL PRIMARY KEY CHECK(length(request_id)=36),
                period INTEGER NOT NULL CHECK(period BETWEEN 200001 AND 999912),
                model_id TEXT NOT NULL CHECK(length(model_id) BETWEEN 1 AND 128),
                model_profile_version INTEGER NOT NULL CHECK(model_profile_version >= 1),
                tariff_version INTEGER NOT NULL REFERENCES ai_tariffs(version),
                settings_version INTEGER NOT NULL CHECK(settings_version >= 0),
                input_token_bound INTEGER NOT NULL CHECK(input_token_bound > 0),
                max_output_tokens INTEGER NOT NULL CHECK(max_output_tokens > 0),
                reservation INTEGER NOT NULL CHECK(reservation >= 0),
                committed INTEGER NOT NULL CHECK(committed >= 0),
                first_live_test INTEGER NOT NULL CHECK(first_live_test IN (0,1)),
                state TEXT NOT NULL CHECK(state IN ('Reserved','NotSent','DispatchClaimed','Settled','Uncertain')),
                reason TEXT NOT NULL CHECK(length(reason) BETWEEN 1 AND 64),
                above_reservation INTEGER NOT NULL CHECK(above_reservation IN (0,1)),
                reserved_at TEXT NOT NULL CHECK(length(reserved_at)=28),
                claimed_at TEXT CHECK(claimed_at IS NULL OR length(claimed_at)=28),
                finished_at TEXT CHECK(finished_at IS NULL OR length(finished_at)=28),
                provider_response_id TEXT UNIQUE CHECK(provider_response_id IS NULL OR length(provider_response_id) BETWEEN 1 AND 256),
                input_tokens INTEGER CHECK(input_tokens IS NULL OR input_tokens >= 0),
                cached_input_tokens INTEGER CHECK(cached_input_tokens IS NULL OR cached_input_tokens >= 0),
                output_tokens INTEGER CHECK(output_tokens IS NULL OR output_tokens >= 0),
                reasoning_tokens INTEGER CHECK(reasoning_tokens IS NULL OR reasoning_tokens >= 0),
                total_tokens INTEGER CHECK(total_tokens IS NULL OR total_tokens >= 0)
            );
            CREATE INDEX ix_ai_requests_period ON ai_requests(period, state);
            CREATE TABLE ai_explanations (
                id TEXT NOT NULL PRIMARY KEY CHECK(length(id)=36),
                request_id TEXT NOT NULL CHECK(length(request_id)=36),
                source TEXT NOT NULL CHECK(source IN ('FailedUpdate','DiagnosticTimeline')),
                origin_id TEXT NOT NULL CHECK(length(origin_id) BETWEEN 1 AND 128),
                model_id TEXT NOT NULL CHECK(length(model_id) BETWEEN 1 AND 128),
                status TEXT NOT NULL CHECK(length(status) BETWEEN 1 AND 32),
                incomplete_reason TEXT NOT NULL CHECK(length(incomplete_reason) BETWEEN 1 AND 32),
                answer TEXT CHECK(answer IS NULL OR (typeof(answer)='text' AND length(CAST(answer AS BLOB)) <= 4194304)),
                answer_truncated INTEGER NOT NULL CHECK(answer_truncated IN (0,1)),
                item_bytes INTEGER NOT NULL CHECK(item_bytes BETWEEN 1 AND 4194304),
                created_at TEXT NOT NULL CHECK(length(created_at)=28),
                expires_at TEXT NOT NULL CHECK(length(expires_at)=28)
            );
            CREATE INDEX ix_ai_explanations_origin ON ai_explanations(source, origin_id, created_at);
            CREATE INDEX ix_ai_explanations_created ON ai_explanations(created_at, id);
            INSERT INTO ai_accounting_state(id,continuity,last_accepted_at,unknown_since_period,review_block) VALUES (1,'NotEstablished',NULL,NULL,0);
            INSERT INTO schema_migrations(version) VALUES (14);
            """, cancellationToken, transaction).ConfigureAwait(false);
        AdvisoryAiLimits defaults = AdvisoryAiLimits.Defaults;
        await AiExecuteAsync(connection, transaction, "INSERT INTO ai_settings VALUES (1,0,0,0,0,$in,$out,$cap,$month,NULL);", cancellationToken,
            ("$in", defaults.MaximumInputTokens), ("$out", defaults.MaximumOutputTokens), ("$cap", defaults.RequestCap.Value), ("$month", defaults.MonthlyBudget.Value)).ConfigureAwait(false);
    }

    /// <summary>
    /// Migration 15 (Task 70 T70-05, ADR-029 Q8): settled detail older than the current and previous 12 UTC months is compacted into
    /// one total per month. Each compacted settled request keeps its app request ID, its provider response ID (so the same response
    /// can never settle again) and its tariff reference (for a dispute). Unresolved requests are never compacted.
    /// Task 70B T70B-01: each compacted settled request also keeps its charge, its first-live-test flag and its five usage counts, so
    /// every later read can check each charge against its usage at its own prices and each monthly total against its requests.
    /// Migration 15 has not shipped in a release; these columns were added to it before it did.
    /// </summary>
    private static async Task CreateAdvisoryAiCompactionSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, """
            CREATE TABLE ai_monthly_totals (
                period INTEGER NOT NULL PRIMARY KEY CHECK(period BETWEEN 200001 AND 999912),
                settled INTEGER NOT NULL CHECK(settled >= 0),
                test_settled INTEGER NOT NULL CHECK(test_settled >= 0 AND test_settled <= settled),
                settled_requests INTEGER NOT NULL CHECK(settled_requests >= 0),
                released_requests INTEGER NOT NULL CHECK(released_requests >= 0)
            );
            CREATE TABLE ai_compacted_requests (
                request_id TEXT NOT NULL PRIMARY KEY CHECK(length(request_id)=36),
                period INTEGER NOT NULL REFERENCES ai_monthly_totals(period),
                tariff_version INTEGER NOT NULL REFERENCES ai_tariffs(version),
                provider_response_id TEXT UNIQUE CHECK(provider_response_id IS NULL OR length(provider_response_id) BETWEEN 1 AND 256),
                committed INTEGER NOT NULL CHECK(committed >= 0),
                first_live_test INTEGER NOT NULL CHECK(first_live_test IN (0,1)),
                input_tokens INTEGER NOT NULL CHECK(input_tokens >= 0),
                cached_input_tokens INTEGER NOT NULL CHECK(cached_input_tokens >= 0),
                output_tokens INTEGER NOT NULL CHECK(output_tokens >= 0),
                reasoning_tokens INTEGER NOT NULL CHECK(reasoning_tokens >= 0),
                total_tokens INTEGER NOT NULL CHECK(total_tokens >= 0)
            );
            INSERT INTO schema_migrations(version) VALUES (15);
            """, cancellationToken, transaction).ConfigureAwait(false);

    /// <summary>
    /// Migration 17 (first live test, Task 71): why paid requests were paused, as <see cref="AdvisoryAiReviewCause"/> flags kept beside
    /// the pause and cleared with it. A pause from before this migration keeps no cause and is explained in general words.
    /// </summary>
    private static async Task CreateAdvisoryAiReviewCauseSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, """
            ALTER TABLE ai_accounting_state ADD COLUMN review_causes INTEGER NOT NULL DEFAULT 0 CHECK(review_causes BETWEEN 0 AND 31);
            INSERT INTO schema_migrations(version) VALUES (17);
            """, cancellationToken, transaction).ConfigureAwait(false);

    private static async Task ValidateAdvisoryAiSchemaAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        await ExecuteAsync(connection, "SELECT connected FROM ai_settings LIMIT 0; SELECT continuity, review_causes FROM ai_accounting_state LIMIT 0; SELECT version FROM ai_tariffs LIMIT 0; SELECT state, committed FROM ai_requests LIMIT 0; SELECT answer FROM ai_explanations LIMIT 0; " +
            "SELECT settled, test_settled FROM ai_monthly_totals LIMIT 0; SELECT provider_response_id, committed, first_live_test, total_tokens FROM ai_compacted_requests LIMIT 0; SELECT web_searches FROM ai_request_extras LIMIT 0;",
            cancellationToken, transaction).ConfigureAwait(false);

    // ---- Settings and tariffs -------------------------------------------------------------------------------------------------

    public async Task<AdvisoryAiSettings> GetSettingsAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        return await ReadSettingsAsync(connection, null, cancellationToken).ConfigureAwait(false) ?? DisconnectedFallback;
    }

    /// <summary>A settings row that fails validation reads as disconnected, so nothing can be sent until the owner reconnects.</summary>
    private static AdvisoryAiSettings DisconnectedFallback => AdvisoryAiSettings.Initial;

    private static async Task<AdvisoryAiSettings?> ReadSettingsAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = AiCommand(connection, transaction,
            "SELECT connected,settings_version,consent_version,credential_generation,max_input_tokens,max_output_tokens,request_cap,monthly_budget FROM ai_settings WHERE id=1;");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        if (!TryLong(reader, 0, out long connected) || connected is not (0 or 1) || !TryLong(reader, 1, out long settingsVersion) || !TryLong(reader, 2, out long consentVersion) ||
            !TryLong(reader, 3, out long generation) || !TryLong(reader, 4, out long input) || !TryLong(reader, 5, out long output) ||
            !TryLong(reader, 6, out long cap) || !TryLong(reader, 7, out long month) || settingsVersion < 0 || consentVersion < 0 || generation < 0 ||
            input is <= 0 or > int.MaxValue || output is <= 0 or > int.MaxValue || cap < 0 || month < 0)
            return null;
        return new(connected == 1, settingsVersion, consentVersion, generation, new((int)input, (int)output, new(cap), new(month)));
    }

    public async Task<AdvisoryAiSettingsWrite> SaveLimitsAsync(AdvisoryAiLimits limits, long expectedSettingsVersion, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(limits);
        if (AdvisoryAiLimitValidation.Validate(limits) != AdvisoryAiLimitProblem.None) return AdvisoryAiSettingsWrite.Invalid;
        return await AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction,
                "UPDATE ai_settings SET max_input_tokens=$in,max_output_tokens=$out,request_cap=$cap,monthly_budget=$month,settings_version=settings_version+1 WHERE id=1 AND settings_version=$expected;",
                cancellationToken, ("$in", limits.MaximumInputTokens), ("$out", limits.MaximumOutputTokens), ("$cap", limits.RequestCap.Value), ("$month", limits.MonthlyBudget.Value),
                ("$expected", expectedSettingsVersion)).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiSettingsWrite.Saved : AdvisoryAiSettingsWrite.VersionConflict;
        }, AdvisoryAiSettingsWrite.StorageFailed, cancellationToken).ConfigureAwait(false);
    }

    public Task<AdvisoryAiSettingsWrite> SetConnectedAsync(bool connected, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction, "UPDATE ai_settings SET connected=$connected,consent_version=consent_version+1,connection_changed_at=$now WHERE id=1;",
                cancellationToken, ("$connected", connected ? 1 : 0), ("$now", Utc(nowUtc))).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiSettingsWrite.Saved : AdvisoryAiSettingsWrite.StorageFailed;
        }, AdvisoryAiSettingsWrite.StorageFailed, cancellationToken);

    public Task<AdvisoryAiSettingsWrite> AdvanceCredentialGenerationAsync(CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction, "UPDATE ai_settings SET credential_generation=credential_generation+1 WHERE id=1;", cancellationToken).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiSettingsWrite.Saved : AdvisoryAiSettingsWrite.StorageFailed;
        }, AdvisoryAiSettingsWrite.StorageFailed, cancellationToken);

    public async Task<AdvisoryAiTariff?> ConfirmTariffAsync(AdvisoryAiTariff tariff, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tariff);
        if (string.IsNullOrEmpty(tariff.ModelId) || tariff.ModelId.Length > 128 || string.IsNullOrEmpty(tariff.ServiceTier) || tariff.ServiceTier.Length > 64 ||
            tariff.InputPerMillion.Value <= 0 || tariff.CachedInputPerMillion.Value <= 0 || tariff.OutputPerMillion.Value <= 0)
            return null;
        return await AiWriteAsync<AdvisoryAiTariff?>(async (connection, transaction) =>
        {
            await using SqliteCommand next = AiCommand(connection, transaction, "SELECT COALESCE(MAX(version),0)+1 FROM ai_tariffs;");
            long version = Convert.ToInt64(await next.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture);
            AdvisoryAiTariff stored = tariff with { Version = version, ConfirmedAtUtc = AtUtcPrecision(tariff.ConfirmedAtUtc) };
            await AiExecuteAsync(connection, transaction, "INSERT INTO ai_tariffs VALUES ($version,$model,$tier,$in,$cached,$out,$confirmed);", cancellationToken,
                ("$version", version), ("$model", stored.ModelId), ("$tier", stored.ServiceTier), ("$in", stored.InputPerMillion.Value),
                ("$cached", stored.CachedInputPerMillion.Value), ("$out", stored.OutputPerMillion.Value), ("$confirmed", Utc(stored.ConfirmedAtUtc))).ConfigureAwait(false);
            // T70-05: a confirmation replaces the older prices for the same model and tier. Older prices that no request (detailed or
            // compacted) refers to are removed, so confirming every day can't grow the ledger. Prices a request used are kept for disputes.
            await AiExecuteAsync(connection, transaction, """
                DELETE FROM ai_tariffs WHERE version < $version AND model_id=$model AND service_tier=$tier
                    AND NOT EXISTS (SELECT 1 FROM ai_requests r WHERE r.tariff_version=ai_tariffs.version)
                    AND NOT EXISTS (SELECT 1 FROM ai_compacted_requests c WHERE c.tariff_version=ai_tariffs.version);
                """, cancellationToken, ("$version", version), ("$model", stored.ModelId), ("$tier", stored.ServiceTier)).ConfigureAwait(false);
            return stored;
        }, null, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdvisoryAiTariff?> GetLatestTariffAsync(string modelId, string serviceTier, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(modelId);
        ArgumentNullException.ThrowIfNull(serviceTier);
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = AiCommand(connection, null,
            "SELECT version,model_id,service_tier,input_rate,cached_input_rate,output_rate,confirmed_at FROM ai_tariffs WHERE model_id=$model AND service_tier=$tier ORDER BY version DESC LIMIT 1;",
            ("$model", modelId), ("$tier", serviceTier));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false)) return null;
        if (!TryLong(reader, 0, out long version) || version < 1 || reader.GetValue(1) is not string model || reader.GetValue(2) is not string tier ||
            !TryLong(reader, 3, out long input) || !TryLong(reader, 4, out long cached) || !TryLong(reader, 5, out long output) ||
            reader.GetValue(6) is not string confirmedText || !TryParseUtc(confirmedText, out DateTimeOffset confirmed) ||
            !string.Equals(model, modelId, StringComparison.Ordinal) || !string.Equals(tier, serviceTier, StringComparison.Ordinal) || input <= 0 || cached <= 0 || output <= 0)
            return null;
        return new(version, model, tier, new(input), new(cached), new(output), confirmed);
    }

    // ---- Ledger -------------------------------------------------------------------------------------------------------------------

    public async Task<AdvisoryAiReserveResult> ReserveAsync(AdvisoryAiReservationRequest request, AdvisoryAiLimits limits, AdvisoryAiPaidRequestMode mode,
        AdvisoryAiTariff tariff, AdvisoryAiModelProfile model, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentNullException.ThrowIfNull(tariff);
        ArgumentNullException.ThrowIfNull(model);
        if (request.RequestId == Guid.Empty || request.Reservation.Value < 0 || request.InputTokenUpperBound <= 0 || request.MaximumOutputTokens <= 0 ||
            !string.Equals(request.ModelId, model.ModelId, StringComparison.Ordinal) || request.TariffVersion != tariff.Version ||
            request.FirstLiveTest != (mode == AdvisoryAiPaidRequestMode.FirstLiveTest))
            throw new ArgumentException("The reservation does not match its model, tariff or mode.", nameof(request));
        try
        {
            await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            AdvisoryAiLedgerSnapshot? snapshot = await SnapshotAsync(connection, transaction, request.Period, request.ReservedAtUtc, cancellationToken).ConfigureAwait(false);
            if (snapshot is null)
            {
                await FlagUnreadableLedgerAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
                return new(AdvisoryAiReservationProblem.LedgerNeedsReview, null);
            }
            // ADR-029 concurrent edit and reserve: the stored settings and prices are read in this same write transaction, so a limit,
            // consent, key or price change committed after the caller read them is seen here and the stale approval cannot reserve.
            AdvisoryAiSettings? stored = await BindingHoldsAsync(connection, transaction, request.Binding, request.ReservedAtUtc, cancellationToken).ConfigureAwait(false);
            if (stored is null || stored.Limits != limits) return new(AdvisoryAiReservationProblem.ApprovalOutdated, snapshot);
            AdvisoryAiReservationProblem problem = AdvisoryAiReservationRule.Check(request.Reservation, stored.Limits, snapshot, mode, tariff, model, request.ReservedAtUtc);
            if (problem != AdvisoryAiReservationProblem.None) return new(problem, snapshot);
            await AiExecuteAsync(connection, transaction, """
                INSERT INTO ai_requests(request_id,period,model_id,model_profile_version,tariff_version,settings_version,input_token_bound,max_output_tokens,
                    reservation,committed,first_live_test,state,reason,above_reservation,reserved_at)
                VALUES ($id,$period,$model,$profile,$tariff,$settings,$in,$out,$reservation,$reservation,$test,'Reserved','None',0,$at);
                """, cancellationToken, ("$id", Id(request.RequestId)), ("$period", request.Period.Key), ("$model", request.ModelId), ("$profile", request.ModelProfileVersion),
                ("$tariff", request.TariffVersion), ("$settings", request.SettingsVersion), ("$in", request.InputTokenUpperBound), ("$out", request.MaximumOutputTokens),
                ("$reservation", request.Reservation.Value), ("$test", request.FirstLiveTest ? 1 : 0), ("$at", Utc(request.ReservedAtUtc))).ConfigureAwait(false);
            await AiExecuteAsync(connection, transaction, "UPDATE ai_accounting_state SET last_accepted_at=$at WHERE id=1 AND (last_accepted_at IS NULL OR last_accepted_at < $at);",
                cancellationToken, ("$at", Utc(request.ReservedAtUtc))).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return new(AdvisoryAiReservationProblem.None, snapshot);
        }
        catch (SqliteException)
        {
            return new(AdvisoryAiReservationProblem.None, null, StorageFailed: true);
        }
    }

    public async Task<AdvisoryAiReservationProblem> CheckReservationAsync(MicroUsd reservation, AdvisoryAiPaidRequestMode mode, AdvisoryAiTariff tariff,
        AdvisoryAiModelProfile model, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(tariff);
        ArgumentNullException.ThrowIfNull(model);
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        // A run recovers interrupted requests before its first reservation, so the answer is read after the same recovery: an abandoned
        // reservation no longer counts, a claimed one still does. The transaction is never committed, so nothing here is kept.
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        _ = await RecoverInterruptedAsync(connection, transaction, nowUtc, cancellationToken).ConfigureAwait(false);
        AdvisoryAiLedgerSnapshot? snapshot = await SnapshotAsync(connection, transaction, AdvisoryAiPeriod.Of(nowUtc), nowUtc, cancellationToken).ConfigureAwait(false);
        if (snapshot is null) return AdvisoryAiReservationProblem.LedgerNeedsReview;
        AdvisoryAiSettings? stored = await ReadSettingsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        return stored is not { Connected: true }
            ? AdvisoryAiReservationProblem.ApprovalOutdated
            : AdvisoryAiReservationRule.Check(reservation, stored.Limits, snapshot, mode, tariff, model, nowUtc);
    }

    /// <summary>The commitments and ledger-wide gates, read inside the reservation's write transaction. Null when a row is invalid.</summary>
    private static async Task<AdvisoryAiLedgerSnapshot?> SnapshotAsync(SqliteConnection connection, SqliteTransaction transaction, AdvisoryAiPeriod period, DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        AdvisoryAiAccountingState? state = await ReadAccountingStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (state is null) return null;
        long settled = 0, outstanding = 0, testSettled = 0, testOutstanding = 0, rows = 0;
        bool inFlight = false;
        await using (SqliteCommand command = AiCommand(connection, transaction, """
            SELECT r.period,r.state,r.committed,r.first_live_test,r.reservation,r.above_reservation,
                (r.input_tokens IS NOT NULL)+(r.cached_input_tokens IS NOT NULL)+(r.output_tokens IS NOT NULL)+(r.reasoning_tokens IS NOT NULL)+(r.total_tokens IS NOT NULL),
                r.input_tokens,r.cached_input_tokens,r.output_tokens,r.reasoning_tokens,r.total_tokens,t.input_rate,t.cached_input_rate,t.output_rate,
                COALESCE(x.web_searches,0),COALESCE(x.cache_write_tokens,0),COALESCE(x.long_cache_write_tokens,0)
            FROM ai_requests r LEFT JOIN ai_tariffs t ON t.version=r.tariff_version LEFT JOIN ai_request_extras x ON x.request_id=r.request_id;
            """))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                rows++;
                if (!TryLong(reader, 0, out long key) || !AdvisoryAiPeriod.TryParseKey(key, out AdvisoryAiPeriod rowPeriod) || !TryName(reader.GetValue(1), out AdvisoryAiRequestState rowState) ||
                    !TryLong(reader, 2, out long committed) || committed < 0 || !TryLong(reader, 3, out long test) || test is not (0 or 1) ||
                    !TryLong(reader, 4, out long reservation) || reservation < 0 || !TryLong(reader, 5, out long above) || above is not (0 or 1) || !TryLong(reader, 6, out long counts) ||
                    !RowIsConsistent(rowState, committed, reservation, above == 1, counts) ||
                    rowState == AdvisoryAiRequestState.Settled && !SettledChargeMatchesUsage(reader, committed))
                    return null;
                try
                {
                    checked
                    {
                        bool holds = AdvisoryAiRequestStates.HoldsReservation(rowState);
                        if (rowState == AdvisoryAiRequestState.Settled && rowPeriod == period) settled += committed;
                        if (holds && rowPeriod == period) outstanding += committed;
                        if (rowState == AdvisoryAiRequestState.Settled && test == 1) testSettled += committed;
                        if (holds && test == 1) testOutstanding += committed;
                    }
                }
                catch (OverflowException)
                {
                    return null;
                }
                inFlight |= AdvisoryAiRequestStates.IsInFlight(rowState);
            }
        }
        // T70B-01: every compacted request must add up on its own (its charge is the cost of its usage at its own prices), and its month's
        // total, test total and request count must equal the sums of its requests. Otherwise the ledger stops for review.
        Dictionary<long, (long Settled, long Test, long Count)> compactedByMonth = [];
        long compacted = 0;
        await using (SqliteCommand command = AiCommand(connection, transaction, """
            SELECT c.period,c.committed,c.first_live_test,0,0,0,0,c.input_tokens,c.cached_input_tokens,c.output_tokens,c.reasoning_tokens,c.total_tokens,
                t.input_rate,t.cached_input_rate,t.output_rate,COALESCE(x.web_searches,0),COALESCE(x.cache_write_tokens,0),COALESCE(x.long_cache_write_tokens,0)
            FROM ai_compacted_requests c LEFT JOIN ai_tariffs t ON t.version=c.tariff_version LEFT JOIN ai_request_extras x ON x.request_id=c.request_id;
            """))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                compacted++;
                if (!TryLong(reader, 0, out long key) || !AdvisoryAiPeriod.TryParseKey(key, out _) || !TryLong(reader, 1, out long committed) || committed < 0 ||
                    !TryLong(reader, 2, out long test) || test is not (0 or 1) || !SettledChargeMatchesUsage(reader, committed))
                    return null;
                try
                {
                    checked
                    {
                        (long monthSettled, long monthTest, long count) = compactedByMonth.GetValueOrDefault(key);
                        compactedByMonth[key] = (monthSettled + committed, monthTest + (test == 1 ? committed : 0), count + 1);
                    }
                }
                catch (OverflowException)
                {
                    return null;
                }
            }
        }

        // T70-05: compacted months still count. Their settled totals stay in the month they belong to and in the cumulative test figure.
        long months = 0;
        await using (SqliteCommand command = AiCommand(connection, transaction, "SELECT period,settled,test_settled,settled_requests,released_requests FROM ai_monthly_totals;"))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                months++;
                if (!TryLong(reader, 0, out long key) || !AdvisoryAiPeriod.TryParseKey(key, out AdvisoryAiPeriod totalPeriod) || !TryLong(reader, 1, out long total) || total < 0 ||
                    !TryLong(reader, 2, out long testTotal) || testTotal < 0 || testTotal > total || !TryLong(reader, 3, out long settledCount) || settledCount < 0 ||
                    !TryLong(reader, 4, out long releasedCount) || releasedCount < 0 ||
                    compactedByMonth.GetValueOrDefault(key) != (total, testTotal, settledCount))
                    return null;
                compactedByMonth.Remove(key);
                try
                {
                    checked
                    {
                        if (totalPeriod == period) settled += total;
                        testSettled += testTotal;
                    }
                }
                catch (OverflowException)
                {
                    return null;
                }
            }
        }
        // A compacted request whose month has no total doesn't add up either.
        if (compactedByMonth.Count > 0 || await CountAsync(connection, transaction, "SELECT COUNT(*) FROM ai_tariffs;", cancellationToken).ConfigureAwait(false) is not long tariffs)
            return null;
        long logical = IAdvisoryAiLedger.LogicalBytes(rows, tariffs, compacted, months);
        bool full = rows >= IAdvisoryAiLedger.MaximumDetailedRows || logical + IAdvisoryAiLedger.RequestRowBytes > IAdvisoryAiLedger.MaximumLogicalBytes;
        return new(new(settled), new(outstanding), new(testSettled), new(testOutstanding), inFlight, state.ReviewBlock, full,
            state.Continuity, AdvisoryAiClock.Evaluate(state.LastAcceptedUtc, nowUtc));
    }

    private static async Task<long?> CountAsync(SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = AiCommand(connection, transaction, sql);
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is long count && count >= 0 ? count : null;
    }

    /// <summary>
    /// T70-05 (ADR-029 Q8): moves settled and released detail older than the current and previous 12 UTC months into monthly totals,
    /// inside the caller's write transaction. It runs only on a ledger that adds up, isn't paused for review and whose clock was
    /// accepted this month, and it proves afterwards that every total (this month's, the test envelope's, and all settled money ever)
    /// is unchanged; otherwise it changes nothing. Unresolved requests stay in full until they are reconciled.
    /// </summary>
    private static async Task<int> CompactSettledDetailAsync(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        AdvisoryAiPeriod period = AdvisoryAiPeriod.Of(nowUtc);
        AdvisoryAiLedgerSnapshot? before = await SnapshotAsync(connection, transaction, period, nowUtc, cancellationToken).ConfigureAwait(false);
        if (before is null || before.ReviewBlock || before.Clock != AdvisoryAiClockVerdict.Accepted) return 0;
        int cutoff = AdvisoryAiPeriod.Of(period.StartUtc.AddMonths(-IAdvisoryAiLedger.DetailedPreviousMonths)).Key;
        if (await CountAsync(connection, transaction, string.Create(CultureInfo.InvariantCulture, $"SELECT COUNT(*) FROM ai_requests WHERE period < {cutoff} AND state IN ('Settled','NotSent');"),
            cancellationToken).ConfigureAwait(false) is not long eligible || eligible == 0)
            return 0;
        long? allBefore = await AllSettledAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (allBefore is null) return 0;

        await AiExecuteAsync(connection, transaction, """
            INSERT INTO ai_monthly_totals(period,settled,test_settled,settled_requests,released_requests)
            SELECT period,
                   SUM(CASE WHEN state='Settled' THEN committed ELSE 0 END),
                   SUM(CASE WHEN state='Settled' AND first_live_test=1 THEN committed ELSE 0 END),
                   SUM(CASE WHEN state='Settled' THEN 1 ELSE 0 END),
                   SUM(CASE WHEN state='NotSent' THEN 1 ELSE 0 END)
            FROM ai_requests WHERE period < $cutoff AND state IN ('Settled','NotSent') GROUP BY period
            ON CONFLICT(period) DO UPDATE SET settled=settled+excluded.settled, test_settled=test_settled+excluded.test_settled,
                settled_requests=settled_requests+excluded.settled_requests, released_requests=released_requests+excluded.released_requests;
            INSERT INTO ai_compacted_requests(request_id,period,tariff_version,provider_response_id,committed,first_live_test,
                input_tokens,cached_input_tokens,output_tokens,reasoning_tokens,total_tokens)
            SELECT request_id,period,tariff_version,provider_response_id,committed,first_live_test,
                input_tokens,cached_input_tokens,output_tokens,reasoning_tokens,total_tokens FROM ai_requests WHERE period < $cutoff AND state='Settled';
            DELETE FROM ai_requests WHERE period < $cutoff AND state IN ('Settled','NotSent');
            """, cancellationToken, ("$cutoff", cutoff)).ConfigureAwait(false);

        AdvisoryAiLedgerSnapshot? after = await SnapshotAsync(connection, transaction, period, nowUtc, cancellationToken).ConfigureAwait(false);
        long? allAfter = await AllSettledAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (after is null || allAfter != allBefore || after.SettledInPeriod != before.SettledInPeriod || after.OutstandingInPeriod != before.OutstandingInPeriod ||
            after.TestSettled != before.TestSettled || after.TestOutstanding != before.TestOutstanding || after.RequestInFlight != before.RequestInFlight)
            throw new InvalidOperationException("Compaction would have changed a spending total.");
        return (int)Math.Min(int.MaxValue, eligible);
    }

    /// <summary>All settled money ever recorded: detailed settled rows plus compacted monthly totals.</summary>
    private static async Task<long?> AllSettledAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken) =>
        await CountAsync(connection, transaction,
            "SELECT (SELECT COALESCE(SUM(committed),0) FROM ai_requests WHERE state='Settled') + (SELECT COALESCE(SUM(settled),0) FROM ai_monthly_totals);", cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Task 70 T70-01: what each state may hold. A request that holds a reservation holds exactly it; a released one holds nothing; an
    /// uncertain one never holds less than its reservation; anything above the reservation carries the breach flag; a settled one has
    /// all five usage counts. A row that breaks this is never trusted for a smaller figure: the whole ledger stops for review.
    /// </summary>
    private static bool RowIsConsistent(AdvisoryAiRequestState state, long committed, long reservation, bool above, long usageCounts) => state switch
    {
        AdvisoryAiRequestState.Reserved or AdvisoryAiRequestState.DispatchClaimed => committed == reservation && !above && usageCounts == 0,
        AdvisoryAiRequestState.NotSent => committed == 0 && !above && usageCounts == 0,
        AdvisoryAiRequestState.Uncertain => committed >= reservation && (committed == reservation || above) && usageCounts is 0 or 5,
        AdvisoryAiRequestState.Settled => (committed <= reservation || above) && usageCounts == 5,
        _ => false
    };

    /// <summary>
    /// T70-01: a settled charge is exactly the cost of its recorded usage at the request's own frozen prices, so a settled row can't be
    /// lowered on its own either. Columns 7–11 are the usage, 12–14 the tariff's rates and
    /// 15–17 what a web-search request used beyond its tokens (for detailed and compacted rows alike).
    /// </summary>
    private static bool SettledChargeMatchesUsage(SqliteDataReader reader, long committed)
    {
        long[] values = new long[11];
        for (int index = 0; index < values.Length; index++)
            if (!TryLong(reader, 7 + index, out values[index]) || values[index] < 0) return false;
        if (values[1] > values[0] || values[3] > values[2] || values[4] != values[0] + values[2]) return false;
        try
        {
            AdvisoryAiTariff rates = new(1, "ledger-check", "ledger-check", new(values[5]), new(values[6]), new(values[7]), DateTimeOffset.UnixEpoch);
            return MicroUsd.Add(AdvisoryAiCost.Actual(new(values[0], values[1], values[2], values[3], values[4]), rates),
                AdvisoryAiCost.ExtraCharge(new(values[8], values[9], values[10]), rates)).Value == committed;
        }
        catch (Exception exception) when (exception is OverflowException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>A ledger that can't be read or doesn't add up stops paid requests until the owner reviews it, even if the row is later changed back.</summary>
    private static async Task FlagUnreadableLedgerAsync(SqliteConnection connection, SqliteTransaction transaction, CancellationToken cancellationToken)
    {
        try
        {
            await SetReviewBlockAsync(connection, transaction, AdvisoryAiReviewCause.LedgerProblem, cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            // The ledger stays unreadable, so every later reservation is refused here again.
        }
    }

    public Task<AdvisoryAiLedgerWrite> ClaimDispatchAsync(Guid requestId, AdvisoryAiApprovalBinding binding, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(binding);
        return AiWriteAsync(async (connection, transaction) =>
        {
            AdvisoryAiRequestState? current = await RequestStateAsync(connection, transaction, requestId, cancellationToken).ConfigureAwait(false);
            if (current is null) return AdvisoryAiLedgerWrite.NotFound;
            if (current == AdvisoryAiRequestState.DispatchClaimed) return AdvisoryAiLedgerWrite.AlreadyDone;
            if (current != AdvisoryAiRequestState.Reserved) return AdvisoryAiLedgerWrite.WrongState;
            // The last check before the network: a disconnect, a settings, consent, key or price change since the reservation, or prices
            // whose 24-hour confirmation has run out by now, stops the claim in the same write transaction that would make it.
            if (await BindingHoldsAsync(connection, transaction, binding, nowUtc, cancellationToken).ConfigureAwait(false) is null) return AdvisoryAiLedgerWrite.Outdated;
            int changed = await AiExecuteAsync(connection, transaction,
                "UPDATE ai_requests SET state='DispatchClaimed',claimed_at=$now WHERE request_id=$id AND state='Reserved' AND settings_version=$settings AND tariff_version=$tariff;",
                cancellationToken, ("$id", Id(requestId)), ("$now", Utc(nowUtc)), ("$settings", binding.SettingsVersion), ("$tariff", binding.TariffVersion)).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiLedgerWrite.Done : AdvisoryAiLedgerWrite.Outdated;
        }, AdvisoryAiLedgerWrite.StorageFailed, cancellationToken);
    }

    /// <summary>
    /// The stored settings when AI is connected, the settings, consent and key-generation versions equal <paramref name="binding"/>'s,
    /// its tariff version is still the newest for that tariff's model and tier and that tariff is current at <paramref name="nowUtc"/>
    /// (ADR-029: owner-confirmed prices last 24 hours); otherwise null. Read inside the caller's write transaction.
    /// </summary>
    private static async Task<AdvisoryAiSettings?> BindingHoldsAsync(SqliteConnection connection, SqliteTransaction transaction, AdvisoryAiApprovalBinding binding,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        AdvisoryAiSettings? stored = await ReadSettingsAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
        if (stored is null || !stored.Connected || stored.SettingsVersion != binding.SettingsVersion || stored.ConsentVersion != binding.ConsentVersion ||
            stored.CredentialGeneration != binding.CredentialGeneration)
            return null;
        await using SqliteCommand command = AiCommand(connection, transaction, """
            SELECT (SELECT COUNT(*) FROM ai_tariffs WHERE version=$version),
                   (SELECT COUNT(*) FROM ai_tariffs newer JOIN ai_tariffs approved ON approved.version=$version
                    WHERE newer.model_id=approved.model_id AND newer.service_tier=approved.service_tier AND newer.version>approved.version),
                   (SELECT confirmed_at FROM ai_tariffs WHERE version=$version);
            """, ("$version", binding.TariffVersion));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || !TryLong(reader, 0, out long exists) || !TryLong(reader, 1, out long newer) ||
            reader.GetValue(2) is not string confirmedText || !TryParseUtc(confirmedText, out DateTimeOffset confirmed))
            return null;
        bool current = nowUtc >= confirmed && nowUtc < confirmed + AdvisoryAiTariff.Validity;
        return exists == 1 && newer == 0 && current ? stored : null;
    }

    public Task<AdvisoryAiLedgerWrite> ReleaseUnclaimedAsync(Guid requestId, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        MoveAsync(requestId, AdvisoryAiRequestState.Reserved, AdvisoryAiRequestState.NotSent,
            "UPDATE ai_requests SET state='NotSent',committed=0,reason='NotSent',finished_at=$now WHERE request_id=$id AND state='Reserved';", nowUtc, cancellationToken);

    private Task<AdvisoryAiLedgerWrite> MoveAsync(Guid requestId, AdvisoryAiRequestState from, AdvisoryAiRequestState to, string sql, DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction, sql, cancellationToken, ("$id", Id(requestId)), ("$now", Utc(nowUtc))).ConfigureAwait(false);
            if (changed == 1) return AdvisoryAiLedgerWrite.Done;
            AdvisoryAiRequestState? current = await RequestStateAsync(connection, transaction, requestId, cancellationToken).ConfigureAwait(false);
            return current is null ? AdvisoryAiLedgerWrite.NotFound : current == to && from != to ? AdvisoryAiLedgerWrite.AlreadyDone : AdvisoryAiLedgerWrite.WrongState;
        }, AdvisoryAiLedgerWrite.StorageFailed, cancellationToken);

    public async Task<AdvisoryAiLedgerWrite> SettleAsync(Guid requestId, AdvisoryAiSettlement settlement, AdvisoryAiUsage? usage, string? providerResponseId,
        DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(settlement);
        if (settlement.State is not (AdvisoryAiRequestState.Settled or AdvisoryAiRequestState.Uncertain) || settlement.Committed.Value < 0)
            throw new ArgumentException("A settlement ends in Settled or Uncertain with a non-negative amount.", nameof(settlement));
        string? responseId = providerResponseId is { Length: >= 1 and <= 256 } ? providerResponseId : null;
        AdvisoryAiUsage? counts = usage is { InputTokens: >= 0, CachedInputTokens: >= 0, OutputTokens: >= 0, ReasoningTokens: >= 0, TotalTokens: >= 0 } ? usage : null;
        return await AiWriteAsync(async (connection, transaction) =>
        {
            SettlementRow? row = await SettlementRowAsync(connection, transaction, requestId, cancellationToken).ConfigureAwait(false);
            if (row is null) return AdvisoryAiLedgerWrite.NotFound;
            if (row.Value.State is AdvisoryAiRequestState.Settled or AdvisoryAiRequestState.Uncertain)
            {
                // ADR-029: only an identical repeat is harmless. Different usage can round to the same charge, so the reason, the breach
                // flag and every token count must match too; anything else is conflicting evidence and stops paid requests for review.
                if (row.Value.State == settlement.State && row.Value.Committed == settlement.Committed.Value && string.Equals(row.Value.ResponseId, responseId, StringComparison.Ordinal) &&
                    string.Equals(row.Value.Reason, settlement.Reason.ToString(), StringComparison.Ordinal) && row.Value.AboveReservation == settlement.AboveReservation &&
                    row.Value.UsageReadable && row.Value.Usage == counts && row.Value.Extra == settlement.Extra)
                    return AdvisoryAiLedgerWrite.AlreadyDone;
                await SetReviewBlockAsync(connection, transaction, AdvisoryAiReviewCause.ConflictingResult, cancellationToken).ConfigureAwait(false);
                return AdvisoryAiLedgerWrite.Conflict;
            }
            if (row.Value.State != AdvisoryAiRequestState.DispatchClaimed)
            {
                // A result for a request that was never claimed, or was released, is unbound evidence: stop paid requests for review.
                await SetReviewBlockAsync(connection, transaction, AdvisoryAiReviewCause.ConflictingResult, cancellationToken).ConfigureAwait(false);
                return row.Value.State == AdvisoryAiRequestState.NotSent ? AdvisoryAiLedgerWrite.Conflict : AdvisoryAiLedgerWrite.WrongState;
            }

            AdvisoryAiSettlement applied = settlement;
            AdvisoryAiLedgerWrite result = AdvisoryAiLedgerWrite.Done;
            if (responseId is not null && await ResponseIdUsedAsync(connection, transaction, responseId, cancellationToken).ConfigureAwait(false))
            {
                // The same provider response cannot settle two requests: keep the larger of the two figures as uncertain and stop.
                long kept = Math.Max(row.Value.Committed, settlement.Committed.Value);
                applied = new(AdvisoryAiRequestState.Uncertain, new(kept), AdvisoryAiUncertainReason.UsageMissingOrUnreliable, true)
                {
                    ReviewCause = settlement.ReviewCauses | AdvisoryAiReviewCause.ConflictingResult
                };
                responseId = null;
                result = AdvisoryAiLedgerWrite.Conflict;
            }
            await AiExecuteAsync(connection, transaction, """
                UPDATE ai_requests SET state=$state,committed=$committed,reason=$reason,above_reservation=$above,finished_at=$now,provider_response_id=$response,
                    input_tokens=$in,cached_input_tokens=$cached,output_tokens=$out,reasoning_tokens=$reasoning,total_tokens=$total
                WHERE request_id=$id AND state='DispatchClaimed';
                """, cancellationToken, ("$state", applied.State.ToString()), ("$committed", applied.Committed.Value), ("$reason", applied.Reason.ToString()),
                ("$above", applied.AboveReservation ? 1 : 0), ("$now", Utc(nowUtc)), ("$response", responseId), ("$in", counts?.InputTokens), ("$cached", counts?.CachedInputTokens),
                ("$out", counts?.OutputTokens), ("$reasoning", counts?.ReasoningTokens), ("$total", counts?.TotalTokens), ("$id", Id(requestId))).ConfigureAwait(false);
            // In the same transaction as the charge it explains; an ordinary request writes no row.
            if (applied.State == AdvisoryAiRequestState.Settled && applied.Extra != AdvisoryAiExtraUse.None)
                await AiExecuteAsync(connection, transaction, "INSERT INTO ai_request_extras(request_id,web_searches,cache_write_tokens,long_cache_write_tokens) VALUES ($id,$searches,$short,$long);",
                    cancellationToken, ("$id", Id(requestId)), ("$searches", applied.Extra.WebSearches), ("$short", applied.Extra.CacheWriteTokens),
                    ("$long", applied.Extra.LongCacheWriteTokens)).ConfigureAwait(false);
            if (applied.NeedsReview) await SetReviewBlockAsync(connection, transaction, applied.ReviewCauses, cancellationToken).ConfigureAwait(false);
            return result;
        }, AdvisoryAiLedgerWrite.StorageFailed, cancellationToken).ConfigureAwait(false);
    }

    public async Task<AdvisoryAiRecovery> RecoverInterruptedAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
        AdvisoryAiRecovery recovery = await RecoverInterruptedAsync(connection, transaction, nowUtc, cancellationToken).ConfigureAwait(false);
        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
        return recovery;
    }

    /// <summary>The recovery itself, inside the caller's write transaction. The caller commits it, or leaves it to roll back.</summary>
    private static async Task<AdvisoryAiRecovery> RecoverInterruptedAsync(SqliteConnection connection, SqliteTransaction transaction, DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        int released = await AiExecuteAsync(connection, transaction,
            "UPDATE ai_requests SET state='NotSent',committed=0,reason='NotSent',finished_at=$now WHERE state='Reserved';", cancellationToken, ("$now", Utc(nowUtc))).ConfigureAwait(false);
        int uncertain = await AiExecuteAsync(connection, transaction,
            "UPDATE ai_requests SET state='Uncertain',reason='Interrupted',finished_at=$now WHERE state='DispatchClaimed';", cancellationToken, ("$now", Utc(nowUtc))).ConfigureAwait(false);
        // Recovery never repairs a row that doesn't add up: it stops paid requests for review instead.
        int compacted = 0;
        if (await SnapshotAsync(connection, transaction, AdvisoryAiPeriod.Of(nowUtc), nowUtc, cancellationToken).ConfigureAwait(false) is null)
            await SetReviewBlockAsync(connection, transaction, AdvisoryAiReviewCause.LedgerProblem, cancellationToken).ConfigureAwait(false);
        else
        {
            // The compaction is all or nothing inside this transaction: if any total would change it is undone and the ledger stops for review.
            await transaction.SaveAsync("compaction", cancellationToken).ConfigureAwait(false);
            try
            {
                compacted = await CompactSettledDetailAsync(connection, transaction, nowUtc, cancellationToken).ConfigureAwait(false);
                await transaction.ReleaseAsync("compaction", cancellationToken).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is InvalidOperationException or SqliteException)
            {
                await transaction.RollbackAsync("compaction", cancellationToken).ConfigureAwait(false);
                await SetReviewBlockAsync(connection, transaction, AdvisoryAiReviewCause.LedgerProblem, cancellationToken).ConfigureAwait(false);
            }
        }
        return new(released, uncertain) { Compacted = compacted };
    }

    public async Task<AdvisoryAiAccountingState> GetAccountingStateAsync(CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        // An unreadable state row blocks paid requests: it reads as review-blocked with no established continuity.
        return await ReadAccountingStateAsync(connection, null, cancellationToken).ConfigureAwait(false)
            ?? new(AdvisoryAiContinuity.NotEstablished, null, null, true);
    }

    private static async Task<AdvisoryAiAccountingState?> ReadAccountingStateAsync(SqliteConnection connection, SqliteTransaction? transaction, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = AiCommand(connection, transaction, "SELECT continuity,last_accepted_at,unknown_since_period,review_block,review_causes FROM ai_accounting_state WHERE id=1;");
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || !TryName(reader.GetValue(0), out AdvisoryAiContinuity continuity) ||
            !TryLong(reader, 3, out long review) || review is not (0 or 1))
            return null;
        DateTimeOffset? last = null;
        if (!reader.IsDBNull(1))
        {
            if (reader.GetValue(1) is not string text || !TryParseUtc(text, out DateTimeOffset parsed)) return null;
            last = parsed;
        }
        AdvisoryAiPeriod? since = null;
        if (!reader.IsDBNull(2))
        {
            if (!TryLong(reader, 2, out long key) || !AdvisoryAiPeriod.TryParseKey(key, out AdvisoryAiPeriod parsed)) return null;
            since = parsed;
        }
        // The cause only explains the pause; a value that isn't a valid set of flags is shown as the general explanation, never trusted.
        AdvisoryAiReviewCause causes = TryLong(reader, 4, out long stored) && stored is >= 0 and <= (long)AdvisoryAiReviewCause.All ? (AdvisoryAiReviewCause)stored : AdvisoryAiReviewCause.None;
        return new(continuity, last, since, review == 1) { ReviewCauses = review == 1 ? causes : AdvisoryAiReviewCause.None };
    }

    public Task<AdvisoryAiAccountingWrite> DeclareContinuityAsync(AdvisoryAiContinuity answer, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        if (answer is not (AdvisoryAiContinuity.DeclaredNoPriorUse or AdvisoryAiContinuity.PriorUseUnknown))
            throw new ArgumentOutOfRangeException(nameof(answer), "The owner answers no prior use, or yes/unsure.");
        return AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction,
                "UPDATE ai_accounting_state SET continuity=$answer,last_accepted_at=$now,unknown_since_period=$since WHERE id=1 AND continuity='NotEstablished';", cancellationToken,
                ("$answer", answer.ToString()), ("$now", Utc(nowUtc)), ("$since", answer == AdvisoryAiContinuity.PriorUseUnknown ? AdvisoryAiPeriod.Of(nowUtc).Key : null)).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiAccountingWrite.Done : AdvisoryAiAccountingWrite.NotApplicable;
        }, AdvisoryAiAccountingWrite.StorageFailed, cancellationToken);
    }

    public Task<AdvisoryAiAccountingWrite> ConfirmNewPeriodAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            AdvisoryAiAccountingState? state = await ReadAccountingStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (state?.LastAcceptedUtc is not DateTimeOffset last || AdvisoryAiClock.Evaluate(last, nowUtc) != AdvisoryAiClockVerdict.NewPeriodNeedsConfirmation)
                return AdvisoryAiAccountingWrite.NotApplicable;
            AdvisoryAiPeriod now = AdvisoryAiPeriod.Of(nowUtc);
            AdvisoryAiContinuity continuity = state.Continuity == AdvisoryAiContinuity.PriorUseUnknown && state.UnknownPriorUseSince is AdvisoryAiPeriod since && now > since
                ? AdvisoryAiContinuity.FreshPeriodConfirmed
                : state.Continuity;
            await AiExecuteAsync(connection, transaction, "UPDATE ai_accounting_state SET last_accepted_at=$now,continuity=$continuity WHERE id=1;", cancellationToken,
                ("$now", Utc(nowUtc)), ("$continuity", continuity.ToString())).ConfigureAwait(false);
            return AdvisoryAiAccountingWrite.Done;
        }, AdvisoryAiAccountingWrite.StorageFailed, cancellationToken);

    public Task<AdvisoryAiAccountingWrite> AcceptClockAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            AdvisoryAiAccountingState? state = await ReadAccountingStateAsync(connection, transaction, cancellationToken).ConfigureAwait(false);
            if (state?.LastAcceptedUtc is not DateTimeOffset last || AdvisoryAiClock.Evaluate(last, nowUtc) != AdvisoryAiClockVerdict.MovedBackwards ||
                AdvisoryAiPeriod.Of(nowUtc) != AdvisoryAiPeriod.Of(last))
                return AdvisoryAiAccountingWrite.NotApplicable;
            await AiExecuteAsync(connection, transaction, "UPDATE ai_accounting_state SET last_accepted_at=$now WHERE id=1;", cancellationToken, ("$now", Utc(nowUtc))).ConfigureAwait(false);
            return AdvisoryAiAccountingWrite.Done;
        }, AdvisoryAiAccountingWrite.StorageFailed, cancellationToken);

    public Task<AdvisoryAiAccountingWrite> FlagClockJumpAsync(CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction, SetReviewBlockSql, cancellationToken, ("$cause", (long)AdvisoryAiReviewCause.ClockJump)).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiAccountingWrite.Done : AdvisoryAiAccountingWrite.NotApplicable;
        }, AdvisoryAiAccountingWrite.StorageFailed, cancellationToken);

    public Task<AdvisoryAiAccountingWrite> AcknowledgeReviewAsync(CancellationToken cancellationToken) =>
        AiWriteAsync(async (connection, transaction) =>
        {
            int changed = await AiExecuteAsync(connection, transaction, "UPDATE ai_accounting_state SET review_block=0,review_causes=0 WHERE id=1 AND review_block=1;", cancellationToken).ConfigureAwait(false);
            return changed == 1 ? AdvisoryAiAccountingWrite.Done : AdvisoryAiAccountingWrite.NotApplicable;
        }, AdvisoryAiAccountingWrite.StorageFailed, cancellationToken);

    public async Task<AdvisoryAiSpendingSummary> GetSummaryAsync(AdvisoryAiPeriod period, CancellationToken cancellationToken)
    {
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteTransaction transaction = connection.BeginTransaction(deferred: true);
        AdvisoryAiLedgerSnapshot? snapshot = await SnapshotAsync(connection, transaction, period, period.StartUtc, cancellationToken).ConfigureAwait(false);
        long earlier = 0;
        int rows = 0;
        await using (SqliteCommand command = AiCommand(connection, transaction,
            "SELECT (SELECT COALESCE(SUM(committed),0) FROM ai_requests WHERE state='Uncertain' AND period < $period), (SELECT COUNT(*) FROM ai_requests);", ("$period", period.Key)))
        await using (SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false))
        {
            if (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                earlier = TryLong(reader, 0, out long value) ? value : 0;
                rows = TryLong(reader, 1, out long count) ? (int)Math.Min(int.MaxValue, count) : 0;
            }
        }
        if (snapshot is null) return new(period, MicroUsd.Zero, MicroUsd.Zero, new(earlier), MicroUsd.Zero, MicroUsd.Zero, rows, true);
        return new(period, snapshot.SettledInPeriod, snapshot.OutstandingInPeriod, new(earlier), snapshot.TestSettled, snapshot.TestOutstanding, rows, snapshot.ReviewBlock);
    }

    /// <summary>
    /// First live test: the pause and its cause are set together. A stored cause value that isn't a valid set of flags is replaced by
    /// every cause rather than allowed to fail the write, so a damaged cause can never stop a pause from being recorded.
    /// </summary>
    private const string SetReviewBlockSql =
        "UPDATE ai_accounting_state SET review_block=1,review_causes=CASE WHEN typeof(review_causes)='integer' AND review_causes BETWEEN 0 AND 31 " +
        "THEN (review_causes | $cause) ELSE 31 END WHERE id=1;";

    private static async Task SetReviewBlockAsync(SqliteConnection connection, SqliteTransaction transaction, AdvisoryAiReviewCause cause, CancellationToken cancellationToken) =>
        await AiExecuteAsync(connection, transaction, SetReviewBlockSql, cancellationToken, ("$cause", (long)(cause & AdvisoryAiReviewCause.All))).ConfigureAwait(false);

    private static async Task<AdvisoryAiRequestState?> RequestStateAsync(SqliteConnection connection, SqliteTransaction transaction, Guid requestId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = AiCommand(connection, transaction, "SELECT state FROM ai_requests WHERE request_id=$id;", ("$id", Id(requestId)));
        object? value = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        return value is not null && TryName(value, out AdvisoryAiRequestState state) ? state : null;
    }

    private readonly record struct SettlementRow(AdvisoryAiRequestState State, long Committed, string? ResponseId, string? Reason, bool AboveReservation,
        AdvisoryAiUsage? Usage, bool UsageReadable, AdvisoryAiExtraUse? Extra);

    private static async Task<SettlementRow?> SettlementRowAsync(SqliteConnection connection, SqliteTransaction transaction, Guid requestId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = AiCommand(connection, transaction, """
            SELECT r.state,r.committed,r.provider_response_id,r.reason,r.above_reservation,r.input_tokens,r.cached_input_tokens,r.output_tokens,r.reasoning_tokens,r.total_tokens,
                COALESCE(x.web_searches,0),COALESCE(x.cache_write_tokens,0),COALESCE(x.long_cache_write_tokens,0)
            FROM ai_requests r LEFT JOIN ai_request_extras x ON x.request_id=r.request_id WHERE r.request_id=$id;
            """, ("$id", Id(requestId)));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false) || !TryName(reader.GetValue(0), out AdvisoryAiRequestState state) || !TryLong(reader, 1, out long committed))
            return null;
        bool above = TryLong(reader, 4, out long aboveFlag) && aboveFlag == 1;
        // Usage is all five counts or none; a partly filled or unreadable set never matches a repeat.
        int present = 0;
        long[] values = new long[5];
        bool readable = true;
        for (int index = 0; index < 5; index++)
        {
            if (reader.IsDBNull(5 + index)) continue;
            present++;
            readable &= TryLong(reader, 5 + index, out values[index]);
        }
        readable &= present is 0 or 5;
        AdvisoryAiUsage? usage = readable && present == 5 ? new(values[0], values[1], values[2], values[3], values[4]) : null;
        return new SettlementRow(state, committed, reader.IsDBNull(2) ? null : reader.GetValue(2) as string, reader.GetValue(3) as string, above, usage, readable,
            TryLong(reader, 10, out long searches) && TryLong(reader, 11, out long shortWrite) && TryLong(reader, 12, out long longWrite) ? new(searches, shortWrite, longWrite) : null);
    }

    private static async Task<bool> ResponseIdUsedAsync(SqliteConnection connection, SqliteTransaction transaction, string responseId, CancellationToken cancellationToken)
    {
        await using SqliteCommand command = AiCommand(connection, transaction, "SELECT (SELECT COUNT(*) FROM ai_requests WHERE provider_response_id=$response) + (SELECT COUNT(*) FROM ai_compacted_requests WHERE provider_response_id=$response);", ("$response", responseId));
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) > 0;
    }

    // ---- Saved explanations -----------------------------------------------------------------------------------------------------

    public async Task<AdvisoryAiExplanationSave> SaveExplanationAsync(AdvisoryAiSavedExplanation explanation, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(explanation);
        if (explanation.Id == Guid.Empty || explanation.RequestId == Guid.Empty || string.IsNullOrEmpty(explanation.OriginId) || explanation.OriginId.Length > 128 ||
            string.IsNullOrEmpty(explanation.ModelId) || explanation.ModelId.Length > 128 || !Enum.IsDefined(explanation.Source) || !Enum.IsDefined(explanation.Status) ||
            !Enum.IsDefined(explanation.IncompleteReason) || explanation.ExpiresAtUtc <= nowUtc)
            return AdvisoryAiExplanationSave.Invalid;
        long itemBytes = (long)AdvisoryAiResourcePolicy.SavedItemMetadataBytes + (explanation.Text is null ? 0 : Encoding.UTF8.GetByteCount(explanation.Text));
        if (itemBytes > AdvisoryAiResourcePolicy.MaximumSavedItemBytes) return AdvisoryAiExplanationSave.TooLarge;
        return await AiWriteAsync(async (connection, transaction) =>
        {
            await AiExecuteAsync(connection, transaction, "DELETE FROM ai_explanations WHERE expires_at <= $now;", cancellationToken, ("$now", Utc(nowUtc))).ConfigureAwait(false);
            string id = Id(explanation.Id);
            await AiExecuteAsync(connection, transaction, "INSERT INTO ai_explanations VALUES ($id,$request,$source,$origin,$model,$status,$incomplete,$answer,$truncated,$bytes,$created,$expires);",
                cancellationToken, ("$id", id), ("$request", Id(explanation.RequestId)), ("$source", explanation.Source.ToString()), ("$origin", explanation.OriginId),
                ("$model", explanation.ModelId), ("$status", explanation.Status.ToString()), ("$incomplete", explanation.IncompleteReason.ToString()), ("$answer", explanation.Text),
                ("$truncated", explanation.TextTruncated ? 1 : 0), ("$bytes", itemBytes), ("$created", Utc(explanation.CreatedAtUtc)), ("$expires", Utc(explanation.ExpiresAtUtc))).ConfigureAwait(false);
            // ADR-028: 8 MiB of saved content in total. The oldest other explanations go first; the new one always fits on its own.
            while (true)
            {
                await using SqliteCommand total = AiCommand(connection, transaction, "SELECT COALESCE(SUM(item_bytes),0) FROM ai_explanations;");
                if (Convert.ToInt64(await total.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false), CultureInfo.InvariantCulture) <= AdvisoryAiResourcePolicy.MaximumSavedContentBytes) break;
                int removed = await AiExecuteAsync(connection, transaction,
                    "DELETE FROM ai_explanations WHERE id = (SELECT id FROM ai_explanations WHERE id <> $id ORDER BY created_at ASC, id ASC LIMIT 1);", cancellationToken, ("$id", id)).ConfigureAwait(false);
                if (removed == 0) break;
            }
            return AdvisoryAiExplanationSave.Saved;
        }, AdvisoryAiExplanationSave.StorageFailed, cancellationToken).ConfigureAwait(false);
    }

    public Task<int?> RemoveExpiredExplanationsAsync(DateTimeOffset nowUtc, CancellationToken cancellationToken) =>
        AiWriteAsync<int?>(async (connection, transaction) =>
            await AiExecuteAsync(connection, transaction, "DELETE FROM ai_explanations WHERE expires_at <= $now;", cancellationToken, ("$now", Utc(nowUtc))).ConfigureAwait(false),
            null, cancellationToken);

    public async Task<IReadOnlyList<AdvisoryAiSavedExplanation>> ListExplanationsAsync(AdvisoryAiSourceKind source, string originId, DateTimeOffset nowUtc, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(originId);
        // FR-AI-06: opening saved explanations also removes every expired one, so the 30 days hold without another save. A failed
        // removal still lists only unexpired rows.
        await RemoveExpiredExplanationsAsync(nowUtc, cancellationToken).ConfigureAwait(false);
        List<AdvisoryAiSavedExplanation> result = [];
        await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
        await using SqliteCommand command = AiCommand(connection, null,
            "SELECT id,request_id,model_id,status,incomplete_reason,answer,answer_truncated,created_at,expires_at FROM ai_explanations WHERE source=$source AND origin_id=$origin AND expires_at > $now ORDER BY created_at DESC, id DESC LIMIT 100;",
            ("$source", source.ToString()), ("$origin", originId), ("$now", Utc(nowUtc)));
        await using SqliteDataReader reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            if (reader.GetValue(0) is not string idText || !Guid.TryParseExact(idText, "D", out Guid id) || reader.GetValue(1) is not string requestText ||
                !Guid.TryParseExact(requestText, "D", out Guid request) || reader.GetValue(2) is not string model || !TryName(reader.GetValue(3), out AdvisoryAiAnswerStatus status) ||
                !TryName(reader.GetValue(4), out AdvisoryAiIncompleteReason incomplete) || !TryLong(reader, 6, out long truncated) || truncated is not (0 or 1) ||
                reader.GetValue(7) is not string createdText || !TryParseUtc(createdText, out DateTimeOffset created) ||
                reader.GetValue(8) is not string expiresText || !TryParseUtc(expiresText, out DateTimeOffset expires))
                continue;
            string? answer = reader.IsDBNull(5) ? null : reader.GetValue(5) as string;
            AdvisoryAiSavedExplanation item = new(id, request, source, originId, model, status, incomplete, answer, truncated == 1, created);
            if (item.ExpiresAtUtc != expires || expires <= nowUtc) continue;
            // Saved text was redacted before it was written; it is redacted again on read in case the row was altered. Task 71C review
            // 71C-R4: what that leaves is what is shown, even nothing. 71C-R2: only what the dialog can format is cleaned and shown, so
            // a long or altered row can't hold up the read; a row cut here is marked cut.
            if (answer is not null)
            {
                (string bounded, bool cut) = AdvisoryAiRedaction.BoundAnswer(answer, AdvisoryAiAnswerFormat.MaximumFormattedCharacters);
                string? clean = AdvisoryAiRedaction.SanitizeAnswer(bounded, int.MaxValue).Value;
                // Codex review of ce0eaf3, C6: a row cut to nothing here stays marked cut, so the dialog says it was too long to show.
                item = item with { Text = clean, TextTruncated = cut || (clean is not null && item.TextTruncated) };
            }
            result.Add(item);
        }
        return result;
    }

    public async Task<bool> DeleteExplanationAsync(Guid id, CancellationToken cancellationToken) =>
        await AiWriteAsync(async (connection, transaction) =>
            await AiExecuteAsync(connection, transaction, "DELETE FROM ai_explanations WHERE id=$id;", cancellationToken, ("$id", Id(id))).ConfigureAwait(false) == 1,
            false, cancellationToken).ConfigureAwait(false);

    // ---- Helpers ------------------------------------------------------------------------------------------------------------------

    private async Task<SqliteConnection> OpenAiAsync(CancellationToken cancellationToken)
    {
        SqliteConnection connection = new(connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await RefuseFutureSchemaAsync(connection, cancellationToken).ConfigureAwait(false);
            await ExecuteAsync(connection, "PRAGMA busy_timeout = 5000;", cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>One immediate write transaction; a storage failure returns <paramref name="failed"/> and nothing is committed.</summary>
    private async Task<T> AiWriteAsync<T>(Func<SqliteConnection, SqliteTransaction, Task<T>> work, T failed, CancellationToken cancellationToken)
    {
        try
        {
            await using SqliteConnection connection = await OpenAiAsync(cancellationToken).ConfigureAwait(false);
            await using SqliteTransaction transaction = connection.BeginTransaction(deferred: false);
            T result = await work(connection, transaction).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            return result;
        }
        catch (SqliteException)
        {
            return failed;
        }
    }

    private static SqliteCommand AiCommand(SqliteConnection connection, SqliteTransaction? transaction, string sql, params (string Name, object? Value)[] parameters)
    {
        SqliteCommand command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach ((string name, object? value) in parameters) command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private static async Task<int> AiExecuteAsync(SqliteConnection connection, SqliteTransaction? transaction, string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using SqliteCommand command = AiCommand(connection, transaction, sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private static bool TryLong(SqliteDataReader reader, int ordinal, out long value)
    {
        value = 0;
        if (reader.IsDBNull(ordinal) || reader.GetValue(ordinal) is not long number) return false;
        value = number;
        return true;
    }

    private static string Id(Guid value) => value.ToString("D", CultureInfo.InvariantCulture);

    /// <summary>Stored times keep 100-nanosecond precision, so a value read back equals the value written.</summary>
    private static DateTimeOffset AtUtcPrecision(DateTimeOffset value) => new(value.UtcDateTime, TimeSpan.Zero);
}
