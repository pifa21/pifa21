using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Npgsql;
using Pifa21.UltimateTeam.Core.Catalog;
using Pifa21.UltimateTeam.Core.Data;
using Pifa21.UltimateTeam.Core.Data.Repositories;
using Pifa21.UltimateTeam.Core.Helpers;
using Pifa21.UltimateTeam.Core.Helpers.Json;
using Pifa21.UltimateTeam.Core.Rules;
using Pifa21.UltimateTeam.Core.Web;
using Pifa21.UltimateTeam.Tests.Api;

namespace Pifa21.UltimateTeam.Tests.Performance;

/// <summary>
/// The transfer market at 100,000+ AI listings (todo.md, transfer market emulation, "Scale"): (a) stored listings in a
/// throwaway database, searched through the real route, against (b) virtual listings generated from the catalogue at
/// search time. A prototype measurement only: no production code path changes, and no live club connection is accepted.
/// </summary>
public static class MarketScaleScenario
{
    private const string G = "/ut/game/fifa21";

    /// <summary>A Sunday in October 2026; the clock moves forward only for the turnover and stability checks.</summary>
    private const long Start = 1_792_400_000;

    public static async Task<JsonObject> RunAsync(int listings, int samples, string revision, Action<string>? progress = null,
        int? cardLimit = null, int virtualScale = 10, CancellationToken token = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(listings, 100);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(listings, 1_000_000);
        ArgumentOutOfRangeException.ThrowIfLessThan(samples, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(samples, 200);
        var clock = new TestRuntime.MovableTime(Start);
        using var rt = TestRuntime.Create(time: clock, marketTarget: 0);
        await using var source = NpgsqlDataSource.Create(rt.ConnectionString);
        var report = new JsonObject
        {
            ["recordedAtUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            ["revision"] = revision,
            ["machine"] = $"{Environment.ProcessorCount} logical CPUs, {Environment.OSVersion.Platform}",
            ["fixture"] = "Throwaway PostgreSQL database with the installed schema and catalogue; synthetic AI listings only",
            ["targetListings"] = listings,
        };

        // The revised D2/D7 card set: any tradeable catalogue card, specials and every rating included, but never a grant-only,
        // Pro or custom card. The promo schedule rule (only promos that have gone live) is not applied here.
        var cards = ListableCards(rt, cardLimit);
        var slots = SlotCounts(cards, listings);
        report["listableCards"] = cards.Count;
        progress?.Invoke($"{cards.Count:N0} listable cards, {slots.Sum():N0} listings planned");

        var stored = await StoredAsync(rt, source, clock, cards, slots, samples, progress, token);
        report["stored"] = stored;
        clock.Now = Start;
        report["virtual"] = Virtual(rt, clock, cards, slots, samples, virtualScale, progress);
        report["passed"] = true;
        return report;
    }

    // ---- the card set -------------------------------------------------------------------------------------------

    internal sealed record Card(long ResourceId, long AssetId, long Rating, long Rareflag, bool Special, long Nation, long League,
        long Team, string Position, long Value, long Low, long High);

    private static List<Card> ListableCards(TestRuntime rt, int? limit)
    {
        var game = rt.Game;
        var rules = game.Rules.Market;
        var list = game.Players.Entries
            .Where(entry => entry.Value.Rating > 0 && !entry.Value.Bool("untradeable") && entry.Key < PlayerCatalog.ResourceRevisionSize
                && !game.Cards.IsGrantOnly(entry.Key) && !game.Cards.IsAquaPro(entry.Key) && game.Cards.RarityAllowed(entry.Value.Rareflag, null))
            .Select(entry =>
            {
                var meta = entry.Value;
                var (low, high) = game.Cards.MarketPriceBounds(entry.Key);
                return new Card(entry.Key, meta.Int("assetId", entry.Key), meta.Rating, meta.Rareflag, meta.IsSpecial, meta.Int("nation"),
                    meta.Int("leagueId"), meta.Int("teamid"), meta.Position.ToUpperInvariant(),
                    rules.FairValueFor(entry.Key, meta.Rating, meta.Rareflag, meta.IsSpecial), low, high);
            })
            .ToList();
        // A spread sample for the smoke test: every n-th card, so all tiers stay represented.
        return limit is { } n && n < list.Count ? list.Where((_, index) => index % (list.Count / n) == 0).Take(n).ToList() : list;
    }

    /// <summary>
    /// Listings per card: every card has at least two, and gold and special cards, the common searches, have more. A
    /// placeholder weighting until the per-card counts are agreed (todo.md).
    /// </summary>
    private static int[] SlotCounts(List<Card> cards, int listings)
    {
        static double Weight(Card card) => card.Special ? 4 : card.Rating >= 83 ? 6 : card.Rating >= 75 ? 3 : 1;
        var total = cards.Sum(Weight);
        var spare = Math.Max(0, listings - 2 * cards.Count);
        var counts = cards.Select(card => 2 + (int)Math.Floor(spare * Weight(card) / total)).ToArray();
        // Hand the rounding remainder to the first cards so the total is exact.
        for (var i = 0; counts.Sum() < listings; i = (i + 1) % counts.Length) counts[i]++;
        return counts;
    }

    // ---- (a) stored listings ----------------------------------------------------------------------------------------

    private static async Task<JsonObject> StoredAsync(TestRuntime rt, NpgsqlDataSource source, TestRuntime.MovableTime clock,
        List<Card> cards, int[] slots, int samples, Action<string>? progress, CancellationToken token)
    {
        var result = new JsonObject();
        var game = rt.Game;
        var ai = game.Rules.Market.AiListings;
        var random = new Random(21);
        var lengths = GameRandom.Seeded("bench-durations", 21);

        // Today's write path, one listing per card: the same calls as SeedAiListingsLockedAsync, in transactions of the
        // AI's maxPerTopUp, each taking the market lock as maintenance does.
        progress?.Invoke("Seeding one listing per card through today's AI insert path");
        var refused = 0;
        var timer = Stopwatch.StartNew();
        foreach (var batch in cards.Chunk(ai.MaxPerTopUp))
        {
            refused += await game.RunRetryableAsync("bench-seed", async uow =>
            {
                await RelationalMarketRepository.LockMarketAsync(uow);
                var failed = 0;
                foreach (var card in batch)
                {
                    var (start, buy) = Prices(game.Rules.Market, card, random);
                    var preview = rt.Fut.Items.BuildPlayer(card.ResourceId, ai.PreviewItemIdBase + random.NextInt64(1, ai.PreviewItemIdSpan + 1), "market");
                    var now = clock.Now;
                    try
                    {
                        await uow.InsertMarketListingAsync(MarketListingKind.Ai, "FUTUser" + random.Next(1000, 10000), null, card.ResourceId,
                            preview, preview.Int("rating"), start, buy, now, now + ai.DrawDuration(lengths));
                    }
                    catch (Exception error) when (error is not PostgresException)
                    {
                        // Catalogue cards today's AI never lists (outside D2/D7) can fail the converter audit; counted, not hidden.
                        failed++;
                    }
                }
                return failed;
            }, token);
        }
        timer.Stop();
        var seeded = cards.Count - refused;
        result["currentPathRows"] = seeded;
        result["currentPathRefusedCards"] = refused;
        result["currentPathMs"] = timer.Elapsed.TotalMilliseconds;
        result["currentPathRowsPerSecond"] = seeded / timer.Elapsed.TotalSeconds;
        progress?.Invoke($"Current path: {seeded:N0} rows in {timer.Elapsed.TotalSeconds:F1} s ({seeded / timer.Elapsed.TotalSeconds:F0}/s), {refused} cards refused");

        // A set-based batched write (option a's "batch the writes"): each card's listing and snapshots copied to its other
        // slots, prices and end times redrawn per listing.
        progress?.Invoke("Copying to the planned listing count with set-based inserts");
        var plan = cards.Select((card, index) => (card.ResourceId, Extra: slots[index] - 1)).Where(p => p.Extra > 0).ToArray();
        timer.Restart();
        var copied = 0L;
        foreach (var batch in plan.Chunk(2000))
        {
            copied += await CopyListingsAsync(source, batch.Select(p => p.ResourceId).ToArray(), batch.Select(p => p.Extra).ToArray(), clock.Now, token);
        }
        timer.Stop();
        result["setBasedRows"] = copied;
        result["setBasedMs"] = timer.Elapsed.TotalMilliseconds;
        result["setBasedRowsPerSecond"] = copied / timer.Elapsed.TotalSeconds;
        progress?.Invoke($"Set-based: {copied:N0} rows in {timer.Elapsed.TotalSeconds:F1} s ({copied / timer.Elapsed.TotalSeconds:F0}/s)");
        await ExecuteAsync(source, "ANALYZE ultimateteam.market_listings; ANALYZE ultimateteam.market_item_snapshots; ANALYZE ultimateteam.market_player_snapshots", token);

        var active = await ScalarAsync(source, "SELECT count(*) FROM ultimateteam.market_listings WHERE state='active'", token);
        var bytes = new JsonObject();
        long totalBytes = 0;
        foreach (var table in new[] { "market_listings", "market_item_snapshots", "market_player_snapshots" })
        {
            var size = await ScalarAsync(source, $"SELECT pg_total_relation_size('ultimateteam.{table}')", token);
            bytes[table] = size;
            totalBytes += size;
        }
        result["activeListings"] = active;
        result["bytes"] = bytes;
        result["bytesPerListing"] = totalBytes / (double)active;
        var meanDuration = ai.MeanDurationSeconds;
        var perDay = active * 86400 / meanDuration;
        result["meanDurationSeconds"] = meanDuration;
        result["steadyStateReplacementsPerSecond"] = active / meanDuration;
        // What finished AI rows would add a day if the purge (aiListings.purgeAfterSeconds) did not delete them.
        result["finishedRowsPerDay"] = perDay;
        result["growthBytesPerDayWithoutPurge"] = perDay * totalBytes / active;
        progress?.Invoke($"{active:N0} active listings, {totalBytes / 1048576.0:F0} MiB ({totalBytes / (double)active:F0} B each); without a purge +{perDay * totalBytes / active / 1073741824.0:F2} GiB/day");

        // FIFA's searches through the real route: filters, paging, the hydrated snapshots and the rendered body.
        var probe = Probe(cards);
        var searches = new JsonArray();
        foreach (var (name, query) in Searches(probe))
        {
            var path = $"{G}/transfermarket?{query}";
            var times = new List<double>();
            FutResponse last = default!;
            for (var i = -2; i < samples; i++)
            {
                timer.Restart();
                last = await rt.Router.HandleAsync(new FutRequest("GET", path, Array.Empty<KeyValuePair<string, string>>(), Array.Empty<byte>()), token);
                timer.Stop();
                if (i >= 0) times.Add(timer.Elapsed.TotalMilliseconds);
            }
            if (last.Status != 200) throw new PerformanceCheckException($"search {name} returned {last.Status}");
            var body = FutJson.ParseObject(Encoding.UTF8.GetString(last.Body))!;
            searches.Add(Timing(name, times, body.Int("total"), body.Arr("auctionInfo")!.Count));
        }
        result["routeSearches"] = searches;

        // The fix the todo names for (a): page in market_listings alone, then cap the total. Same filters, no snapshot joins.
        var paged = new JsonArray();
        foreach (var (name, where, parameters) in PagedSearches(probe, clock.Now, game.ClubId))
        {
            var times = new List<double>();
            long found = 0;
            for (var i = -2; i < samples; i++)
            {
                timer.Restart();
                await using var command = source.CreateCommand($"""
                    SELECT (SELECT count(*) FROM (SELECT 1 FROM ultimateteam.market_listings l WHERE {where} LIMIT 1000) capped),
                        ARRAY(SELECT l.market_listing_id FROM ultimateteam.market_listings l WHERE {where}
                            ORDER BY l.end_time, l.market_listing_id LIMIT 21 OFFSET @offset)
                    """);
                foreach (var (key, value) in parameters) command.Parameters.AddWithValue(key, value);
                await using var reader = await command.ExecuteReaderAsync(token);
                await reader.ReadAsync(token);
                found = reader.GetInt64(0);
                timer.Stop();
                if (i >= 0) times.Add(timer.Elapsed.TotalMilliseconds);
            }
            var row = Timing(name, times, found, null);
            // This harness's own client adds a steady ~25 ms per command on Windows (the plans run in about 1 ms), so the
            // database's planning plus execution time is the comparable figure; the last plan shows the scan.
            var serverTimes = new List<double>();
            var lines = new JsonArray();
            for (var i = 0; i < samples; i++)
            {
                await using var explain = source.CreateCommand($"""
                    EXPLAIN (ANALYZE, BUFFERS, COSTS OFF)
                    SELECT (SELECT count(*) FROM (SELECT 1 FROM ultimateteam.market_listings l WHERE {where} LIMIT 1000) capped),
                        ARRAY(SELECT l.market_listing_id FROM ultimateteam.market_listings l WHERE {where}
                            ORDER BY l.end_time, l.market_listing_id LIMIT 21 OFFSET @offset)
                    """);
                foreach (var (key, value) in parameters) explain.Parameters.AddWithValue(key, value);
                await using var steps = await explain.ExecuteReaderAsync(token);
                lines = new JsonArray();
                var serverMs = 0.0;
                while (await steps.ReadAsync(token))
                {
                    var line = steps.GetString(0);
                    lines.Add(line);
                    if (line.StartsWith("Planning Time: ", StringComparison.Ordinal) || line.StartsWith("Execution Time: ", StringComparison.Ordinal))
                        serverMs += double.Parse(line[(line.IndexOf(':') + 2)..line.LastIndexOf(' ')], System.Globalization.CultureInfo.InvariantCulture);
                }
                serverTimes.Add(serverMs);
            }
            row["databaseP50Ms"] = Math.Round(Percentile(serverTimes, 0.5), 2);
            row["databaseP95Ms"] = Math.Round(Percentile(serverTimes, 0.95), 2);
            row["plan"] = lines;
            paged.Add(row);
        }
        result["pagedQueryOnly"] = paged;

        timer.Restart();
        for (var i = 0; i < samples; i++) await ScalarAsync(source, "SELECT count(*) FROM ultimateteam.market_listings WHERE state = 'active'", token);
        timer.Stop();
        result["hubActiveCountMs"] = timer.Elapsed.TotalMilliseconds / samples;

        // Turnover: one maintenance interval at a time, expire what has ended through the real path, then replace it.
        var cycles = new JsonArray();
        for (var cycle = 0; cycle < 3; cycle++)
        {
            clock.Now += game.Rules.Market.MaintenanceIntervalSeconds;
            timer.Restart();
            var expired = await rt.Fut.Market.ExpireDueAsync(token);
            timer.Stop();
            var expireMs = timer.Elapsed.TotalMilliseconds;
            var ended = await QueryAsync(source, $"""
                SELECT resource_id, count(*) FROM ultimateteam.market_listings
                WHERE kind = 'ai' AND state = 'expired' AND end_time = {clock.Now} GROUP BY resource_id
                """, token);
            timer.Restart();
            var replaced = ended.Count == 0 ? 0 : await CopyListingsAsync(source, ended.Select(e => e.Key).ToArray(), ended.Select(e => (int)e.Value).ToArray(), clock.Now, token);
            timer.Stop();
            cycles.Add(new JsonObject
            {
                ["expired"] = expired,
                ["expireMs"] = expireMs,
                ["replaced"] = replaced,
                ["replaceMs"] = timer.Elapsed.TotalMilliseconds,
            });
        }
        result["turnoverCycles"] = cycles;
        var rows = cycles.Sum(c => c!["expired"]!.GetValue<int>());
        var ms = cycles.Sum(c => c!["expireMs"]!.GetValue<double>() + c!["replaceMs"]!.GetValue<double>());
        result["turnoverMsPerListing"] = rows == 0 ? 0 : ms / rows;
        result["steadyStateTurnoverMsPerSecond"] = rows == 0 ? 0 : ms / rows * (active / meanDuration);
        progress?.Invoke($"Turnover: {rows} listings over {cycles.Count} cycles, {(rows == 0 ? 0 : ms / rows):F2} ms each");
        return result;
    }

    private static (long Start, long BuyNow) Prices(MarketRules rules, Card card, Random random)
    {
        var ai = rules.AiListings;
        double Uniform(FactorRange range) => range.Minimum + (range.Maximum - range.Minimum) * random.NextDouble();
        var start = Math.Clamp(rules.SnapUp((long)(card.Value * Uniform(ai.StartingBidFactor))), card.Low, card.High);
        return (start, Math.Max(start, Math.Min(card.High, rules.SnapUp((long)(card.Value * Uniform(ai.BuyNowFactor))))));
    }

    /// <summary>
    /// Copies each card's first AI listing <paramref name="extra"/> times with its item and player snapshots, as one
    /// transaction. Prices are redrawn within 85-115% of the source's, durations from the AI's four, and creation times
    /// spread back over one duration so end times are spread too.
    /// </summary>
    private static async Task<long> CopyListingsAsync(NpgsqlDataSource source, long[] resources, int[] extra, long now, CancellationToken token)
    {
        await using var connection = await source.OpenConnectionAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(token);
        await using (var command = new NpgsqlCommand("""
            CREATE TEMP TABLE bench_copies(market_listing_id bigint, resource_id bigint) ON COMMIT DROP;
            CREATE TEMP TABLE bench_sources ON COMMIT DROP AS
                SELECT DISTINCT ON (l.resource_id) l.*, p.extra
                FROM ultimateteam.market_listings l JOIN unnest(@resources, @extra) AS p(resource_id, extra) ON p.resource_id = l.resource_id
                WHERE l.kind = 'ai' ORDER BY l.resource_id, l.market_listing_id;
            WITH drawn AS (
                SELECT s.*, (ARRAY[1800,3600,7200,21600])[1 + floor(random() * 4)::int] AS d,
                    greatest(150, round(s.starting_bid * (0.85 + random() * 0.3) / 50) * 50)::bigint AS start
                FROM bench_sources s CROSS JOIN LATERAL generate_series(1, s.extra) g
            ), timed AS (
                SELECT drawn.*, @now - floor(random() * (d - 1))::bigint AS created FROM drawn
            ), inserted AS (
                INSERT INTO ultimateteam.market_listings(kind,seller_club_id,seller_name,seller_item_id,definition_id,resource_id,rating,
                    starting_bid,buy_now,current_bid,offers,state,created_at,end_time,sold_price,seller_cleared,duration_seconds,
                    asset_id,nation_id,league_id,team_id,preferred_position,rareflag,is_special)
                SELECT 'ai', NULL, seller_name, NULL, definition_id, resource_id, rating,
                    start, greatest(start, round(buy_now * (0.85 + random() * 0.3) / 50) * 50)::bigint, 0, 0, 'active', created, created + d, 0, false, d,
                    asset_id, nation_id, league_id, team_id, preferred_position, rareflag, is_special
                FROM timed
                RETURNING market_listing_id, resource_id
            )
            INSERT INTO bench_copies SELECT * FROM inserted;
            INSERT INTO ultimateteam.market_item_snapshots(market_listing_id,definition_id,definition_revision,timestamp,item_state,pile,
                untradeable,owners,last_sale_price,extension_payload,wire_representation)
            SELECT c.market_listing_id, h.definition_id, h.definition_revision, h.timestamp, h.item_state, h.pile, h.untradeable, h.owners,
                h.last_sale_price, h.extension_payload, h.wire_representation
            FROM bench_copies c JOIN bench_sources s ON s.resource_id = c.resource_id
            JOIN ultimateteam.market_item_snapshots h ON h.market_listing_id = s.market_listing_id;
            INSERT INTO ultimateteam.market_player_snapshots(market_listing_id,contracts,fitness,injury_type,injury_games,suspension,morale,
                training,position_override,chemistry_style_definition_id,native_play_style,assists,lifetime_assists,loyalty_bonus,match_stats)
            SELECT c.market_listing_id, p.contracts, p.fitness, p.injury_type, p.injury_games, p.suspension, p.morale, p.training,
                p.position_override, p.chemistry_style_definition_id, p.native_play_style, p.assists, p.lifetime_assists, p.loyalty_bonus, p.match_stats
            FROM bench_copies c JOIN bench_sources s ON s.resource_id = c.resource_id
            JOIN ultimateteam.market_player_snapshots p ON p.market_listing_id = s.market_listing_id;
            """, connection, transaction) { CommandTimeout = 600 })
        {
            command.Parameters.AddWithValue("resources", resources);
            command.Parameters.AddWithValue("extra", extra);
            command.Parameters.AddWithValue("now", now);
            await command.ExecuteNonQueryAsync(token);
        }
        long copied;
        await using (var count = new NpgsqlCommand("SELECT count(*) FROM bench_copies", connection, transaction))
        {
            copied = Convert.ToInt64(await count.ExecuteScalarAsync(token));
        }
        await transaction.CommitAsync(token);
        return copied;
    }

    // ---- the searches ---------------------------------------------------------------------------------------------

    private sealed record Probes(long League, long Nation, long Asset, string Position);

    /// <summary>The commonest league and nation among gold cards and a mid-rated gold card: searches that find many listings.</summary>
    private static Probes Probe(List<Card> cards)
    {
        var gold = cards.Where(card => card.Rating >= 75 && !card.Special).ToList();
        var league = gold.GroupBy(card => card.League).MaxBy(group => group.Count())!.Key;
        var nation = gold.GroupBy(card => card.Nation).MaxBy(group => group.Count())!.Key;
        var asset = gold.OrderBy(card => Math.Abs(card.Rating - 84)).ThenBy(card => card.ResourceId).First().AssetId;
        return new Probes(league, nation, asset, "ST");
    }

    private static IEnumerable<(string Name, string Query)> Searches(Probes p) => new[]
    {
        ("any, first page", "type=player&num=21&start=0"),
        ("any, page 21", "type=player&num=21&start=420"),
        ("gold", "type=player&lev=gold&num=21&start=0"),
        ("gold league + ST", $"type=player&lev=gold&leag={p.League}&pos={p.Position}&num=21&start=0"),
        ("one card", $"type=player&maskedDefId={p.Asset}&num=21&start=0"),
        ("gold, Buy Now <= 5,000", "type=player&lev=gold&maxb=5000&num=21&start=0"),
        ("specials", "type=player&rare=SP&num=21&start=0"),
        ("gold nation, bid >= 1,000", $"type=player&lev=gold&nat={p.Nation}&micr=1000&num=21&start=0"),
        ("no match", "type=player&maskedDefId=999999999&num=21&start=0"),
    };

    private static IEnumerable<(string Name, string Where, (string, object)[] Parameters)> PagedSearches(Probes p, long now, long viewer)
    {
        // The viewer's own listings are left out, as in market.search.page.
        var live = $"l.state = 'active' AND l.end_time > @now AND l.seller_club_id IS DISTINCT FROM {viewer}::bigint";
        return new (string, string, (string, object)[])[]
        {
            ("any, first page", live, new (string, object)[] { ("now", now), ("offset", 0) }),
            ("any, page 21", live, new (string, object)[] { ("now", now), ("offset", 420) }),
            ("gold", live + " AND l.rating >= 75", new (string, object)[] { ("now", now), ("offset", 0) }),
            ("gold league + ST", live + " AND l.rating >= 75 AND l.league_id = @league AND upper(l.preferred_position) = 'ST'",
                new (string, object)[] { ("now", now), ("offset", 0), ("league", p.League) }),
            ("one card", live + " AND (l.asset_id = @asset OR l.resource_id = @asset)", new (string, object)[] { ("now", now), ("offset", 0), ("asset", p.Asset) }),
            ("gold, Buy Now <= 5,000", live + " AND l.rating >= 75 AND l.buy_now <= 5000", new (string, object)[] { ("now", now), ("offset", 0) }),
            ("specials", live + " AND (l.rareflag > 1 OR l.is_special)", new (string, object)[] { ("now", now), ("offset", 0) }),
        };
    }

    // ---- (b) virtual listings --------------------------------------------------------------------------------------

    private static JsonObject Virtual(TestRuntime rt, TestRuntime.MovableTime clock, List<Card> cards, int[] slots, int samples,
        int scale, Action<string>? progress)
    {
        var result = new JsonObject();
        var timer = Stopwatch.StartNew();
        var market = new VirtualMarket(rt.Game.Rules.Market, cards, slots);
        timer.Stop();
        result["listings"] = market.Count;
        result["buildMs"] = timer.Elapsed.TotalMilliseconds;
        var probe = Probe(cards);
        var searches = new JsonArray();
        foreach (var (name, query) in Searches(probe))
        {
            var filter = VirtualMarket.Filter.From(QueryString.Parse(query), rt.Game.Rules.Club);
            var times = new List<double>();
            var renderTimes = new List<double>();
            VirtualMarket.Page page = default!;
            for (var i = -2; i < samples; i++)
            {
                timer.Restart();
                page = market.Search(filter, clock.Now);
                timer.Stop();
                var searchMs = timer.Elapsed.TotalMilliseconds;
                // The item each auction carries, built as the AI seller builds its preview and converted as search renders it.
                timer.Restart();
                foreach (var listing in page.Listings)
                {
                    _ = rt.Fut.Native.PlayerItem(rt.Fut.Items.BuildPlayer(listing.ResourceId, ClubRepository.MarketItemIdOf(listing.TradeId), "market"));
                }
                timer.Stop();
                if (i >= 0)
                {
                    times.Add(searchMs);
                    renderTimes.Add(timer.Elapsed.TotalMilliseconds);
                }
            }
            var row = Timing(name, times, page.Total, page.Listings.Count);
            row["renderPageMeanMs"] = renderTimes.Average();
            searches.Add(row);
        }
        result["searches"] = searches;

        // Stability: the same search at the same instant gives the same page, and a listing keeps its id and prices until it
        // ends. Thirty minutes later, every listing that has not ended is still there unchanged, and none that has ended is.
        var any = VirtualMarket.Filter.From(QueryString.Parse("type=player"), rt.Game.Rules.Club);
        var first = market.Search(any with { Limit = int.MaxValue }, clock.Now);
        var again = market.Search(any with { Limit = int.MaxValue }, clock.Now);
        var stable = first.Listings.SequenceEqual(again.Listings);
        clock.Now += 1800;
        var later = market.Search(any with { Limit = int.MaxValue }, clock.Now).Listings.ToDictionary(l => l.TradeId);
        var survivors = first.Listings.Where(l => l.EndTime > clock.Now).ToList();
        var kept = survivors.Count(l => later.TryGetValue(l.TradeId, out var now) && now == l);
        var ended = first.Listings.Count(l => l.EndTime <= clock.Now && later.ContainsKey(l.TradeId));
        clock.Now = Start;
        result["samePageAtSameInstant"] = stable;
        result["listingsStillLiveAfter30Min"] = survivors.Count;
        result["keptIdAndPrices"] = kept;
        result["endedButStillListed"] = ended;
        result["activeAfter30Min"] = later.Count;
        if (!stable || kept != survivors.Count || ended != 0)
            throw new PerformanceCheckException("virtual listings were not stable between searches");

        // Headroom: the same generator at ten times the listings.
        var big = new VirtualMarket(rt.Game.Rules.Market, cards, slots.Select(s => s * scale).ToArray());
        var bigTimes = new List<double>();
        for (var i = -2; i < samples; i++)
        {
            timer.Restart();
            _ = big.Search(any, clock.Now);
            timer.Stop();
            if (i >= 0) bigTimes.Add(timer.Elapsed.TotalMilliseconds);
        }
        result["scaled"] = Timing($"any, first page at {big.Count:N0}", bigTimes, big.Count, null);
        progress?.Invoke($"Virtual: {market.Count:N0} listings; unfiltered search {searches[0]!["p50Ms"]} ms p50; {big.Count:N0} listings {Percentile(bigTimes, 0.5):F1} ms p50");
        return result;
    }

    /// <summary>
    /// Virtual AI listings: slot i belongs to one card and runs back-to-back auctions of one of the AI's durations, offset by a
    /// per-slot phase. The auction live at time t, its id, end time and prices all follow from (slot, epoch), so nothing is
    /// stored until a player bids, buys or watches one (not prototyped here: that would copy it into market_listings).
    /// </summary>
    internal sealed class VirtualMarket
    {
        // Trade ids above every stored listing and below 2^53, so a JSON number holds them exactly. A real build would need
        // them inside the market item id range instead (ClubRepository.FirstMarketItemId; todo.md).
        private const long IdBase = 1L << 50;
        private const int SlotBits = 22;

        private readonly MarketRules _rules;
        private readonly Card[] _cards;
        private readonly int[] _cardOfSlot;
        private readonly int[] _firstSlot;
        private readonly long[] _durations;

        public VirtualMarket(MarketRules rules, List<Card> cards, int[] slots)
        {
            if (slots.Sum() >= 1 << SlotBits) throw new ArgumentOutOfRangeException(nameof(slots), "too many slots for the id layout");
            _rules = rules;
            _cards = cards.ToArray();
            _firstSlot = new int[_cards.Length + 1];
            for (var i = 0; i < _cards.Length; i++) _firstSlot[i + 1] = _firstSlot[i] + slots[i];
            _cardOfSlot = new int[_firstSlot[^1]];
            for (var i = 0; i < _cards.Length; i++) Array.Fill(_cardOfSlot, i, _firstSlot[i], slots[i]);
            // The weights to a tenth, as a table the slot hash indexes.
            _durations = rules.AiListings.Durations.SelectMany(d => Enumerable.Repeat(d.Seconds, (int)Math.Round(d.Weight * 10))).ToArray();
        }

        public int Count => _cardOfSlot.Length;

        public sealed record Listing(long TradeId, long ResourceId, long StartingBid, long BuyNow, long CreatedAt, long EndTime);

        public sealed record Page(int Total, List<Listing> Listings);

        public sealed record Filter(long? MinRating, long? MaxRating, long? Asset, long? Nation, long? League, long? Team,
            IReadOnlySet<string>? Positions, bool Specials, long? MinBuy, long? MaxBuy, long? MinBid, long? MaxBid, int Offset, int Limit)
        {
            public static Filter From(QueryValues query, ClubRules club)
            {
                long? Int(params string[] keys) => keys.Select(query.First).FirstOrDefault(v => v is not null) is { } text && long.TryParse(text, out var n) && n != 0 ? n : null;
                var level = query.First("lev");
                var position = query.First("pos")?.ToUpperInvariant();
                return new Filter(level switch { "silver" => 65, "gold" => 75, _ => null }, level switch { "bronze" => 64, "silver" => 74, _ => null },
                    Int("maskedDefId"), Int("nat"), Int("leag"), Int("team"),
                    position?.Split('-', StringSplitOptions.RemoveEmptyEntries).ToHashSet(), query.First("rare") == "SP",
                    Int("minb"), Int("maxb"), Int("micr"), Int("macr"), (int)(Int("start") ?? 0), (int)(Int("num") ?? 16));
            }
        }

        private bool Matches(Card card, Filter f) =>
            (f.MinRating is not { } min || card.Rating >= min) && (f.MaxRating is not { } max || card.Rating <= max)
            && (f.Asset is not { } asset || card.AssetId == asset || card.ResourceId == asset)
            && (f.Nation is not { } nation || card.Nation == nation) && (f.League is not { } league || card.League == league)
            && (f.Team is not { } team || card.Team == team) && (f.Positions is not { } positions || positions.Contains(card.Position))
            && (!f.Specials || card.Special);

        /// <summary>The auction slot <paramref name="slot"/> is running at <paramref name="now"/>.</summary>
        public Listing At(int slot, long now)
        {
            var card = _cards[_cardOfSlot[slot]];
            var shape = Mix((ulong)slot);
            var duration = _durations[(int)(shape % (ulong)_durations.Length)];
            var phase = (long)((shape >> 8) % (ulong)duration);
            var epoch = (now + phase) / duration;
            var created = epoch * duration - phase;
            var draw = Mix(shape ^ (ulong)epoch);
            var ai = _rules.AiListings;
            double Factor(FactorRange range, int shift) => range.Minimum + (range.Maximum - range.Minimum) * ((draw >> shift) & 0xFFFF) / 65535.0;
            var start = Math.Clamp(_rules.SnapUp((long)(card.Value * Factor(ai.StartingBidFactor, 0))), card.Low, card.High);
            var buy = Math.Max(start, Math.Min(card.High, _rules.SnapUp((long)(card.Value * Factor(ai.BuyNowFactor, 16)))));
            return new Listing(IdBase + (epoch << SlotBits) + slot, card.ResourceId, start, buy, created, created + duration);
        }

        public Page Search(Filter filter, long now)
        {
            var wanted = (long)filter.Offset + filter.Limit;
            // The soonest-ending `wanted` listings, kept in a max-heap on (end time, id) so the latest is dropped first.
            var heap = new PriorityQueue<Listing, (long, long)>(Comparer<(long, long)>.Create((a, b) => b.CompareTo(a)));
            var total = 0;
            for (var c = 0; c < _cards.Length; c++)
            {
                if (!Matches(_cards[c], filter)) continue;
                for (var slot = _firstSlot[c]; slot < _firstSlot[c + 1]; slot++)
                {
                    var listing = At(slot, now);
                    if ((filter.MinBuy is { } minBuy && listing.BuyNow < minBuy) || (filter.MaxBuy is { } maxBuy && listing.BuyNow > maxBuy)
                        || (filter.MinBid is { } minBid && listing.StartingBid < minBid) || (filter.MaxBid is { } maxBid && listing.StartingBid > maxBid))
                        continue;
                    total++;
                    var key = (listing.EndTime, listing.TradeId);
                    if (heap.Count < wanted) heap.Enqueue(listing, key);
                    else if (heap.TryPeek(out _, out var latest) && key.CompareTo(latest) < 0) heap.EnqueueDequeue(listing, key);
                }
            }
            var ordered = new List<Listing>(heap.Count);
            while (heap.TryDequeue(out var listing, out _)) ordered.Add(listing);
            ordered.Reverse();
            return new Page(total, ordered.Skip(filter.Offset).Take(filter.Limit).ToList());
        }

        // SplitMix64 finaliser: a fixed, well-spread hash, so a slot's auctions are the same in every process.
        private static ulong Mix(ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    private static JsonObject Timing(string name, List<double> times, long matches, int? returned)
    {
        var row = new JsonObject
        {
            ["name"] = name,
            ["matches"] = matches,
            ["p50Ms"] = Math.Round(Percentile(times, 0.5), 2),
            ["p95Ms"] = Math.Round(Percentile(times, 0.95), 2),
            ["maxMs"] = Math.Round(times.Max(), 2),
        };
        if (returned is { } count) row["returned"] = count;
        return row;
    }

    private static double Percentile(List<double> values, double fraction)
    {
        var sorted = values.Order().ToList();
        return sorted[Math.Clamp((int)Math.Ceiling(fraction * sorted.Count) - 1, 0, sorted.Count - 1)];
    }

    private static async Task<long> ScalarAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        await using var command = source.CreateCommand(sql);
        command.CommandTimeout = 600;
        return Convert.ToInt64(await command.ExecuteScalarAsync(token));
    }

    private static async Task ExecuteAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        await using var command = source.CreateCommand(sql);
        command.CommandTimeout = 600;
        await command.ExecuteNonQueryAsync(token);
    }

    private static async Task<List<KeyValuePair<long, long>>> QueryAsync(NpgsqlDataSource source, string sql, CancellationToken token)
    {
        await using var command = source.CreateCommand(sql);
        await using var reader = await command.ExecuteReaderAsync(token);
        var rows = new List<KeyValuePair<long, long>>();
        while (await reader.ReadAsync(token)) rows.Add(new(reader.GetInt64(0), reader.GetInt64(1)));
        return rows;
    }
}
