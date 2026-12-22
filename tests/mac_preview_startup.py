"""Exercise startup and the new app's side of the update handoff on a macOS runner."""

from contextlib import contextmanager, suppress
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


def fake_cli():
    # Even a version probe is premature while the previous process owns the app.
    Path(__file__).with_name("cli-started").touch()
    if sys.argv[1:] == ["--version"]:
        print("codex-cli 0.123.4")
        return
    if sys.argv[1:] != ["app-server"]:
        raise SystemExit(1)
    for method, request_id in (("initialize", 1), ("initialized", None), ("account/rateLimits/read", 2)):
        message = json.loads(input())
        if (message.get("method"), message.get("id")) != (method, request_id):
            raise SystemExit(1)
        if method == "initialize":
            print('{"id":1,"result":{}}', flush=True)
    # The app can dispose its CLI as soon as it receives the reply.
    Path(__file__).with_name("quota-requested").touch()
    print('{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":2,"windowDurationMins":300}}}}',
          flush=True)
    sys.stdin.readline()  # EOF also stops this child if the app exits early.


@contextmanager
def launch(executable, work, *arguments):
    cli = work / "codex"
    cli.write_bytes(f"#!{sys.executable} -I\n".encode() + Path(__file__).read_bytes())
    cli.chmod(0o700)
    env = {
        "HOME": str(work), "TMPDIR": str(work), "PATH": "/usr/bin:/bin",
        "CODEX_HOME": str(work / ".codex"), "STELLATIDE_CODEX_PATH": str(cli),
        "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(work / "runtime"),
    }
    # Override NSUserDefaults in this process only. GitHub responses are simulated in unit tests.
    with subprocess.Popen([executable, "-DisableUpdateCheckOnLaunch", "1", *arguments],
                          cwd=work, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as app:
        try:
            yield app
        finally:
            if app.poll() is None:
                app.kill()


def check_quota(app, work):
    deadline = time.monotonic() + 40
    while not (work / "quota-requested").exists() and app.poll() is None:
        if time.monotonic() >= deadline:
            raise SystemExit("Mac startup timed out before account/rateLimits/read.")
        time.sleep(0.1)
    try:
        status = app.wait(timeout=2)
    except subprocess.TimeoutExpired:
        return
    reason = f"signal {-status}" if status < 0 else f"exit code {status}"
    raise SystemExit(f"Mac preview exited during startup ({reason}).")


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
    with handoff_server() as (server, argument), launch(executable, work, argument) as app:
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
            if (work / "cli-started").exists():
                raise SystemExit("Mac preview started Codex before the handoff decision.")
            if decision == "accept":
                peer.sendall(b"\x01")
            else:
                if decision == "reject":
                    peer.sendall(b"\x00")
                try:
                    # Leave a silent peer connected through the client's ten-second deadline.
                    status = app.wait(timeout=5 if decision == "reject" else 16)
                except subprocess.TimeoutExpired:
                    raise SystemExit(f"Mac preview kept running after handoff {decision}.") from None
                if status != 0:
                    raise SystemExit(f"Mac handoff {decision} exited abnormally ({status}).")
                if (work / "cli-started").exists():
                    raise SystemExit(f"Mac handoff {decision} must exit without starting Codex.")
                return
        check_quota(app, work)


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
        with launch(executable, Path(work)) as app:
            check_quota(app, Path(work))
    print("Mac preview requested synthetic quota and stayed running for two seconds.", flush=True)
    for decision in ("accept", "reject", "timeout"):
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
