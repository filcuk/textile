"""Tests the script itself: it must not touch what it did not create, or record anything private. Needs no server."""

from __future__ import annotations

import argparse
import base64
import contextlib
import copy
import io
import json
import sys
import tempfile
import unittest
import uuid
from pathlib import Path
from typing import Any
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parent))

from clean import NO_ID, Cleaner  # noqa: E402
import run  # noqa: E402
from client import Answer, Check, Service  # noqa: E402
from compare import compare  # noqa: E402
from guard import Guard, Refused  # noqa: E402

ID, OTHER = "11111111-aaaa-bbbb-cccc-222222222222", "33333333-aaaa-bbbb-cccc-444444444444"


class CleanerTests(unittest.TestCase):
    def setUp(self) -> None:
        self.cleaner = Cleaner("textile-check-1")
        self.cleaner.name_id(ID, "workspace")

    def test_ids_times_and_addresses(self) -> None:
        text = f"{ID.upper()} {OTHER} {NO_ID} 2026-12-27T10:11:12.345Z https://wabi-x.analysis.windows.net/v1/a https://contoso.com/b"
        expected = f"<workspace> <id> {NO_ID} 0000-00-00T00:00:00.000Z <api>/v1/a https://<host>/b"
        self.assertEqual(expected, self.cleaner.text(text))

    def test_what_a_token_says_is_removed(self) -> None:
        claims = {"name": "Ann Example", "upn": "ann@contoso.com", "ipaddr": "10.1.2.3"}
        token = f"eyJh.{base64.urlsafe_b64encode(json.dumps(claims).encode()).decode().rstrip('=')}.sig"
        self.cleaner.hide_token(token)
        text = self.cleaner.text(f"ANN EXAMPLE of contoso.com, ann@contoso.com at 10.1.2.3 with {token}, or bob@fabrikam.com")
        self.assertEqual("<private> of <private>, <private> at <private> with <private>, or <email>", text)

    def test_unknown_text_is_hidden(self) -> None:
        value = {"displayName": "Payroll", "status": "Running", "id": ID, "count": 3, "description": "", "tenant": "Contoso"}
        cleaned = {"displayName": "<text>", "status": "Running", "id": "<workspace>", "count": 3, "description": "", "tenant": "<text>"}
        self.assertEqual(cleaned, self.cleaner.value(value))
        self.assertEqual({"displayName": "<run> A"}, self.cleaner.value({"displayName": "textile-check-1 A"}))

    def test_other_objects_are_left_out_of_lists(self) -> None:
        value = {"value": [{"id": OTHER, "displayName": "Payroll"}, {"id": ID}], "continuationToken": "abc"}
        self.assertEqual({"value": [{"id": "<workspace>"}], "continuationToken": "<token>"}, self.cleaner.value(value))

    def test_other_items_of_an_existing_workspace_are_left_out(self) -> None:
        self.cleaner.shared, self.cleaner.shared_name = ID, "Finance"
        value = {"value": [{"id": OTHER, "workspaceId": ID}, {"id": OTHER, "workspaceId": ID, "displayName": "textile-check-1 A"}]}
        self.assertEqual(1, len(self.cleaner.value(value)["value"]))
        self.assertEqual({"message": "<private> is full"}, self.cleaner.value({"message": "Finance is full"}))

    def test_long_error_codes_are_kept(self) -> None:
        error = {"errorCode": "UnsupportedOperationForSchemasEnabledLakehouse"}
        self.assertEqual(error, self.cleaner.value(error))
        self.assertEqual({"errorCode": "<long>"}, self.cleaner.value({"errorCode": "a1" * 30}))

    def test_names_with_underscores_are_ours(self) -> None:
        name = self.cleaner.run.replace("-", "_") + "_L"
        self.assertEqual({"value": [{"displayName": "<run>_L"}]}, self.cleaner.value({"value": [{"displayName": name}, {"displayName": "Payroll"}]}))

    def test_only_known_headers(self) -> None:
        self.assertEqual({"retry-after": "5"}, self.cleaner.headers({"set-cookie": "a", "retry-after": "5", "requestid": ID}))


class CompareTests(unittest.TestCase):
    def report(self, recorded: object, actual: object, known: str | None = None) -> tuple[str, int]:
        check = Check("g", "T", lambda service: None, steps={"s": actual}, known={"s": known} if known else {})
        lines, unexplained, _ = compare({"T": {"steps": {"s": recorded}}}, [check])
        return "\n".join(lines), unexplained

    def test_differences_are_reported(self) -> None:
        text, count = self.report({"status": 400, "body": {"a": [1, 2]}}, {"status": 404, "body": {"a": [1]}})
        self.assertEqual(2, count)
        self.assertIn("| s | `status` | `400` | `404` |", text)
        self.assertIn("| s | `body.a[1]` | `2` | `(missing)` |", text)

    def test_error_texts_may_differ_but_not_be_missing(self) -> None:
        self.assertEqual(0, self.report({"message": "a"}, {"message": "b"})[1])
        self.assertEqual(1, self.report({"message": "a"}, {})[1] and 1)

    def test_known_differences_are_shown_but_do_not_count(self) -> None:
        text, count = self.report(1, 2, known="on purpose")
        self.assertEqual(0, count)
        self.assertIn("Known: on purpose", text)

    def test_checks_without_a_recording_are_not_compared(self) -> None:
        self.assertEqual(([], 0, 0), compare({}, [Check("g", "T", lambda service: None, steps={"s": 1})]))


class GuardTests(unittest.TestCase):
    OWN, ITEM = str(uuid.uuid4()), str(uuid.uuid4())

    def setUp(self) -> None:
        self.guard = Guard("textile-check-1", shared=ID)
        self.guard.created("workspace", self.OWN)
        self.guard.created("item", self.ITEM)

    def refused(self, method: str, path: str, body: Any = None, api: str = "fabric") -> None:
        with self.subTest(f"{method} {path} {body}"), self.assertRaises(Refused):
            self.guard.check(method, path, body, api)

    def test_foreign_objects(self) -> None:
        for method in ("POST", "PATCH", "PUT", "DELETE"):
            self.refused(method, f"/v1/workspaces/{OTHER}")
            self.refused(method, f"/v1/workspaces/{OTHER}/items")
            self.refused(method, f"/v1/workspaces/{OTHER}/items/{self.ITEM}")
            self.refused(method, f"/v1/workspaces/{ID}/items/{OTHER}")
            self.refused(method, f"/v1/workspaces/{ID}/notebooks/{OTHER}/updateDefinition")

    def test_the_existing_workspace_itself(self) -> None:
        for reserved in (False, True):
            self.guard.reserved = reserved
            for method in ("PATCH", "PUT", "DELETE"):
                self.refused(method, f"/v1/workspaces/{ID.upper()}")
                self.refused(method, f"/v1/workspaces/{ID}/items")
            for action in ("roleAssignments", "assignToCapacity", "unassignFromCapacity", "git/connect", "folders", "provisionIdentity"):
                self.refused("POST", f"/v1/workspaces/{ID}/{action}")

    def test_unknown_addresses(self) -> None:
        self.refused("POST", "/v1/connections", {"displayName": "textile-check-1"})
        self.refused("DELETE", f"/v1.0/myorg/groups/{self.OWN}", api="powerbi")
        self.refused("DELETE", f"/v1/workspaces/{self.OWN}/../{OTHER}")
        self.refused("DELETE", f"/v1/workspaces/{self.OWN}/%2e%2e/{OTHER}")
        self.refused("DELETE", f"/v1/workspaces/{self.OWN}/")
        self.refused("OPTIONS", f"/v1/workspaces/{self.OWN}")

    def test_names(self) -> None:
        items = f"/v1/workspaces/{ID}/items"
        for body in (None, {}, "{", {"displayName": ""}, {"displayName": "Payroll"}, {"displayName": "textile-check-12"}, {"displayName": "textile_check_12"},
                     {"displayName": "textile_check_1 A"}, {"displayName": "textile-check-1_A"}, '{"displayName": "Payroll"}'):
            self.refused("POST", items, body)
        self.refused("PATCH", f"{items}/{self.ITEM}", {"displayName": "Payroll"})
        self.refused("POST", "/v1/workspaces", {"displayName": "Payroll"})

    def test_jobs(self) -> None:
        path = f"/v1/workspaces/{ID}/items/{self.ITEM}/jobs/RunNotebook/instances"
        self.refused("POST", path)
        self.guard.jobs = True
        self.refused("POST", path)
        self.guard.starting_job = True
        self.guard.check("POST", path, None, "fabric")
        self.refused("POST", path.replace(self.ITEM, OTHER))

    def test_what_is_allowed(self) -> None:
        for method, path, body in (
            ("GET", f"/v1/workspaces/{OTHER}/items", None),
            ("POST", "/v1/workspaces", {"displayName": "TEXTILE-CHECK-1"}),
            ("POST", "/v1/workspaces", "{"),
            ("POST", f"/v1/workspaces/{ID}/items", {"displayName": "textile-check-1 A"}),
            ("POST", f"/v1/workspaces/{ID}/lakehouses", {"displayName": "textile_check_1_A"}),
            ("DELETE", f"/v1/workspaces/{ID}/items/{self.ITEM}", None),
            ("POST", f"/v1/workspaces/{self.OWN}/roleAssignments", {}),
            ("DELETE", f"/v1/workspaces/{self.OWN}", None),
        ):
            self.guard.check(method, path, body, "fabric")

    def test_deployment_pipelines(self) -> None:
        pipeline, pipelines = str(uuid.uuid4()), "/v1/deploymentPipelines"
        self.guard.created("deployment pipeline", pipeline)
        own, stage = f"{pipelines}/{pipeline}", f"{pipelines}/{pipeline}/stages/{OTHER}"
        for method, path, body in (
            ("POST", pipelines, {"displayName": "textile-check-1 P"}),
            ("PATCH", own, {"displayName": "textile-check-1 Q"}),
            ("DELETE", own, None),
            ("POST", f"{stage}/assignWorkspace", {"workspaceId": self.OWN.upper()}),
            ("POST", f"{stage}/assignWorkspace", {}),
            ("POST", f"{stage}/unassignWorkspace", None),
            ("POST", f"{own}/deploy", {}),
            ("POST", f"{own}/deploy", {"createdWorkspaceDetails": {"name": "textile-check-1 New"}}),
        ):
            self.guard.check(method, path, body, "fabric")
        for reserved in (False, True):
            self.guard.reserved = reserved
            for workspace in (ID, ID.upper(), OTHER, None, [self.OWN]):
                self.refused("POST", f"{stage}/assignWorkspace", {"workspaceId": workspace})
        for body in (None, "{", '{"workspaceId": 1}'):
            self.refused("POST", f"{stage}/assignWorkspace", body)
        for body in (None, "{", {"createdWorkspaceDetails": {}}, {"createdWorkspaceDetails": "x"}, {"createdWorkspaceDetails": {"name": "Payroll"}}):
            self.refused("POST", f"{own}/deploy", body)
        self.refused("POST", pipelines, {"displayName": "Payroll"})
        self.refused("DELETE", pipelines)
        self.refused("PATCH", own, {"displayName": "Payroll"})
        for method, path in (("DELETE", ""), ("PATCH", ""), ("POST", "/deploy"), ("POST", f"/stages/{OTHER}/unassignWorkspace"), ("POST", "/roleAssignments")):
            self.refused(method, f"{pipelines}/{OTHER}{path}", {})

    def test_files(self) -> None:
        own, shared = f"/{self.OWN}/{OTHER}/Files/a.txt", f"/{ID}/{self.ITEM}/Files/a.txt"
        source = {"x-ms-rename-source": shared}
        for method, path, headers in (
            ("HEAD", f"/{OTHER}/{OTHER}", {}), ("PUT", own + "?resource=file", {}), ("PATCH", shared, {}), ("PUT", own, source), ("DELETE", shared, {}),
        ):  # fmt: skip
            self.guard.check(method, path, "text", "onelake", headers)
        for path in (f"/{OTHER}/{self.ITEM}/Files/a", f"/{ID}/{OTHER}/Files/a", f"/{ID}", f"/{ID}/", "/Finance/Lake.Lakehouse/Files/a",
                     f"/{ID}/{self.ITEM}/../{OTHER}/Files/a", f"/{ID}/{self.ITEM}/%2e%2e/{OTHER}", f"/{ID}/{self.ITEM}//{OTHER}"):  # fmt: skip
            for method in ("PUT", "PATCH", "DELETE", "POST"):
                self.refused(method, path, api="onelake")
            with self.subTest(source=path), self.assertRaises(Refused):
                self.guard.check("PUT", own, None, "onelake", {"X-Ms-Rename-Source": path})
        with self.assertRaises(Refused):
            self.guard.check("PUT", own, None, "onelake", {"x-ms-copy-source": "https://example.com"})
        with self.assertRaises(Refused):
            self.guard.check("DELETE", f"/v1/workspaces/{self.OWN}", None, "fabric", {"X-HTTP-Method-Override": "PATCH"})

    def test_existing_objects_never_become_ours(self) -> None:
        with self.assertRaises(Refused):
            self.guard.created("workspace", ID.upper())


class FakeFabric(Service):
    """Workspaces and items in memory. `lose_answer` drops the connection after creating the n-th object."""

    state: dict[str, dict[str, dict[str, Any]]]
    sent: list[str]
    lose_answer = 0
    slow_jobs = False
    pipelines: dict[str, dict[str, Any]] = {}

    def _pipelines(self, method: str, parts: list[str], body: Any) -> Answer:
        """Each pipeline has one stage, whose workspace is created by deploying."""
        if method == "POST" and not parts:
            value = str(uuid.uuid4())
            self.pipelines[value] = {"displayName": body["displayName"], "workspace": None}
            return self.answer(201, {"id": value, **body})
        if not parts:
            return self.answer(200, {"value": [{"id": key, **entry} for key, entry in self.pipelines.items()]})
        if parts[0] not in self.pipelines:
            return Answer(404, {}, b"")
        pipeline = self.pipelines[parts[0]]
        if parts[-1] == "deploy":
            pipeline["workspace"], name = str(uuid.uuid4()), body["createdWorkspaceDetails"]["name"]
            self.state[pipeline["workspace"]] = {"displayName": name, "items": {}}
            return Answer(202, {}, b"")
        if method == "DELETE":
            del self.pipelines[parts[0]]
            return Answer(200, {}, b"")
        if len(parts) == 1:
            return self.answer(200, {"id": parts[0], **pipeline})
        workspace = pipeline["workspace"]
        return self.answer(200, {"id": parts[-1], "workspaceId": workspace, "workspaceName": self.state[workspace]["displayName"]})

    def token(self, api: str) -> str:
        return ""

    def _request(self, method: str, path: str, body: Any, api: str, token: str | None, headers: Any = None) -> Answer:
        self.sent.append(f"{method} {path}")
        parts = path.split("?")[0].split("/")[3:]
        if path.startswith("/v1/deploymentPipelines"):
            return self._pipelines(method, parts, body)
        if method == "DELETE" and len(parts) == 1 and any(parts[0] == entry["workspace"] for entry in self.pipelines.values()):
            return Answer(400, {}, b"")
        if "jobs" in parts:
            location = {"location": f"https://api.fabric.microsoft.com{path}/{OTHER}?a=b"}
            status = {"id": OTHER, "status": "InProgress" if self.slow_jobs else "Completed"}
            return Answer(202, location, b"") if method == "POST" else self.answer(200, status)
        if parts and parts[0] not in self.state:
            return Answer(404, {}, b"")
        place = self.state if len(parts) < 2 else self.state[parts[0]]["items"]
        if len(parts) in (0, 2):
            if method == "GET":
                return self.answer(200, {"value": [{"id": key, **entry} for key, entry in place.items()]})
            value = str(uuid.uuid4())
            place[value] = {"type": "Workspace", "items": {}, **body}
            FakeFabric.lose_answer -= 1
            if FakeFabric.lose_answer == 0:
                raise ConnectionResetError
            return self.answer(201, {"id": value, **body})
        value = parts[-1]
        if value not in place:
            return Answer(404, {}, b"")
        if method == "DELETE":
            del place[value]
            return Answer(200, {}, b"")
        return self.answer(200, {"id": value, **place[value]})

    @staticmethod
    def answer(status: int, value: Any) -> Answer:
        return Answer(status, {}, json.dumps(value).encode())


class RunTests(unittest.TestCase):
    """Whole runs next to the items of other people."""

    def setUp(self) -> None:
        folder = tempfile.TemporaryDirectory()
        self.addCleanup(folder.cleanup)
        self.output = Path(folder.name)
        item = {"displayName": "Payroll", "type": "Notebook"}
        self.others = {
            ID: {"displayName": "Finance", "items": {str(uuid.uuid4()): item}},
            OTHER: {"displayName": "textile-check-old", "items": {}},
        }
        FakeFabric.state, FakeFabric.sent = copy.deepcopy(self.others), []
        FakeFabric.lose_answer, FakeFabric.slow_jobs = 0, False
        FakeFabric.pipelines = {OTHER: {"displayName": "Payroll", "workspace": OTHER}}
        for name, value in (("Service", FakeFabric), ("OUTPUT", self.output), ("CREATED", self.output / "created.jsonl")):
            patch = mock.patch.object(run, name, value)
            patch.start()
            self.addCleanup(patch.stop)

    def fabric(self, *checks: Check, **options: Any) -> tuple[int, str]:
        defaults = {"workspace": ID, "capacity": None, "reserved": False, "jobs": False, "slow": False, "dry_run": False, "yes": True}
        with contextlib.redirect_stdout(io.StringIO()) as output:
            result = run.fabric(argparse.Namespace(**{**defaults, **options}), list(checks))
        return result, output.getvalue()

    @staticmethod
    def create(service: Service) -> None:
        service.own_workspace()
        service.item("a", "Notebook", "A")
        service.item("b", "Notebook", "B")

    def clean_up(self) -> list[str]:
        return FakeFabric(None, created=run.CREATED).clean_up()

    def test_everything_created_is_deleted_and_nothing_else(self) -> None:
        result, output = self.fabric(Check("g", "T", self.create, "items"))
        self.assertEqual(0, result, output)
        self.assertEqual(self.others, FakeFabric.state)
        self.assertEqual(3, sum(request.startswith("DELETE") for request in FakeFabric.sent))
        self.assertNotIn("Payroll", (self.output / "g.json").read_text(encoding="utf-8"))
        self.assertEqual("", run.CREATED.read_text(encoding="utf-8"))

    def test_a_faulty_check_is_stopped_before_it_sends_anything(self) -> None:
        item = next(iter(self.others[ID]["items"]))
        check = Check("g", "T", lambda service: service.call("x", "DELETE", f"/v1/workspaces/{ID}/items/{item}"), "items")
        result, output = self.fabric(check)
        self.assertEqual(1, result)
        self.assertIn("not sent", output)
        self.assertEqual(self.others, FakeFabric.state)
        self.assertFalse([request for request in FakeFabric.sent if not request.startswith("GET")])

    def test_an_interrupted_run_is_cleaned_up_later(self) -> None:
        def interrupted(service: Service) -> None:
            self.create(service)
            raise KeyboardInterrupt

        with mock.patch.object(FakeFabric, "clean_up", side_effect=KeyboardInterrupt), self.assertRaises(KeyboardInterrupt):
            self.fabric(Check("g", "T", interrupted, "items"))
        self.assertEqual(3, len(FakeFabric.state))
        self.assertEqual([], self.clean_up())
        self.assertEqual(self.others, FakeFabric.state)

    def test_an_object_with_a_lost_answer_is_reported_but_kept(self) -> None:
        for number, kind in ((1, "workspace"), (2, "item")):
            with self.subTest(kind):
                FakeFabric.state = copy.deepcopy(self.others)
                run.CREATED.unlink(missing_ok=True)
                FakeFabric.lose_answer = number
                result, output = self.fabric(Check("g", "T", self.create, "items"))
                self.assertEqual(1, result)
                self.assertRegex(output, f"{kind} .* was not deleted, because its creation was not confirmed")
                self.assertEqual(1, len(self.clean_up()))

    def test_renamed_objects_are_kept(self) -> None:
        def renamed(service: Service) -> None:
            self.create(service)
            next(reversed(FakeFabric.state[ID]["items"].values()))["displayName"] = "Now used by Ann"

        result, output = self.fabric(Check("g", "T", renamed, "items"))
        self.assertEqual(1, result)
        self.assertIn("is now named 'Now used by Ann', so it was not deleted", output)
        self.assertEqual(["Payroll", "Now used by Ann"], [item["displayName"] for item in FakeFabric.state[ID]["items"].values()])

    def test_deployment_pipelines_and_the_workspaces_they_create_are_deleted(self) -> None:
        def deploy(service: Service, look: bool) -> None:
            pipeline = service.call(None, "POST", "/v1/deploymentPipelines", {"displayName": service.name("P")}).id
            path = f"/v1/deploymentPipelines/{pipeline}"
            service.call(None, "POST", f"{path}/deploy", {"createdWorkspaceDetails": {"name": service.name("New")}})
            if look:
                service.call(None, "GET", f"{path}/stages/{ID}")
            # A stage of another pipeline proves nothing.
            service.call(None, "GET", f"/v1/deploymentPipelines/{OTHER}/stages/{ID}")

        others = copy.deepcopy(FakeFabric.pipelines)
        result, output = self.fabric(Check("g", "T", lambda service: deploy(service, True)))
        self.assertEqual(0, result, output)
        self.assertEqual((self.others, others), (FakeFabric.state, FakeFabric.pipelines))

        # Without its ID, the new workspace is only reported.
        result, output = self.fabric(Check("g", "T", lambda service: deploy(service, False)))
        self.assertEqual(1, result)
        self.assertRegex(output, "workspace .* was not deleted, because its creation was not confirmed")
        self.assertEqual(others, FakeFabric.pipelines)
        self.assertEqual(len(self.others) + 1, len(FakeFabric.state))

    def test_changes_by_others_are_reported(self) -> None:
        def remove(service: Service) -> None:
            FakeFabric.state[ID]["items"].clear()

        self.assertIn("missing: Notebook 'Payroll'", self.fabric(Check("g", "T", remove, "items"))[1])

    def test_checks_that_cannot_run_are_skipped(self) -> None:
        checks = [
            Check("g", "Whole", self.create, "whole workspace"),
            Check("g", "Jobs", self.create, "items", jobs=True),
            Check("g", "Slow", self.create, "items", slow=True),
        ]
        output = self.fabric(*checks, Check("g", "Assign", self.create, "capacity"), reserved=False)[1]
        self.assertEqual(4, output.count("skipped"))
        self.assertIn("needs --workspace or --capacity", self.fabric(Check("g", "Items", self.create, "items"), workspace=None)[1])
        self.assertEqual(self.others, FakeFabric.state)

    def test_a_reserved_workspace_must_be_empty(self) -> None:
        with self.assertRaisesRegex(SystemExit, "needs an empty workspace"):
            self.fabric(reserved=True)

    def test_jobs_that_take_too_long_are_cancelled(self) -> None:
        def job(service: Service) -> None:
            service.job("run", service.item(None, "Notebook", "A").id, "RunNotebook")

        self.assertEqual(0, self.fabric(Check("g", "T", job, "items", jobs=True), jobs=True)[0])
        self.assertFalse([request for request in FakeFabric.sent if request.endswith("/cancel")])
        FakeFabric.slow_jobs = True
        with mock.patch("client.MAX_WAIT", 0):
            result, output = self.fabric(Check("g", "T", job, "items", jobs=True), jobs=True)
        self.assertEqual(1, result)
        self.assertIn("a job took too long and was cancelled", output)
        self.assertEqual(1, sum(request.endswith("/cancel") for request in FakeFabric.sent))
        self.assertEqual(self.others, FakeFabric.state)


if __name__ == "__main__":
    unittest.main()
