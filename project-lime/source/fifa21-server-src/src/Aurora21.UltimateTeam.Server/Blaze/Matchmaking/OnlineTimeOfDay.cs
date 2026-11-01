namespace Aurora21.UltimateTeam.Server.Blaze.Matchmaking;

/// <summary>
/// The time of day online FUT matches (Division Rivals, FUT Champions, online Friendlies) are played at: the match
/// handoff's <c>championsWeekendLeagueTimeOfDay</c>, in FIFA's own values (fifa_ng_db stadiums.timeofday1-4: 1 Day,
/// 3 Night; nearly every stadium lists both). CardsDLL reads it beside championsWeekendLeagueStadiumId (keys 0x495/0x496,
/// 0x1802b6513) into the match settings. The server sent 0, so every online match was played by day (owner, 2026-10-18).
/// Random alternates by the UTC hour: a FUT Champions create is read before the pairing, so both players' requests, seconds
/// apart, must get the same time without a game id. Kept in memory: the panel's <c>online.timeOfDay</c> changes it for the next match, and a restart
/// returns to blaze.json <c>online.timeOfDay</c>.
/// </summary>
public sealed class OnlineTimeOfDay
{
    public const long Day = 1;
    public const long Night = 3;
    public static readonly string[] Modes = ["day", "night", "random"];

    private string _mode;

    public OnlineTimeOfDay(string? initial = null) => _mode = Valid(initial ?? "random");

    public string Mode
    {
        get => Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, Valid(value));
    }

    /// <summary>The time of day a match starting now gets under the current mode.</summary>
    // shortcut: two Random creates either side of a full hour can differ; pair-time choice covers Rivals, WL creates take the hour.
    public long Now(DateTimeOffset? now = null) => Mode switch
    {
        "day" => Day,
        "night" => Night,
        _ => (now ?? DateTimeOffset.UtcNow).Hour % 2 == 0 ? Day : Night,
    };

    private static string Valid(string mode) => Modes.Contains(mode)
        ? mode
        : throw new ArgumentOutOfRangeException(nameof(mode), mode, "The time of day is day, night or random.");
}
