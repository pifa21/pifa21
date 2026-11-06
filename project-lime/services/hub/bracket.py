"""Tournament structure for the Anti Grind hub (owner, 2026-11-06): fixtures for each format, group/league tables and
knockout progression. Pure functions on plain dicts, so the store can run them inside one transaction and tests can
check them without a database.

Formats
  knockout1        single-match knockout (byes when the team count is not a power of two)
  knockout2        two-match knockout (home and away legs, aggregate score)
  groups_knockout  round-robin groups, then a single-match knockout of the qualifiers
  league           round robin (``legs`` 1 or 2), table decides the winner

A fixture is a dict: stage ('knockout' | 'group' | 'league'), round (1..), slot (position in the round), leg (1 | 2),
group_name, home, away (team ids; None = not known yet), label. Knockout winners move on to round+1, slot//2.
"""
import random

POINTS_WIN, POINTS_DRAW = 3, 1


def knockout_size(n):
    size = 1
    while size < n:
        size *= 2
    return size


def round_label(teams_in_round):
    return {2: "Final", 4: "Semi-final", 8: "Quarter-final"}.get(teams_in_round, f"Round of {teams_in_round}")


def knockout_fixtures(team_ids, legs=1, rng=None, start_round=1, seeded=False):
    """Every fixture of a knockout for these teams. Unseeded draws are random; seeded keeps the given order (group
    qualifiers, already arranged so group winners meet runners-up). A team without an opponent in round 1 has a bye
    (its fixture has away None and is decided at once by advance_byes)."""
    teams = list(team_ids)
    if not seeded:
        (rng or random.SystemRandom()).shuffle(teams)
    size = knockout_size(max(2, len(teams)))
    # Byes go to distinct round-1 ties: the first len(teams) slots, spread so no tie is two byes.
    order = _bye_spread(teams, size)
    fixtures = []
    rounds = size.bit_length() - 1
    for r in range(rounds):
        ties = size >> (r + 1)
        label = round_label(ties * 2)
        for slot in range(ties):
            home = order[slot * 2] if r == 0 else None
            away = order[slot * 2 + 1] if r == 0 else None
            for leg in range(1, legs + 1):
                if r == 0 and away is None and leg == 2:
                    continue                      # a bye has no second leg
                h, a = (home, away) if leg == 1 else (away, home)
                fixtures.append({"stage": "knockout", "round": start_round + r, "slot": slot, "leg": leg, "group_name": None,
                                 "home": h, "away": a, "label": label + (f" (leg {leg})" if legs == 2 else "")})
    return fixtures


def _bye_spread(teams, size):
    byes = size - len(teams)
    order = [None] * size
    # Ties 0..byes-1 get one team and a bye; the rest get two teams.
    it = iter(teams)
    for tie in range(size // 2):
        order[tie * 2] = next(it, None)
        order[tie * 2 + 1] = None if tie < byes else next(it, None)
    return order


def round_robin(team_ids, legs=1, rng=None):
    """Circle-method round robin: every team meets every other team once (twice with legs=2, home and away swapped).
    Returns (round, home, away) tuples; a team sits out a round when the count is odd."""
    teams = list(team_ids)
    (rng or random.SystemRandom()).shuffle(teams)
    if len(teams) % 2:
        teams.append(None)
    n = len(teams)
    rounds = []
    for r in range(n - 1):
        pairs = []
        for i in range(n // 2):
            h, a = teams[i], teams[n - 1 - i]
            if h is not None and a is not None:
                pairs.append((h, a) if r % 2 == 0 else (a, h))
        rounds.append(pairs)
        teams = [teams[0]] + [teams[-1]] + teams[1:-1]
    out = [(r + 1, h, a) for r, pairs in enumerate(rounds) for h, a in pairs]
    if legs == 2:
        out += [(len(rounds) + r, a, h) for r, h, a in out]
    return out


def league_fixtures(team_ids, legs=1, rng=None):
    return [{"stage": "league", "round": r, "slot": i, "leg": 1, "group_name": None, "home": h, "away": a,
             "label": f"Matchday {r}"} for i, (r, h, a) in enumerate(round_robin(team_ids, legs, rng))]


def group_fixtures(team_ids, group_count, legs=1, rng=None):
    """Teams drawn at random into groups A, B, ... (sizes differ by at most one), each a round robin."""
    teams = list(team_ids)
    (rng or random.SystemRandom()).shuffle(teams)
    groups = {chr(65 + g): teams[g::group_count] for g in range(group_count)}
    fixtures = []
    for name, members in groups.items():
        for i, (r, h, a) in enumerate(round_robin(members, legs, rng)):
            fixtures.append({"stage": "group", "round": r, "slot": i, "leg": 1, "group_name": name, "home": h, "away": a,
                             "label": f"Group {name}, matchday {r}"})
    return groups, fixtures


def table(team_ids, fixtures):
    """Standings from played fixtures: points (3/1/0), goal difference, goals for, then team id for a stable order."""
    rows = {t: {"team": t, "played": 0, "won": 0, "drawn": 0, "lost": 0, "gf": 0, "ga": 0, "points": 0} for t in team_ids}
    for f in fixtures:
        if f.get("home_goals") is None or f.get("away_goals") is None or f["home"] not in rows or f["away"] not in rows:
            continue
        for team, gf, ga in ((f["home"], f["home_goals"], f["away_goals"]), (f["away"], f["away_goals"], f["home_goals"])):
            row = rows[team]
            row["played"] += 1
            row["gf"] += gf
            row["ga"] += ga
            if gf > ga:
                row["won"] += 1
                row["points"] += POINTS_WIN
            elif gf == ga:
                row["drawn"] += 1
                row["points"] += POINTS_DRAW
            else:
                row["lost"] += 1
    ordered = sorted(rows.values(), key=lambda r: (-r["points"], -(r["gf"] - r["ga"]), -r["gf"], r["team"]))
    for i, row in enumerate(ordered):
        row["position"] = i + 1
        row["gd"] = row["gf"] - row["ga"]
    return ordered


def qualifiers(groups, group_tables, advance):
    """Knockout order for group qualifiers: group winners meet runners-up of another group (A1-B2, B1-A2, ...)."""
    names = sorted(groups)
    ranked = {g: [row["team"] for row in group_tables[g][:advance]] for g in names}
    order = []
    for place in range(0, advance, 2):
        for i, g in enumerate(names):
            other = names[(i + 1) % len(names)]
            first = ranked[g][place] if place < len(ranked[g]) else None
            second = ranked[other][place + 1] if place + 1 < len(ranked[other]) else None
            order += [first, second]
    return [t for t in order if t is not None]


def tie_winner(legs_fixtures, decision=None):
    """The winner of a knockout tie from its played legs: the higher score (aggregate over two legs), else the
    administrator's decision (penalties, a replay, a ruling). None while undecided."""
    if decision:
        return decision
    if not legs_fixtures or any(f.get("home_goals") is None for f in legs_fixtures):
        return None
    totals = {}
    for f in legs_fixtures:
        totals[f["home"]] = totals.get(f["home"], 0) + f["home_goals"]
        totals[f["away"]] = totals.get(f["away"], 0) + f["away_goals"]
    (a, ga), (b, gb) = sorted(totals.items())
    if ga == gb:
        return None
    return a if ga > gb else b
