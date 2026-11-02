"""The long jobs of Anti Revival Tools (owner, 2026-11-02), each started by the app as its own process; every line it prints
is shown in the app's log, the last line is "RESULT {json}".
    py -3.14 pipelines.py card    spec.json   picture + design + player + stats -> add_card.py, card tests, deploy, commit
    py -3.14 pipelines.py design  spec.json   card picture + frame + name        -> add_design.py, tests, deploy --content
    py -3.14 pipelines.py cardstate spec.json  {ids, disabled}: turn custom cards off (no pick/pack gives them) or on again
    py -3.14 pipelines.py carddelete spec.json {id}: a card added here and never deployed, removed from the project
    py -3.14 pipelines.py publish spec.json   launcher update (only changed files) every player installs at the next start
A card or design that fails its tests is removed again; club data is never touched (deploy backs up both databases first).
"""
import json
import os
import shutil
import subprocess
import sys
import tempfile
import urllib.request
from pathlib import Path

sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
import cardkit  # noqa: E402

ROOT, SERVER, SOURCE = cardkit.ROOT, cardkit.SERVER, cardkit.SOURCE
USER = Path(os.environ.get("USERPROFILE", ""))
DOTNET = USER / ".dotnet10" / "dotnet.exe"
POSTGRES = SOURCE / "fifa21-online" / "postgres"
SSH_KEY = USER / ".ssh" / "antirevival_vps"
CODES = Path(os.environ.get("LOCALAPPDATA", "")) / "AntiRevival" / "owner-admin" / "vps-codes.txt"


def say(text):
    print(text, flush=True)


def stream(command, cwd=None, env=None):
    say("> " + " ".join(Path(str(c)).name if i < 2 else str(c) for i, c in enumerate(command[:7])) + (" …" if len(command) > 7 else ""))
    process = subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True,
                               encoding="utf-8", errors="replace", creationflags=cardkit.NO_WINDOW)
    out = []
    for line in process.stdout:
        out.append(line)
        if line.strip():
            say("  " + line.rstrip()[:300])
    if process.wait() != 0:
        raise RuntimeError(f"{Path(str(command[1] if len(command) > 1 else command[0])).name} failed")
    return "".join(out)


def stage(n, total, text):
    say(f"STAGE {n}/{total} {text}")


def test_env():
    return dict(os.environ, ULTIMATETEAM_POSTGRES_ROOT=str(POSTGRES), PATH=f"{DOTNET.parent};{os.environ.get('PATH', '')}",
                DOTNET_ROOT=str(DOTNET.parent))


def preflight(deploy=True):
    problems = []
    if not (POSTGRES / "win-x64" / "bin" / "pg_ctl.exe").exists():
        problems.append(f"PostgreSQL for the tests is missing ({POSTGRES / 'win-x64' / 'bin'}).")
    if not DOTNET.exists():
        problems.append(f"The .NET 10 SDK is missing ({DOTNET}).")
    if deploy and not SSH_KEY.exists():
        problems.append(f"The server's SSH key is missing ({SSH_KEY}).")
    if problems:
        raise RuntimeError(" ".join(problems))


def run_tests(filter_):
    stream([str(DOTNET), "test", str(next(SERVER.glob("tests/*.UltimateTeam.Tests"))), "-c", "Debug", "-p:OutputPath=bin\\toolsapp\\",
            "--filter", filter_], cwd=SERVER, env=test_env())


def commit(message, paths):
    cardkit.run_hidden(["git", "add", "-A", *paths], cwd=ROOT)
    cardkit.run_hidden(["git", "commit", "-m", message], cwd=ROOT)


def card(spec):
    """spec: cut, place, flag, rid, rating, position, team, league, attrs, inPick, deploy."""
    preflight(spec.get("deploy", True))
    work = Path(tempfile.mkdtemp(prefix="ar-card-"))
    added = None
    try:
        total = 4 if spec.get("deploy", True) else 2
        stage(1, total, "Adding the card")
        _, canvas = cardkit.portrait(spec["cut"], spec["place"])
        canvas.save(work / "portrait.png")
        (work / "attributes.json").write_text(json.dumps(spec["attrs"]), encoding="utf-8")
        command = [sys.executable, str(cardkit.CUSTOM_CARDS / "add_card.py"), "--base", str(spec["rid"]), "--design", str(spec["flag"]),
                   "--rating", str(spec["rating"]), "--position", spec["position"], "--image", str(work / "portrait.png"), "--head-ready",
                   "--attributes", str(work / "attributes.json")]
        if spec.get("team"):
            command += ["--team", str(spec["team"]), "--league", str(spec["league"])]
        if not spec.get("inPick", True):
            command.append("--grant-only")
        added = json.loads(stream(command).strip().splitlines()[-1])
        stage(2, total, "Building and testing (about 5 minutes)")
        run_tests("FullyQualifiedName~CardMigrationsTests|FullyQualifiedName~DesignCardsTests.EveryDesignCard|"
                  "FullyQualifiedName~FullCatalogSnapshotPreserves")
    except (RuntimeError, ValueError, KeyError, IndexError, OSError) as error:
        say(f"FAILED: {error}")
        if added:
            say("Removing the card again…")
            cardkit.run_hidden([sys.executable, str(cardkit.CUSTOM_CARDS / "add_card.py"), "--remove", str(added["resourceId"])])
        return {"ok": False, "error": str(error)}
    finally:
        shutil.rmtree(work, ignore_errors=True)
    if not spec.get("deploy", True):
        return {"ok": True, **added, "deployed": False}
    try:
        stage(3, 4, "Deploying to the Anti Revival server")
        stream([sys.executable, str(ROOT / "deploy" / "deploy_fifa21.py"), "--heads", f"p{added['resourceId']}", "--card", str(added["resourceId"])])
        stage(4, 4, "Saving in the project")
        commit(f"Anti Revival Tools: {added['label']} (migration {added['version']})",
               ["source/fifa21-online/runtime-source/ultimateteam21/custom-players.json",
                "source/fifa21-online/runtime-source/ultimateteam21/rules/cards.json",
                f"source/fifa21-server-src/database-setup/migrations/{added['migration']}", "source/fifa21-server-src/src"])
    except RuntimeError as error:
        say(f"DEPLOY FAILED: {error}. The card stays in the project; deploy again from FIFA 21 > Server.")
        return {"ok": False, "error": str(error), **added, "deployed": False}
    return {"ok": True, **added, "deployed": True}


def design(spec):
    """spec: image, name, frame, text (hex)."""
    preflight()
    added = None
    try:
        stage(1, 3, "Making the card art and the rarity")
        added = json.loads(stream([sys.executable, str(cardkit.CUSTOM_CARDS / "add_design.py"), "--image", spec["image"], "--name", spec["name"],
                                   "--frame", ",".join(map(str, spec["frame"])), "--text", spec["text"]]).strip().splitlines()[-1])
        stage(2, 3, "Building and testing (about 5 minutes)")
        run_tests("FullyQualifiedName~DesignMigrationsTests|FullyQualifiedName~DesignCardsTests.EveryDesignCard|"
                  "FullyQualifiedName~FullCatalogSnapshotPreserves")
    except (RuntimeError, ValueError, KeyError, IndexError, OSError) as error:
        say(f"FAILED: {error}")
        if added:
            say("Removing the design again…")
            cardkit.run_hidden([sys.executable, str(cardkit.CUSTOM_CARDS / "add_design.py"), "--remove", str(added["rarity"])])
        return {"ok": False, "error": str(error)}
    try:
        stage(3, 3, "Deploying the design to the server")
        stream([sys.executable, str(ROOT / "deploy" / "deploy_fifa21.py"), "--content"])
        commit(f"Anti Revival Tools: card design {spec['name']} (rarity {added['rarity']}, migration {added['version']})",
               ["source/fifa21-server-src/tools/custom-cards/designs", f"source/fifa21-server-src/database-setup/migrations/{added['migration']}",
                "source/fifa21-server-src/src"])
    except RuntimeError as error:
        say(f"DEPLOY FAILED: {error}")
        return {"ok": False, "error": str(error), **added}
    return {"ok": True, **added}


RULES = cardkit.DATA / "rules" / "cards.json"


def cardimage(spec):
    """A card's new picture (spec: card, cut, place, fade): its portrait in custom-playerheads (the old one kept in the
    tools cache), uploaded with deploy_fifa21.py --heads p<id> --skip-build. Every club's copy uses it: FIFA asks the server
    for a card's portrait, so players see it the next time FIFA 21 starts. The old portrait comes back if the upload fails."""
    preflight()
    rid = int(spec["card"])
    heads = cardkit.DATA / "custom-playerheads"
    work = Path(tempfile.mkdtemp(prefix="ar-image-"))
    backup = cardkit.CACHE / "portrait-backups" / f"p{rid}-{int(__import__('time').time())}"
    try:
        stage(1, 2, "Making the portrait")
        _, canvas = cardkit.portrait(spec["cut"], spec["place"], spec.get("fade", True))
        canvas.save(work / "portrait.png")
        fade = bool(spec.get("fade", True))
        cardkit.kit.convert(work / "portrait.png", str(rid), work, apply_fade=fade, apply_corner_fade=fade)
        backup.mkdir(parents=True, exist_ok=True)
        for suffix in (".dds", ".png"):
            if (heads / f"p{rid}{suffix}").exists():
                shutil.copyfile(heads / f"p{rid}{suffix}", backup / f"p{rid}{suffix}")
            shutil.copyfile(work / f"p{rid}{suffix}", heads / f"p{rid}{suffix}")
        say(f"Old portrait kept in {backup}")
        try:
            stage(2, 2, "Putting it on the server")
            stream([sys.executable, str(ROOT / "deploy" / "deploy_fifa21.py"), "--heads", f"p{rid}", "--card", str(rid), "--skip-build"])
        except RuntimeError as error:
            for suffix in (".dds", ".png"):
                if (backup / f"p{rid}{suffix}").exists():
                    shutil.copyfile(backup / f"p{rid}{suffix}", heads / f"p{rid}{suffix}")
            return {"ok": False, "error": f"{error}; the old picture was put back"}
    finally:
        shutil.rmtree(work, ignore_errors=True)
    return {"ok": True, "card": rid}


def set_disabled(ids):
    """rules/cards.json customCards.disabled = ids, keeping the file's own layout."""
    import re
    text = RULES.read_text(encoding="utf-8")
    line = '"disabled": [' + ", ".join(str(i) for i in sorted(ids)) + "]"
    if re.search(r'"disabled": \[[^\]]*\]', text):
        text = re.sub(r'"disabled": \[[^\]]*\]', line, text, count=1)
    else:   # after the last list of customCards (iconVersions)
        start = text.index('"iconVersions": [')
        end = text.index("]", start) + 1
        text = text[:end] + ",\n    " + line + text[end:]
    RULES.write_text(text, encoding="utf-8")
    assert sorted(json.loads(text)["customCards"]["disabled"]) == sorted(ids)


def cardstate(spec):
    """Disable or enable custom cards: the rules list the server reads (no pick or pack offers a disabled card; owned copies
    stay), uploaded with deploy_fifa21.py --skip-build (backup, upload, restart)."""
    preflight()
    current = set(json.loads(RULES.read_text(encoding="utf-8"))["customCards"].get("disabled", []))
    ids = {int(i) for i in spec["ids"]}
    wanted = (current | ids) if spec["disabled"] else (current - ids)
    stage(1, 2, "Updating the card rules")
    set_disabled(wanted)
    try:
        stage(2, 2, "Putting them on the server")
        stream([sys.executable, str(ROOT / "deploy" / "deploy_fifa21.py"), "--skip-build"])
    except RuntimeError as error:
        set_disabled(current)
        return {"ok": False, "error": f"{error}; nothing was changed"}
    commit(f"Anti Revival Tools: custom cards {'disabled' if spec['disabled'] else 'enabled'}: {', '.join(map(str, sorted(ids)))}",
           ["source/fifa21-online/runtime-source/ultimateteam21/rules/cards.json"])
    return {"ok": True, "disabled": sorted(wanted)}


def live_cards():
    out = subprocess.run(["ssh", "-i", str(SSH_KEY), "-o", "BatchMode=yes", "-o", "ConnectTimeout=20", "azureuser@20.217.82.57",
                          "sudo /usr/local/sbin/antirevival-accounts cards"], capture_output=True, text=True, stdin=subprocess.DEVNULL,
                         creationflags=cardkit.NO_WINDOW)
    data = json.loads(out.stdout.strip().splitlines()[-1])
    return {c["id"]: c for c in data["cards"]}


def carddelete(spec):
    """Removes a card added here that never reached the server (add_card.py --remove: data, rules, portrait, migration). A
    card on the server stays in the catalogue: clubs may own it, and removing it would take players from their clubs."""
    rid = int(spec["id"])
    stage(1, 2, "Checking the server")
    live = live_cards()
    if rid in live:
        raise RuntimeError(f"card {rid} is on the server (owned by {live[rid]['clubs']} clubs): disable it instead")
    stage(2, 2, "Removing it from the project")
    stream([sys.executable, str(cardkit.CUSTOM_CARDS / "add_card.py"), "--remove", str(rid)])
    return {"ok": True, "removed": rid}


def publish(spec):
    """spec: notes. The next patch version after the server's; only changed files reach players."""
    preflight()
    if not CODES.exists():
        raise RuntimeError(f"The server codes file is missing: {CODES}")
    latest = json.loads(urllib.request.urlopen("http://20.217.82.57/launcher/latest.json?from=tools", timeout=15).read().decode("utf-8"))
    major, minor, patch = (int(v) for v in latest["version"].split(".")[:3])
    version = f"{major}.{minor}.{patch + 1}"
    stage(1, 3, f"Building launcher {version} (the server has {latest['version']})")
    lines = CODES.read_text(encoding="utf-8").splitlines()
    env = dict(test_env(), VpsFifa21Code=next(l for l in lines if l.startswith("AR21:")),
               VpsFifa20Code=next(l for l in lines if l.startswith("AR20:")), VpsFifa20QosPort="31099")
    payload = Path(tempfile.mkdtemp(prefix="ar-payload-"))
    try:
        stream(["powershell", "-NoProfile", "-ExecutionPolicy", "Bypass", "-File", str(SOURCE / "Publish-AntiRevival-Launcher.ps1"),
                "-Version", version, "-OutputDirectory", str(SOURCE / "SEND TO PLAYERS"), "-PayloadOut", str(payload), "-ReplaceExisting"],
               cwd=SOURCE, env=env)
        exe = SOURCE / "SEND TO PLAYERS" / "Anti Revival Launcher.exe"
        stage(2, 3, "Publishing the changed files")
        stream([sys.executable, str(ROOT / "deploy" / "publish_launcher_update.py"), "--version", version, "--payload", str(payload),
                "--exe", str(exe), "--notes", spec.get("notes") or "Improvements."])
        stage(3, 3, "Updating the download on GitHub")
        stream(["gh", "release", "upload", "launcher", str(exe), "--repo", "kevthedev10/project-lime", "--clobber"])
    finally:
        shutil.rmtree(payload, ignore_errors=True)
    return {"ok": True, "version": version}


def main():
    job, spec = sys.argv[1], json.loads(Path(sys.argv[2]).read_text(encoding="utf-8"))
    try:
        result = {"card": card, "design": design, "publish": publish, "cardstate": cardstate, "carddelete": carddelete,
                  "cardimage": cardimage}[job](spec)
    except (RuntimeError, OSError, ValueError, KeyError, StopIteration) as error:
        say(f"FAILED: {error}")
        result = {"ok": False, "error": str(error)}
    say("RESULT " + json.dumps(result, ensure_ascii=False))


if __name__ == "__main__":
    main()
