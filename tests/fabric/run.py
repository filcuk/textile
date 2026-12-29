"""Checks textile against real Fabric. See "Checks against real Fabric" in DEVELOPMENT.md.

python tests/fabric/run.py textile --url http://127.0.0.1:5080   compare a running textile with the recordings
python tests/fabric/run.py fabric --workspace <id>               ask real Fabric, and save the cleaned answers for review
python tests/fabric/run.py fabric --workspace <id> --dry-run     only show the changes, using a running textile
python tests/fabric/run.py accept                                keep the reviewed answers as recordings
python tests/fabric/run.py clean-up                              delete what an interrupted run left in Fabric
"""

from __future__ import annotations

import argparse
import datetime
import importlib
import json
import sys
import urllib.request
import uuid
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))

from client import CannotContinue, Check, Service  # noqa: E402
from compare import compare  # noqa: E402
from guard import Refused  # noqa: E402

RECORDINGS = HERE / "recordings"
OUTPUT = HERE.parents[1] / "artifacts" / "fabric-checks"
CREATED = OUTPUT / "created.jsonl"
LOCAL = "http://127.0.0.1:5080"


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
        except Refused as error:
            check.problem = service.cleaner.text(f"not sent: {error}")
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


def why_not(check: Check, options: argparse.Namespace) -> str | None:
    """Tells why a check cannot run with these options."""
    if check.jobs and not options.jobs:
        return "runs jobs, so it needs --jobs"
    if check.slow and not options.slow:
        return "creates many items, so it needs --slow"
    if check.needs == "items" and not (options.workspace or options.capacity):
        return "needs --workspace or --capacity"
    if check.needs == "capacity" and not options.capacity:
        return "needs a new workspace on a capacity: --capacity"
    if check.needs == "whole workspace" and not (options.capacity or options.reserved):
        return "needs a workspace of its own: --capacity, or --workspace with --reserved"
    return None


def items_of(service: Service) -> dict[str, tuple[str, str]]:
    """Type and name of every item in the existing workspace."""
    items = service.read_all(f"/v1/workspaces/{service.guard.shared}/items")
    return {item["id"].lower(): (item["type"], item["displayName"]) for item in items}


def changes(before: dict[str, tuple[str, str]], after: dict[str, tuple[str, str]]) -> list[str]:
    def label(item: tuple[str, str]) -> str:
        return f"{item[0]} {item[1]!r}"

    return [
        *(f"missing: {label(before[key])}" for key in before.keys() - after.keys()),
        *(f"added: {label(after[key])}" for key in after.keys() - before.keys()),
        *(f"changed: {label(before[key])} is now {label(after[key])}" for key in before.keys() & after.keys() if before[key] != after[key]),
    ]


def prepare(service: Service, reserved: bool) -> tuple[str, dict[str, tuple[str, str]]]:
    """Looks at the existing workspace, without changing it."""
    try:
        found = service.call(None, "GET", f"/v1/workspaces/{service.guard.shared}")
        if found.status != 200:
            raise CannotContinue(f"got status {found.status}")
        before = items_of(service)
    except CannotContinue as error:
        raise SystemExit(f"The workspace cannot be read: {error}") from None
    if reserved and before:
        raise SystemExit(f"--reserved needs an empty workspace, but this one has {len(before)} items.")
    service.guard.existing |= before.keys()
    service.cleaner.shared_name = found.json["displayName"]
    return found.json["displayName"], before


def local_capacity(url: str) -> str:
    """The capacity that textile always has."""
    found = Service(url).call(None, "GET", "/v1/capacities").json
    return found["value"][0]["id"]


def stand_in(options: argparse.Namespace) -> Service:
    """Prepares a running textile to take the place of Fabric, with an existing workspace that has an item."""
    url = options.url.rstrip("/")
    try:
        with urllib.request.urlopen(f"{url}/_textile/health", timeout=10) as answer:
            json.load(answer)
    except (OSError, ValueError):
        raise SystemExit(f"--dry-run needs a running textile at {url}.") from None
    shared = None
    if options.workspace:
        owner = Service(url, local_capacity(url))
        shared = owner.own_workspace()
        if not options.reserved:
            owner.item(None, "Notebook", "of somebody else")
    created = OUTPUT / "dry-run" / "created.jsonl"
    created.unlink(missing_ok=True)

    def show(change: str) -> None:
        print(f"  {change.replace(shared, options.workspace) if shared else change}")

    return Service(
        url, options.capacity and local_capacity(url), shared=shared, reserved=options.reserved, jobs=options.jobs, created=created, show=show
    )


def fabric(options: argparse.Namespace, checks: list[Check]) -> int:
    skipped = [(check, reason) for check in checks if (reason := why_not(check, options))]
    checks = [check for check in checks if not why_not(check, options)]
    if options.dry_run:
        service = stand_in(options)
    else:
        service = Service(
            None, options.capacity, shared=options.workspace, reserved=options.reserved, jobs=options.jobs, created=CREATED
        )
        service.token("fabric")
    place, before = prepare(service, options.reserved) if options.workspace else ("", {})

    for check, reason in skipped:
        print(f"skipped {check.group}: {check.title} - {reason}")
    print(f"\nThis runs {len(checks)} checks against {'textile in place of Fabric' if options.dry_run else 'real Fabric, with your account'}.")
    print("It creates one or more new workspaces, and deletes them at the end.")
    if options.workspace and not options.dry_run:
        print(f"It also adds items to the existing workspace {place!r}, which has {len(before)} items, and deletes them at the end.")
    print(f"Everything it creates is named {service.run}. It changes nothing else.")
    jobs = sum(check.jobs for check in checks)
    print(f"Checks that run jobs, one at a time, using the capacity: {jobs}." if jobs else "It runs no jobs.")
    if not (options.yes or options.dry_run) and input("Continue? Type yes: ").strip().lower() != "yes":
        return 1

    left: list[str] = []
    try:
        run(service, checks)
    finally:
        print("\nCleaning up")
        left = service.clean_up()
        if options.workspace:
            try:
                left += [f"In the existing workspace, {change}" for change in changes(before, items_of(service))]
            except (CannotContinue, OSError) as error:
                left.append(f"The existing workspace could not be compared with its state before the run ({error})")
        print("\n".join(left) or "Everything that was created is deleted.")
        if options.workspace and not left:
            print("The existing workspace has the same items as before.")
    failed = bool(left) or any(check.problem for check in checks)
    if options.dry_run:
        print("\nNothing was sent to Fabric.")
        return int(failed)

    today = datetime.date.today().isoformat()
    for group in dict.fromkeys(check.group for check in checks):
        answers = {
            check.title: {"recorded": today, "steps": check.steps}
            for check in checks
            if check.group == group and not check.problem
        }
        write(OUTPUT, group, answers)
    print(f"\nSaved in {OUTPUT}. Review these files, then run: python tests/fabric/run.py accept")
    return int(failed)


def textile(options: argparse.Namespace, checks: list[Check]) -> int:
    url = options.url.rstrip("/")
    try:
        capacity = local_capacity(url)
    except OSError:
        raise SystemExit(f"There is no textile at {url}.") from None
    run(Service(url, capacity, jobs=True), checks)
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


def workspace_id(value: str) -> str:
    return str(uuid.UUID(value))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    for name in ("textile", "fabric"):
        command = commands.add_parser(name)
        command.add_argument("--only", nargs="+", metavar="GROUP", help="run only these groups")
        command.add_argument("--slow", action="store_true", help="include checks that create many items")
        command.add_argument("--url", default=LOCAL, help="address of a running textile")
        if name == "textile":
            command.add_argument("--new", action="store_true", help="compare with answers that are not accepted yet")
        else:
            place = command.add_mutually_exclusive_group()
            place.add_argument("--workspace", type=workspace_id, metavar="ID", help="existing workspace on a capacity, to add items to")
            place.add_argument("--capacity", metavar="ID", help="capacity for new workspaces")
            command.add_argument("--reserved", action="store_true", help="the workspace is empty and only there for these checks")
            command.add_argument("--jobs", action="store_true", help="include checks that run jobs, which use the capacity")
            command.add_argument("--dry-run", action="store_true", help="show the changes, with textile in place of Fabric")
            command.add_argument("--yes", action="store_true", help="do not ask before starting")
    commands.add_parser("accept")
    commands.add_parser("clean-up")
    options = parser.parse_args()

    if options.command == "accept":
        return accept()
    if options.command == "clean-up":
        left = Service(None, created=CREATED).clean_up()
        print("\n".join(left) or "Nothing is left.")
        return int(bool(left))
    checks = load(options.only)
    if options.command == "textile":
        return textile(options, [check for check in checks if options.slow or not check.slow])
    if options.reserved and not options.workspace:
        parser.error("--reserved needs --workspace")
    return fabric(options, checks)


if __name__ == "__main__":
    sys.exit(main())
