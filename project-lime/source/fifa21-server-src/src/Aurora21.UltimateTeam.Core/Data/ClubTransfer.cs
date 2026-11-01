using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Aurora21.UltimateTeam.Core.Data;

/// <summary>What a copy of a club holds, to show a player two copies side by side.</summary>
public sealed record ClubCopySummary(long Coins, long Points, int Items, int Players, int UnopenedPacks, int Matches,
    long Won, long Drawn, long Lost, long? LastActivity)
{
    public JsonObject ToJson() => new()
    {
        ["coins"] = Coins, ["points"] = Points, ["items"] = Items, ["players"] = Players, ["unopenedPacks"] = UnopenedPacks,
        ["matches"] = Matches, ["won"] = Won, ["drawn"] = Drawn, ["lost"] = Lost, ["lastActivity"] = LastActivity,
    };
}

/// <summary>The result of reading a club: the portable document and the fingerprint of this host's rows.</summary>
public sealed record ClubExport(JsonObject Document, string Fingerprint, ClubCopySummary Summary);

/// <summary>What an import changed: rows written per table, and rows left out because this host lacks what they refer to.</summary>
public sealed record ClubImportResult(IReadOnlyDictionary<string, int> Written, IReadOnlyDictionary<string, int> Skipped);

/// <summary>
/// Portable clubs (owner, 2026-10-16): copies one club, everything it owns, between Anti Revival hosts, so an account is the
/// same club on every host. The tables are found from the database itself, not listed by hand, so a later migration that
/// adds a club table is carried too:
/// <list type="bullet">
/// <item>every base table with a <c>club_id</c> column, and every table whose foreign key leads to one of those (items →
/// player items, squads → squad players → roles, draft runs → picks, …), except per-host state: the market watch list,
/// <c>club_sync</c>, and <c>club_player_search</c>, which the items trigger rebuilds;</item>
/// <item>the club row's own values (coins, points, the native item counter, …) but never its id, persona, sign-in session or
/// creation time.</item>
/// </list>
/// Surrogate ids (identity and serial columns) differ on every host, so an import allocates new ids and rewrites every
/// foreign key that points at them; club-scoped native ids are kept. A row whose catalogue reference (a card, pack or
/// settlement) does not exist on this host is left out and counted rather than failing the import. The whole import is
/// one transaction: the integrity triggers check it at commit, and any failure leaves the host's copy as it was.
/// </summary>
public static class ClubTransfer
{
    public const string Format = "anti-revival-club/1";

    /// <summary>Per-host state, never carried.</summary>
    private static readonly HashSet<string> Excluded = new(StringComparer.Ordinal) { "market_watch", "club_sync", "club_player_search" };

    /// <summary>Carried, but not part of the fingerprint: they change when a game merely signs in or a match starts.</summary>
    private static readonly HashSet<string> Volatile = new(StringComparer.Ordinal)
    {
        "client_data", "match_clock", "rivals_pending", "squad_battles_pending", "champion_pending", "champion_connection_claims", "match_settlements",
    };

    /// <summary>Club row columns that belong to this host's row, not to the club's content.</summary>
    private static readonly HashSet<string> ClubRowKept = new(StringComparer.Ordinal) { "id", "persona_id", "nucleus_id", "display_name", "sid", "token", "created_at" };

    private sealed record Fk(string Column, string Parent, string ParentColumn, bool Nullable);

    private sealed record Table(string Name, IReadOnlyList<string> Columns, IReadOnlyList<string> Pk, string? Generated,
        string? Sequence, bool Identity, IReadOnlyList<Fk> Fks, string Filter);

    private sealed record Plan(IReadOnlyList<Table> Order, HashSet<(string Table, string Column)> Deferred, IReadOnlyList<string> ClubColumns);

    private static Plan? _plan;
    private static readonly SemaphoreSlim PlanGate = new(1, 1);

    /// <summary>The tables a club owns, in an order where every parent comes before its children.</summary>
    private static async ValueTask<Plan> PlanAsync(IUnitOfWork work)
    {
        if (_plan is { } cachedPlan) return cachedPlan;
        await PlanGate.WaitAsync();
        try
        {
            if (_plan is { } again) return again;
            var columns = await work.QueryAsync("""
                -- query: club-transfer.columns
                SELECT c.table_name, c.column_name, c.is_nullable = 'YES', c.is_identity = 'YES', COALESCE(c.column_default, '')
                FROM information_schema.columns c
                JOIN information_schema.tables t ON t.table_schema = c.table_schema AND t.table_name = c.table_name AND t.table_type = 'BASE TABLE'
                WHERE c.table_schema = 'ultimateteam' ORDER BY c.table_name, c.ordinal_position
                """, r => (Table: r.GetString(0), Column: r.GetString(1), Nullable: r.GetBoolean(2), Identity: r.GetBoolean(3), Default: r.GetString(4)));
            var fks = await work.QueryAsync("""
                -- query: club-transfer.foreign-keys
                SELECT cc.relname, a.attname, pc.relname, b.attname
                FROM pg_constraint c
                JOIN pg_class cc ON cc.oid = c.conrelid
                JOIN pg_class pc ON pc.oid = c.confrelid
                JOIN pg_attribute a ON a.attrelid = c.conrelid AND a.attnum = c.conkey[1]
                JOIN pg_attribute b ON b.attrelid = c.confrelid AND b.attnum = c.confkey[1]
                WHERE c.contype = 'f' AND c.connamespace = 'ultimateteam'::regnamespace AND array_length(c.conkey, 1) = 1
                """, r => (Child: r.GetString(0), Column: r.GetString(1), Parent: r.GetString(2), ParentColumn: r.GetString(3)));
            var pks = await work.QueryAsync("""
                -- query: club-transfer.primary-keys
                SELECT c.relname, a.attname FROM pg_index i
                JOIN pg_class c ON c.oid = i.indrelid
                JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
                WHERE i.indisprimary AND c.relnamespace = 'ultimateteam'::regnamespace
                ORDER BY c.relname, array_position(i.indkey::int2[], a.attnum)
                """, r => (Table: r.GetString(0), Column: r.GetString(1)));

            var byTable = columns.GroupBy(c => c.Table).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var nullable = columns.ToDictionary(c => (c.Table, c.Column), c => c.Nullable);
            // table → how its rows belong to the club: its own club_id (null) or the foreign key to an owned parent.
            var owned = new Dictionary<string, (string Column, string Parent, string ParentColumn)?>(StringComparer.Ordinal);
            foreach (var (table, cols) in byTable)
                if (table != "clubs" && !Excluded.Contains(table) && cols.Any(c => c.Column == "club_id"))
                    owned[table] = null;
            for (var grew = true; grew;)
            {
                grew = false;
                foreach (var fk in fks.Where(f => owned.ContainsKey(f.Parent) && !owned.ContainsKey(f.Child) && !Excluded.Contains(f.Child) && f.Child != f.Parent))
                {
                    owned[fk.Child] = (fk.Column, fk.Parent, fk.ParentColumn);
                    grew = true;
                }
            }
            // The row filter of a table under alias a: its own club_id, or "its parent key is one of the club's parent rows".
            string FilterOf(string table, string alias) => owned[table] is { } link
                ? $"{alias}.{link.Column} IN (SELECT {alias}p.{link.ParentColumn} FROM ultimateteam.{link.Parent} {alias}p WHERE {FilterOf(link.Parent, alias + "p")})"
                : $"{alias}.club_id = @club";

            var tables = new Dictionary<string, Table>(StringComparer.Ordinal);
            foreach (var name in owned.Keys)
            {
                var cols = byTable[name];
                var generated = cols.FirstOrDefault(c => c.Identity || c.Default.StartsWith("nextval(", StringComparison.Ordinal));
                string? sequence = null;
                if (generated.Column is not null)
                    sequence = await work.ScalarAsync<string?>("SELECT pg_get_serial_sequence(@t, @c)", ("t", "ultimateteam." + name), ("c", generated.Column));
                tables[name] = new Table(name, cols.Select(c => c.Column).ToList(), pks.Where(p => p.Table == name).Select(p => p.Column).ToList(),
                    generated.Column, sequence, generated.Identity,
                    fks.Where(f => f.Child == name).Select(f => new Fk(f.Column, f.Parent, f.ParentColumn, nullable[(name, f.Column)])).ToList(),
                    FilterOf(name, "x"));
            }

            // Parents before children; a cycle is broken at a nullable foreign key, filled in after the inserts.
            var order = new List<Table>();
            var deferred = new HashSet<(string, string)>();
            var remaining = new HashSet<string>(tables.Keys, StringComparer.Ordinal);
            while (remaining.Count > 0)
            {
                var ready = remaining.Where(t => tables[t].Fks.All(f => f.Parent == t || !remaining.Contains(f.Parent) || !tables.ContainsKey(f.Parent)))
                    .OrderBy(t => t, StringComparer.Ordinal).FirstOrDefault();
                if (ready is null)
                {
                    ready = remaining.OrderBy(t => t, StringComparer.Ordinal).First(t => tables[t].Fks
                        .Where(f => f.Parent != t && remaining.Contains(f.Parent)).All(f => f.Nullable));
                    foreach (var f in tables[ready].Fks.Where(f => f.Parent != ready && remaining.Contains(f.Parent))) deferred.Add((ready, f.Column));
                }
                order.Add(tables[ready]);
                remaining.Remove(ready);
            }
            var clubColumns = byTable["clubs"].Select(c => c.Column).Where(c => !ClubRowKept.Contains(c)).ToList();
            return _plan = new Plan(order, deferred, clubColumns);
        }
        finally
        {
            PlanGate.Release();
        }
    }

    private static string OrderBy(Table table) =>
        table.Pk.Count > 0 ? string.Join(", ", table.Pk.Select(p => "x." + p)) : "x::text";

    /// <summary>Reads the club of this unit of work: the portable document, its fingerprint and its summary.</summary>
    public static async ValueTask<ClubExport> ExportAsync(IUnitOfWork work, string account, long schemaVersion)
    {
        var plan = await PlanAsync(work);
        var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var clubText = await work.ScalarAsync<string>(
            $"SELECT (to_jsonb(c) - ARRAY[{string.Join(",", ClubRowKept.Select(k => $"'{k}'"))}])::text FROM ultimateteam.clubs c WHERE c.id = @club");
        hash.AppendData(Encoding.UTF8.GetBytes("clubs\n" + clubText + "\n"));
        var tables = new JsonObject();
        foreach (var table in plan.Order)
        {
            var text = await work.ScalarAsync<string>(
                $"SELECT COALESCE(jsonb_agg(to_jsonb(x) ORDER BY {OrderBy(table)}), '[]'::jsonb)::text FROM ultimateteam.{table.Name} x WHERE {table.Filter}");
            if (!Volatile.Contains(table.Name)) hash.AppendData(Encoding.UTF8.GetBytes(table.Name + "\n" + text + "\n"));
            tables[table.Name] = JsonNode.Parse(text);
        }
        var club = (JsonObject)JsonNode.Parse(clubText)!;
        var document = new JsonObject
        {
            ["format"] = Format,
            ["schemaVersion"] = schemaVersion,
            ["account"] = account,
            ["exportedAt"] = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            ["club"] = club,
            ["tables"] = tables,
        };
        var summary = Summarize(document);
        document["summary"] = summary.ToJson();
        return new ClubExport(document, Convert.ToHexString(hash.GetHashAndReset()), summary);
    }

    /// <summary>Only the fingerprint of the club of this unit of work (the same value <see cref="ExportAsync"/> returns).</summary>
    public static async ValueTask<string> FingerprintAsync(IUnitOfWork work) => (await ExportAsync(work, "", 0)).Fingerprint;

    /// <summary>The summary of a portable document (coins, cards, matches, last activity).</summary>
    public static ClubCopySummary Summarize(JsonObject document)
    {
        var club = document["club"] as JsonObject ?? new JsonObject();
        var tables = document["tables"] as JsonObject ?? new JsonObject();
        JsonArray Rows(string name) => tables[name] as JsonArray ?? [];
        static long Number(JsonNode? node) => ClubTransfer.Number(node) ?? 0;
        var record = Rows("club_records").OfType<JsonObject>().FirstOrDefault();
        long? last = null;
        foreach (var stamp in Rows("items").OfType<JsonObject>().Select(i => Number(i["timestamp"]))
                     .Concat(Rows("match_history").OfType<JsonObject>().Select(m => Number(m["played_at"]))))
        {
            var seconds = stamp > 100_000_000_000 ? stamp / 1000 : stamp;
            if (seconds > 0 && (last is null || seconds > last)) last = seconds;
        }
        return new ClubCopySummary(Number(club["credits"]), Number(club["fifa_points"]), Rows("items").Count, Rows("player_items").Count,
            Rows("unopened_packs").Count, Rows("match_history").Count,
            Number(record?["won"]), Number(record?["draw"]), Number(record?["loss"]), last);
    }

    /// <summary>
    /// Replaces the club of this unit of work with the document's club. The caller has locked the club and backed up its
    /// current copy. The club's own active and expired market listings (they show this host's old copy) are taken down first
    /// and its bids withdrawn; sold listings stay as history.
    /// </summary>
    /// <summary>The last migration that changed a table (193); every later one changes content only. Raise it with the next table change.</summary>
    public const long SameClubLayoutSince = 193;

    public static async ValueTask<ClubImportResult> ImportAsync(IUnitOfWork work, JsonObject document, long schemaVersion)
    {
        if (document["format"]?.GetValue<string>() != Format) throw new InvalidDataException("This is not an Anti Revival club file.");
        var version = Number(document["schemaVersion"]) ?? 0;
        // A club saved by an older server whose tables are the same as this host's loads too (owner, 2026-10-26: a 3.0.27 club
        // was refused by the 3.0.28 host); a newer server's club never loads on an older host.
        if (version > schemaVersion || version < SameClubLayoutSince)
            throw new InvalidDataException($"The club was saved by a server with database version {version}; this host has version {schemaVersion}. " +
                                           "Both players need the same Anti Revival version (run the latest updater).");
        var plan = await PlanAsync(work);
        var tables = document["tables"] as JsonObject ?? throw new InvalidDataException("The club file has no tables.");
        var written = new Dictionary<string, int>(StringComparer.Ordinal);
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal);

        // 1. This host's old copy: market listings first (an item with an active listing cannot be deleted), then every row.
        await work.ExecuteAsync("DELETE FROM ultimateteam.market_watch WHERE club_id = @club");
        await work.ExecuteAsync("DELETE FROM ultimateteam.market_listings WHERE seller_club_id = @club AND state IN ('active', 'expired')");
        await work.ExecuteAsync("UPDATE ultimateteam.market_listings SET bidder_club_id = NULL, current_bid = 0 WHERE bidder_club_id = @club AND state = 'active'");
        foreach (var table in plan.Order.Reverse())
            await work.ExecuteAsync($"DELETE FROM ultimateteam.{table.Name} x WHERE {table.Filter}");

        // 2. The club row's own values.
        var club = document["club"] as JsonObject ?? throw new InvalidDataException("The club file has no club row.");
        var clubRow = new JsonObject();
        foreach (var column in plan.ClubColumns) clubRow[column] = club[column]?.DeepClone();
        await work.ExecuteAsync($"""
            UPDATE ultimateteam.clubs c SET ({string.Join(", ", plan.ClubColumns)}) = ({string.Join(", ", plan.ClubColumns.Select(column => "r." + column))})
            FROM jsonb_populate_record(NULL::ultimateteam.clubs, @row::jsonb) r WHERE c.id = @club
            """, ("row", ClubSql.Json(clubRow)));

        // 3. The rows, parents first, with new surrogate ids and every foreign key rewritten.
        var maps = new Dictionary<(string Table, string Column), Dictionary<string, JsonNode?>>();
        var personaClubs = (await work.QueryAsync("SELECT persona_id, id FROM ultimateteam.clubs", r => (r.GetInt64(0), r.GetInt64(1))))
            .GroupBy(p => p.Item1).ToDictionary(g => g.Key, g => g.Min(p => p.Item2));
        var fixups = new List<(Table Table, JsonNode? Pk, Fk Fk, string OldValue)>();
        string Key(JsonNode? node) => node?.ToJsonString() ?? "null";
        foreach (var table in plan.Order)
        {
            var rows = (tables[table.Name] as JsonArray ?? []).OfType<JsonObject>().Select(row => (JsonObject)row.DeepClone()).ToList();
            if (rows.Count == 0) continue;
            var drop = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
            // A portable club can have been exported before a catalogue migration moved a card back to its
            // canonical footballer. The card definition is authoritative on this host; carry the squad slot
            // forward to that current footballer instead of rejecting the whole club at the deferred invariant.
            if (table.Name == "squad_players")
            {
                var alreadyCurrent = new HashSet<JsonObject>(ReferenceEqualityComparer.Instance);
                var definitions = rows.Select(row => Number(row["definition_id"]))
                    .Where(id => id is > 0).Select(id => id!.Value).Distinct().ToArray();
                var currentFootballers = (await work.QueryAsync("""
                    SELECT definition_id, footballer_id FROM ultimateteam.player_card_definitions
                    WHERE definition_id = ANY(@definitions)
                    """, r => (Definition: r.GetInt64(0), Footballer: r.GetInt64(1)), ("definitions", definitions)))
                    .ToDictionary(row => row.Definition, row => row.Footballer);
                foreach (var row in rows)
                {
                    if (Number(row["definition_id"]) is { } definition && currentFootballers.TryGetValue(definition, out var footballer))
                    {
                        if (Number(row["footballer_id"]) == footballer) alreadyCurrent.Add(row);
                        row["footballer_id"] = footballer;
                    }
                    else
                        drop.Add(row);
                }
                // A stale row can normalize to a footballer already in that squad. Keep the canonical row when
                // present (otherwise the earliest slot) and let the usual child-row orphan handling drop its roles.
                foreach (var duplicates in rows.Where(row => !drop.Contains(row))
                    .GroupBy(row => $"{Key(row["squad_id"])}|{Key(row["footballer_id"])}")
                    .Where(group => group.Count() > 1))
                {
                    foreach (var duplicate in duplicates
                        .OrderByDescending(row => alreadyCurrent.Contains(row))
                        .ThenBy(row => Number(row["slot_index"]) ?? long.MaxValue)
                        .ThenBy(row => Number(row["id"]) ?? long.MaxValue)
                        .Skip(1))
                        drop.Add(duplicate);
                }
            }
            // Catalogue references this host lacks.
            foreach (var fk in table.Fks.Where(f => f.Parent != "clubs" && !plan.Order.Any(t => t.Name == f.Parent)))
            {
                var values = rows.Select(r => r[fk.Column]).Where(v => v is not null).Select(v => v is JsonValue s && s.TryGetValue(out string? text) ? text! : v!.ToJsonString()).Distinct().ToArray();
                if (values.Length == 0) continue;
                var found = (await work.QueryAsync($"SELECT DISTINCT {fk.ParentColumn}::text FROM ultimateteam.{fk.Parent} WHERE {fk.ParentColumn}::text = ANY(@values)",
                    r => r.GetString(0), ("values", values))).ToHashSet(StringComparer.Ordinal);
                foreach (var row in rows)
                {
                    var value = row[fk.Column];
                    if (value is null) continue;
                    var text = value is JsonValue s && s.TryGetValue(out string? t) ? t! : value.ToJsonString();
                    if (!found.Contains(text)) drop.Add(row);
                }
            }
            List<long> newIds = [];
            if (table.Generated is not null && table.Sequence is not null)
                newIds = await work.QueryAsync("SELECT nextval(@seq::regclass) FROM generate_series(1, @n)", r => r.GetInt64(0),
                    ("seq", table.Sequence), ("n", rows.Count));
            var next = 0;
            var kept = new List<JsonObject>();
            foreach (var row in rows)
            {
                if (drop.Contains(row)) continue;
                var original = (JsonObject)row.DeepClone();
                var orphan = false;
                foreach (var fk in table.Fks)
                {
                    var value = row[fk.Column];
                    if (value is null || fk.Parent == "clubs") continue;
                    if (plan.Deferred.Contains((table.Name, fk.Column)))
                    {
                        row[fk.Column] = null;
                        continue;
                    }
                    if (maps.TryGetValue((fk.Parent, fk.ParentColumn), out var map))
                    {
                        if (map.TryGetValue(Key(value), out var mapped)) row[fk.Column] = mapped?.DeepClone();
                        else orphan = true;   // its parent row was left out
                    }
                }
                if (orphan) { drop.Add(row); continue; }
                if (row.ContainsKey("club_id")) row["club_id"] = work.ClubId;
                if (table.Generated is not null && newIds.Count > 0) row[table.Generated] = newIds[next++];
                if (table.Name == "match_history")
                    row["opponent_club_id"] = Number(row["opponent_persona"]) is { } id && personaClubs.TryGetValue(id, out var opponent) && opponent != work.ClubId
                        ? opponent : null;
                // Remember every value, unchanged ones too, for the children that refer to it: a new id can equal the old one
                // (live 2026-10-26: squad 237 kept id 237, was missing from the map, and its 22 players were dropped as orphans).
                foreach (var column in table.Columns)
                {
                    if (column == "club_id" || plan.Deferred.Contains((table.Name, column))) continue;
                    if (!maps.TryGetValue((table.Name, column), out var map)) maps[(table.Name, column)] = map = [];
                    map[Key(original[column])] = row[column]?.DeepClone();
                }
                foreach (var fk in table.Fks.Where(f => plan.Deferred.Contains((table.Name, f.Column)) && original[f.Column] is not null))
                    fixups.Add((table, table.Pk.Count == 1 ? row[table.Pk[0]]?.DeepClone() : null, fk, Key(original[fk.Column])));
                kept.Add(row);
            }
            if (drop.Count > 0) skipped[table.Name] = drop.Count;
            if (kept.Count == 0) continue;
            await work.ExecuteAsync($"""
                INSERT INTO ultimateteam.{table.Name} ({string.Join(", ", table.Columns)}) {(table.Identity ? "OVERRIDING SYSTEM VALUE " : "")}
                SELECT {string.Join(", ", table.Columns.Select(c => "r." + c))} FROM jsonb_populate_recordset(NULL::ultimateteam.{table.Name}, @rows::jsonb) r
                """, ("rows", ClubSql.Json(new JsonArray(kept.Select(r => (JsonNode)r).ToArray()))));
            written[table.Name] = kept.Count;
        }

        // 4. The foreign keys that closed a cycle.
        foreach (var (table, pk, fk, oldValue) in fixups)
        {
            if (pk is null || !maps.TryGetValue((fk.Parent, fk.ParentColumn), out var map) || !map.TryGetValue(oldValue, out var mapped)) continue;
            await work.ExecuteAsync($"UPDATE ultimateteam.{table.Name} SET {fk.Column} = (@value::jsonb #>> '{{}}')::bigint WHERE {table.Pk[0]} = (@pk::jsonb #>> '{{}}')::bigint",
                ("value", ClubSql.JsonText(mapped?.ToJsonString() ?? "null")), ("pk", ClubSql.JsonText(pk.ToJsonString())));
        }
        return new ClubImportResult(written, skipped);
    }

    /// <summary>Which portable copy this host holds of a club: its lineage, generation and exact version, and the fingerprint then.</summary>
    public sealed record SyncState(string SyncId, long Generation, string Version, string Fingerprint);

    /// <summary>The club's sync record on this host, or null when this host never synced it.</summary>
    public static async ValueTask<SyncState?> SyncStateAsync(IUnitOfWork work)
    {
        var rows = await work.QueryAsync("SELECT sync_id, generation, version, fingerprint FROM ultimateteam.club_sync WHERE club_id = @club",
            r => new SyncState(r.GetString(0), r.GetInt64(1), r.GetString(2), r.GetString(3)));
        return rows.Count == 0 ? null : rows[0];
    }

    public static ValueTask<int> SetSyncStateAsync(IUnitOfWork work, SyncState state, string source) =>
        work.ExecuteAsync("""
            INSERT INTO ultimateteam.club_sync(club_id, sync_id, generation, version, fingerprint, synced_at, source)
            VALUES (@club, @id, @generation, @version, @fingerprint, @now, @source)
            ON CONFLICT (club_id) DO UPDATE SET sync_id = EXCLUDED.sync_id, generation = EXCLUDED.generation, version = EXCLUDED.version,
                fingerprint = EXCLUDED.fingerprint, synced_at = EXCLUDED.synced_at, source = EXCLUDED.source
            """, ("id", state.SyncId), ("generation", state.Generation), ("version", state.Version), ("fingerprint", state.Fingerprint),
            ("now", work.NowSeconds), ("source", source));
    /// <summary>The newest migration this database has.</summary>
    public static ValueTask<long> SchemaVersionAsync(IUnitOfWork work) =>
        work.ScalarAsync<long>("SELECT COALESCE(max(version), 0)::bigint FROM ultimateteam.schema_migrations");

    /// <summary>A JSON number as a long, whatever numeric type the node holds; null when it is not a number.</summary>
    public static long? Number(JsonNode? node) => node is not JsonValue value ? null
        : value.TryGetValue(out long l) ? l : value.TryGetValue(out int i) ? i : value.TryGetValue(out double d) ? (long)d
        : value.TryGetValue(out System.Text.Json.JsonElement e) && e.ValueKind == System.Text.Json.JsonValueKind.Number && e.TryGetInt64(out var n) ? n : null;

    public static string Iso(long? seconds) =>
        seconds is { } value ? DateTimeOffset.FromUnixTimeSeconds(value).ToString("O", CultureInfo.InvariantCulture) : "";
}
