"""Tests the script itself, above all that nothing private reaches a recording. Needs no server."""

from __future__ import annotations

import base64
import json
import sys
import unittest
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

from clean import NO_ID, Cleaner  # noqa: E402
from client import Check  # noqa: E402
from compare import compare  # noqa: E402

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


if __name__ == "__main__":
    unittest.main()
