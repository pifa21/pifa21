# Couch Play (offline House Rules) squad contract: decoded from CardsDLL_Win64_retail.dll

All addresses are RVAs in `C:\Program Files\EA Games\FIFA 21\CardsDLL_Win64_retail.dll` (image base 0x180000000).
The DLL has no RTTI. Disassembled with capstone 5.0.7 and pefile during the 2026-10-28/29 hosted test session. Findings below are
observed in the disassembly unless marked otherwise; none has been confirmed in game yet.

## How FIFA reads FUT JSON (observed)
- The reader is a token stream. `0x232c10` = Next(); token codes: 0xa = end object, 0xb = key, 0xd = end array,
  6 = null. `0x231e30` reads an int, `0x232250` reads a string, `0x327010` skips a value.
- Field names are not referenced by code. `0x37ab00` builds an RB tree at startup: for n in 0..0x587 it FNV-1
  hashes (basis 0x811c9dc5) the string at pointer table `0x44aac0 + 8n` and stores id n. Parsers hash the JSON
  key, look it up (`0x37acd0`) and switch on the id. Unknown key = 0x589, skipped.
- Calibration: the Squad Battles hub reply (a bare JSON object the server already sends and FIFA accepts) does
  two Next() calls before its key loop (`0x2f866b`, `0x2f8677`).

## Request 1: `GET /ut/game/fifa21/houserules/user/squads/offline/lite?categoryNames=COMMUNITY,TOTW,FIFA&nations=<id>,<id>…`
- URL built in `0x34fa50` from up to 10 nation ids; reply type `RS4:FutGetHouseRulesPartialSquadsServerResponse`
  (factory `0x34f800`, vtable `0x48e7c8`, parser = slot 1 `0x34fcb0`, 30 s timeout).
- Three Next() before the element loop, then end-array check, so the body is a **top-level JSON array**:

```json
[ { "category": "COMMUNITY" | "TOTW" | "FIFA",        // id 0xa2, string; parser compares with "TOTW"
    "nationId": 14,                                      // id 0x2d4, int
    "leagues": [                                         // id 0x268, array; element parser 0x336b10
      { "leagueId": 13,                                  // id 0x269, int
        "squads": [                                      // id 0x458, array; element 0x336810 -> 0x3365d0
          { "squadId": 1,        // 0x46c int
            "squadName": "…",    // 0x46d string, buffer 0x21 (32 chars)
            "clubAbbr": "…",     // 0xca  string, buffer 5 (4 chars)
            "rating": 80,        // 0x3c0 int
            "attRating": 80,     // 0x36  int
            "midRating": 80,     // 0x2be int
            "defRating": 80,     // 0x122 int
            "chemistry": 100,    // 0xba  int
            "badgeId": 0,        // 0x6a  int
            "estDate": 0 } ] } ] } ]   // 0x194 int
```
- `0x336810` also formats `TeamName_Abbr15_%d` after parsing a squad (team-name localisation; argument not yet traced).

## Request 2: `GET /ut/game/fifa21/houserules/user/squads/offline?categoryName=<cat>&squadIds=<id>`
- Reply type `RS4:FutGetOfflineSquadServerResponse` (factory `0x2c2240`, vtable `0x4865e8`, parser `0x2c2900`).
- Branch on the current FE game mode (`[mgr+0x318]()`): 1005 or 1007 -> one Next() more then the general squad
  parser `0x3248e0` (two Next() total, the same as Squad Battles' `FutGetSquadBattleSquadServerResponse` at
  `0x2fa3c0`) = **a bare squad object**. Otherwise three Next() then a loop = a top-level array of squads.
- Mode 1007 is `fefifa::FUTOfflineHouseRules` (`0xc7e30`), 1005 is `fefifa::FUTOnlineHouseRules` (`0xc8200`).
  Couch Play is offline House Rules, so **Couch Play gets a bare squad object**, the same shape as the server's
  Squad Battles opponent squad (`Resources/Templates/squad-battles/opponent-squad.json`, played live 2026-10-28).
- `0x3248e0` is shared by Squad Battles squads, SBC challenges, Draft auto-choice and set types.

## Unconfirmed
- What `estDate`, `badgeId` and `nationId` values FIFA displays for each category, and how `FIFA` squads map to
  real teams (`TeamName_Abbr15_%d`).
- The FRIENDS category uses `/houserules/user/friends/club/info?personaIdList=` (not implemented here).
- Whether FIFA accepts these replies in game: the server routes are tested against the decoded shapes only.
  Before them, selecting Couch Play froze the game (hosted test, 2026-10-28).

## Server implementation
- Routes: `SquadBattlesRoutes.CouchSquadsAsync`; service: `SquadBattlesService.CouchPlay.cs`; templates:
  `Resources/Templates/friendlies/couch-squad-{category,league,summary}.json`.
- COMMUNITY is this week's Squad Battles set (the hub's tiles), and a chosen squad is the same document as
  `sqbt/user/opponentsquad/{id}`. TOTW is every archived Team of the Week up to the current one, newest first,
  and a chosen squad is the `featuredsquad/{id}?featureConsumerId=sqbttotw` document. FIFA (real club) squads
  are not offered. Each category has one league (leagueId 0) and echoes the first requested nation;
  attRating, midRating and defRating repeat the overall rating.
- An unknown category or squad id gets a 404. Tests: `CouchPlaySquadsTests`.
