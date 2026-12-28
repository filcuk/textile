"""Checks a published textile: python tests/smoke.py <executable>, or --url <address> for a running one."""

from __future__ import annotations

import json
import queue
import re
import shutil
import ssl
import subprocess
import sys
import tempfile
import threading
import time
import urllib.error
import urllib.request
from pathlib import Path

RDL = '<Report xmlns="http://schemas.microsoft.com/sqlserver/reporting/2016/01/reportdefinition" />'


TLS = ssl.create_default_context()


def call(url: str, method: str = "GET", body: bytes | None = None, kind: str = "application/json", token: str = "fake"):
    request = urllib.request.Request(url, body, {"Content-Type": kind}, method=method)
    if token:
        request.add_header("Authorization", f"Bearer {token}")
    try:
        with urllib.request.urlopen(request, timeout=10, context=TLS) as response:
            return response.status, response.read()
    except urllib.error.HTTPError as error:
        return error.code, error.read()


def expect(status: int, *args, **kwargs):
    actual, body = call(*args, **kwargs)
    assert actual == status, f"{args}: expected {status}, got {actual}: {body!r}"
    return json.loads(body) if body[:1] in (b"{", b"[") else body


def wait_until_ready(url: str) -> None:
    deadline = time.monotonic() + 30
    while True:
        try:
            expect(200, f"{url}/_textile/health")
            return
        except OSError:
            if time.monotonic() > deadline:
                raise
            time.sleep(0.2)


def exercise(url: str) -> str:
    """Uses JSON, uploads, storage, time zones and errors, which are most likely to break in a native build."""
    expect(401, f"{url}/v1/workspaces", token="")
    workspace = expect(201, f"{url}/v1/workspaces", "POST", b'{"displayName": "Smoke test"}')["id"]
    expect(201, f"{url}/v1/workspaces/{workspace}/items", "POST", b'{"displayName": "N", "type": "Notebook"}')
    items = expect(200, f"{url}/v1/workspaces/{workspace}/items")["value"]
    assert [item["displayName"] for item in items] == ["N"]

    # A past start runs a job at once. The time zone data comes from the operating system.
    jobs = f"{url}/v1/workspaces/{workspace}/items/{items[0]['id']}/jobs"
    schedule = {
        "enabled": True,
        "configuration": {
            "type": "Daily",
            "times": ["09:00"],
            "startDateTime": "2024-01-01T00:00:00",
            "endDateTime": "2099-01-01T00:00:00",
            "localTimeZoneId": "Central Standard Time",
        },
    }
    expect(201, f"{jobs}/RunNotebook/schedules", "POST", json.dumps(schedule).encode())
    (job,) = expect(200, f"{jobs}/instances")["value"]
    assert job["invokeType"] == "Scheduled"

    group = f"{url}/v1.0/myorg/groups/{workspace}"
    form = f'--x\r\nContent-Disposition: form-data; name="file"; filename="R.rdl"\r\n\r\n{RDL}\r\n--x--\r\n'
    upload = f"{group}/imports?datasetDisplayName=R.rdl&nameConflict=Abort"
    expect(202, upload, "POST", form.encode(), "multipart/form-data; boundary=x")
    (report,) = expect(200, f"{group}/reports")["value"]
    assert expect(200, f"{group}/reports/{report['id']}/Export") == RDL.encode()

    assert expect(501, f"{url}/v1/unknown")["errorCode"] == "TextileNotEmulated"
    return workspace


def serve(executable: str, *options: str, scheme: str = "http") -> tuple[subprocess.Popen, str]:
    process = subprocess.Popen(
        [executable, "serve", "--port", "0", *options], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True
    )
    found: queue.Queue[str | None] = queue.Queue()

    def read() -> None:
        for line in process.stdout or ():
            print(line, end="")
            if match := re.search(rf"listening on: ({scheme}://\S+)", line):
                found.put(match[1])
        found.put(None)

    threading.Thread(target=read, daemon=True).start()
    url = found.get(timeout=30)
    assert url, "textile did not start"
    return process, url


def make_certificate(folder: str) -> tuple[str, str] | None:
    """Python cannot make one itself."""
    if not (program := shutil.which("openssl")):
        return None
    certificate, key = str(Path(folder) / "cert.pem"), str(Path(folder) / "key.pem")
    command = [program, "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "2", "-subj", "/CN=localhost"]
    command += ["-addext", "subjectAltName=IP:127.0.0.1", "-keyout", key, "-out", certificate]
    subprocess.run(command, check=True, capture_output=True)
    return certificate, key


def stop(process: subprocess.Popen) -> None:
    process.terminate()
    process.wait(timeout=10)


def main() -> None:
    if sys.argv[1] == "--url":
        wait_until_ready(sys.argv[2])
        exercise(sys.argv[2])
    else:
        executable = str(Path(sys.argv[1]).resolve())
        with tempfile.TemporaryDirectory() as folder:
            data = str(Path(folder) / "state.db")
            process, url = serve(executable, "--data", data)
            try:
                workspace = exercise(url)
            finally:
                stop(process)
            process, url = serve(executable, "--data", data)
            try:
                expect(200, f"{url}/v1/workspaces/{workspace}")
            finally:
                stop(process)
            if not (files := make_certificate(folder)):
                raise SystemExit("HTTPS was not checked, because openssl is not installed.")
            TLS.load_verify_locations(files[0])
            options = ("--https-port", "0", "--certificate", files[0], "--certificate-key", files[1])
            process, url = serve(executable, *options, scheme="https")
            try:
                exercise(url)
            finally:
                stop(process)
    print("Smoke test passed.")


if __name__ == "__main__":
    main()
