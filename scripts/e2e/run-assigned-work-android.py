#!/usr/bin/env python3
"""Verify a hosted pilot APK signs in and refreshes assignments after restart.

Use a disposable, unlocked Android emulator without Field installed. Trust the
fixture CA on the emulator before running. The script temporarily routes the
APK endpoint through a local TLS observer using the fixture certificate and
private key. Build the APK with its server URL ending in /deployment/ and point
--url at the fixture's unprefixed upstream. Seed exactly one task assigned to
the named non-admin worker.

Pass a mode-0600 JSON credentials file with username and password properties.
Use a short-lived test JWT for password. The script leaves the APK installed
on the emulator. The report records counts, the expected task ID and the installed APK digest.

Example:
    scripts/e2e/run-assigned-work-android.py --serial 127.0.0.1:5573 \
        --apk /path/to/hosted.apk --input-apk /path/to/fixture-input.apk --tls-key /private/fixture.key \
        --url https://127.0.0.1:5191 --ca /path/to/ca.crt --tls-cert /path/to/fixture.crt \
        --service svc-field-inspections-feature --task <seeded-task-uuid> --assignee <canonical-actor> \
        --credentials /private/worker.json --report /path/to/report.json
"""

import argparse
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
from pathlib import Path
import re
import runpy
import ssl
import subprocess
import threading
import time
from urllib.parse import parse_qs, urlencode, urlsplit
from urllib.error import HTTPError
from urllib.request import HTTPRedirectHandler, HTTPSHandler, Request, build_opener, urlopen

ANDROID = runpy.run_path(str(Path(__file__).with_name("run-installed-android-upgrade.py")))
Android = ANDROID["Android"]
PACKAGE = ANDROID["PACKAGE"]
DEPLOYMENT_PREFIX = "/deployment"
PROFILE_ROUTE = "/api/v1/auth/session"
TASKS_ROUTE = "/api/v1/tasks"
TOKEN_ROUTE = "/sharing/rest/generateToken"


class NoRedirect(HTTPRedirectHandler):
    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def carries_credentials(path, headers):
    return path == DEPLOYMENT_PREFIX + TOKEN_ROUTE or "Authorization" in headers or "X-API-Key" in headers


def has_assignment(body, args):
    items = body.get("items", [])
    return (
        (len(items) == 1 or getattr(args, "allow_other_assignments", False))
        and sum(item.get("taskId") == args.task for item in items) == 1
        and all(item.get("assignee") == args.assignee for item in items)
        and not body.get("nextCursor")
    )


def has_named_profile(body, args):
    personal_actor = body.get("personalActorId")
    return (
        body.get("actorId") == args.assignee
        and isinstance(personal_actor, str)
        and bool(personal_actor.strip())
        and personal_actor != args.assignee
        and personal_actor == getattr(args, "personal_actor", personal_actor)
    )


def readback(args, username, password):
    context = ssl.create_default_context(cafile=str(args.ca))
    base = args.url.rstrip("/")

    def request(route, data=None, headers=None):
        with urlopen(Request(base + route, data, headers or {}), context=context, timeout=15) as response:
            return json.load(response)

    token = request(TOKEN_ROUTE, urlencode({
        "username": username, "password": password, "client": "requestip", "f": "json",
    }).encode()).get("token")
    if not token:
        raise RuntimeError("Fixture worker failed token exchange")
    headers = {"Authorization": f"Bearer {token}"}
    profile = request(PROFILE_ROUTE, headers=headers)
    if not has_named_profile(profile, args):
        raise RuntimeError("Bridged worker did not resolve to its existing task actor and an individual push actor")
    query = urlencode({"serviceId": args.service, "assignee": args.assignee})
    if not has_assignment(request(TASKS_ROUTE + "?" + query, headers=headers), args):
        raise RuntimeError("Fixture worker did not read exactly the expected assignment")
    return profile["personalActorId"]


def enter(android, input_apk, username, password):
    package = "io.honua.fixtureinput"
    if android.shell("pm", "list", "packages", package):
        raise RuntimeError("Use an emulator without the credential entry helper installed")
    android.adb("install", "--no-streaming", str(input_apk))
    try:
        command = f'run-as {package} sh -c "mkdir -p files && cat > files/fixture"'
        subprocess.run(
            [*android.command, "shell", "-T", command],
            input=f"{username}\n{password}\n", text=True, capture_output=True, timeout=30, check=True,
        )
        result = android.shell("am", "instrument", "-w", f"{package}/.FixtureInput")
        if "root=io.honua.collect" not in result or "inputCount=2" not in result:
            raise RuntimeError("Credential helper did not fill both Field inputs")
    finally:
        android.adb("uninstall", package)


class Observer:
    def __init__(self, args):
        self.lock = threading.Lock()
        self.credential_requests = 0
        self.expected_sign_in = None
        self.signed_out_request_count = None
        self.exchange_count = 0
        self.exchange_denied = False
        self.phase = 0
        self.refreshes = [0, 0]
        self.bearer_digest = None
        self.verified_profile = False
        self.mismatch = False
        context = ssl.create_default_context(cafile=str(args.ca))
        opener = build_opener(HTTPSHandler(context=context), NoRedirect())
        observer = self

        class Handler(BaseHTTPRequestHandler):
            def log_message(self, *_):
                pass

            def parse_request(self):
                if not super().parse_request():
                    return False
                path = urlsplit(self.path).path
                with observer.lock:
                    if carries_credentials(path, self.headers):
                        observer.credential_requests += 1
                    # Capture eligibility when the headers arrive, including for requests
                    # whose bodies are still in flight when the second worker taps Sign in.
                    self.expected_sign_in = None
                    if (self.command == "POST" and path == DEPLOYMENT_PREFIX + TOKEN_ROUTE
                            and self.headers.get_content_type() == "application/x-www-form-urlencoded"
                            and "Authorization" not in self.headers and "X-API-Key" not in self.headers):
                        self.expected_sign_in = observer.expected_sign_in
                return True

            def do_POST(self):
                self.forward()

            def do_GET(self):
                self.forward()

            def forward(self):
                path = urlsplit(self.path)
                with observer.lock:
                    phase = observer.phase
                if path.path not in {DEPLOYMENT_PREFIX + route for route in (PROFILE_ROUTE, TASKS_ROUTE, TOKEN_ROUTE)}:
                    self.send_error(404)
                    return
                upstream_route = path.path.removeprefix(DEPLOYMENT_PREFIX)
                headers = {name: self.headers[name] for name in ("Authorization", "X-API-Key", "Content-Type")
                           if name in self.headers}
                try:
                    size = int(self.headers.get("Content-Length", "0"))
                    if not 0 <= size <= 65536:
                        self.send_error(413)
                        return
                    data = self.rfile.read(size) if self.command == "POST" else None
                    upstream_target = args.url.rstrip("/") + upstream_route
                    if path.query:
                        upstream_target += "?" + path.query
                    request = Request(upstream_target, data, headers, method=self.command)
                    try:
                        response = opener.open(request, timeout=15)
                    except HTTPError as error:
                        response = error
                    with response:
                        encoded = response.read()
                        if response.status == 200:
                            body = json.loads(encoded)
                            observer.observe(path, body, headers.get("Authorization", ""), args, phase)
                            if self.expected_sign_in and isinstance(body.get("token"), str) and body["token"]:
                                form = parse_qs(data.decode("utf-8"))
                                observer.finish_worker_sign_in(self.expected_sign_in, form)
                        self.send_response(response.status)
                        self.send_header("Content-Type", response.headers.get("Content-Type", "application/json"))
                        self.send_header("Content-Length", str(len(encoded)))
                        self.end_headers()
                        self.wfile.write(encoded)
                except (OSError, ValueError, TypeError):
                    self.close_connection = True

        self.server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
        front = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
        front.load_cert_chain(args.tls_cert, args.tls_key)
        self.server.socket = front.wrap_socket(self.server.socket, server_side=True)
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)

    def expect_worker_sign_in(self, username, password):
        with self.lock:
            self.expected_sign_in = (username, password)

    def finish_worker_sign_in(self, expected, form):
        with self.lock:
            if (self.expected_sign_in == expected
                    and form.get("username") == [expected[0]] and form.get("password") == [expected[1]]):
                # Only the successful, explicitly requested exchange may carry credentials.
                self.signed_out_request_count = self.credential_requests - 1
                self.expected_sign_in = None

    def verify_signed_out_traffic(self):
        with self.lock:
            if self.signed_out_request_count is None:
                raise RuntimeError("The observer did not see the requested second worker sign-in")
            if self.signed_out_request_count:
                raise RuntimeError(f"Signed-out app sent {self.signed_out_request_count} credential-bearing requests")
            return self.signed_out_request_count

    def observe(self, path, body, authorization, args, phase):
        with self.lock:
            if path.path == DEPLOYMENT_PREFIX + TOKEN_ROUTE:
                if isinstance(body.get("token"), str) and body["token"]:
                    self.exchange_count += 1
                    self.bearer_digest = hashlib.sha256(("Bearer " + body["token"]).encode()).digest()
                else:
                    self.exchange_denied = True
                return
            same_bearer = self.bearer_digest == hashlib.sha256(authorization.encode()).digest()
            if path.path == DEPLOYMENT_PREFIX + PROFILE_ROUTE:
                self.verified_profile = same_bearer and has_named_profile(body, args)
                if not self.verified_profile:
                    self.mismatch = True
            elif same_bearer and self.verified_profile and has_assignment(body, args):
                query = parse_qs(path.query)
                if query.get("serviceId") == [args.service] and query.get("assignee") == [args.assignee]:
                    self.refreshes[phase] += 1
                    return
                self.mismatch = True
            else:
                self.mismatch = True

    def wait(self, phase):
        deadline = time.monotonic() + 120
        while time.monotonic() < deadline:
            with self.lock:
                if self.exchange_denied:
                    raise RuntimeError("Native fixture token exchange was denied")
                if self.mismatch or self.exchange_count > 1:
                    raise RuntimeError("Native refresh used an unexpected worker or assignment")
                if self.exchange_count == 1 and self.refreshes[phase] >= 1:
                    return self.refreshes[phase]
            time.sleep(0.25)
        raise RuntimeError(f"Native refresh timed out (exchanges={self.exchange_count}, "
                           f"profile={self.verified_profile}, refreshes={self.refreshes}, phase={phase})")


def launch_and_check(android, phase):
    try:
        # The disposable Pixel emulator can leave a Launcher ANR dialog above Field.
        # Launch Field directly and keep its own error dialogs visible.
        android.shell("am", "force-stop", "com.google.android.apps.nexuslauncher")
        android.launch()
    except (RuntimeError, OSError, subprocess.SubprocessError):
        def probe(*command):
            try:
                return subprocess.check_output(
                    [*android.command, *command], stderr=subprocess.PIPE, timeout=10
                )
            except (OSError, subprocess.SubprocessError):
                return b""

        pid = probe("shell", "pidof", PACKAGE).strip()
        windows = probe("shell", "dumpsys", "window", "windows")
        focus = re.search(rb"^\s*mCurrentFocus=(.*)$", windows, re.MULTILINE)
        exits = probe("shell", "dumpsys", "activity", "exit-info", PACKAGE)
        exit_reason = re.search(rb"\breason=(\d+)\b", exits)
        evidence = {
            "phase": phase,
            "deviceConnected": probe("get-state").strip() == b"device",
            "appProcessRunning": bool(re.fullmatch(rb"[0-9]+( [0-9]+)*", pid)),
            "appWindowFocused": PACKAGE.encode() + b"/" in focus[1] if focus else None,
            "lastAppExitReason": int(exit_reason[1]) if exit_reason else None,
        }
        print(json.dumps(evidence), flush=True)
        raise


def run(args):
    url = urlsplit(args.url)
    if (url.scheme != "https" or url.hostname != "127.0.0.1" or not url.port
            or url.username or url.password or url.path not in ("", "/") or url.query or url.fragment
            or args.credentials.stat().st_mode & 0o077 or args.tls_key.stat().st_mode & 0o077):
        raise RuntimeError("Use a loopback HTTPS URL and private credentials and TLS key files")
    credentials = json.loads(args.credentials.read_text())
    username, password = credentials["username"], credentials["password"]
    args.personal_actor = readback(args, username, password)
    android = Android(args.adb, args.serial)
    if android.shell("getprop", "ro.kernel.qemu") != "1":
        raise RuntimeError("A disposable emulator is required")
    if android.shell("pm", "list", "packages", PACKAGE):
        raise RuntimeError("Use an emulator without Field installed")
    observer = Observer(args)
    device_port = f"tcp:{url.port}"
    reverse = [line.split() for line in android.adb("reverse", "--list").decode().splitlines()]
    previous = next((mapping[2] for mapping in reverse if len(mapping) == 3 and mapping[1] == device_port), None)
    if previous:
        raise RuntimeError("The disposable emulator already has a fixture port mapping")
    observer.thread.start()
    try:
        android.adb("reverse", device_port, f"tcp:{observer.server.server_port}")
        if "Success" not in android.adb("install", "--no-streaming", str(args.apk)).decode():
            raise RuntimeError("Field installation failed")
        launch_and_check(android, "first-launch")
        android.tap("More", kind="FrameLayout")
        android.tap("Account")
        enter(android, args.input_apk, username, password)
        android.tap("Sign in", kind="Button")
        def signed_in(root):
            for node in root.iter("node"):
                if (node.get("package") == PACKAGE
                        and node.get("text", "").startswith("Signed in as ")):
                    return True
            return None

        android.screen(signed_in, "the native Account signed-in label")
        first = observer.wait(0)
        android.shell("am", "force-stop", PACKAGE)
        with observer.lock:
            observer.phase = 1
        launch_and_check(android, "cold-relaunch")
        android.tap("More", kind="FrameLayout")
        android.tap("Account")
        android.screen(signed_in, "the restored Account signed-in label")
        resumed = observer.wait(1)
        readback(args, username, password)
        with args.apk.open("rb") as apk:
            digest = hashlib.file_digest(apk, "sha256").hexdigest()
        installed = android.shell("pm", "path", PACKAGE).removeprefix("package:")
        if android.shell("sha256sum", installed).split()[0] != digest:
            raise RuntimeError("Installed APK digest differed from the provided APK")
        args.report.write_text(json.dumps({
            "apkSha256": digest,
            "personalActorSha256": hashlib.sha256(args.personal_actor.encode()).hexdigest(),
            "initialAuthenticatedRefreshes": first,
            "relaunchAuthenticatedRefreshes": resumed,
            "coldRelaunch": True,
            "accountSignedInLabelChecks": 2,
            "workerAssignmentReadbacks": 2,
            "verifiedNamedActorAtDeploymentPrefix": observer.verified_profile,
            "taskId": args.task,
        }, indent=2) + "\n")
    finally:
        try:
            android.shell("rm", "-f", android.xml_path)
            android.adb("reverse", "--remove", device_port)
        finally:
            observer.server.shutdown()
            observer.server.server_close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    for option in ("serial", "url", "service", "task", "assignee"):
        parser.add_argument("--" + option, required=True)
    for option in ("apk", "input-apk", "ca", "tls-cert", "tls-key", "credentials", "report"):
        parser.add_argument("--" + option, type=Path, required=True)
    try:
        run(parser.parse_args())
    except (RuntimeError, OSError, ValueError, KeyError, subprocess.SubprocessError) as error:
        # Suppress raw protocol, device and subprocess messages.
        raise SystemExit(str(error) if type(error) is RuntimeError else type(error).__name__) from None


if __name__ == "__main__":
    main()
