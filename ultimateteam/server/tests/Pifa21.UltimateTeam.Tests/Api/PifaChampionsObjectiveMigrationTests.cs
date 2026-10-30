using Pifa21.UltimateTeam.Core.Data;
using Npgsql;
using Xunit;

namespace Pifa21.UltimateTeam.Tests.Api;

/// <summary>
/// Migration 181 renames "FUT Champions" to "PIFA Champions" in a database whose objective copy predates the rename,
/// through the server's own upgrade, keeping operator edits around the phrase; a second upgrade changes nothing.
/// </summary>
public sealed class PifaChampionsObjectiveMigrationTests
{
    [Fact]
    public async Task ExistingObjectiveCopyIsRenamedWithoutDiscardingOperatorEdits()
    {
        using var rt = TestRuntime.Create(marketTarget: 0);
        // A database from before the rename: the old phrase, one operator edit beside it, and 181 not yet applied.
        rt.Game.InUnit(async work =>
        {
            await work.ExecuteAsync("""
                SELECT set_config('ultimateteam.content_publish','on',true);
                UPDATE ultimateteam.content_rules
                SET value=to_jsonb(replace(value #>> '{}', 'PIFA Champions', 'FUT Champions'))
                WHERE file='objectives' AND jsonb_typeof(value)='string'
                  AND strpos(value #>> '{}', 'PIFA Champions') > 0;
                UPDATE ultimateteam.content_rules
                SET value=to_jsonb((value #>> '{}') || ' Operator edit')
                WHERE file='objectives' AND path->>-1='description'
                  AND strpos(value #>> '{}', 'FUT Champions') > 0
                  AND path=(SELECT path FROM ultimateteam.content_rules
                    WHERE file='objectives' AND path->>-1='description'
                      AND strpos(value #>> '{}', 'FUT Champions') > 0
                    ORDER BY ordinal LIMIT 1);
                DELETE FROM ultimateteam.schema_migrations WHERE version>=181;
                """);
            return 0;
        });
        long OldPhrase() => rt.Game.InUnit(work => work.ScalarAsync<long>("""
            SELECT count(*) FROM ultimateteam.content_rules
            WHERE file='objectives' AND strpos(value #>> '{}', 'FUT Champions') > 0
            """));
        bool EditKept() => rt.Game.InUnit(work => work.ScalarAsync<bool>("""
            SELECT count(*)=1 FROM ultimateteam.content_rules
            WHERE file='objectives' AND path->>-1='description'
              AND (value #>> '{}') LIKE '%PIFA Champions% Operator edit'
            """));
        Assert.True(OldPhrase() > 1);

        await using var source = NpgsqlDataSource.Create(rt.ConnectionString);
        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(0, OldPhrase());
        Assert.True(EditKept());
        Assert.True(rt.Game.InUnit(work => work.ScalarAsync<bool>(
            "SELECT EXISTS(SELECT 1 FROM ultimateteam.schema_migrations WHERE version=181)")));

        await RelationalSchemaBootstrap.InstallForRuntimeAsync(source);
        Assert.Equal(0, OldPhrase());
        Assert.True(EditKept());
    }
}
