"""Test harness for the Windows host prototype of product logs (step 0, #2035).

Runs Vector as a plain user process (no service, no admin) against configs/*.yaml and the
HostWinTool helper, and prints the evidence used in FINDINGS.md.

Usage: python -I harness.py <q2|q2remove|q3|q3sec|q4|q4env|q6files|q6events|q6buffer|all>
Everything it creates lives under work\\<case>\\ (git-ignored).
"""
import ctypes
import json
import os
import shutil
import subprocess
import sys
import threading
import time
from collections import Counter, defaultdict
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

HERE = os.path.dirname(os.path.abspath(__file__))
WORK = os.path.join(HERE, "work")
VECTOR = os.path.join(WORK, "vector", "bin", "vector.exe")
TOOL = os.path.join(WORK, "tool-bin", "Release", "net8.0-windows", "HostWinTool.exe")
CONFIGS = os.path.join(HERE, "configs")
EVENT_PROVIDER = "Visual Studio Profiler"  # already registered under Application; writing needs no admin

CREATE_NEW_CONSOLE = 0x00000010


def log(msg):
    print(f"{time.strftime('%H:%M:%S')} {msg}", flush=True)


def fresh_case(name):
    path = os.path.join(WORK, name)
    if os.path.exists(path):
        shutil.rmtree(path)
    os.makedirs(path)
    return path


def render(template, case, out_path, **extra):
    with open(os.path.join(CONFIGS, template), encoding="utf-8") as f:
        text = f.read()
    text = text.replace("@CASE_DQ@", case.replace("\\", "\\\\"))
    text = text.replace("@CASE_FS@", case.replace("\\", "/"))
    text = text.replace("@CASE@", case)
    for key, value in extra.items():
        text = text.replace(f"@{key}@", value)
    os.makedirs(os.path.dirname(out_path), exist_ok=True)
    with open(out_path, "w", encoding="utf-8") as f:
        f.write(text)
    return out_path


class Vector:
    """Vector in its own (hidden) console so it can be stopped gracefully with CTRL+C."""

    def __init__(self, case, args, tag, env=None):
        self.log_path = os.path.join(case, f"vector-{tag}.log")
        self.log_file = open(self.log_path, "w", encoding="utf-8")
        si = subprocess.STARTUPINFO()
        si.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        si.wShowWindow = 0  # SW_HIDE
        full_env = dict(os.environ)
        full_env.update(env or {})
        self.proc = subprocess.Popen([VECTOR, "--color", "never"] + args, stdout=self.log_file,
                                     stderr=subprocess.STDOUT, creationflags=CREATE_NEW_CONSOLE,
                                     startupinfo=si, env=full_env)
        log(f"vector started pid={self.proc.pid} ({tag})")

    def stop(self, graceful=True, timeout=30):
        if self.proc.poll() is None:
            if graceful:
                # A separate process attaches to Vector's console and sends CTRL+C there.
                subprocess.run([sys.executable, "-I", __file__, "_ctrlc", str(self.proc.pid)], check=False)
            else:
                self.proc.kill()  # TerminateProcess: a crash, nothing flushed
            try:
                self.proc.wait(timeout)
            except subprocess.TimeoutExpired:
                log("vector did not stop in time, killing")
                self.proc.kill()
                self.proc.wait()
        self.log_file.close()
        log(f"vector stopped ({'graceful' if graceful else 'killed'}), exit={self.proc.returncode}")

    def grep(self, *needles):
        with open(self.log_path, encoding="utf-8", errors="replace") as f:
            return [line.rstrip() for line in f if any(n in line for n in needles)]


def ctrl_c(pid):
    k = ctypes.windll.kernel32
    k.FreeConsole()
    if not k.AttachConsole(pid):
        print(f"AttachConsole({pid}) failed: {ctypes.GetLastError()}")
        return
    k.SetConsoleCtrlHandler(None, True)
    k.GenerateConsoleCtrlEvent(0, 0)  # CTRL_C_EVENT to every process on that console
    time.sleep(1)
    k.FreeConsole()


def tool(*args, wait=True):
    cmd = [TOOL] + [str(a) for a in args]
    if wait:
        out = subprocess.run(cmd, capture_output=True, text=True)
        return (out.stdout + out.stderr).strip()
    return subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)


def read_out(path):
    if not os.path.exists(path):
        return []
    events = []
    with open(path, encoding="utf-8") as f:
        for line in f:
            line = line.strip()
            if line:
                events.append(json.loads(line))
    return events


def parse_message(event):
    try:
        return json.loads(event["message"])
    except (KeyError, ValueError, TypeError):
        return None


def root_dir(case, app, logname="main"):
    path = os.path.join(case, "Program Data", "HSM", "logs", app, logname)
    os.makedirs(path, exist_ok=True)
    return path


# ---------------------------------------------------------------- Q2: files held open by a writer
SHARES = ["Read", "ReadWrite", "ReadWriteDelete"]


def q2():
    case = fresh_case("q2")
    os.makedirs(os.path.join(case, "data"))
    cfg = render("q2-held-files.yaml", case, os.path.join(case, "vector.yaml"), REMOVE="")
    vec = Vector(case, ["--config", cfg], "run")
    time.sleep(3)
    writers = {}
    # Each writer: 300 lines, 10 ms apart, rolls every 100 lines while Vector holds the file.
    for share in SHARES:
        for mode in ("rename", "delete"):
            app = f"{mode}-{share.lower()}"
            path = os.path.join(root_dir(case, app), "app.log")
            writers[app] = (path, tool("write", path, share, 300, 10, 100, mode, 0, wait=False))
    for app, (path, proc) in writers.items():
        out, _ = proc.communicate()
        log(f"writer {app}:\n    " + "\n    ".join(out.strip().splitlines()))
    # A second writer run appends to the existing current file that Vector already holds open.
    for share in SHARES:
        app = f"rename-{share.lower()}"
        path = writers[app][0]
        out = tool("write", path, share, 50, 5)
        log(f"writer {app} reopen existing file held by Vector:\n    " + "\n    ".join(out.splitlines()))
    time.sleep(4)
    vec.stop()
    events = read_out(os.path.join(case, "out.jsonl"))
    by_app = defaultdict(list)
    for e in events:
        m = parse_message(e)
        if m:
            by_app[e.get("application")].append(((m["run"], m["gen"]), m["seq"], e.get("file")))
    for app in sorted(writers):
        got = by_app.get(app, [])
        keys = Counter((g, s) for g, s, _ in got)
        dups = sum(c - 1 for c in keys.values() if c > 1)
        files = sorted({os.path.basename(f) for _, _, f in got})
        expected = 300 + (50 if app.startswith("rename") else 0)
        log(f"RESULT {app}: received {len(got)} lines, unique {len(keys)}, expected {expected}, "
            f"duplicates {dups}, files {files}")
    sample = events[0] if events else {}
    log(f"sample event: {json.dumps(sample)}")
    for line in vec.grep("ERROR", "WARN"):
        log(f"vector: {line}")


# ---------------------------------------------------------------- Q2: removal of held files
def q2remove():
    case = fresh_case("q2remove")
    os.makedirs(os.path.join(case, "data"))
    remove = "    remove_after_secs: 3"
    cfg = render("q2-held-files.yaml", case, os.path.join(case, "vector.yaml"), REMOVE=remove)
    # The REMOVE line sits after the source block; indent it into the source.
    with open(cfg, encoding="utf-8") as f:
        text = f.read()
    with open(cfg, "w", encoding="utf-8") as f:
        f.write(text.replace("    read_from: beginning\n" + remove, "    read_from: beginning\n" + remove))
    vec = Vector(case, ["--config", cfg], "run")
    time.sleep(3)
    procs = {}
    # Writers write 20 lines, then pause 12 s with the handle open (Vector reaches EOF and waits
    # 3 s to remove), then write 20 more lines, then hold 3 s and close.
    for share in SHARES:
        path = os.path.join(root_dir(case, f"held-{share.lower()}"), "app.log")
        procs[share] = (path, tool("write", path, share, 40, 10, 0, "rename", 3, 20, 12, wait=False))
    for share, (path, proc) in procs.items():
        out, _ = proc.communicate()
        log(f"writer {share}:\n    " + "\n    ".join(out.strip().splitlines()))
    for _ in range(8):
        time.sleep(4)
        log("after writers closed: " + ", ".join(f"{s} exists={os.path.exists(p)}" for s, (p, _) in procs.items()))
    vec.stop()
    events = read_out(os.path.join(case, "out.jsonl"))
    by_app = defaultdict(list)
    for e in events:
        m = parse_message(e)
        if m:
            by_app[e.get("application")].append(m["seq"])
    for share in SHARES:
        seqs = by_app.get(f"held-{share.lower()}", [])
        log(f"RESULT {share}: Vector received {len(seqs)} of 40 lines; max seq {max(seqs) if seqs else None}")
    for line in vec.grep("remov", "Remov", "delet", "ERROR", "WARN"):
        log(f"vector: {line}")

    # Deleting by another process while the writer holds the file and Vector has read it all.
    case2 = fresh_case("q2delete")
    os.makedirs(os.path.join(case2, "data"))
    cfg2 = render("q2-held-files.yaml", case2, os.path.join(case2, "vector.yaml"), REMOVE="")
    vec2 = Vector(case2, ["--config", cfg2], "run")
    time.sleep(3)
    holders = {}
    for share in SHARES:
        path = os.path.join(root_dir(case2, f"other-{share.lower()}"), "app.log")
        holders[share] = (path, tool("write", path, share, 10, 10, 0, "rename", 10, wait=False))
    time.sleep(4)  # Vector has read all 10 lines; writers hold their handles
    for share, (path, _) in holders.items():
        log(f"probe {share} while writer holds it: {tool('probe', path)}")
    for share, (path, _) in holders.items():
        log(f"another process deletes {share} file held by writer and Vector: {tool('delete', path)}")
    for share, (path, proc) in holders.items():
        out, _ = proc.communicate()
        log(f"writer {share}:\n    " + "\n    ".join(out.strip().splitlines()))
    for share, (path, _) in holders.items():
        if os.path.exists(path):
            log(f"probe {share} after the writer closed (Vector still has it open): {tool('probe', path)}")
    vec2.stop()


# ---------------------------------------------------------------- Q3: Windows Event Log
def count_tags(events):
    tags = Counter()
    seqs = defaultdict(Counter)
    for e in events:
        msg = str(e.get("message", ""))
        if "hsm-prototype" in msg:
            parts = msg.split()
            tag, seq = parts[1], parts[2]
            tags[tag] += 1
            seqs[tag][seq] += 1
    return {t: (tags[t], len(seqs[t]), sum(c - 1 for c in seqs[t].values() if c > 1)) for t in sorted(tags)}


def q3(read_existing="false", case_name="q3"):
    case = fresh_case(case_name)
    os.makedirs(os.path.join(case, "data"))
    cfg = render("q3-eventlog.yaml", case, os.path.join(case, "vector.yaml"),
                 PROVIDER=EVENT_PROVIDER, READ_EXISTING=read_existing)
    run_id = time.strftime("%H%M%S")
    t = lambda name: f"{case_name}-{run_id}-{name}"  # unique tags per run
    log(f"pre-existing events written before the first start: {tool('event', EVENT_PROVIDER, 5, t('PRE'))}")
    vec = Vector(case, ["--config", cfg], "run1")
    time.sleep(6)
    log(tool("event", EVENT_PROVIDER, 20, t("RUNNING1")))
    time.sleep(8)
    vec.stop(graceful=True)
    log(tool("event", EVENT_PROVIDER, 20, t("STOPPED")))
    vec = Vector(case, ["--config", cfg], "run2")
    time.sleep(6)
    log(tool("event", EVENT_PROVIDER, 20, t("RUNNING2")))
    time.sleep(8)
    log(tool("event", EVENT_PROVIDER, 20, t("BEFORECRASH")))
    time.sleep(1.5)  # shorter than checkpoint_interval_secs (5)
    vec.stop(graceful=False)
    log(tool("event", EVENT_PROVIDER, 10, t("AFTERCRASH")))
    vec = Vector(case, ["--config", cfg], "run3")
    time.sleep(10)
    vec.stop(graceful=True)
    events = read_out(os.path.join(case, "out.jsonl"))
    log(f"RESULT read_existing_events={read_existing}: total {len(events)} events")
    for tag, (n, uniq, dups) in count_tags(events).items():
        log(f"RESULT tag {tag}: received {n}, unique {uniq}, duplicates {dups}")
    if events:
        log(f"sample event: {json.dumps(events[0])}")
    log("data dir contents: " + ", ".join(
        os.path.relpath(os.path.join(r, f), case) for r, _, fs in os.walk(os.path.join(case, "data")) for f in fs))
    for name in ("run1", "run2", "run3"):
        p = os.path.join(case, f"vector-{name}.log")
        with open(p, encoding="utf-8", errors="replace") as f:
            for line in f:
                if any(k in line for k in ("ERROR", "WARN", "windows_event_log", "checkpoint", "bookmark")):
                    log(f"vector {name}: {line.rstrip()}")


def q3sec():
    """Security (access denied for a non-admin) and a missing channel next to Application."""
    case = fresh_case("q3sec")
    os.makedirs(os.path.join(case, "data"))
    vec = Vector(case, ["--config", os.path.join(CONFIGS, "q3-security-and-missing.yaml")], "run")
    time.sleep(6)
    tag = f"q3sec-{time.strftime('%H%M%S')}"
    log(tool("event", EVENT_PROVIDER, 3, tag))
    time.sleep(8)
    log(f"vector still running after the other sources failed: {vec.proc.poll() is None}")
    vec.stop()
    got = [e for e in read_out(os.path.join(case, "out.jsonl")) if tag in str(e.get("message"))]
    log(f"RESULT Application source delivered {len(got)} of 3 events after Security and the missing channel failed")
    for line in vec.grep("WARN", "ERROR"):
        log(f"vector: {line}")


# ---------------------------------------------------------------- Q4: config directory
def q4():
    case = fresh_case("q4")
    os.makedirs(os.path.join(case, "data"))
    conf = os.path.join(case, "conf.d")
    os.makedirs(conf)
    render("q4/00-global.yaml", case, os.path.join(conf, "00-global.yaml"))
    render("q4/src_a.yaml", case, os.path.join(conf, "src_a.yaml"))
    writers = {}
    for app in ("app-a", "app-b", "app-c"):
        path = os.path.join(root_dir(case, app), "app.log")
        # 100 ms per line for ~75 s
        writers[app] = tool("write", path, "ReadWriteDelete", 750, 100, wait=False)
    vec = Vector(case, ["--config-dir", conf, "--watch-config"], "run")
    marks = []

    def mark(what):
        marks.append((time.time(), what))
        log(f"STEP {what}")

    time.sleep(8)
    mark("add src_b.yaml")
    render("q4/src_b.yaml", case, os.path.join(conf, "src_b.yaml"))
    time.sleep(10)
    mark("modify src_b.yaml (forward slashes + offset_key)")
    render("q4/src_b.modified.yaml", case, os.path.join(conf, "src_b.yaml"))
    time.sleep(10)
    mark("add invalid src_bad.yaml")
    render("q4/src_bad.yaml", case, os.path.join(conf, "src_bad.yaml"))
    time.sleep(10)
    mark("remove src_bad.yaml")
    os.remove(os.path.join(conf, "src_bad.yaml"))
    time.sleep(8)
    mark("add sources\\src_c.yaml (namespaced subfolder)")
    render("q4/src_c.namespaced.yaml", case, os.path.join(conf, "sources", "src_c.yaml"))
    time.sleep(10)
    mark("remove src_b.yaml")
    os.remove(os.path.join(conf, "src_b.yaml"))
    time.sleep(10)
    mark("end")
    vec.stop()
    for p in writers.values():
        p.kill()
    events = read_out(os.path.join(case, "out.jsonl"))
    start = marks[0][0] - 8
    per_app = defaultdict(list)
    for e in events:
        m = parse_message(e)
        ts = e.get("timestamp")
        app = os.path.basename(os.path.dirname(os.path.dirname(e.get("file", ""))))
        per_app[app].append((m["seq"] if m else None, "offset_after_modify" in e, ts))
    for when, what in marks:
        log(f"mark +{when - start:5.1f}s {what}")
    for app, rows in sorted(per_app.items()):
        seqs = [s for s, _, _ in rows if s is not None]
        modified = sum(1 for _, mod, _ in rows if mod)
        dups = sum(c - 1 for c in Counter(seqs).values() if c > 1)
        log(f"RESULT {app}: {len(rows)} lines, seq {min(seqs)}..{max(seqs)}, duplicates {dups}, "
            f"lines with offset_after_modify {modified}, first ts {rows[0][2]}, last ts {rows[-1][2]}")
    for line in vec.grep("Reload", "reload", "ERROR", "WARN", "Configuration", "config"):
        log(f"vector: {line}")


def q4env():
    case = fresh_case("q4env")
    os.makedirs(os.path.join(case, "data-env"))
    root_dir(case, "app-a")
    root_dir(case, "app-b")
    tool("write", os.path.join(case, "Program Data", "HSM", "logs", "app-a", "main", "app.log"), "ReadWrite", 5, 1)
    tool("write", os.path.join(case, "Program Data", "HSM", "logs", "app-b", "main", "app.log"), "ReadWrite", 5, 1)
    cfg = render("q4/env.yaml", case, os.path.join(case, "env.yaml"))
    env = dict(os.environ, HSMTEST_ROOT=case)
    for flags in ([], ["--dangerously-allow-env-var-interpolation"]):
        out = subprocess.run([VECTOR, "--color", "never"] + flags + ["validate", "--no-environment", cfg],
                             capture_output=True, text=True, env=env)
        log(f"validate {flags or '(default)'} exit={out.returncode}:\n    " +
            "\n    ".join((out.stdout + out.stderr).strip().splitlines()[:12]))
    for flags in ([], ["--dangerously-allow-env-var-interpolation"]):
        out_file = os.path.join(case, "out-env.jsonl")
        if os.path.exists(out_file):
            os.remove(out_file)
        shutil.rmtree(os.path.join(case, "data-env"))
        os.makedirs(os.path.join(case, "data-env"))
        vec = Vector(case, flags + ["--config", cfg], "run" + ("-flag" if flags else "-default"),
                     env={"HSMTEST_ROOT": case})
        time.sleep(6)
        vec.stop()
        events = read_out(out_file)
        files = Counter(os.path.basename(os.path.dirname(os.path.dirname(e["file"]))) for e in events)
        log(f"RESULT run {flags or '(default)'}: {len(events)} events by app {dict(files)}")
        for line in vec.grep("ERROR", "WARN", "interpolat", "HSMTEST"):
            log(f"vector: {line}")


# ---------------------------------------------------------------- Q6: data directory and restart
def q6files():
    case = fresh_case("q6files")
    os.makedirs(os.path.join(case, "data"))
    cfg = render("q2-held-files.yaml", case, os.path.join(case, "vector.yaml"), REMOVE="")
    path = os.path.join(root_dir(case, "app"), "app.log")
    tool("write", path, "ReadWrite", 100, 1)
    vec = Vector(case, ["--config", cfg], "run1")
    time.sleep(5)
    vec.stop()
    tool("write", path, "ReadWrite", 50, 1)  # appended while Vector is stopped
    data_files = [os.path.relpath(os.path.join(r, f), case) for r, _, fs in os.walk(os.path.join(case, "data")) for f in fs]
    log(f"data dir after graceful stop: {data_files}")
    for f in data_files:
        if f.endswith(".json"):
            with open(os.path.join(case, f), encoding="utf-8") as fh:
                log(f"{f}: {fh.read()[:600]}")
    vec = Vector(case, ["--config", cfg], "run2")
    time.sleep(5)
    vec.stop()
    events = read_out(os.path.join(case, "out.jsonl"))
    log(f"RESULT restart with data dir kept: {len(events)} events (expected 150)")
    msgs = Counter(e["message"] for e in events)  # each line carries its writer run id
    log(f"RESULT restart with data dir kept: distinct lines {len(msgs)}, repeated lines {sum(c - 1 for c in msgs.values())}")
    shutil.rmtree(os.path.join(case, "data"))
    os.makedirs(os.path.join(case, "data"))
    vec = Vector(case, ["--config", cfg], "run3-datadir-lost")
    time.sleep(5)
    vec.stop()
    events = read_out(os.path.join(case, "out.jsonl"))
    msgs = Counter(e["message"] for e in events)
    log(f"RESULT after data dir lost: {len(events)} events in total, repeated lines {sum(c - 1 for c in msgs.values())}")


def q6events():
    case = fresh_case("q6events")
    os.makedirs(os.path.join(case, "data"))
    for read_existing in ("false", "true"):
        cfg = render("q3-eventlog.yaml", case, os.path.join(case, f"vector-{read_existing}.yaml"),
                     PROVIDER=EVENT_PROVIDER, READ_EXISTING=read_existing)
        run_id = time.strftime("%H%M%S")
        vec = Vector(case, ["--config", cfg], f"warm-{read_existing}")
        time.sleep(6)
        log(tool("event", EVENT_PROVIDER, 5, f"q6-{run_id}-WARM"))
        time.sleep(7)
        vec.stop()
        shutil.rmtree(os.path.join(case, "data"))
        os.makedirs(os.path.join(case, "data"))
        log(tool("event", EVENT_PROVIDER, 5, f"q6-{run_id}-WHILELOST"))
        before = len(read_out(os.path.join(case, "out.jsonl")))
        vec = Vector(case, ["--config", cfg], f"lost-{read_existing}")
        time.sleep(15)
        vec.stop()
        events = read_out(os.path.join(case, "out.jsonl"))[before:]
        tags = count_tags(events)
        log(f"RESULT data dir lost, read_existing_events={read_existing}: {len(events)} events after restart; "
            f"WHILELOST {tags.get(f'q6-{run_id}-WHILELOST')}, distinct tags {len(tags)}")
        shutil.rmtree(os.path.join(case, "data"))
        os.makedirs(os.path.join(case, "data"))


class Stub(BaseHTTPRequestHandler):
    lines = 0
    accept = True

    def do_POST(self):
        body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
        if not Stub.accept:
            self.send_response(503)
            self.end_headers()
            return
        Stub.lines += body.count(b"\n") + (0 if body.endswith(b"\n") else 1)
        self.send_response(200)
        self.end_headers()

    def log_message(self, *args):
        pass


def q6buffer():
    case = fresh_case("q6buffer")
    os.makedirs(os.path.join(case, "data"))
    cfg = render("q6-buffer.yaml", case, os.path.join(case, "vector.yaml"))
    path = os.path.join(root_dir(case, "app"), "app.log")
    server = ThreadingHTTPServer(("127.0.0.1", 18301), Stub)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    Stub.accept = False  # server "down": every request answered 503
    tool("write", path, "ReadWrite", 200, 1)
    vec = Vector(case, ["--config", cfg], "run1-server-down")
    time.sleep(8)
    vec.stop(graceful=False)  # a crash while the lines are only in the disk buffer
    files = []
    for r, _, fs in os.walk(os.path.join(case, "data")):
        for f in fs:
            p = os.path.join(r, f)
            files.append(f"{os.path.relpath(p, case)} ({os.path.getsize(p)} B)")
    log("data dir with undelivered lines: " + "; ".join(files))
    Stub.accept = True
    vec = Vector(case, ["--config", cfg], "run2-server-up")
    time.sleep(10)
    vec.stop()
    log(f"RESULT stub received {Stub.lines} lines after restart (200 written while it refused)")
    server.shutdown()
    for line in vec.grep("ERROR", "WARN"):
        log(f"vector: {line}")


if __name__ == "__main__":
    what = sys.argv[1] if len(sys.argv) > 1 else "all"
    # The shell that started us may ignore CTRL+C, and child processes inherit that flag, so
    # Vector would never see the graceful-stop event. Re-enable it before starting children.
    ctypes.windll.kernel32.SetConsoleCtrlHandler(None, False)
    if what == "_ctrlc":
        ctrl_c(int(sys.argv[2]))
        sys.exit(0)
    for name in ([what] if what != "all" else ["q2", "q2remove", "q3", "q3sec", "q4", "q4env", "q6files", "q6events", "q6buffer"]):
        log(f"==================== {name}")
        if name == "q3true":
            q3("true", "q3true")
        else:
            globals()[name]()
