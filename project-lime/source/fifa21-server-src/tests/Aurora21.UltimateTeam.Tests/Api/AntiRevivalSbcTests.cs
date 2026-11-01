using System.Globalization;
using System.Text.Json.Nodes;
using Aurora21.UltimateTeam.Core.Catalog;
using Aurora21.UltimateTeam.Core.Data.Repositories;
using Aurora21.UltimateTeam.Core.Helpers.Json;
using Aurora21.UltimateTeam.Core.Services.Modes;
using Aurora21.UltimateTeam.Core.Services.Store;
using Aurora21.UltimateTeam.Core.Web;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 182's SBCs (kevin, kxyn, Rageed; requirements as migration 191 left them) and their Prime Icon Pack reward, and
/// migration 191's Pro Player SBC and its Pro Card Pack reward, end to end: each squad is a real squad of
/// FIFA 21 catalogue cards found by a search that uses the server's own chemistry model and squad rating, saved and submitted
/// through the real SBC routes; every requirement is shown to be checked on its own; the reward opens to one Prime Icon.
/// </summary>
public sealed class AntiRevivalSbcTests
{
    private const string G = "/ut/game/fifa21";
    private const string Formation = "f442";

    /// <summary>One authored requirement: what the validator counts, and the bound it must meet.</summary>
    private sealed record Rule(string Type, JsonObject Attributes);

    private static IReadOnlyList<Rule> Rules(SbcChallenge challenge) =>
        challenge.Source.Obj("requirements")!.Arr("rules")!.OfType<JsonObject>()
            .Select(rule => new Rule(rule.Text("type"), rule.Obj("attributes")!)).Where(rule => rule.Type != "PLAYERS").ToList();

    /// <summary>A catalogue card with its resource id (PlayerMeta itself does not carry it).</summary>
    private sealed record CardRef(long ResourceId, PlayerMeta Meta)
    {
        public long Rating => Meta.Rating;
        public long Rareflag => Meta.Rareflag;
        public string Position => Meta.Position;
        public long Int(string key) => Meta.Int(key);
        public long IntOr(string key, long whenMissing, long whenFalsy = 0) => Meta.IntOr(key, whenMissing, whenFalsy);
    }

    private static List<CardRef> All(TestRuntime rt) => rt.Game.Players.Entries.Select(entry => new CardRef(entry.Key, entry.Value)).ToList();

    private static SbcChallenge Challenge(TestRuntime rt, string key) => rt.Game.Sbc.Challenges.Single(c => c.Key == key);

    private static long PrimePackId(TestRuntime rt) => rt.Game.InUnit(uow => uow.QueryAsync(
        "SELECT pack_id FROM ultimateteam.store_packs WHERE name='Prime Icon Pack' AND resource_pool='prime_icons'",
        reader => reader.GetInt64(0))).Single();

    private static long ProPackId(TestRuntime rt) => rt.Game.InUnit(uow => uow.QueryAsync(
        "SELECT pack_id FROM ultimateteam.store_packs WHERE name='Pro Card Pack' AND resource_pool='pro_cards'",
        reader => reader.GetInt64(0))).Single();

    /// <summary>The reward pack of a challenge's set and the cards it may open to.</summary>
    private static (long Pack, IReadOnlySet<long> Pool) Reward(TestRuntime rt, string challengeKey) => CustomCard(challengeKey) is { } card
        ? (rt.Game.InUnit(uow => uow.QueryAsync("SELECT pack_id FROM ultimateteam.store_packs WHERE resource_pool=@pool",
            reader => reader.GetInt64(0), ("pool", $"custom_card_{card}"))).Single(), new HashSet<long> { card })
        : challengeKey == "AR_PRO_CARD_SQUAD"
        ? (ProPackId(rt), rt.Fut.Pools.ProCardPool())
        : (PrimePackId(rt), rt.Fut.Pools.PrimeIconCards());

    // ------------------------------------------------------------------ catalogue

    /// <summary>FIFA 21 shows and checks only six requirement lines: every line of these challenges must be among them.</summary>
    [Theory]
    [MemberData(nameof(Sbcs))]
    public void EveryRequirementLineIsShownInGame(string key)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var challenge = Challenge(rt, key);
        var lines = SbcText.Requirements(rt.Game.Rules.Sbc, challenge.Source).ToList();
        Assert.InRange(lines.Count, 1, 6);
        Assert.Contains(lines, line => line.Label.Contains("Chemistry", StringComparison.Ordinal));
        Assert.Contains(lines, line => line.Label.Contains("Squad Rating", StringComparison.Ordinal));
    }

    [Fact]
    public void TheProPlayerSetIsLiveAndRewardsOneProCardPack()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pro = ProPackId(rt);
        var config = rt.Game.Packs.GetPackConfig(pro);
        Assert.Equal(("pro_cards", 1L), (config.Text("resource_pool"), config.Int("size")));
        var set = rt.Game.Sbc.Sets.Single(s => s.Key == "AR_PRO_CARD");
        Assert.True(rt.Game.Sbc.IsLive(set.Key));
        var reward = set.Source.Obj("rewards")!.Arr("entries")!.OfType<JsonObject>().Single();
        Assert.Equal(("PACK", pro), (reward.Text("type"), reward.Obj("attributes")!.Int("packId")));
        // The pool is exactly the developers' Pro cards, and the pack is never sold.
        Assert.Equal(rt.Game.Cards.ProCardIds.Where(id => rt.Game.Players.Find(id) is not null).OrderBy(id => id), rt.Fut.Pools.ProCardPool().OrderBy(id => id));
        Assert.NotEmpty(rt.Fut.Pools.ProCardPool());
        Assert.DoesNotContain(pro, rt.CallObject("GET", $"{G}/store/purchasegroup/all")["purchase"].Objects().Select(tile => tile["id"].L()));
    }

    [Fact]
    public void TheThreeSetsAreLiveWithOneChallengeAndAPrimeIconPackReward()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var prime = PrimePackId(rt);
        var config = rt.Game.Packs.GetPackConfig(prime);
        Assert.Equal("prime_icons", config.Text("resource_pool"));
        Assert.Equal(1, config.Int("size"));
        var sets = rt.CallObject("GET", $"{G}/sbs/sets").ToJsonString();
        foreach (var key in new[] { "AR_KEVIN", "AR_KXYN", "AR_RAGEED" })
        {
            var set = rt.Game.Sbc.Sets.Single(s => s.Key == key);
            Assert.True(rt.Game.Sbc.IsLive(set.Key), $"{key} is not live");
            Assert.Contains($"\"setId\":{set.Id}", sets.Replace(" ", ""), StringComparison.Ordinal);
            var reward = set.Source.Obj("rewards")!.Arr("entries")!.OfType<JsonObject>().Single();
            Assert.Equal(("PACK", prime), (reward.Text("type"), reward.Obj("attributes")!.Int("packId")));
            Assert.Single(rt.Game.Sbc.Challenges, c => c.SetId == set.Id);
        }
    }

    [Fact]
    public void ThePrimeIconPoolIsExactlyThePrimeVersionOfEveryIcon()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var pool = rt.Fut.Pools.PrimeIconCards();
        // Icons have three versions (Base, Mid, Prime) per footballer; Prime is the highest rated. Grant-only cards
        // (the Rageed Icon, which borrows Eusébio's asset for its look) are no version of a footballer.
        var icons = All(rt).Where(card => card.Rareflag == 12 && !rt.Game.Cards.IsGrantOnly(card.ResourceId))
            .GroupBy(card => card.IntOr("assetId", card.ResourceId, card.ResourceId)).ToList();
        Assert.NotEmpty(pool);
        Assert.All(pool, id => Assert.Equal(12, rt.Game.Players.Find(id)!.Rareflag));
        foreach (var id in pool)
        {
            var card = rt.Game.Players.Find(id)!;
            var versions = icons.Single(group => group.Key == card.IntOr("assetId", id, id));
            Assert.Equal(versions.Max(v => v.Rating), card.Rating);
        }
        Assert.Equal(pool.Count, pool.Select(id => rt.Game.Players.Find(id)!.IntOr("assetId", id, id)).Distinct().Count());
    }

    /// <summary>The five choices of the pick token a Prime Icon Pack opens to (migration 192), and the one kept.</summary>
    private static (List<long> Choices, long Kept) OpenPrimePick(TestRuntime rt, long prime)
    {
        var store = rt.Game.Store();
        var token = Assert.Single(store.ListItems("unassigned"));
        var choices = rt.CallObject("POST", $"{G}/item/nontargeted?itemId={token.Int("id")}")["choiceData"]!.AsArray().OfType<JsonObject>()
            .Select(choice => choice.Int("resourceId")).ToList();
        rt.Call("POST", $"{G}/playerpicks/item/{choices[0]}/select");
        return (choices, choices[0]);
    }

    [Fact]
    public void APrimeIconPackIsAPickOfFiveDifferentPrimeIcons()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var prime = PrimePackId(rt);
        Assert.Equal(5, rt.Game.Packs.GetPackConfig(prime).Int("player_pick_count"));
        var pool = rt.Fut.Pools.PrimeIconCards();
        var store = rt.Game.Store();
        var offered = new HashSet<long>();
        for (var opening = 0; opening < 12; opening++)
        {
            store.DeletePile("unassigned");
            store.AddUnopenedPack(prime, "test");
            var response = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = prime });
            Assert.True(response.Status == 200, $"Prime Icon Pack returned {response.Status}: {response.Body}");
            var (choices, kept) = OpenPrimePick(rt, prime);
            Assert.Equal(5, choices.Count);
            Assert.All(choices, id => Assert.Contains(id, pool));
            Assert.Equal(5, choices.Select(id => rt.Game.Players.Find(id)!.IntOr("assetId", id, id)).Distinct().Count());
            Assert.NotEmpty(store.ItemsWithResource(kept));
            offered.UnionWith(choices);
        }
        Assert.True(offered.Count > 15, $"12 picks offered only {offered.Count} different Prime Icons");
    }

    // ------------------------------------------------------------------ squads

    /// <summary>The account SBCs, and the custom card SBCs of migration 195 (rules/cards.json customCards.sbc).</summary>
    public static TheoryData<string> Sbcs
    {
        get
        {
            var data = new TheoryData<string> { "AR_KEVIN_SQUAD", "AR_KXYN_SQUAD", "AR_RAGEED_SQUAD", "AR_PRO_CARD_SQUAD" };
            var rules = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "rules", "cards.json")))!;
            var customs = JsonNode.Parse(File.ReadAllText(Path.Combine(TestRuntime.DataRoot, "custom-players.json")))!;
            foreach (var id in rules["customCards"]!["sbc"]!.AsArray().Concat(rules["customCards"]!["designSbc"]!.AsArray()))
            {
                var key = $"AR_CUSTOM_{id!.GetValue<long>()}_SQUAD";   // migration 195's and 199's custom card SBCs
                var card = customs[id.GetValue<long>().ToString(CultureInfo.InvariantCulture)]!;
                // Migration 208: only the Ballon d'Or and 99-rated cards keep their SBC.
                if (card["rareflag"]!.GetValue<long>() != 102 && card["rating"]!.GetValue<long>() != 99) continue;
                data.Add(key);
                // A Ballon d'Or card's SBC (migration 200) takes three squads.
                if (customs[id.GetValue<long>().ToString(CultureInfo.InvariantCulture)]!["rareflag"]!.GetValue<long>() == 102)
                {
                    data.Add(key + "2");
                    data.Add(key + "3");
                }
            }
            return data;
        }
    }

    /// <summary>The custom card a custom card SBC rewards, or null for the account SBCs.</summary>
    private static long? CustomCard(string challengeKey) => challengeKey.StartsWith("AR_CUSTOM_", StringComparison.Ordinal)
        ? long.Parse(challengeKey["AR_CUSTOM_".Length..challengeKey.IndexOf("_SQUAD", StringComparison.Ordinal)], CultureInfo.InvariantCulture) : null;

    [Theory]
    [MemberData(nameof(Sbcs))]
    public async Task AValidSquadCompletesTheSbcAndGrantsItsReward(string key)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var challenge = Challenge(rt, key);
        var squad = Solve(rt, challenge);
        var store = rt.Game.Store();
        store.DeletePile("unassigned");
        SaveSquad(rt, challenge, squad);
        // The starter club may already own a copy of a squad card, so count copies rather than expect none.
        var before = squad.ToDictionary(resource => resource, resource => store.ItemsWithResource(resource).Count);

        var result = await rt.Fut.Sbc.SubmitAsync(challenge.Id);
        Assert.NotEqual("INVALID", result.Body!["status"]?.S());
        Assert.Contains(challenge.Key, store.SbcCompleted());
        // The submitted cards are consumed: exactly one copy of each.
        Assert.All(squad, resource => Assert.Equal(before[resource] - 1, store.ItemsWithResource(resource).Count));
        // A set of several squads (the Ballon d'Or SBCs) pays its card only once every squad is in.
        var others = rt.Game.Sbc.Challenges.Where(c => c.SetId == challenge.SetId && c.Id != challenge.Id).ToList();
        if (CustomCard(key) is { } setCard && others.Count > 0)
        {
            Assert.Empty(store.ItemsWithResource(setCard));
            foreach (var other in others)
            {
                SaveSquad(rt, other, Solve(rt, other));
                Assert.NotEqual("INVALID", (await rt.Fut.Sbc.SubmitAsync(other.Id)).Body!["status"]?.S());
            }
        }

        // A custom card SBC (migrations 195-196) pays the card itself, straight into Unassigned.
        if (CustomCard(key) is { } customCard)
        {
            Assert.NotEmpty(store.ItemsWithResource(customCard));
            Assert.All(store.ListItems("unassigned").Where(item => item.Int("resourceId") == customCard), item => Assert.True(item.Bool("untradeable")));
            return;
        }
        // The set reward: exactly one reward pack (Prime Icon Pack, or Pro Card Pack), which opens to exactly one of its cards.
        var (pack, pool) = Reward(rt, key);
        Assert.Equal(1, store.UnopenedPackIds().Count(id => id == pack));
        var opened = rt.CallRaw("POST", $"{G}/purchased/items", new JsonObject { ["packId"] = pack });
        Assert.Equal(200, opened.Status);
        if (key == "AR_PRO_CARD_SQUAD" || CustomCard(key) is not null)
        {
            // One card: a Pro card, or exactly the custom card the SBC names.
            var card = Assert.Single(store.ListItems("unassigned"));
            Assert.Contains(card.Int("resourceId"), pool);
        }
        else
        {
            // A Prime Icon Pick (migration 192): five Prime Icons offered, the chosen one kept.
            var (choices, kept) = OpenPrimePick(rt, pack);
            Assert.All(choices, id => Assert.Contains(id, pool));
            Assert.NotEmpty(store.ItemsWithResource(kept));
        }
        Assert.DoesNotContain(pack, store.UnopenedPackIds());
    }

    /// <summary>
    /// Each requirement on its own: starting from a squad that meets every rule, one rule's bound is moved just past what
    /// that squad has; the submission is refused with that rule's own line, and nothing is consumed or awarded.
    /// </summary>
    [Theory]
    [MemberData(nameof(Sbcs))]
    public async Task EveryRequirementIsEnforcedOnItsOwn(string key)
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var challenge = Challenge(rt, key);
        var squad = Solve(rt, challenge);
        SaveSquad(rt, challenge, squad);
        var cards = squad.Select(id => rt.Game.Players.Find(id)!).ToList();
        var labels = new SbcLabels(rt, challenge);
        foreach (var rule in Rules(challenge))
        {
            var original = rule.Attributes.DeepClone().AsObject();
            switch (rule.Type)
            {
                case "NATION_PLAYERS":
                    rule.Attributes["min"] = cards.Count(c => c.Int("nation") == rule.Attributes.Int("nationId")) + 1; break;
                case "CLUB_PLAYERS":
                    rule.Attributes["min"] = cards.Count(c => c.Int("teamid") == rule.Attributes.Int("clubId")) + 1; break;
                case "SAME_CLUB":
                    rule.Attributes["max"] = cards.GroupBy(c => c.Int("teamid")).Max(g => g.Count()) - 1; break;
                case "RATING":
                    rule.Attributes["min"] = SbcSquadRating.CalculateSbcSquadRating(cards.Select(c => (int)c.Rating)) + 1; break;
                case "CHEMISTRY":
                    rule.Attributes["min"] = Chemistry(rt, squad) + 1; break;
                case "TOTW":
                    rule.Attributes["min"] = cards.Count(c => c.Rareflag == 3) + 1; break;
                default:
                    throw new InvalidOperationException("unexpected rule " + rule.Type);
            }
            var refused = await rt.Fut.Sbc.SubmitAsync(challenge.Id);
            Assert.Equal("INVALID", refused.Body!["status"]?.S());
            Assert.Contains(labels.Of(rule), refused.Body!["message"]!.S());
            Assert.Empty(rt.Game.Store().SbcCompleted());
            Assert.All(squad, resource => Assert.NotEmpty(rt.Game.Store().ItemsWithResource(resource)));
            rule.Attributes.Clear();
            foreach (var (name, value) in original) rule.Attributes[name] = value?.DeepClone();
        }
        // With every rule back as authored, the same squad is accepted.
        Assert.NotEqual("INVALID", (await rt.Fut.Sbc.SubmitAsync(challenge.Id)).Body!["status"]?.S());
    }

    [Fact]
    public async Task RealisticWrongSquadsAreRefused()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // kevin with only two Chelsea players: refused on the Chelsea line.
        var kevin = Challenge(rt, "AR_KEVIN_SQUAD");
        var squad = Solve(rt, kevin).ToList();
        var chelsea = squad.Where(id => rt.Game.Players.Find(id)!.Int("teamid") == 5).ToList();
        var replacement = All(rt).Where(c => c.Int("teamid") == 1 && c.Position == rt.Game.Players.Find(chelsea[0])!.Position
            && c.Rating >= 80).Select(c => c.ResourceId).First(id => !squad.Contains(id));
        for (var i = 0; i < chelsea.Count - 2; i++) squad[squad.IndexOf(chelsea[i])] = All(rt)
            .Where(c => c.Int("teamid") != 5 && c.Position == rt.Game.Players.Find(chelsea[i])!.Position && c.Rating >= 80)
            .Select(c => c.ResourceId).First(id => !squad.Contains(id));
        if (chelsea.Count <= 2) squad[squad.IndexOf(chelsea[0])] = replacement;
        SaveSquad(rt, kevin, squad);
        var refused = await rt.Fut.Sbc.SubmitAsync(kevin.Id);
        Assert.Equal("INVALID", refused.Body!["status"]?.S());
        Assert.Contains("Chelsea", refused.Body!["message"]!.S());

        // kxyn with two players from one club: refused (the same-club line, or an earlier line the swap broke).
        var kxyn = Challenge(rt, "AR_KXYN_SQUAD");
        var unique = Solve(rt, kxyn).ToList();
        var first = rt.Game.Players.Find(unique[1])!;
        var clubmate = All(rt).Where(c => c.Int("teamid") == first.Int("teamid") && c.IntOr("assetId", 0, 0) != first.IntOr("assetId", 0, 0))
            .OrderByDescending(c => c.Rating).Select(c => c.ResourceId).First(id => !unique.Contains(id));
        unique[2] = clubmate;
        SaveSquad(rt, kxyn, unique);
        Assert.Equal("INVALID", (await rt.Fut.Sbc.SubmitAsync(kxyn.Id)).Body!["status"]?.S());

        // Two copies of one card cannot fill two slots: the save keeps distinct items, and a duplicate footballer is refused.
        var rageed = Challenge(rt, "AR_RAGEED_SQUAD");
        var valid = Solve(rt, rageed).ToList();
        valid[10] = valid[9];
        SaveSquad(rt, rageed, valid);
        Assert.Equal("INVALID", (await rt.Fut.Sbc.SubmitAsync(rageed.Id)).Body!["status"]?.S());
        Assert.Empty(rt.Game.Store().SbcCompleted());
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>The label the server shows for each authored rule (the refusal message names it).</summary>
    private sealed class SbcLabels(TestRuntime rt, SbcChallenge challenge)
    {
        // Read at call time: the label carries the rule's current bound.
        private List<string> _labels => SbcText.Requirements(rt.Game.Rules.Sbc, challenge.Source).Select(r => r.Label).ToList();

        public string Of(Rule rule) => rule.Type switch
        {
            "NATION_PLAYERS" => _labels.First(l => l.Contains(rule.Attributes.Text("selectionName"), StringComparison.Ordinal)),
            "CLUB_PLAYERS" => _labels.First(l => l.Contains(rule.Attributes.Text("selectionName"), StringComparison.Ordinal)),
            "SAME_CLUB" => "Max players from same Club",
            "RATING" => "Min Squad Rating",
            "CHEMISTRY" => "Min Squad Chemistry",
            "TOTW" => "Team of the Week players",
            _ => rule.Type,
        };
    }

    private static void SaveSquad(TestRuntime rt, SbcChallenge challenge, IReadOnlyList<long> squad)
    {
        var ids = squad.Select(resource => rt.Fut.Items.MakePlayer(resource, "club").Int("id")).ToList();
        var save = new JsonObject
        {
            ["chemistry"] = 100, ["rating"] = 99, ["formation"] = Formation,
            ["manager"] = new JsonArray(new JsonObject { ["id"] = 0, ["dream"] = false }),
            ["players"] = new JsonArray(Enumerable.Range(0, 23).Select(index => (JsonNode)new JsonObject
            {
                ["index"] = index,
                ["itemData"] = new JsonObject { ["id"] = index < ids.Count ? ids[index] : 0, ["dream"] = false },
            }).ToArray()),
        };
        Assert.Equal(200, rt.CallRaw("PUT", $"{G}/sbs/challenge/{challenge.Id}/squad", save).Status);
    }

    private static int Chemistry(TestRuntime rt, IReadOnlyList<long> squad) =>
        rt.Game.Chemistry.SquadChemistry(Formation, squad.Select((resource, index) => (JsonObject?)rt.Fut.Native.PlayerItem(
            rt.Fut.Items.BuildPlayer(resource, 1_000_000 + index, "club"))).ToList(), null)!.Value;

    /// <summary>
    /// A squad (resource ids in f442 slot order) meeting every rule of the challenge, found by simulated annealing over real
    /// catalogue cards: the score is the shortfall on each rule, computed exactly as the validator computes it.
    /// </summary>
    private static List<long> Solve(TestRuntime rt, SbcChallenge challenge)
    {
        var rules = Rules(challenge);
        var model = rt.Game.Chemistry;
        var slots = model.Formations[Formation];
        var wanted = rules.Where(r => r.Type is "NATION_PLAYERS" or "CLUB_PLAYERS").ToList();
        var minRating = rules.Single(r => r.Type == "RATING").Attributes.Int("min");
        // Candidates: tradeable-looking gold cards, plus every card any rule names (the one Palestinian is rated 66).
        var named = All(rt).Where(c => wanted.Any(w => w.Type == "NATION_PLAYERS"
            ? c.Int("nation") == w.Attributes.Int("nationId") : c.Int("teamid") == w.Attributes.Int("clubId"))).ToList();
        var namedIds = named.Select(c => c.ResourceId).ToHashSet();
        // A challenge naming no club or nation (Pro Player) may take any league.
        var leagues = wanted.Count == 0 ? All(rt).Select(c => c.Int("leagueId")).ToHashSet()
            : named.Where(c => c.Rating >= 80).Select(c => c.Int("leagueId")).ToHashSet();
        var pool = All(rt).Where(c => !rt.Game.Cards.IsGrantOnly(c.ResourceId) && c.Rareflag != 12
                && ((c.Rating >= Math.Max(80, minRating - 2) && leagues.Contains(c.Int("leagueId"))) || namedIds.Contains(c.ResourceId)))
            .Select(c => c.ResourceId).Distinct().ToList();
        var natives = pool.ToDictionary(id => id, id => rt.Fut.Native.PlayerItem(rt.Fut.Items.BuildPlayer(id, 1_000_000, "club")));
        var cards = pool.ToDictionary(id => id, id => rt.Game.Players.Find(id)!);
        var byPosition = pool.GroupBy(id => model.Positions.IndexOf(cards[id].Position.ToUpperInvariant())).ToDictionary(g => g.Key, g => g.ToList());

        double Score(long[] squad)
        {
            var meta = squad.Select(id => cards[id]).ToList();
            double shortfall = 0;
            foreach (var rule in rules)
            {
                var a = rule.Attributes;
                shortfall += rule.Type switch
                {
                    "NATION_PLAYERS" => Math.Max(0, a.Int("min") - meta.Count(c => c.Int("nation") == a.Int("nationId"))) * 20,
                    "CLUB_PLAYERS" => Math.Max(0, a.Int("min") - meta.Count(c => c.Int("teamid") == a.Int("clubId"))) * 20,
                    "SAME_CLUB" => Math.Max(0, meta.GroupBy(c => c.Int("teamid")).Max(g => g.Count()) - a.Int("max")) * 20,
                    "RATING" => Math.Max(0, a.Int("min") - SbcSquadRating.CalculateSbcSquadRating(meta.Select(c => (int)c.Rating))) * 6,
                    "TOTW" => Math.Max(0, a.Int("min") - meta.Count(c => c.Rareflag == 3)) * 20,
                    "CHEMISTRY" => Math.Max(0, a.Int("min") - model.SquadChemistry(Formation, squad.Select(id => (JsonObject?)natives[id]).ToList(), null)!.Value),
                    _ => 0,
                };
            }
            shortfall += (squad.Length - meta.Select(c => c.IntOr("assetId", 0, 0)).Distinct().Count()) * 30;
            return shortfall;
        }

        var random = new Random(challenge.Id);
        List<long> Options(int slot) => byPosition.GetValueOrDefault(slots[slot]) is { Count: > 0 } exact && random.NextDouble() < 0.85 ? exact : pool;
        for (var restart = 0; restart < 12; restart++)
        {
            var squad = Enumerable.Range(0, slots.Count).Select(slot => Options(slot)).Select(options => options[random.Next(options.Count)]).ToArray();
            var score = Score(squad);
            var temperature = 8.0;
            for (var step = 0; step < 60_000 && score > 0; step++)
            {
                var slot = random.Next(slots.Count);
                var options = Options(slot);
                var candidate = (long[])squad.Clone();
                candidate[slot] = random.NextDouble() < 0.35 && named.Count > 0 ? named[random.Next(named.Count)].ResourceId : options[random.Next(options.Count)];
                if (!cards.ContainsKey(candidate[slot])) continue;
                var next = Score(candidate);
                if (next <= score || random.NextDouble() < Math.Exp((score - next) / temperature))
                {
                    squad = candidate;
                    score = next;
                }
                temperature = Math.Max(0.05, temperature * 0.9997);
            }
            if (score == 0) return squad.ToList();
        }
        throw new InvalidOperationException($"no squad meeting {challenge.Key} was found in the FIFA 21 catalogue");
    }
}
