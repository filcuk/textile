"""Checks textile against real Fabric. See "Checks against real Fabric" in DEVELOPMENT.md.

python tests/fabric/run.py textile --url http://127.0.0.1:5080   compare a running textile with the recordings
python tests/fabric/run.py fabric --capacity <id>                ask real Fabric, and save the cleaned answers for review
python tests/fabric/run.py accept                                keep the reviewed answers as recordings
python tests/fabric/run.py clean-up                              delete what an interrupted run left in Fabric
"""

from __future__ import annotations

import argparse
import datetime
import importlib
import json
import sys
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

from client import CannotContinue, Check, Service  # noqa: E402
from compare import compare  # noqa: E402

RECORDINGS = HERE / "recordings"
OUTPUT = HERE.parents[1] / "artifacts" / "fabric-checks"
CREATED = OUTPUT / "created-workspaces.txt"


def load(only: list[str] | None) -> list[Check]:
    names = sorted(path.stem for path in (HERE / "checks").glob("*.py"))
    if unknown := set(only or ()) - set(names):
        raise SystemExit(f"Unknown group: {', '.join(sorted(unknown))}. Known: {', '.join(names)}")
    return [check for name in names if not only or name in only for check in importlib.import_module(f"checks.{name}").CHECKS]


def run(service: Service, checks: list[Check]) -> None:
    for check in checks:
        service.current = check
        try:
            check.run(service)
        except CannotContinue as error:
            check.problem = service.cleaner.text(str(error))
        except OSError as error:
            check.problem = f"no connection ({type(error).__name__})"
        print(f"{'FAILED' if check.problem else 'done  '} {check.group}: {check.title}{f' - {check.problem}' if check.problem else ''}")


def read(folder: Path, group: str) -> dict:
    path = folder / f"{group}.json"
    return json.loads(path.read_text(encoding="utf-8"))["checks"] if path.exists() else {}


def write(folder: Path, group: str, checks: dict) -> None:
    folder.mkdir(parents=True, exist_ok=True)
    text = json.dumps({"checks": checks}, indent=2, ensure_ascii=False)
    (folder / f"{group}.json").write_text(text + "\n", encoding="utf-8", newline="\n")


def fabric(options: argparse.Namespace, checks: list[Check]) -> int:
    print(f"This runs {len(checks)} checks against real Fabric, with your account.")
    if any(check.needs == "capacity" for check in checks):
        print("It creates workspaces named textile-check-..., runs small jobs in them, and deletes them at the end.")
        print("The capacity is billed or uses up its allowance as usual.")
    if not options.yes and input("Continue? Type yes: ").strip().lower() != "yes":
        return 1
    service = Service(None, options.capacity, CREATED)
    service.token("fabric")
    try:
        run(service, checks)
    finally:
        if left := service.delete_created():
            print(f"{left} workspaces could not be deleted. Run clean-up later.")
    today = datetime.date.today().isoformat()
    for group in dict.fromkeys(check.group for check in checks):
        answers = {
            check.title: {"recorded": today, "steps": check.steps}
            for check in checks
            if check.group == group and not check.problem
        }
        write(OUTPUT, group, answers)
    print(f"\nSaved in {OUTPUT}. Review these files, then run: python tests/fabric/run.py accept")
    return int(any(check.problem for check in checks))


def textile(options: argparse.Namespace, checks: list[Check]) -> int:
    run(Service(options.url.rstrip("/"), str(uuid.uuid4()), CREATED), checks)
    folder = OUTPUT if options.new else RECORDINGS
    lines: list[str] = []
    unexplained = compared = 0
    for group in dict.fromkeys(check.group for check in checks):
        mine = [check for check in checks if check.group == group]
        found, count, steps = compare(read(folder, group), mine)
        lines += [f"## {group}", "", *found] if found else []
        unexplained, compared = unexplained + count, compared + steps
    if lines:
        print("\n" + "\n".join(lines))
    failed = sum(check.problem is not None for check in checks)
    print(f"\n{len(checks)} checks, {failed} failed. {compared} steps compared with Fabric, {unexplained} unexplained differences.")
    return int(bool(failed or unexplained))


def accept() -> int:
    files = sorted(OUTPUT.glob("*.json"))
    if not files:
        raise SystemExit("There are no new answers. Run it against Fabric first.")
    for file in files:
        # A partial run replaces only the checks it made.
        write(RECORDINGS, file.stem, {**read(RECORDINGS, file.stem), **read(OUTPUT, file.stem)})
        file.unlink()
        print(f"Recorded {file.stem}")
    return 0


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("textile", "fabric"):
        command = commands.add_parser(name)
        command.add_argument("--only", nargs="+", metavar="GROUP", help="run only these groups")
        command.add_argument("--slow", action="store_true", help="include checks that create many items")
        if name == "textile":
            command.add_argument("--url", default="http://127.0.0.1:5080")
            command.add_argument("--new", action="store_true", help="compare with answers that are not accepted yet")
        else:
            command.add_argument("--capacity", help="ID of a capacity to use; without it, only checks that need none run")
            command.add_argument("--yes", action="store_true", help="do not ask before starting")
    commands.add_parser("accept")
    commands.add_parser("clean-up")
    options = parser.parse_args()

    if options.command == "accept":
        return accept()
    if options.command == "clean-up":
        left = Service(None, None, CREATED).delete_created()
        print(f"{left} workspaces left.")
        return int(left > 0)
    checks = [check for check in load(options.only) if options.slow or not check.slow]
    if options.command == "textile":
        return textile(options, checks)
    checks = [check for check in checks if options.capacity or check.needs == "nothing"]
    return fabric(options, checks)


if __name__ == "__main__":
    sys.exit(main())
