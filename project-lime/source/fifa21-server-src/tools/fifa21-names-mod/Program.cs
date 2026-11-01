using System.Data;
using System.Text.Json.Nodes;
using FifaLibrary;
using FrostySdk;
using FrostySdk.Frostbite;
using FrostySdk.Interfaces;
using FrostySdk.Managers;

// Usage: Aurora21-NamesMod dump <game dir> <player id,...>
//        Aurora21-NamesMod build <game dir> <names.json> <output dir>   (names.json: [{"playerid":..., "name":"Khatib"}])
var mode = args[0];
var game = Path.GetFullPath(args[1]);
var rest = args.Skip(2).Select(a => mode == "dump" ? a : Path.GetFullPath(a)).ToArray();
Directory.SetCurrentDirectory(AppContext.BaseDirectory);   // FMT resolves its SDK relative to the working directory
if (!new CacheManager().LoadData("FIFA21", game, new Logger(), false, false)) throw new InvalidDataException("Native asset index failed");
if (!TypeLibrary.Initialize(true)) throw new InvalidDataException("FIFA21 SDK could not be loaded.");
foreach (var entry in AssetManager.Instance.EnumerateEbx().Where(e => e.Name == "core/chunkfiles/chunkfilecollector" && string.IsNullOrWhiteSpace(e.Type)))
    entry.Type = "ChunkFileCollector";
var dbEntry = AssetManager.Instance.GetCustomAssetEntry("legacy", "data/db/fifa_ng_db.db");
var metaEntry = AssetManager.Instance.GetCustomAssetEntry("legacy", "data/db/fifa_ng_db-meta.xml");
var source = Read(AssetManager.Instance.GetCustomAsset("legacy", dbEntry));
var meta = Read(AssetManager.Instance.GetCustomAsset("legacy", metaEntry));
using var db = new DbFile(new MemoryStream(source.ToArray()), new MemoryStream(meta));
DataTable Table(DbFile file, string name) => file.GetTables().Single(t => t.ToString() == name).ConvertToDataTable();

if (mode == "list")
{
    foreach (var e in AssetManager.Instance.EnumerateCustomAssets("legacy").Where(e => e.Name.Contains("/db/") || e.Name.EndsWith(".db") || e.Name.Contains("squad") || e.Name.Contains("roster")))
        Console.WriteLine(e.Name + " " + e.Size);
    return;
}
if (mode == "noop")
{
    using var outStream = new MemoryStream();
    var w0 = new DbWriter(outStream, db.Platform);
    db.SaveDb(w0); db.ComputeAllCrc(new DbReader(outStream, db.Platform), w0);
    var bytes = outStream.ToArray();
    Console.WriteLine($"source {source.Length} saved {bytes.Length} identical {source.AsSpan().SequenceEqual(bytes)}");
    using var re = new DbFile(new MemoryStream(bytes), new MemoryStream(meta));
    foreach (var t in db.GetTables())
    {
        var a = t.ConvertToDataTable(); var b = Table(re, t.ToString());
        var diff = a.Rows.Count != b.Rows.Count ? -1 : Enumerable.Range(0, a.Rows.Count).Count(i => !a.Rows[i].ItemArray.SequenceEqual(b.Rows[i].ItemArray));
        if (diff != 0) Console.WriteLine($"  {t}: {diff} rows differ of {a.Rows.Count}");
    }
    var first = Enumerable.Range(0, Math.Min(source.Length, bytes.Length)).FirstOrDefault(i => source[i] != bytes[i], -1);
    Console.WriteLine("first differing byte " + first);
    return;
}
if (mode == "tables")
{
    foreach (var t in db.GetTables())
        Console.WriteLine($"cap {t}: records {t.NRecords} valid {t.NValidRecords} size {t.TableDescriptor.RecordSize}");
    foreach (var t in db.GetTables().Where(t => t.ToString() is "playernames" or "dcplayernames" or "editedplayernames" or "players"))
    {
        var dt = t.ConvertToDataTable();
        var ids = dt.Rows.Cast<DataRow>().Select(r => Convert.ToInt64(r["nameid"])).DefaultIfEmpty(0).ToList();
        Console.WriteLine($"{t}: rows {dt.Rows.Count} ids {ids.Min()}..{ids.Max()} fields " + string.Join(", ",
            t.TableDescriptor.FieldDescriptors.Select(f => $"{f.FieldName}:{f.FieldType}:{f.Depth}:{f.RangeLow}")));
        foreach (var r in dt.Rows.Cast<DataRow>().Take(3)) Console.WriteLine("   " + string.Join(" | ", r.ItemArray));
    }
    return;
}
if (mode == "dump")
{
    Console.WriteLine("TABLES " + string.Join(", ", db.GetTables().Select(t => t.ToString()).Where(n => n.Contains("name") || n == "players")));
    var dumpPlayers = Table(db, "players"); var dumpNames = Table(db, "playernames");
    Console.WriteLine("players: " + string.Join(",", dumpPlayers.Columns.Cast<DataColumn>().Select(c => c.ColumnName).Where(c => c.Contains("name") || c == "playerid")));
    Console.WriteLine("playernames: " + string.Join(",", dumpNames.Columns.Cast<DataColumn>().Select(c => c.ColumnName)) + " rows " + dumpNames.Rows.Count
        + " maxid " + dumpNames.Rows.Cast<DataRow>().Max(r => Convert.ToInt64(r["nameid"])));
    var byId = dumpNames.Rows.Cast<DataRow>().ToDictionary(r => Convert.ToInt64(r["nameid"]), r => r["name"]);
    foreach (var id in rest[0].Split(',').Select(long.Parse))
    {
        var row = dumpPlayers.Rows.Cast<DataRow>().FirstOrDefault(r => Convert.ToInt64(r["playerid"]) == id);
        if (row is null) { Console.WriteLine($"{id}: not in players"); continue; }
        string N(string c) { var v = Convert.ToInt64(row[c]); return $"{c}={v}:'{(byId.TryGetValue(v, out var s) ? s : "?")}'"; }
        Console.WriteLine($"{id}: {N("firstnameid")} {N("lastnameid")} {N("commonnameid")} {N("playerjerseynameid")}");
    }
    return;
}
if (mode is "compile" or "verify")
{
    // compile <game dir> <fbmod> <expected fifa_ng_db.db> <work dir>: the leaderboard tool's recipe (CompiledMod.cs).
    // The compiler reads Data/Patch through junctions and writes independent copies under ModData.
    if (System.Diagnostics.Process.GetProcessesByName("FIFA21").Length != 0) throw new InvalidOperationException("Close FIFA 21 first.");
    var staging = Path.Combine(rest[2], "compiler");
    var basePath = typeof(FileSystem).GetField("basePath", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    var compiled = Path.Combine(staging, "ModData");
    if (mode == "compile") {
    if (Directory.Exists(staging)) throw new InvalidDataException("Compiler directory already exists: " + staging);
    Directory.CreateDirectory(staging);
    foreach (var folder in new[] { "Data", "Patch" })
    {
        var start = new System.Diagnostics.ProcessStartInfo("cmd.exe") { UseShellExecute = false, CreateNoWindow = true };
        foreach (var arg in new[] { "/c", "mklink", "/J", Path.Combine(staging, folder), Path.Combine(game, folder) }) start.ArgumentList.Add(arg);
        using var child = System.Diagnostics.Process.Start(start)!;
        child.WaitForExit();
        if (child.ExitCode != 0) throw new IOException("Could not create source junction: " + folder);
    }
    File.Copy(Path.Combine(game, "FIFA21.exe"), Path.Combine(staging, "FIFA21.exe"));
    basePath.SetValue(FileSystem.Instance, staging.TrimEnd('\\') + "\\");
    var executor = new ModdingSupport.ModExecutor { fs = FileSystem.Instance };
    if (!await executor.BuildModData(new Logger(), rest[0])) throw new InvalidDataException("FIFA21 mod compilation failed.");
    foreach (var folder in new[] { "Data", "Patch" }) Directory.Delete(Path.Combine(staging, folder));   // junctions only
    File.Copy(Path.Combine(game, "FIFA21.exe"), Path.Combine(compiled, "FIFA21.exe"));
    }
    basePath.SetValue(FileSystem.Instance, compiled.TrimEnd('\\') + "\\");
    typeof(FileSystem).GetField("cacheName", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .SetValue(FileSystem.Instance, "AntiRevival-names");
    FileSystem.Instance.ResetManifest();
    if (!new CacheManager().LoadData("FIFA21", compiled, new Logger(), false, false)) throw new InvalidDataException("Compiled asset index failed.");
    if (!TypeLibrary.Initialize(true)) throw new InvalidDataException("Compiled asset SDK could not be loaded.");
    foreach (var e in AssetManager.Instance.EnumerateEbx().Where(e => e.Name == "core/chunkfiles/chunkfilecollector" && string.IsNullOrWhiteSpace(e.Type)))
        e.Type = "ChunkFileCollector";
    var built = Read(AssetManager.Instance.GetCustomAsset("legacy", AssetManager.Instance.GetCustomAssetEntry("legacy", "data/db/fifa_ng_db.db")));
    if (!built.AsSpan().SequenceEqual(File.ReadAllBytes(rest[1]))) throw new InvalidDataException("Compiled fifa_ng_db.db differs from the built one.");
    Console.WriteLine("COMPILED " + compiled + " (fifa_ng_db.db verified)");
    return;
}
if (mode == "identity")
{
    // identity <game dir> <output dir>: the unchanged database as a mod, to test the FMT pipeline alone in game.
    Directory.CreateDirectory(rest[0]);
    File.WriteAllBytes(Path.Combine(rest[0], "fifa_ng_db.db"), source);
    AssetManager.Instance.ModifyCustomAsset("legacy", dbEntry.Name, source.ToArray());
    using (var file = File.Create(Path.Combine(rest[0], "antirevival-names.fbmod")))
    using (var modWriter = new FrostbiteModWriter(file, new ModSettings { Title = "identity", Author = "AntiRevival", Category = "Gameplay", Version = "1" })) modWriter.WriteProject();
    Console.WriteLine("IDENTITY fbmod written");
    return;
}
if (mode != "build") throw new ArgumentException("unknown mode");
var wanted = JsonNode.Parse(File.ReadAllText(rest[0]))!.AsArray().Select(n => (Id: n!["playerid"]!.GetValue<long>(),
    Name: n["name"]!.GetValue<string>(), First: n["first"]!.GetValue<string>(),
    Source: n["source"]?.GetValue<long>() ?? n["playerid"]!.GetValue<long>())).ToList();   // source: template row when the stand-in is missing
var output = rest[1];
// rest[2]: every asset id FUT uses (players.json); those rows are never taken.
var futIds = File.ReadAllLines(rest[2]).Where(l => l.Length > 0).Select(long.Parse).ToHashSet();
Directory.CreateDirectory(output);
var playersTable = db.GetTables().Single(t => t.ToString() == "players");
var dcTable = db.GetTables().Single(t => t.ToString() == "dcplayernames");
var players = playersTable.ConvertToDataTable();
var dc = dcTable.ConvertToDataTable();
var origPlayers = players.Copy(); var origDc = dc.Copy();
var nameCols = new[] { "firstnameid", "lastnameid", "commonnameid", "playerjerseynameid" };
var referenced = players.Rows.Cast<DataRow>().SelectMany(r => nameCols.Select(c => Convert.ToInt64(r[c]))).ToHashSet();
var free = dc.Rows.Cast<DataRow>().Where(r => !referenced.Contains(Convert.ToInt64(r["nameid"]))).ToList();
// A name the game already has (playernames, dcplayernames; exact text) is reused; only the others take free dc rows.
var nameIds = new Dictionary<string, long>(StringComparer.Ordinal);
foreach (var r in Table(db, "playernames").Rows.Cast<DataRow>().Concat(dc.Rows.Cast<DataRow>().Where(r => referenced.Contains(Convert.ToInt64(r["nameid"])))))
    nameIds.TryAdd((string)r["name"], Convert.ToInt64(r["nameid"]));
var distinct = wanted.SelectMany(w => new[] { w.Name, w.First }).Distinct().Where(n => !nameIds.ContainsKey(n)).ToList();
if (free.Count < distinct.Count) throw new InvalidDataException($"only {free.Count} free dcplayernames rows for {distinct.Count} names");
for (var i = 0; i < distinct.Count; i++) { free[i]["name"] = distinct[i]; nameIds[distinct[i]] = Convert.ToInt64(free[i]["nameid"]); }
// Each added Icon gets its OWN row: a player no team lists and no FUT card uses takes a copy of the Icon's stand-in
// (attributes, head, body) with the Icon's names. The stand-in (a real player) is left exactly as it is.
// Owner (2026-10-29): use useless bronze players. Donors = the lowest-rated players no FUT card uses, free agents
// (team 111592 "NG - FA" only) first; they become the Icons everywhere, which the owner accepted.
const long FreeAgents = 111592;
var teamsOf = Table(db, "teamplayerlinks").Rows.Cast<DataRow>().GroupBy(r => Convert.ToInt64(r["playerid"]))
    .ToDictionary(g => g.Key, g => g.Select(r => Convert.ToInt64(r["teamid"])).ToList());
var rowById = players.Rows.Cast<DataRow>().ToDictionary(r => Convert.ToInt64(r["playerid"]));
var standIns = wanted.Select(w => w.Id).ToHashSet();
var donors = rowById.Keys.Where(id => !futIds.Contains(id) && !standIns.Contains(id) && Convert.ToInt32(rowById[id]["overallrating"]) >= 45)   // under 45: VOLTA/story placeholders
    .OrderBy(id => teamsOf.GetValueOrDefault(id, []).All(t => t == FreeAgents) ? 0 : 1)
    .ThenBy(id => Convert.ToInt32(rowById[id]["overallrating"])).ThenBy(id => id).Take(wanted.Count).ToList();
if (donors.Count < wanted.Count) throw new InvalidDataException("not enough donor rows");
var report = new List<string>();
var map = new JsonArray();
var target = new Dictionary<long, (string Name, string First)>();
for (var i = 0; i < wanted.Count; i++)
{
    var (id, name, first, from) = wanted[i];
    var src = rowById.GetValueOrDefault(from) ?? throw new InvalidDataException($"player {from} not in the FIFA 21 database");
    var row = rowById[donors[i]];
    var was = $"rated {row["overallrating"]}, teams {string.Join("/", teamsOf.GetValueOrDefault(donors[i], []))}";
    foreach (DataColumn c in players.Columns)
        if (c.ColumnName != "playerid") row[c.ColumnName] = src[c.ColumnName];
    row["firstnameid"] = nameIds[first]; row["lastnameid"] = nameIds[name];
    row["commonnameid"] = nameIds[name]; row["playerjerseynameid"] = nameIds[name];
    target[donors[i]] = (name, first);
    map.Add(new JsonObject { ["standIn"] = id, ["playerid"] = donors[i], ["name"] = name, ["firstName"] = first });
    report.Add($"{name}: row {donors[i]} (was {was}) = copy of {from}, names {first} / {name}");
}
playersTable.ConvertFromDataTable(players);
dcTable.ConvertFromDataTable(dc);
using var saved = new MemoryStream();
db.SaveDb(new DbWriter(saved, db.Platform));
var rebuilt = saved.ToArray();
if (rebuilt.Length != source.Length) throw new InvalidDataException("table sizes changed");
// Table regions: the offsets SaveDb wrote are those of the original layout (same sizes).
var offsets = (uint[])typeof(DbFile).GetField("m_TableOffset", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.GetValue(db)!;
var tables = db.GetTables().ToList();
long tablesBase = db.SignaturePosition + 8 + 4 + 4 + 4 + 4 + tables.Count * 8 + 4;   // signature, length, ?, nTables, crc, (name, offset) each, crc
var bounds = offsets.Select((o, i) => (Start: tablesBase + o, Index: i)).OrderBy(x => x.Start).ToList();
var result = (byte[])source.Clone();
foreach (var name in new[] { "players", "dcplayernames" })
{
    var index = tables.FindIndex(t => t.ToString() == name);
    var pos = bounds.FindIndex(b => b.Index == index);
    var start = bounds[pos].Start; var end = pos + 1 < bounds.Count ? bounds[pos + 1].Start : source.Length;
    Array.Copy(rebuilt, start, result, start, end - start);
}
using (var patched = new MemoryStream(result)) db.ComputeAllCrc(new DbReader(patched, db.Platform), new DbWriter(patched, db.Platform));
// Verify: every table other than the two decodes exactly as the original; those two differ only as intended.
using var original = new DbFile(new MemoryStream(source), new MemoryStream(meta));
using var check = new DbFile(new MemoryStream(result), new MemoryStream(meta));
foreach (var t in original.GetTables().Where(t => t.ToString() is not ("players" or "dcplayernames")))
{
    var a = t.ConvertToDataTable(); var b = Table(check, t.ToString());
    if (a.Rows.Count != b.Rows.Count || Enumerable.Range(0, a.Rows.Count).Any(i => !a.Rows[i].ItemArray.SequenceEqual(b.Rows[i].ItemArray)))
        throw new InvalidDataException("unrelated table changed: " + t);
}
var afterPlayers = Table(check, "players"); var afterDc = Table(check, "dcplayernames");
var dcName = afterDc.Rows.Cast<DataRow>().ToDictionary(r => Convert.ToInt64(r["nameid"]), r => (string)r["name"]);
foreach (DataRow r in Table(check, "playernames").Rows) dcName.TryAdd(Convert.ToInt64(r["nameid"]), (string)r["name"]);   // reused names
for (var i = 0; i < afterPlayers.Rows.Count; i++)
{
    var before = origPlayers.Rows[i]; var after = afterPlayers.Rows[i]; var pid = Convert.ToInt64(after["playerid"]);
    if (!target.TryGetValue(pid, out var want))
    {
        if (!before.ItemArray.SequenceEqual(after.ItemArray)) throw new InvalidDataException($"unrelated change: player {pid}");
        continue;
    }
    if (dcName[Convert.ToInt64(after["commonnameid"])] != want.Name || dcName[Convert.ToInt64(after["firstnameid"])] != want.First)
        throw new InvalidDataException($"player {pid}: wrong names");
}
var changedDc = Enumerable.Range(0, afterDc.Rows.Count).Count(i => !origDc.Rows[i].ItemArray.SequenceEqual(afterDc.Rows[i].ItemArray));
if (changedDc != distinct.Count) throw new InvalidDataException($"dcplayernames: {changedDc} rows changed");
File.WriteAllBytes(Path.Combine(output, "fifa_ng_db.db"), result);
File.WriteAllLines(Path.Combine(output, "names-report.txt"), report);
File.WriteAllText(Path.Combine(output, "icon-players.json"), map.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
AssetManager.Instance.ModifyCustomAsset("legacy", dbEntry.Name, result);
var settings = new ModSettings { Title = "AntiRevival player names", Author = "AntiRevival", Category = "Gameplay", Version = "1",
    Description = "Custom Icons and design cards show their own players' names." };
using (var file = File.Create(Path.Combine(output, "antirevival-names.fbmod")))
using (var modWriter = new FrostbiteModWriter(file, settings)) modWriter.WriteProject();
Console.WriteLine($"NAMES-MOD {wanted.Count} Icons have their own rows; stand-ins and all other tables unchanged");

static byte[] Read(Stream s) { using var m = new MemoryStream(); s.CopyTo(m); return m.ToArray(); }
sealed class Logger : ILogger
{
    public void Log(string text, params object[] values) { }
    public void LogWarning(string text, params object[] values) => Console.WriteLine(text);
    public void LogError(string text, params object[] values) => Console.WriteLine(text);
}
