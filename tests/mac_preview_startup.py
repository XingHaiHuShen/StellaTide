"""GitHub macOS smoke test for the unpacked executable, not Finder or Gatekeeper."""

import json
import os
from pathlib import Path
import subprocess
import sys
from tempfile import TemporaryDirectory
import time


def fake_cli():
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


def check_startup(executable, work):
    cli = work / "codex"
    cli.write_bytes(f"#!{sys.executable} -I\n".encode() + Path(__file__).read_bytes())
    cli.chmod(0o700)
    env = {
        "HOME": str(work), "TMPDIR": str(work), "PATH": "/usr/bin:/bin",
        "CODEX_HOME": str(work / ".codex"), "STELLATIDE_CODEX_PATH": str(cli),
        "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(work / "runtime"),
    }
    with subprocess.Popen([executable], cwd=work, env=env, stdin=subprocess.DEVNULL,
                          stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL) as app:
        try:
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
        finally:
            if app.poll() is None:
                app.kill()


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
        check_startup(executable, Path(work))
    print("Mac preview requested synthetic quota and stayed running for two seconds.")


if __name__ == "__main__":
    try:
        if Path(__file__).name == "codex":
            fake_cli()
        else:
            main()
    except OSError as error:
        raise SystemExit(f"Mac startup I/O error ({error.errno}).") from None
