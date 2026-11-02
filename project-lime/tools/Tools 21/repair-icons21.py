"""Repairs a FIFA 21 host whose 45 added Custom Icons are still on the separate Icon players of 3.0.40 / 3.1.x (migration 202)
after migration 203 (owner, 2026-10-31: a guest's club was refused, "squad player ... definition does not declare
footballer ..."). 203 recognised only 3.0.40's rows; this puts every Icon card back on its stand-in (asset) and on the
footballer of the card it is built on, whatever rows 202 used. Squads, Draft runs and items follow; a squad that also
holds the stand-in player keeps that player and drops the Icon's slot (the Icon card stays in the club).

Run on the HOST PC with the launcher closed:  AntiRevival Repair Icons 21.cmd   (backs up the club database first;
--check only reports). Uses the installed Anti Revival runtime's own Python, database helper and server program.
"""
import json, os, shutil, subprocess, sys, time
from pathlib import Path

ICONS = [   # (Icon card resource id, stand-in asset id, resource id of the card it is built on)
    (251892636, 234396, 234396),
    (251866836, 242019, 242019),
    (251882570, 224330, 224330),
    (251847836, 189596, 189596),
    (251835884, 177644, 177644),
    (251902930, 244690, 244690),
    (251889780, 231540, 231540),
    (251875378, 217138, 217138),
    (251851598, 193358, 193358),
    (251891319, 233079, 233079),
    (251873767, 215527, 215527),
    (251878230, 219990, 16997206),
    (251895869, 237629, 17014845),
    (251876863, 218623, 16995839),
    (251909543, 251303, 17028519),
    (251862732, 204492, 204492),
    (251882824, 224584, 17001800),
    (251835923, 177683, 177683),
    (251847355, 189115, 16966331),
    (251839965, 181725, 181725),
    (251850881, 192641, 192641),
    (235048421, 167397, 167397),
    (251849211, 190971, 190971),
    (251868690, 210450, 210450),
    (251886333, 228093, 228093),
    (251790980, 132740, 33687172),
    (251900186, 241946, 241946),
    (251828837, 170597, 170597),
    (251864206, 205966, 16983182),
    (251892611, 234371, 17011587),
    (251900147, 241907, 241907),
    (251887828, 229588, 229588),
    (251833332, 175092, 175092),
    (251913774, 255534, 255534),
    (251868499, 210259, 210259),
    (251901812, 243572, 243572),
    (251913351, 255111, 255111),
    (251856539, 198299, 198299),
    (251899736, 241496, 241496),
    (251880703, 222463, 222463),
    (251897258, 239018, 239018),
    (251857379, 199139, 199139),
    (251902501, 244261, 244261),
    (251854312, 196072, 196072),
    (251852260, 194020, 194020)
]

local = Path(os.environ["LOCALAPPDATA"]) / "AntiRevival"
active = json.loads((local / "LocalFUT" / "components" / "active.json").read_text(encoding="utf-8"))
runtime = local / "LocalFUT" / "components" / active["directory"]
host = Path(os.environ.get("AR21_HOST_HOME") or local / "FIFA21Online" / "host")
server = runtime / "fifa21-online" / "AntiRevival21-UltimateTeam-Server.exe"
sys.path.insert(0, str(runtime / "fifa20-online"))
from antirevival20.data import pg  # noqa: E402

check = "--check" in sys.argv
running = subprocess.run(["tasklist", "/FI", "IMAGENAME eq AntiRevival21-UltimateTeam-Server.exe"], capture_output=True, text=True).stdout
if "AntiRevival21-UltimateTeam-Server.exe" in running:
    sys.exit("The FIFA 21 host is running. Close the Anti Revival Launcher (Stop & Restore) and run this again.")
env = dict(os.environ, ULTIMATETEAM_RUNTIME_ROOT=str(host / "runtime"), ULTIMATETEAM21_USER_CONFIG_ROOT=str(host / "config"),
           ULTIMATETEAM_POSTGRES_ROOT=str(runtime / "fifa21-online" / "postgres"))
data = host / "runtime" / "postgres"
if not check:
    backup = host.parent / f"host-postgres-before-icon-repair-{time.strftime('%Y%m%d-%H%M%S')}"
    shutil.copytree(data, backup)
    print(f"Backup of the club database: {backup}")
started = json.loads(subprocess.run([str(server), "postgres", "start"], env=env, capture_output=True, text=True, check=True).stdout.strip().splitlines()[-1])
try:
    conn = pg.connect(f"host=127.0.0.1 port={started['port']} dbname=ultimateteam user=ultimateteam "
                      f"password={(data / 'ultimateteam.password').read_text().strip()}")
    cur = conn.cursor()

    def q(sql, *args):
        cur.execute(sql, args)
        return cur.fetchall() if cur.description else []

    print("Database migration:", q("SELECT max(version) FROM ultimateteam.schema_migrations")[0][0])
    q("BEGIN")                    # one transaction: the repair commits whole or not at all
    q("CREATE TEMP TABLE icon_fix(resource_id bigint, stand_in bigint, base_resource bigint)")
    for row in ICONS:
        q("INSERT INTO icon_fix VALUES (?, ?, ?)", *row)
    q("""CREATE TEMP TABLE icon_moves AS
         SELECT d.definition_id, d.native_resource_id, p.footballer_id AS own_fid, bp.footballer_id AS base_fid
         FROM icon_fix i
         JOIN ultimateteam.item_definitions d ON d.family_id = 1 AND d.native_resource_id = i.resource_id
         JOIN ultimateteam.player_card_definitions p ON p.definition_id = d.definition_id
         JOIN ultimateteam.item_definitions bd ON bd.family_id = 1 AND bd.native_resource_id = i.base_resource
         JOIN ultimateteam.player_card_definitions bp ON bp.definition_id = bd.definition_id
         WHERE bp.footballer_id <> p.footballer_id""")
    moves = q("SELECT native_resource_id, definition_id, own_fid, base_fid FROM icon_moves ORDER BY 1")
    assets = q("""SELECT count(*) FROM icon_fix i JOIN ultimateteam.item_definitions d
                  ON d.family_id = 1 AND d.native_resource_id = i.resource_id WHERE d.native_asset_id <> i.stand_in""")[0][0]
    print(f"Icons still on their own player: {len(moves)}; Icon cards on another face: {assets}")
    for m in moves:
        print("  Icon", m[0], "card", m[1], "footballer", m[2], "->", m[3])
    if check or (not moves and not assets):
        print("Nothing to repair." if not moves and not assets else "Check only: nothing was changed.")
        conn.rollback()
    else:
        q("SET CONSTRAINTS ALL DEFERRED")
        q("SELECT set_config('ultimateteam.content_publish', 'on', true)")
        dropped = q("""SELECT s.id FROM ultimateteam.squad_players s JOIN icon_moves m ON s.footballer_id = m.own_fid
                       WHERE EXISTS (SELECT 1 FROM ultimateteam.squad_players b WHERE b.squad_id = s.squad_id AND b.footballer_id = m.base_fid)""")
        for (sid,) in dropped:
            q("DELETE FROM ultimateteam.squad_tactic_instructions WHERE squad_player_id = ?", sid)
            q("DELETE FROM ultimateteam.squad_roles WHERE squad_player_id = ?", sid)
            q("DELETE FROM ultimateteam.squad_players WHERE id = ?", sid)
        q("""DELETE FROM ultimateteam.draft_seen_footballers s USING icon_moves m WHERE s.footballer_id = m.own_fid
             AND EXISTS (SELECT 1 FROM ultimateteam.draft_seen_footballers b WHERE b.run_id = s.run_id AND b.footballer_id = m.base_fid)""")
        for table in ("draft_seen_footballers", "draft_picks", "draft_choices", "squad_players"):
            q(f"UPDATE ultimateteam.{table} s SET footballer_id = m.base_fid FROM icon_moves m WHERE s.footballer_id = m.own_fid")
        q("UPDATE ultimateteam.player_card_definitions p SET footballer_id = m.base_fid FROM icon_moves m WHERE p.definition_id = m.definition_id")
        q("""UPDATE ultimateteam.item_definitions d SET native_asset_id = i.stand_in FROM icon_fix i
             WHERE d.family_id = 1 AND d.native_resource_id = i.resource_id AND d.native_asset_id <> i.stand_in""")
        q("DELETE FROM ultimateteam.content_rules WHERE file = 'cards' AND path->>0 = 'addedIconRows'")
        q("SELECT set_config('ultimateteam.content_publish', '', true)")
        conn.commit()
        print(f"Repaired {len(moves)} Icon(s); {len(dropped)} squad slot(s) that also held the stand-in were emptied.")
        print("Start Host & Play again; guests can now load their clubs.")
finally:
    subprocess.run([str(server), "postgres", "stop"], env=env, capture_output=True)
