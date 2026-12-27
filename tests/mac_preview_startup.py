"""Exercise the signed app's startup reads, activity hooks and update handoff on a macOS runner."""

from contextlib import contextmanager, nullcontext, suppress
import hashlib
import json
import os
from pathlib import Path
import plistlib
import socket
import stat
import subprocess
import sys
from tempfile import TemporaryDirectory
import time
import unicodedata
import uuid


SESSION, TURN = str(uuid.UUID(int=1)), str(uuid.UUID(int=2))
EVENTS = {"UserPromptSubmit": 0, "PermissionRequest": 3, "Stop": 1, "Interrupt": 1, "SessionEnd": 2}
DOMAIN = "com.xinghaihushen.stellatide.mac.preview"


def activity_reply(work, request):
    method, params = request["method"], request["params"]
    hooks = work / ".codex" / "hooks.json"
    if method == "hooks/list" and params["cwds"] == [str(hooks.parent)]:
        entries = json.loads(hooks.read_text())["hooks"]
        return {"data": [{"hooks": [
            {"eventName": name[0].lower() + name[1:], "command": groups[0]["hooks"][0]["command"],
             "handlerType": "command", "enabled": True, "timeoutSec": 3, "trustStatus": "trusted",
             "source": "user", "sourcePath": str(hooks)} for name, groups in entries.items()
        ]}]}
    if method == "thread/turns/list" and params["threadId"] == SESSION and params["itemsView"] == "notLoaded":
        if (work / "complete").exists():
            return {"data": [{"id": TURN, "status": "completed", "completedAt": int(time.time())}]}
        (work / "running").touch()
        return {"data": [{"id": TURN, "status": "inProgress"}]}
    if method == "thread/list" and params["includedThreadIds"] == [SESSION]:
        read = (work / "read").exists()
        if not read:
            (work / "unread-checked").touch()
        receipt = {"revision": "2" if read else "1",
                   "firstUnread": None if read else {"type": "turn", "turnId": TURN}}
        return {"data": [{"id": SESSION}], "readStates": {SESSION: receipt}}
    raise SystemExit(1)


def fake_cli():
    # Even a version probe is premature while the previous process owns the app.
    work = Path(__file__).parent
    (work / "cli-started").touch()
    if sys.argv[1:] == ["--version"]:
        print("codex-cli 0.123.4")
        return
    if sys.argv[1:] != ["app-server"]:
        raise SystemExit(1)
    # The kernel releases this lock even if the app stops the client abruptly.
    # Count every launch, including a client that never sends a request.
    import fcntl
    with (work / f"client-{uuid.uuid4().hex}").open("x") as client:
        fcntl.flock(client, fcntl.LOCK_EX)
        serve_client(work, client)


def serve_client(work, client):
    for method, request_id in (("initialize", 1), ("initialized", None)):
        message = json.loads(input())
        if (message.get("method"), message.get("id")) != (method, request_id):
            raise SystemExit(1)
        if method == "initialize":
            experimental = message["params"].get("capabilities", {}).get("experimentalApi", False)
            print('{"id":1,"result":{}}', flush=True)
    # Both history and activity use experimentalApi. Only activity may reuse its connection.
    role = None
    for line in sys.stdin:
        request = json.loads(line)
        first = role is None
        if first and experimental is False and request == {"method": "account/rateLimits/read", "id": 2}:
            role = "quota"
            result = {"accountId": "synthetic",
                      "rateLimits": {"primary": {"usedPercent": 2, "windowDurationMins": 300}}}
        elif first and experimental is True and request == {"method": "account/usage/read", "id": 2}:
            role = "tokens"
            result = {"summary": {"lifetimeTokens": 123},
                      "dailyUsageBuckets": [{"startDate": time.strftime("%Y-%m-%d"), "tokens": 12}]}
        elif (role in (None, "activity") and experimental is True and
              request["method"] in ("hooks/list", "thread/turns/list", "thread/list")):
            role = "activity"
            result = activity_reply(work, request)
        else:
            client.write("invalid")
            raise SystemExit(1)
        if first:
            # The app can dispose its CLI as soon as it receives the reply.
            client.write("trust" if request["method"] == "hooks/list" else role)
            client.flush()
        print(json.dumps({"id": request["id"], "result": result}), flush=True)


def app_environment(work):
    cli = work / "codex"
    cli.write_bytes(f"#!{sys.executable} -I\n".encode() + Path(__file__).read_bytes())
    cli.chmod(0o700)
    return {
        "HOME": str(work), "TMPDIR": str(work), "PATH": "/usr/bin:/bin",
        "CODEX_HOME": str(work / ".codex"), "STELLATIDE_CODEX_PATH": str(cli),
        "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(work / "runtime"),
    }


def check_localization(executable, work):
    # Run the signed single-file app, not the test build with loose satellite assemblies.
    env = app_environment(work)
    for language in ("zh-CN", "en-US"):
        zh = language == "zh-CN"
        try:
            result = subprocess.run([executable, "--check-localization", language], cwd=work, env=env,
                                    stdin=subprocess.DEVNULL, capture_output=True, timeout=15)
            panel = json.loads(result.stdout)
        except (subprocess.TimeoutExpired, UnicodeDecodeError, json.JSONDecodeError):
            raise SystemExit(f"Missing or invalid {language} localization sample.") from None
        if result.returncode or (work / "cli-started").exists():
            raise SystemExit(f"Unexpected launch during the {language} localization check.")
        if panel != {
            "Name": "每周额度" if zh else "Weekly quota",
            "Reset": "周六 21:34 重置" if zh else "Resets Sat 21:34",
            "Margin": "余量 0%" if zh else "Margin 0%",
            "Labels": (["累计 Token", "单日 Token 峰值", "最长任务时长", "当前连续天数", "最长连续天数"] if zh else
                       ["Lifetime tokens", "Peak daily tokens", "Longest turn", "Current streak", "Longest streak"]),
            "Values": (["123", "12", "22 小时 48 分钟", "0 天", "4 天"] if zh else
                       ["123", "12", "22h 48m", "0 days", "4 days"]),
            "Today": "12 Token" if zh else "12 tokens",
        }:
            raise SystemExit(f"Unexpected {language} quota or token labels in the signed app.")


def source_settings(work, mode):
    if mode == "damaged":
        return '{"CodexEnabled":true}'
    agy = mode == "antigravity"
    return json.dumps({
        "CodexEnabled": mode == "codex", "AntigravityEnabled": agy,
        "Pinned": int(agy), "Group": 0, "Window": 0, "SetupComplete": mode != "setup", "CodexWindow": None,
        # An explicit missing path keeps the check independent of installed software.
        "AgyPath": str(work / "missing" / "agy") if agy else None,
    })


@contextmanager
def saved_sources(executable, env, work, mode, monitor):
    # macOS preferences can be served by a per-user daemon even with a private
    # HOME. Exercise the signed app's own domain only on a clean Actions runner.
    root = os.environ.get("RUNNER_TEMP")
    if (sys.platform != "darwin" or os.environ.get("GITHUB_ACTIONS") != "true" or not root or
            not executable.resolve(strict=True).is_relative_to(Path(root).resolve(strict=True)) or
            plistlib.loads((executable.parents[1] / "Info.plist").read_bytes())["CFBundleIdentifier"] != DOMAIN):
        raise SystemExit("Source setup requires the signed preview in a temporary GitHub Actions runner.")

    def defaults(*args):
        result = subprocess.run(["/usr/bin/defaults", *args], env=env, stdin=subprocess.DEVNULL,
                                capture_output=True, timeout=10)
        if result.returncode:
            raise SystemExit("Unable to prepare or restore the Mac preview test preferences.")
        return result.stdout

    def read():
        domains = {item.strip() for item in defaults("domains").decode().split(",")}
        return plistlib.loads(defaults("export", DOMAIN, "-")) if DOMAIN in domains else {}

    keys = {"QuotaSources", "MonitorCodexSessions", "DisabledPlugins", "DisableUpdateCheckOnLaunch",
            "GitHubUpdateChannel", "MenuDisplayMode", "PanelTheme", "InterfaceLanguage", "TimeFormat",
            "MenuIconOnly", "CodexResetReauthorizationRequired"}
    if keys.intersection(read()):
        raise SystemExit("Mac preview preferences already exist. Use a clean runner to avoid overwriting them.")

    # The first launch and an accepted legacy handoff persist their own initial
    # source record. A legacy preference whose value is zero still counts.
    expected = {}
    if mode == "legacy":
        expected["MonitorCodexSessions"] = 0
    else:
        initial = {"fresh": "setup", "upgrade": "codex"}.get(mode, mode)
        expected["QuotaSources"] = source_settings(work, initial)
        if monitor:
            expected["MonitorCodexSessions"] = 1
    try:
        for key, value in expected.items():
            if key == "QuotaSources" and mode in ("fresh", "upgrade"):
                continue
            defaults("write", DOMAIN, key, "-int" if isinstance(value, int) else "-string", str(value))
        yield
    finally:
        stored = read()
        for key, value in expected.items():
            if key not in stored:
                continue
            if mode in ("fresh", "upgrade") and key == "QuotaSources":
                matches = json.loads(stored[key]) == json.loads(value)
            else:
                matches = stored[key] == value
            if not matches:
                raise SystemExit("Unexpected Mac preview preferences. Leaving the changed key untouched.")
            defaults("delete", DOMAIN, key)
        if keys.intersection(read()):
            raise SystemExit("Mac preview test preferences were not restored.")
    if not expected.keys() <= stored.keys():
        raise SystemExit("Mac preview did not retain the expected source settings.")


@contextmanager
def launch(executable, work, *arguments, monitor=False, sources=None):
    env = app_environment(work)
    # A second launch shares the first instance's already prepared domain.
    preferences = saved_sources(executable, env, work, sources, monitor) if sources else nullcontext()
    # Transient arguments must never override an explicit opt-out or establish
    # an old installation. GitHub responses are simulated in unit tests.
    if sources == "disabled":
        arguments = (*arguments, "-QuotaSources", source_settings(work, "codex"))
    with preferences, subprocess.Popen([executable, "-DisableUpdateCheckOnLaunch", "1",
                                        "-MonitorCodexSessions", "0", *arguments],
                                       cwd=work, env=env, stdin=subprocess.DEVNULL,
                                       stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as app:
        try:
            yield app, env
        finally:
            if app.poll() is None:
                app.kill()


def activity_directory(work, codex):
    key = hashlib.sha256(str(codex).encode()).hexdigest()[:16].upper()
    return work / ".stellatide" / key


def invoke_hook(executable, env, event):
    permission = event == "PermissionRequest"
    argument = "--activity-permission" if permission else "--activity-hook"
    payload = {"hook_event_name": event, "session_id": SESSION, "turn_id": TURN,
               "prompt": "private prompt", "tool_input": {"command": "private command"}}
    try:
        result = subprocess.run([executable, argument], cwd=env["HOME"], env=env,
                                input=json.dumps(payload).encode(), capture_output=True, timeout=3)
    except subprocess.TimeoutExpired:
        raise SystemExit(f"{event} did not exit within the Codex hook deadline.") from None
    # Permission requests must leave all approval decisions to Codex.
    expected = b"" if permission else b'{"continue":true}\n'
    if result.returncode or result.stderr or result.stdout != expected:
        raise SystemExit(f"Unexpected {event} output or exit status.")


def check_activity_hooks(executable, work):
    env = app_environment(work)
    codex = work / "separate profile"
    codex.mkdir(mode=0o700)
    env["CODEX_HOME"] = str(codex) + "/"
    directory = activity_directory(work, codex)
    invoke_hook(executable, env, "UserPromptSubmit")
    invoke_hook(executable, env, "PermissionRequest")
    if directory.parent.exists() or any(codex.iterdir()):
        raise SystemExit("Activity hooks wrote local state with the menu app closed.")

    directory.parent.mkdir(mode=0o700)
    directory.mkdir(mode=0o700)
    path = directory / "a.sock"
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as listener:
        listener.bind(str(path))
        path.chmod(0o600)
        listener.listen(1)
        listener.settimeout(2)
        for event, kind in EVENTS.items():
            invoke_hook(executable, env, event)
            try:
                peer, _ = listener.accept()
                with peer:
                    peer.settimeout(2)
                    with peer.makefile("rb") as stream:
                        data = stream.read(1025)
                frame = json.loads(data)
            except TimeoutError:
                raise SystemExit(f"Missing or incomplete {event} activity frame.") from None
            except (json.JSONDecodeError, UnicodeDecodeError):
                raise SystemExit(f"Invalid {event} activity frame.") from None
            ticks = frame.pop("TimestampTicks", None) if isinstance(frame, dict) else None
            expected = {"Kind": kind, "SessionId": SESSION, "TurnId": None if kind == 2 else TURN}
            if len(data) > 1024 or type(ticks) is not int or ticks <= 0 or frame != expected:
                raise SystemExit(f"Unexpected or excessive {event} activity metadata.")
    if (work / "cli-started").exists():
        raise SystemExit("Running a hook launched a CLI.")


def trust_client_exited(work):
    import fcntl
    for path in work.glob("client-*"):
        with path.open() as client:
            if client.read() != "trust":
                continue
            try:
                fcntl.flock(client, fcntl.LOCK_SH | fcntl.LOCK_NB)
            except BlockingIOError:
                return False
            return True
    return False


def check_activity_monitor(executable, work):
    codex = work / ".codex"
    codex.mkdir(mode=0o700)
    hooks = codex / "hooks.json"
    quoted = "'" + str(executable).replace("'", "'\\''") + "'"
    entries = {}
    for name in EVENTS:
        command = quoted + (" --activity-permission" if name == "PermissionRequest" else " --activity-hook")
        entries[name] = [{"hooks": [{"type": "command", "command": command, "timeout": 3}]}]
    hooks.write_text(json.dumps({"hooks": entries}))
    hooks.chmod(0o600)
    directory = activity_directory(work, codex)
    reminders = directory / "activity-reminders.json"
    with launch(executable, work, monitor=True, sources="codex") as (app, env):
        def wait_for(stage, ready):
            deadline = time.monotonic() + 15
            while not ready():
                if app.poll() is not None or time.monotonic() >= deadline:
                    raise SystemExit(f"Mac activity check failed at {stage}.")
                time.sleep(0.1)

        wait_for("trusted listener", (directory / "a.sock").is_socket)
        # The first turn poll and trust-only idle timeout both take three seconds.
        # Exercise a definite reconnect, then require one client for all turn and read checks.
        wait_for("idle trust client exit", lambda: trust_client_exited(work))
        invoke_hook(executable, env, "UserPromptSubmit")
        wait_for("running turn", (work / "running").exists)
        invoke_hook(executable, env, "Stop")
        (work / "complete").touch()
        wait_for("unread result", lambda: reminders.exists() and (work / "unread-checked").exists())
        if stat.S_IMODE(directory.stat().st_mode) != 0o700 or stat.S_IMODE(reminders.stat().st_mode) != 0o600:
            raise SystemExit("The activity reminder is not private.")
        saved = json.loads(reminders.read_text())
        # A single confirmed completion, with no prompt, command or title.
        if not isinstance(saved, list) or len(saved) != 1 or not isinstance(saved[0], dict):
            raise SystemExit("Expected one activity reminder.")
        ticks = saved[0].pop("TimestampTicks", None)
        if type(ticks) is not int or ticks <= 0 or saved != [{"SessionId": SESSION, "TurnId": TURN, "Status": 2}]:
            raise SystemExit("Unexpected data in the saved activity reminder.")
        (work / "read").touch()
        wait_for("read receipt", lambda: json.loads(reminders.read_text()) == [])
        check_startup_reads(app, work, monitor=True)


def check_startup_reads(app, work, *, tokens=True, monitor=False):
    expected = {"quota"}
    if tokens:
        expected.add("tokens")
    if monitor:
        expected.update(("trust", "activity"))

    def missing():
        clients = [path.read_text() for path in work.glob("client-*")]
        roles = set(clients) - {""}  # A client may still be initializing.
        if len(clients) > len(expected) or roles - expected:
            raise SystemExit("Mac startup opened an unexpected client or shared a one-shot connection.")
        return expected - roles

    deadline = time.monotonic() + 40
    while waiting := missing():
        if app.poll() is not None:
            break
        if time.monotonic() >= deadline:
            raise SystemExit(f"Mac startup timed out waiting for {', '.join(sorted(waiting))}.")
        time.sleep(0.1)
    try:
        status = app.wait(timeout=2)
    except subprocess.TimeoutExpired:
        if missing():
            raise SystemExit("Mac startup clients changed after the initial requests.")
        return
    reason = f"signal {-status}" if status < 0 else f"exit code {status}"
    raise SystemExit(f"Mac preview exited during startup ({reason}).")


def assert_codex_inactive(work):
    paths = (work / "cli-started", work / ".stellatide", work / "Library/Application Support/StellaTide/Resets")
    if any(path.exists() for path in paths):
        raise SystemExit("Mac preview started a disabled Codex client, activity monitor or reset service.")


def check_inactive_startup(app, work):
    with suppress(subprocess.TimeoutExpired):
        app.wait(timeout=3)
        raise SystemExit("Mac preview exited while Codex was disabled.")
    assert_codex_inactive(work)


def check_second_launch(executable, original, temp):
    # A separate synthetic home makes even a premature CLI probe observable.
    with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
        with launch(executable, Path(work)) as (second, _):
            try:
                status = second.wait(timeout=15)
            except subprocess.TimeoutExpired:
                raise SystemExit("A second Mac menu app kept running.") from None
            if status != 0 or original.poll() is not None or (Path(work) / "cli-started").exists():
                raise SystemExit("A second Mac launch disturbed the original app or started Codex.")


@contextmanager
def handoff_server():
    # MacRelaunch uses an absolute Unix socket because LaunchServices can change TMPDIR.
    key = uuid.uuid4().hex
    path = Path("/private/tmp") / f"stellatide-{key}"
    with socket.socket(socket.AF_UNIX, socket.SOCK_STREAM) as server:
        previous = os.umask(0o177)
        try:
            server.bind(str(path))
        finally:
            os.umask(previous)
        created = path.lstat()
        if not stat.S_ISSOCK(created.st_mode) or created.st_uid != os.geteuid():
            raise SystemExit("Unexpected file at Mac handoff socket path.")
        try:
            if created.st_mode & 0o077:
                raise SystemExit("Mac handoff socket is not private.")
            server.listen(1)
            server.settimeout(40)
            yield server, f"--stellatide-relaunch={key}"
        finally:
            with suppress(FileNotFoundError):
                if os.path.samestat(created, path.lstat()):
                    path.unlink()


def check_handoff(executable, work, decision):
    info = plistlib.loads((executable.parents[1] / "Info.plist").read_bytes())
    version = info["CFBundleShortVersionString"]
    name = unicodedata.normalize("NFC", str(executable))
    expected = hashlib.sha256(f"StellaTide/1\n{version}\n{name}".encode()).digest()
    inactive = decision == "accept-disabled"
    mode = "disabled" if inactive else "upgrade" if decision == "previous-installer" else "codex"
    with handoff_server() as (server, argument), launch(
            executable, work, argument, monitor=inactive, sources=mode) as (app, _):
        try:
            peer, _ = server.accept()
        except TimeoutError:
            raise SystemExit("Mac preview did not connect for the update handoff.") from None
        with peer:
            # Darwin's SOL_LOCAL / LOCAL_PEERPID identifies the app this test launched.
            if peer.getsockopt(0, 2) != app.pid:
                raise SystemExit("Unexpected Mac handoff peer.")
            peer.settimeout(5)
            try:
                with peer.makefile("rb") as stream:
                    identity = stream.read(len(expected))
            except TimeoutError:
                raise SystemExit("Mac preview timed out sending its handoff identity.") from None
            if identity != expected:
                raise SystemExit("Mac handoff version or executable did not match the signed bundle.")

            # Keep the socket open without replying. A candidate must wait for explicit acceptance.
            with suppress(subprocess.TimeoutExpired):
                app.wait(timeout=0.5)
                raise SystemExit("Mac preview exited before the handoff decision.")
            assert_codex_inactive(work)
            if decision in ("accept", "accept-disabled", "reject-after-ready"):
                peer.sendall(b"\x02")
                if peer.recv(1) != b"\x03":
                    raise SystemExit("The candidate must confirm readiness without starting Codex.")
                assert_codex_inactive(work)
            if decision in ("accept", "accept-disabled", "previous-installer"):
                peer.sendall(b"\x01")
            else:
                if decision in ("reject", "reject-after-ready"):
                    peer.sendall(b"\x00")
                try:
                    # Leave a silent peer connected through the client's ten-second deadline.
                    status = app.wait(timeout=16 if decision == "timeout" else 5)
                except subprocess.TimeoutExpired:
                    raise SystemExit(f"Mac preview kept running after handoff {decision}.") from None
                if status != 0:
                    raise SystemExit(f"Mac handoff {decision} exited abnormally ({status}).")
                assert_codex_inactive(work)
                return
        if inactive:
            check_inactive_startup(app, work)
        else:
            check_startup_reads(app, work)


def main():
    if (sys.platform != "darwin" or os.uname().machine != "arm64" or
            os.environ.get("GITHUB_ACTIONS") != "true" or not os.environ.get("RUNNER_TEMP")):
        raise SystemExit("Requires a GitHub Actions macOS arm64 runner.")
    temp = Path(os.environ["RUNNER_TEMP"]).resolve(strict=True)
    if len(sys.argv) != 2:
        raise SystemExit("Usage: mac_preview_startup.py <StellaTide.app>")
    bundle = Path(sys.argv[1]).resolve(strict=True)
    executable = bundle / "Contents/MacOS/StellaTide"
    if (bundle.name != "StellaTide.app" or not bundle.is_relative_to(temp) or
            executable.resolve(strict=True) != executable):
        raise SystemExit("Expected an unpacked StellaTide.app under RUNNER_TEMP.")
    with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
        check_localization(executable, Path(work))
    print("Mac preview formatted quota and token text in Chinese and English.", flush=True)
    with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
        with launch(executable, Path(work), sources="codex") as (app, _):
            check_startup_reads(app, Path(work))
            check_second_launch(executable, app, temp)
    print("Mac preview requested quota and token history on separate connections.", flush=True)
    print("A second ordinary launch exited without starting another CLI.", flush=True)
    with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
        with launch(executable, Path(work), "-DisabledPlugins", "4", sources="codex") as (app, _):
            check_startup_reads(app, Path(work), tokens=False)
    print("Mac preview requested only quota with Token Activity disabled.", flush=True)
    with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
        with launch(executable, Path(work), sources="legacy") as (app, _):
            check_startup_reads(app, Path(work))
    print("Mac preview recognized a saved legacy preference set to zero.", flush=True)
    for mode in ("fresh", "setup", "disabled", "damaged", "antigravity"):
        # A legacy activity opt-in must not override the current source settings.
        with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
            with launch(executable, Path(work), monitor=mode != "fresh", sources=mode) as (app, _):
                check_inactive_startup(app, Path(work))
        print(f"Mac preview left Codex inactive ({mode}).", flush=True)
    # Darwin's Unix socket path limit is 103 UTF-8 bytes. /tmp itself is a symlink.
    with TemporaryDirectory(dir="/private/tmp", prefix="st-hooks-", ignore_cleanup_errors=True) as work:
        check_activity_hooks(executable, Path(work))
    print("Mac preview hooks exited cleanly and sent only session activity metadata.", flush=True)
    with TemporaryDirectory(dir="/private/tmp", prefix="st-monitor-", ignore_cleanup_errors=True) as work:
        check_activity_monitor(executable, Path(work))
    print("Mac preview recorded a synthetic completion and cleared it on read.", flush=True)
    for decision in ("accept", "accept-disabled", "previous-installer", "reject", "reject-after-ready", "timeout"):
        with TemporaryDirectory(dir=temp, ignore_cleanup_errors=True) as work:
            check_handoff(executable, Path(work), decision)
        print(f"Mac preview handoff passed ({decision}).", flush=True)


if __name__ == "__main__":
    try:
        if Path(__file__).name == "codex":
            fake_cli()
        else:
            main()
    except OSError as error:
        raise SystemExit(f"Mac startup I/O error ({error.errno}).") from None
