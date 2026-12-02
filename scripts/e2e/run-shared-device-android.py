#!/usr/bin/env python3
"""Verify crew sign-out and account switching on the installed assigned-work APK."""

import argparse
import hashlib
import json
from pathlib import Path
import runpy
import subprocess
from types import SimpleNamespace

pilot = runpy.run_path(str(Path(__file__).with_name("run-assigned-work-android.py")))
PACKAGE = pilot["PACKAGE"]


def account(android, phase):
    pilot["launch_and_check"](android, phase)
    android.tap("More", kind="FrameLayout")
    android.tap("Account")


def signed_out(root):
    nodes = [node for node in root.iter("node") if node.get("package") == PACKAGE]
    if any(node.get("text", "").startswith(("Signed in as ", "Sign out", "Retry sign out")) for node in nodes):
        return None
    fields = [node.get("text", "") for node in nodes if node.get("class") == "android.widget.EditText"]
    enabled = any(node.get("text") == "Sign in" and node.get("class") == "android.widget.Button"
                  and node.get("enabled") == "true" for node in nodes)
    if enabled and len(fields) == 2 and fields[0] in ("", "Username") and fields[1] in ("", "API key / token"):
        return True
    return None


def run(args):
    state = args.state
    if any((state / name).stat().st_mode & 0o077 for name in ("worker.json", "worker-b.json", "tls.key")):
        raise RuntimeError("Use private worker and fixture key files")
    original = json.loads((state / "report.json").read_text())
    first_worker = json.loads((state / "worker.json").read_text())["username"]
    worker = json.loads((state / "worker-b.json").read_text())
    task = json.loads((state / "task-b.json").read_text())
    fixture = SimpleNamespace(url="https://127.0.0.1:5191", ca=state / "tls.crt", tls_cert=state / "tls.crt",
                              tls_key=state / "tls.key", task=task["taskId"], service=task["serviceId"],
                              assignee=task["assignee"], allow_other_assignments=True)
    fixture.personal_actor = pilot["readback"](fixture, worker["username"], worker["password"])
    if hashlib.sha256(fixture.personal_actor.encode()).hexdigest() == original["personalActorSha256"]:
        raise RuntimeError("The two fixture credentials resolved to the same personal account")
    android = pilot["Android"](args.adb, args.serial)
    if android.shell("getprop", "ro.kernel.qemu") != "1":
        raise RuntimeError("A disposable emulator is required")
    apk = android.shell("pm", "path", PACKAGE).removeprefix("package:")
    if android.shell("sha256sum", apk).split()[0] != original["apkSha256"]:
        raise RuntimeError("The installed APK differs from the original worker's artifact")
    port = "tcp:5191"
    if any(port in line.split()[1:2] for line in android.adb("reverse", "--list").decode().splitlines()):
        raise RuntimeError("Fixture port is already routed")
    observer = pilot["Observer"](fixture)
    observer.thread.start()
    mapped = False
    try:
        android.shell("am", "force-stop", PACKAGE)
        account(android, "original-account")
        android.element(f"Signed in as {first_worker}. Sync uses your account.")
        android.tap("Sign out", kind="Button")
        android.screen(signed_out, "empty sign-in fields after sign-out")
        android.shell("am", "force-stop", PACKAGE)
        android.adb("reverse", port, f"tcp:{observer.server.server_port}")
        mapped = True
        account(android, "signed-out-relaunch")
        android.screen(signed_out, "empty sign-in fields after cold relaunch")
        pilot["enter"](android, state / "input/input.apk", worker["username"], worker["password"])
        observer.expect_worker_sign_in(worker["username"], worker["password"])
        android.tap("Sign in", kind="Button")
        second_label = f"Signed in as {worker['username']}. Sync uses your account."
        android.element(second_label)
        signed_out_requests = observer.verify_signed_out_traffic()
        first = observer.wait(0)
        android.shell("am", "force-stop", PACKAGE)
        with observer.lock:
            observer.phase = 1
        account(android, "second-account-relaunch")
        android.element(second_label)
        resumed = observer.wait(1)
        pilot["readback"](fixture, worker["username"], worker["password"])
        args.report.write_text(json.dumps({
            "apkSha256": original["apkSha256"], "distinctPersonalAccounts": True,
            "emptySignInAfterSignOutAndRestart": True, "signedOutRelaunchCredentialRequests": signed_out_requests,
            "secondWorkerTokenExchanges": observer.exchange_count, "secondWorkerVerifiedProfile": observer.verified_profile,
            "secondWorkerAuthenticatedRefreshes": first, "secondWorkerRelaunchAuthenticatedRefreshes": resumed,
        }, indent=2) + "\n")
    finally:
        try:
            android.shell("rm", "-f", android.xml_path)
        finally:
            try:
                if mapped:
                    android.adb("reverse", "--remove", port)
            finally:
                observer.server.shutdown()
                observer.server.server_close()


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--adb", default="adb")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--state", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    try:
        run(parser.parse_args())
    except (OSError, KeyError, ValueError, subprocess.SubprocessError) as error:
        raise SystemExit(f"Installed shared-device gate failed ({type(error).__name__})") from None
