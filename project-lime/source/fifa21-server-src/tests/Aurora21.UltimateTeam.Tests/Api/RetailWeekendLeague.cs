using Microsoft.Extensions.Logging;

namespace Aurora21.UltimateTeam.Tests.Api;

/// <summary>
/// A test runtime with retail FIFA 21's Weekend League: Friday 07:00 to Monday 07:00 UTC and entry for FUT Champions Points.
/// The bundled rules make FUT Champions open any time (weekendLeague.alwaysOpen, a week-long lengthSeconds; migration 192,
/// AntiRevivalChampionsAndPicksTests); these tests keep checking the retail schedule, entry, settlement and rewards
/// underneath it, which an operator gets back by switching alwaysOpen off and setting lengthSeconds to 259200.
/// </summary>
internal static class RetailWeekendLeague
{
    public static TestRuntime Create(ILoggerFactory? loggers = null, TimeProvider? time = null, Action<string>? prepareRoot = null,
        string? connectionString = null, int? marketTarget = null, bool initializeRelationalClub = false)
    {
        var rt = TestRuntime.Create(loggers: loggers, time: time, prepareRoot: prepareRoot, connectionString: connectionString,
            marketTarget: marketTarget, initializeRelationalClub: initializeRelationalClub);
        var rules = rt.Game.Rules.Seasons.WeekendLeague;
        rules.AlwaysOpen = false;
        rules.LengthSeconds = 259_200;
        return rt;
    }
}
