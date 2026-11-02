using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Aurora21.UltimateTeam.Core.Content;
using Aurora21.UltimateTeam.Core.Services.Market;

namespace Aurora21.UltimateTeam.Server.Panel;

/// <summary>
/// The AI seller on Market log (todo.md, transfer market emulation): GET market-log/ai reports its listings, the bids on them
/// and the coins the market took out of or put into clubs over the period; POST market-log/ai switches it, by publishing
/// market.json aiListings.target live like any other rules save (a Changes history entry), and can end the listings no player
/// has bid on.
/// </summary>
public sealed partial class OperatorPanel
{
    private static readonly JsonArray MarketTargetPath = ["aiListings", "target"];

    private async Task<(int, object)?> MarketAiAsync(ApiRequest request)
    {
        switch (request.Method)
        {
            case "GET":
                return (200, await MarketAiStateAsync(QueryInt(request, "hours", 24, 1, 24 * 90), request.Aborted));
            case "POST":
                return (200, await SwitchMarketAiAsync(request));
            default:
                throw new PanelError(405, "method not allowed");
        }
    }

    private async Task<object> MarketAiStateAsync(int hours, CancellationToken cancellationToken)
    {
        var ai = game.Live.Current.Rules.Market.AiListings;
        var configured = game.Config.Switches.MarketTarget;
        var since = game.NowSeconds - hours * 3600L;
        var row = (await game.UnitOfWork.RunReadAsync(0, work => work.QueryAsync("""
            SELECT
                count(*) FILTER (WHERE kind = 'ai'),
                count(*) FILTER (WHERE kind = 'ai' AND bidder_club_id IS NOT NULL),
                count(DISTINCT bidder_club_id) FILTER (WHERE kind = 'ai'),
                coalesce(sum(current_bid) FILTER (WHERE kind = 'ai' AND bidder_club_id IS NOT NULL), 0),
                count(*) FILTER (WHERE kind = 'player'),
                count(*) FILTER (WHERE kind = 'ai' AND bidder_club_id IS NULL AND current_bid > 0),
                (SELECT count(*) FROM ultimateteam.market_trades WHERE sold_at > @since AND seller_club_id IS NULL),
                (SELECT coalesce(sum(price), 0) FROM ultimateteam.market_trades WHERE sold_at > @since AND seller_club_id IS NULL),
                (SELECT count(*) FROM ultimateteam.market_trades WHERE sold_at > @since AND seller_club_id IS NOT NULL),
                (SELECT coalesce(sum(price - seller_proceeds), 0) FROM ultimateteam.market_trades WHERE sold_at > @since AND seller_club_id IS NOT NULL),
                (SELECT count(*) FROM ultimateteam.market_trades WHERE sold_at > @since AND buyer_club_id IS NULL),
                (SELECT coalesce(sum(seller_proceeds), 0) FROM ultimateteam.market_trades WHERE sold_at > @since AND buyer_club_id IS NULL)
            FROM ultimateteam.market_listings WHERE state = 'active'
            """, reader => Enumerable.Range(0, 12).Select(reader.GetInt64).ToArray(), ("since", since)), cancellationToken)).Single();
        return new
        {
            hours,
            // The environment variable, when set, wins over the rule (FeatureSwitches.MarketTarget), so the panel cannot switch it.
            buyers = new { dailyCoinCap = game.Live.Current.Rules.Market.AiBuyers.DailyCoinCap, clubDailyCoinCap = game.Live.Current.Rules.Market.AiBuyers.ClubDailyCoinCap },
            @switch = new
            {
                target = ai.Target, maxTarget = ai.MaxTarget, environmentTarget = configured,
                effectiveTarget = Math.Clamp(configured ?? ai.Target, 0, ai.MaxTarget),
            },
            // withBids counts player bids; aiLed the listings an AI bidder (market.json aiBidders) leads, which hold no coins.
            listings = new { active = row[0], withBids = row[1], bidders = row[2], coinsInBids = row[3], playerActive = row[4], aiLed = row[5] },
            coins = new
            {
                // AI sellers receive nothing, so a sale's whole price leaves the economy; a player sale loses its tax.
                aiSales = row[6], aiSaleCoins = row[7], playerSales = row[8], taxCoins = row[9], destroyed = row[7] + row[9],
                // AI buyers (market.json aiBuyers) pay sellers from no club: the market's one source of new coins.
                aiBuys = row[10], created = row[11],
            },
        };
    }

    private async Task<object> SwitchMarketAiAsync(ApiRequest request)
    {
        var ai = game.Live.Current.Rules.Market.AiListings;
        if (game.Config.Switches.MarketTarget is { } configured)
            throw new PanelError(409, $"The server's ULTIMATETEAM21_MARKET_TARGET setting ({configured}) decides the AI seller's listing target; remove it to switch the AI seller here.");
        var target = WholeField(request.Body, "target") ?? throw new PanelError(400, "target is the number of AI listings to keep, 0 to switch the AI seller off.");
        if (target < 0 || target > ai.MaxTarget) throw new PanelError(400, $"target is from 0 to {ai.MaxTarget}.");
        var endUnbid = FlagField(request.Body, "endUnbid") ?? false;
        if (endUnbid && target != 0) throw new PanelError(400, "Only switching the AI seller off can end its listings.");

        if (target != ai.Target)
        {
            try
            {
                await _changesets.SaveLiveAsync(RulesArea.AreaName, new JsonObject { ["file"] = "market", ["path"] = MarketTargetPath.DeepClone() },
                    ContentOperation.Update, new JsonObject { ["value"] = target }, TextField(request.Body, "by") ?? "Market log", request.Aborted);
            }
            catch (ContentChangeException refused)
            {
                throw new PanelError(refused.Status, refused.Message);
            }
        }
        var ended = 0;
        if (endUnbid)
        {
            try
            {
                ended = await players.Local.Fut.Market.EndUnbidAiListingsAsync(request.Aborted);
            }
            catch (MarketException error)
            {
                throw new PanelError(409, $"The AI seller is off, but its listings were not ended: {error.Message}.");
            }
        }
        _log.LogInformation("PANEL {Remote} set the AI seller's listing target from {Before} to {Target} and ended {Ended} unbid AI listings",
            request.Remote, ai.Target, target, ended);
        return new { ended, state = await MarketAiStateAsync(24, request.Aborted) };
    }
}
