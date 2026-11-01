using Npgsql;
using Aurora21.UltimateTeam.Core.Data;
using Aurora21.UltimateTeam.Core.Rules;
using Xunit;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// Squad Battles' generated 4-4-2 follows FIFA's own f442 slot order, right side first (chemistry.json and Draft's formations;
/// migration 216). Before, the full-backs and wide midfielders were the other way round.
/// </summary>
public sealed class SquadBattlesFormationSidesTests
{
    [Fact]
    public void TheGeneratedFourFourTwoStartersFollowFifasSlotOrder()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        var rules = rt.Game.Rules;
        Assert.Equal("f442", rules.SquadBattles.Formation);
        var starters = rules.SquadBattles.SlotPositions.Take(rules.Club.Squad.Starters).Select(slot => slot[0]).ToList();
        Assert.Equal(rules.Draft.FormationPositions("f442"), starters);
        var chemistry = rt.Game.Chemistry;
        Assert.Equal(["GK", "RB", "RCB", "LCB", "LB", "RM", "RCM", "LCM", "LM", "RS", "LS"],
            chemistry.Formations["f442"].Select(position => chemistry.Positions[position]));
    }

    /// <summary>An upgraded database with the old default slots is swapped; one an operator edited is left as it is.</summary>
    [Fact]
    public async Task TheUpgradeSwapsOnlyTheOldDefaultSides()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        string Value(int slot, int index) => rt.Game.InUnit(work => work.ScalarAsync<string>(
            "SELECT value #>> '{}' FROM ultimateteam.content_rules WHERE file='squad_battles' AND path=@path::jsonb",
            ("path", $"[\"slotPositions\",{slot},{index}]")));
        // Puts back the old default sides (slot 5's second position as given, in JSON) and forgets migration 216.
        void Restore(string slotFiveSecond = "\"LW\"") => rt.Game.InUnit(work => work.ExecuteAsync($"""
            SELECT set_config('ultimateteam.content_publish','on',true);
            UPDATE ultimateteam.content_rules SET value = CASE path::text
                WHEN '["slotPositions", 1, 0]' THEN '"LB"' WHEN '["slotPositions", 1, 1]' THEN '"LWB"'
                WHEN '["slotPositions", 4, 0]' THEN '"RB"' WHEN '["slotPositions", 4, 1]' THEN '"RWB"'
                WHEN '["slotPositions", 5, 0]' THEN '"LM"' WHEN '["slotPositions", 5, 1]' THEN '{slotFiveSecond}'
                WHEN '["slotPositions", 8, 0]' THEN '"RM"' WHEN '["slotPositions", 8, 1]' THEN '"RW"' END::jsonb
            WHERE file = 'squad_battles' AND path::text IN ('["slotPositions", 1, 0]', '["slotPositions", 1, 1]', '["slotPositions", 4, 0]',
                '["slotPositions", 4, 1]', '["slotPositions", 5, 0]', '["slotPositions", 5, 1]', '["slotPositions", 8, 0]', '["slotPositions", 8, 1]');
            DELETE FROM ultimateteam.schema_migrations WHERE version >= 216;
            """));
        await using var source = NpgsqlDataSource.Create(rt.ConnectionString);

        Restore();
        Assert.Equal(("LB", "RB", "LM", "RM"), (Value(1, 0), Value(4, 0), Value(5, 0), Value(8, 0)));
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(("RB", "RWB", "LB", "LWB"), (Value(1, 0), Value(1, 1), Value(4, 0), Value(4, 1)));
        Assert.Equal(("RM", "RW", "LM", "LW"), (Value(5, 0), Value(5, 1), Value(8, 0), Value(8, 1)));

        // One of the eight edited by an operator: nothing moves.
        Restore("\"CF\"");
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(("LB", "RB", "LM", "CF", "RM"), (Value(1, 0), Value(4, 0), Value(5, 0), Value(5, 1), Value(8, 0)));
    }
}
