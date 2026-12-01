import argparse
import os
import re
import subprocess
import time

from capture import adb, click, dest, dump, eventtime, js, log, pkg, serial, sh, ui, wait
import xml.etree.ElementTree as ET


def camera_node(xml, patterns):
    for n in ET.fromstring(xml).iter("node"):
        txt = " ".join(n.get(k, "") for k in ("resource-id", "content-desc", "text"))
        if not any(re.search(pattern, txt, re.I) for pattern in patterns):
            continue
        x1, y1, x2, y2 = map(int, re.findall(r"-?\d+", n.get("bounds", "")))
        return (x1 + x2) // 2, (y1 + y2) // 2, txt
    return None


def screenshot(name):
    with (dest / name).open("wb") as f:
        subprocess.run(["adb", "-s", serial, "exec-out", "screencap", "-p"], stdout=f, check=True)


def form():
    click("Inspection")
    wait(lambda: js('!!document.getElementById("asset-name")'))


def photo():
    stats = []
    before = 0
    sh("pm", "grant", pkg, "android.permission.CAMERA")
    for i in range(6):
        form()
        js(
            "var entry=document.getElementById('asset-name');entry.value='Camera timing';entry.dispatchEvent(new Event('change',{bubbles:true}))"
        )
        click("Capture and queue")
        xml = ui()
        dump(f"camera-{i}-before.xml", xml)
        shutter = wait(
            lambda: camera_node(
                ui(),
                [
                    r":id/shutter_button",
                    r":id/photo_capture",
                    r" take photo",
                    r" take picture",
                    r" shutter ",
                ],
            ),
            20,
        )
        screenshot(f"camera-{i}-view.png")
        adb("logcat", "-c")
        sh(f"log -t HONUA168 SHUTTER; input tap {shutter[0]} {shutter[1]}")
        if i == 0:
            confirm = wait(
                lambda: camera_node(
                    ui(),
                    [
                        r":id/done_button",
                        r":id/btn_done",
                        r":id/review_done",
                        r":id/done ",
                        r" done ",
                        r"confirm",
                        r" use photo",
                    ],
                ),
                15,
            )
            dump("camera-confirm.xml", ui())
            screenshot("camera-confirm.png")
        else:
            time.sleep(0.28)
        sh(f"log -t HONUA168 CONFIRM; input tap {confirm[0]} {confirm[1]}")
        until = time.monotonic() + 20
        while time.monotonic() < until and not eventtime(
            log(), "HONUA168_PHOTO_OUTBOX_PERSISTED"
        ):
            if time.monotonic() > until - 19:
                node = camera_node(
                    ui(),
                    [
                        r":id/done_button",
                        r":id/btn_done",
                        r":id/review_done",
                        r":id/done ",
                        r" use photo",
                    ],
                )
                if node:
                    sh(f"input tap {node[0]} {node[1]}")
            time.sleep(0.1)
        logs = log()
        dump(f"photo-{i}.log", logs)
        start = eventtime(logs, "SHUTTER")
        end = eventtime(logs, "HONUA168_PHOTO_OUTBOX_PERSISTED")
        if not end:
            raise RuntimeError(
                "Photo did not persist: " + str(js("document.body.innerText"))
            )
        cnt = wait(
            lambda: js('document.querySelector("[data-testid=pending]")?.textContent')
        )
        n = int(cnt.split()[0])
        if i > 0 and n != before + 1:
            raise RuntimeError("pending count did not increment")
        before = n
        if i == 0:
            continue  # Calibrate camera confirmation coordinates, exclude discovery time.
        stats.append(
            {
                "shutterToPersistMs": round(1000 * (end - start)),
                "shutterToFirstConfirmMs": round(
                    1000 * (eventtime(logs, "CONFIRM") - start)
                ),
                "pending": n,
                "shutterControl": shutter,
                "confirmControl": confirm,
            }
        )
        print("photo", stats[-1], flush=True)
        dump("photo.json", stats)


def focus():
    form()
    adb("logcat", "-c")
    tb = os.environ.get(
        "TB_SERVICE", "com.google.android.marvin.talkback/.TalkBackService"
    )
    sh(
        "settings",
        "put",
        "secure",
        "enabled_accessibility_services",
        tb + ":io.honua.spikefocus/.FocusObserver",
    )
    sh("settings", "put", "secure", "accessibility_enabled", 1)
    time.sleep(2)
    dump("accessibility-services.txt", sh("dumpsys", "accessibility"))
    dump("focus-before-window.txt", sh("dumpsys", "activity", "activities"))
    w, h = map(int, re.findall(r"(\d+)x(\d+)", sh("wm", "size"))[-1])
    passed = False
    for i in range(30):
        sh(
            "input",
            "swipe",
            int(w * 0.22),
            int(h * 0.56),
            int(w * 0.78),
            int(h * 0.56),
            220,
        )
        time.sleep(0.4)
        logs = log()
        hit = [
            x for x in logs.splitlines() if "HONUA168FOCUS" in x and "pkg=" + pkg in x
        ]
        dump("focus-events.txt", "\n".join(hit))
        if all(
            any("EditText" in line and label.lower() in line.lower() for line in hit)
            for label in ["Asset name", "Notes"]
        ):
            passed = True
            print("Both editable fields focused by TalkBack", flush=True)
            break
    dump("focus-after-window.txt", sh("dumpsys", "activity", "activities"))
    dump("focus.log", log())
    screenshot("focus.png")
    print((dest / "focus-events.txt").read_text(), flush=True)
    if not passed:
        raise RuntimeError("TalkBack did not focus both labelled input fields")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("gate", choices=("photo", "focus"))
    gate = parser.parse_args().gate
    {"photo": photo, "focus": focus}[gate]()
