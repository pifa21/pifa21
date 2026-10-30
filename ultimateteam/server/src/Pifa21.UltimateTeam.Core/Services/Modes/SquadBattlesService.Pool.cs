using System.Text.Json.Nodes;
using Pifa21.UltimateTeam.Core.Catalog;
using Pifa21.UltimateTeam.Core.Data;
using Pifa21.UltimateTeam.Core.Helpers;
using Pifa21.UltimateTeam.Core.Helpers.Json;
using Pifa21.UltimateTeam.Core.Models;
using Pifa21.UltimateTeam.Core.Rules;
using Pifa21.UltimateTeam.Core.Services.Club;

namespace Pifa21.UltimateTeam.Core.Services.Modes;

/// <summary>One squad of the day's generated pool: the same for every club on its day.</summary>
public sealed record SquadBattlesPoolSquad(long Day, int Index, string Name, string Formation, string Theme, long Target, List<long> Players);

/// <summary>
/// The day's pool of generated Squad Battles opponents (squad_battles.json <c>pool</c>): what a set takes when the real clubs
/// cannot fill a slot, so each refresh brings new squads on a server with few clubs. See its _poolComment.
/// </summary>
public sealed partial class SquadBattlesService
{
    private SquadBattlesPoolRules Pool => Rules.Pool;

    /// <summary>
    /// A pool squad for a set slot: one of the bucket's third that no other slot of the set holds, one not faced this week
    /// when there is one; null when the pool is off.
    /// </summary>
    private int? PickPoolIndex(string bucket, long day, HashSet<long> taken, long[] faced, GameRandom random)
    {
        if (Pool.SquadsPerDay == 0)
        {
            return null;
        }
        var candidates = Pool.BucketIndexes(bucket).Where(index => !taken.Contains(SquadBattlesPoolRules.Key(day, index))).ToList();
        var fresh = candidates.Where(index => !faced.Contains(SquadBattlesPoolRules.Key(day, index))).ToList();
        var choices = fresh.Count > 0 ? fresh : candidates;
        return choices.Count == 0 ? null : random.Choice(choices);
    }

    /// <summary>
    /// Pool squad <paramref name="index"/> of <paramref name="day"/>, seeded by both: its target rating, name, formation (Draft's
    /// slot order, which is FIFA's own; the bench takes slotPositions 11-22) and theme, then its players. A league or nation theme
    /// takes an anchor card near the target and fills every slot it can from the anchor's league or nation.
    /// </summary>
    public SquadBattlesPoolSquad PoolSquad(long day, int index)
    {
        var random = GameRandom.Seeded("squad-battles-pool", day, index);
        var target = Pool.TargetRating(index);
        var formation = random.Choice(Pool.Formations);
        var draft = Game.Rules.Draft;
        List<List<string>> slots;
        if (draft.FormationPositions(formation) is { } starters && Game.Chemistry.Formations.ContainsKey(formation))
        {
            slots = starters.Select(position => draft.PositionAliases.GetValueOrDefault(position) ?? [position])
                .Concat(Rules.SlotPositions.Skip(starters.Count)).ToList();
        }
        else
        {
            (formation, slots) = (Rules.Formation, Rules.SlotPositions);
        }
        var theme = random.WeightedChoice(Pool.Themes, Pool.Themes.Select(entry => entry.Weight).ToList()).Name;
        Func<PlayerMeta, bool>? accepts = null;
        if (theme != "mixed")
        {
            var anchors = Game.Players.Entries
                .Where(entry => Generatable(entry.Key, entry.Value) && Math.Abs(entry.Value.Rating - target) <= Pool.AnchorRatingDistance)
                .Select(entry => entry.Value).ToList();
            if (anchors.Count == 0)
            {
                theme = "mixed";
            }
            else
            {
                var field = theme == "league" ? "leagueId" : "nation";
                var value = random.Choice(anchors).Int(field);
                accepts = meta => meta.Int(field) == value;
            }
        }
        var names = Pool.NameFirst.Distinct().SelectMany(first => Pool.NameSecond.Distinct().Select(second => $"{first} {second}")).ToList();
        var name = GameRandom.Seeded("squad-battles-pool-names", day).Sample(names, names.Count)[index % names.Count];
        return new SquadBattlesPoolSquad(day, index, name, formation, theme, target, PickPlayers(slots, target, random, accepts));
    }

    /// <summary>A pool squad's document for a hub slot, with its chemistry computed by FIFA's own model.</summary>
    private async ValueTask<JsonObject> PoolOpponentAsync(IUnitOfWork uow, long slot, SquadBattlesPoolSquad squad)
    {
        var view = await ClubPresentationView.LoadActivesAsync(uow, _fut.Club.CustomisationStates(), includeManager: true);
        var actives = (await _fut.Club.ActiveClubItemsAsync(uow, view))
            .Where(item => MatchItemStates.Contains(item.Text("itemState")))
            .ToList();
        var manager = _fut.Club.DefaultManager(view);
        var rating = StarterRating(squad.Players);
        // The estDate and chemistry are set by the caller and below; the document needs a value for each meanwhile.
        var document = OpponentDocument(slot, squad.Name, squad.Formation, squad.Players, 0, rating >= Rules.FiveStarFromRating ? 5 : 4,
            Rules.HomeAway.EstDateBase.ToString(System.Globalization.CultureInfo.InvariantCulture), actives, manager);
        var starters = Starters(document).Select(item => (JsonObject?)item).ToList();
        document["chemistry"] = Game.Chemistry.SquadChemistry(squad.Formation, starters, manager) ?? 0;
        return document;
    }
}
