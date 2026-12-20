"""Verify a completed isolated selftest run, including its requested mod list."""
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET
from PIL import Image, ImageStat


def check(folder):
    log, = folder.glob("Player-*.log")
    lines = log.read_text(encoding="utf-8-sig", errors="replace").splitlines()
    config = ET.parse(folder / "requested.xml")
    requested = [m.text.lower() for m in config.findall("activeMods/li")]
    active, = [line.split("packages=")[1].lower().split(",") for line in lines
               if "[OWTEST] INFO: packages=" in line]
    problems = []
    if requested != active:
        problems.append(f"package mismatch {requested} vs {active}")
    done = [line for line in lines if "[OWTEST] DONE " in line]
    if len(done) != 1 or not re.search(r"passed=[1-9]\d* failed=0 errors=0\b", done[0]):
        problems.append(f"incomplete or failed run {done}")
    for index, line in enumerate(lines):
        if " CRIT " in line or " ERROR " in line or "Exception" in line:
            problems.append(line)
        # Vanilla generators can run out of shelf space or give a triggered ambush
        # a Wait job while its raid job is active. Match the callers as well as text.
        if folder.name in {"complex", "site"} and " WARN " in line:
            stack = "\n".join(lines[index + 1:index + 6])
            if line.endswith("Getting random element from empty collection.") and re.search(
                r"RimWorld\.RoomContents_(Complex|Warehouse)Corridor\.SpawnShelves\(", stack
            ):
                continue
            if " starting job Wait " in line and "while already having job Goto " in line and (
                "RimWorld.SignalAction_Ambush.DoAction(" in stack
            ):
                continue
        if folder.name in {"legacysave", "autosave"} and line.endswith(
            " WARN [Verse] [OpenWorld] This Open World save has no format marker. "
            "Loading will continue, but this save is unsupported."
        ):
            continue
        if " WARN " in line and not re.search(
            r"WARN (?:\[NativeAllocationRuntime\] Persistent allocation .* was not freed before shutdown\."
            r"|\[Verse\] \[OpenWorld\] Known gap: multi-cell thing .* crosses a chunk boundary; ownership follows Position .*"
            r"|\[Verse\] All weather commonalities were zero\. Defaulting to Clear\."
            r"|\[Verse\] Scatterer .* could not find cell to generate at\."
            r"|\[Verse\] A hidden ritual precept was missing, adding: Funeral \(no corpse\))$", line
        ):
            problems.append(line)
    shots = {match[1] for line in lines if (match := re.search(r"screenshot (owtest_\w+\.png)", line))}
    if folder.name == "ui":
        shots.update(["owtest_ui_world.png", "owtest_ui_settings.png"])
    if folder.name == "gen":
        shots.add("owtest_gen_overview.png")
    shots.update(path.name for path in folder.glob("owtest_*.png"))
    for name in shots:
        with Image.open(folder / name) as image:
            image.load()
            if min(image.size) < 240 or ImageStat.Stat(image.convert("L")).stddev[0] < 3:
                problems.append(f"blank or undersized screenshot {name}")
    if folder.name == "year":
        cycles = [int(m[1]) for line in lines if (m := re.search(r"perf soak cycle=(\d+) ", line))]
        if cycles != list(range(1, 25)):
            problems.append(f"incomplete year {cycles}")
    print(folder.name, done, active, len(shots), "screenshots")
    for problem in problems:
        print(problem)
    return not problems


if __name__ == "__main__":
    try:
        sys.exit(0 if check(Path(sys.argv[1])) else 1)
    except (OSError, ValueError, ET.ParseError) as error:
        print(f"Cannot verify {sys.argv[1]}: {error}")
        sys.exit(1)
