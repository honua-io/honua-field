import sys, subprocess, json, urllib.request, time, pathlib, base64, os
import websocket

base = pathlib.Path(
    os.environ.get("HONUA_SPIKE_RUN_DIR", pathlib.Path(__file__).resolve().parent)
)
serial = os.environ.get("ANDROID_SERIAL", "emulator-5554")
dest = base / "results"
dest.mkdir(exist_ok=True)
pkg = "io.honua.collect.spike"


def adb(*args, check=True):
    return subprocess.run(
        ["adb", "-s", serial, *map(str, args)],
        capture_output=True,
        check=check,
        text=True,
    ).stdout.strip()


def sh(*a):
    return adb("shell", *a)


def dump(n, v):
    (dest / n).write_text(v if isinstance(v, str) else json.dumps(v, indent=2))


def tabs():
    pid = sh("pidof", pkg)
    adb("forward", "tcp:9222", "localabstract:webview_devtools_remote_" + pid)
    return json.load(
        urllib.request.urlopen("http://localhost:9222/json/list", timeout=2)
    )


def call(ws, method, params=None):
    ws.send(json.dumps({"id": 1, "method": method, "params": params or {}}))
    while True:
        obj = json.loads(ws.recv())
        if obj.get("id") == 1:
            if "error" in obj:
                raise RuntimeError(obj["error"])
            return obj["result"]


def connection():
    return websocket.create_connection(
        tabs()[0]["webSocketDebuggerUrl"], suppress_origin=True, timeout=45
    )


def cdp(method, params=None):
    ws = connection()
    try:
        return call(ws, method, params)
    finally:
        ws.close()


def js(s):
    r = cdp(
        "Runtime.evaluate",
        {
            "expression": s,
            "returnByValue": True,
            "awaitPromise": True,
            "userGesture": True,
        },
    )
    if "exceptionDetails" in r:
        raise RuntimeError(r)
    return r["result"].get("value")


def wait(f, limit=20):
    start = time.monotonic()
    last = None
    while time.monotonic() - start < limit:
        try:
            last = f()
            if last:
                return last
        except Exception as ex:
            last = str(ex)
        time.sleep(0.17)
    raise RuntimeError("timeout / " + str(last))


def click(label):
    return js(
        'Array.from(document.querySelectorAll("button")).find(b=>b.textContent.includes('
        + json.dumps(label)
        + ")).click()"
    )


def ui():
    sh("uiautomator", "dump", "/sdcard/honua168-ui.xml")
    return sh("cat", "/sdcard/honua168-ui.xml")


def log():
    return "\n".join(
        line
        for line in adb("logcat", "-d", "-v", "epoch").splitlines()
        if any(
            tag in line
            for tag in ("HONUA168", "ActivityTaskManager:", "chromium:", "DOTNET:")
        )
    )


def eventtime(logs, key):
    line = next((x for x in reversed(logs.splitlines()) if key in x), None)
    return float(line.strip().split()[0]) if line else None


def cold():
    act = (
        sh("cmd", "package", "resolve-activity", "--brief", pkg)
        .splitlines()[-1]
        .strip()
    )
    stats = []
    for i in range(5):
        sh("am", "force-stop", pkg)
        adb("logcat", "-c")
        am = sh("log -t HONUA168 START_REQUEST; am start -W -n " + act)
        epoch = wait(lambda: js("window.honuaTodayEpoch"), 90)
        logs = log()
        dump("cold-" + str(i) + ".log", logs)
        t = epoch / 1000
        s = eventtime(logs, "START_REQUEST")
        stats.append(
            {
                "applicationMs": round((t - s) * 1000),
                "am": am,
                "today": js(
                    'document.querySelector("[data-testid=pending]").textContent'
                ),
            }
        )
        dump("cold.json", stats)
        print("cold", stats[-1], flush=True)


def pan():
    click("Map")
    wait(lambda: js('!!document.querySelector("#spike-map canvas")'), 35)
    click("Prepare and load")
    wait(
        lambda: js("document.querySelector('[role=status]').textContent").startswith(
            "Loaded 50000"
        ),
        120,
    )
    module = "./_content/Honua.Collect.Spike.Shared/map.js"
    import threading

    stats = []
    for i in range(5):
        layers = sh("dumpsys", "SurfaceFlinger", "--list").splitlines()
        candidates = [
            name for name in reversed(layers)
            if name.startswith(pkg + "/") and "MainActivity" in name and "Splash" not in name
        ]
        for name in candidates:
            timing = sh("dumpsys SurfaceFlinger --latency '" + name + "'").splitlines()
            if len(timing) > 1:
                layer = name
                break
        else:
            raise RuntimeError(f"Cannot identify an app presentation surface in {candidates}")
        sh("dumpsys SurfaceFlinger --latency-clear '" + layer + "'")
        samples = []
        stop = threading.Event()

        def sample():
            while not stop.is_set():
                samples.append(sh("dumpsys SurfaceFlinger --latency '" + layer + "'"))
                stop.wait(0.65)

        th = threading.Thread(target=sample)
        th.start()
        try:
            v = json.loads(js("import('" + module + "').then(m=>m.measure())"))
        finally:
            stop.set()
            th.join()
        samples.append(sh("dumpsys SurfaceFlinger --latency '" + layer + "'"))

        def frame_set(text):
            return {
                int(a.split()[1])
                for a in text.splitlines()
                if len(a.split()) == 3
                and a.split()[1].isdigit()
                and 0 < int(a.split()[1]) < 9000000000000000000
            }

        frames = sorted(frame_set("\n".join(samples)))
        fps = (
            round((len(frames) - 1) * 1e9 / (frames[-1] - frames[0]), 2)
            if len(frames) > 1
            else None
        )
        stats.append(
            {
                "map": v,
                "sfLayer": layer,
                "sfSamples": len(frames),
                "sfFps": fps,
                "sfFirstLastNs": frames[:: max(1, len(frames) - 1)],
            }
        )
        dump("pan.json", stats)
        dump("sf-" + str(i) + ".txt", "\n".join(samples))
        print("pan", i, v["renderEventsPerSecond"], fps, flush=True)


def tile():
    stats = []
    for i in range(5):
        click("Today")
        wait(lambda: js('!!document.querySelector("[data-testid=pending]")'))
        click("Map")
        wait(lambda: js('!!document.querySelector("#spike-map canvas")'))
        js("delete window.honuaTileMeasurement")
        ws = connection()
        try:
            doc = call(ws, "DOM.getDocument")["root"]["nodeId"]
            node = call(
                ws, "DOM.querySelector", {"nodeId": doc, "selector": "#archive"}
            )["nodeId"]
            call(
                ws,
                "DOM.setFileInputFiles",
                {
                    "nodeId": node,
                    "files": [
                        os.environ.get(
                            "ARCHIVE_PATH", "/sdcard/Download/portland.pmtiles"
                        )
                    ],
                },
            )
        finally:
            ws.close()
        v = wait(lambda: js("window.honuaTileMeasurement || null"), 30)
        print("tile", i, v, flush=True)
        stats.append(v)
        dump("tile.json", stats)
        (dest / f"tile-{i}.png").write_bytes(
            base64.b64decode(cdp("Page.captureScreenshot")["data"])
        )


def main():
    op = sys.argv[1]
    if op == "cold":
        cold()
    elif op == "pan":
        pan()
    elif op == "tile":
        tile()
    elif op == "js":
        print(json.dumps(js(sys.argv[2]), indent=2))
    elif op == "click":
        click(sys.argv[2])
    elif op == "ui":
        print(ui())
    elif op == "log":
        print(log())


if __name__ == "__main__":
    main()
