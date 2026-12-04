import argparse
import ctypes
import hashlib
import json
import os
from pathlib import Path
import plistlib
from queue import Queue
import subprocess
from tempfile import TemporaryDirectory, TemporaryFile
from threading import Thread
from time import monotonic


def run(*command, **kwargs):
    subprocess.run(command, check=True, timeout=180, **kwargs)


def check_mcp(command, cwd, env):
    with TemporaryFile(mode="w+t", encoding="utf-8") as stderr:
        with subprocess.Popen(command, cwd=cwd, env=env, stdin=subprocess.PIPE,
                              stdout=subprocess.PIPE, stderr=stderr, text=True,
                              encoding="utf-8") as process:
            lines = Queue()

            def read_stdout():
                for line in process.stdout:
                    lines.put(line)
                lines.put(None)

            reader = Thread(target=read_stdout, daemon=True)
            reader.start()
            deadline = monotonic() + 45

            def send(method, request_id=None, params=None):
                message = {"jsonrpc": "2.0", "method": method}
                if params is not None:
                    message["params"] = params
                if request_id is not None:
                    message["id"] = request_id
                process.stdin.write(json.dumps(message) + "\n")
                process.stdin.flush()
                if request_id is None:
                    return None
                line = lines.get(timeout=max(0, deadline - monotonic()))
                if line is None:
                    raise AssertionError(f"MCP closed stdout during {method}")
                reply = json.loads(line)
                if reply.get("id") != request_id or "result" not in reply or "error" in reply:
                    raise AssertionError(f"MCP {method} failed: {reply}")
                return reply["result"]

            try:
                protocol = "2025-06-18"
                initialized = send("initialize", 1, {
                    "protocolVersion": protocol, "capabilities": {},
                    "clientInfo": {"name": "Release smoke test", "version": "1"},
                })
                assert initialized["protocolVersion"] == protocol, initialized
                send("notifications/initialized")
                send("ping", 2)
                tools = send("tools/list", 3)["tools"]
                assert any(tool["name"] == "eve_computer" for tool in tools), tools
                process.stdin.close()
                assert process.wait(timeout=max(0, deadline - monotonic())) == 0
            except Exception:
                if process.poll() is None:
                    process.kill()
                    process.wait()
                stderr.seek(0)
                print(stderr.read(), flush=True)
                raise
            finally:
                reader.join(timeout=5)


def smoke(executable, launcher, workspace, screenshots):
    cwd = workspace / "working directory"
    cwd.mkdir()
    env = {**os.environ, "EVEBC_DATA": str(workspace / "sample data"),
           "DOTNET_BUNDLE_EXTRACT_BASE_DIR": str(workspace / "dotnet bundle extraction")}
    screenshots.mkdir(parents=True)
    run(str(executable), "--render-desktop", str(screenshots), cwd=cwd, env=env)
    pngs = list(screenshots.glob("*.png"))
    assert {"window-ship.png", "window-settings-assistant.png", "tray-menu.png", "tray-muted.png"} <= {
        png.name for png in pngs
    }
    for png in pngs:
        with png.open("rb") as stream:
            assert stream.read(8) == b"\x89PNG\r\n\x1a\n", png
    check_mcp([str(executable), "--mcp"], cwd, env)
    check_mcp([str(executable)], cwd, env)
    if launcher:
        check_mcp([str(launcher)], cwd, env)
    print(f"Validated {len(pngs)} desktop PNGs and MCP handshake")


def check_linux_install_preserves_user_command(package, workspace):
    workspace.mkdir()
    home = workspace / "home"
    data = home / ".local/share"
    env = {**os.environ, "HOME": str(home), "XDG_DATA_HOME": str(data), "XDG_CONFIG_HOME": str(home / ".config")}
    exe = home / ".local/bin/eve-board-computer"
    exe.parent.mkdir(parents=True)
    wrapper = b'#!/bin/sh\nexec /opt/board --profile my-pilot "$@"\n'
    exe.write_bytes(wrapper)
    exe.chmod(0o755)

    run(str(package / "install.sh"), env=env)
    installed = data / "io.github.beepometer.eve-board-computer"
    assert (installed / "eve-board-computer").is_file()
    assert not exe.is_symlink() and exe.read_bytes() == wrapper and exe.stat().st_mode & 0o111
    run(str(installed / "install.sh"), "uninstall", env=env)
    assert not installed.exists()
    assert not exe.is_symlink() and exe.read_bytes() == wrapper and exe.stat().st_mode & 0o111


def check_linux_install(package, workspace):
    check_linux_install_preserves_user_command(package, workspace / "existing-command")
    home = workspace / "local home"
    data = home / "XDG data %"
    config = home / "XDG config"
    home.mkdir()
    env = {**os.environ, "HOME": str(home), "XDG_DATA_HOME": str(data), "XDG_CONFIG_HOME": str(config)}
    run(str(package / "install.sh"), env=env)
    app_id = "io.github.beepometer.eve-board-computer"
    desktop = data / "applications" / f"{app_id}.desktop"
    icon = data / "icons/hicolor/256x256/apps" / f"{app_id}.png"
    startup = config / "autostart" / desktop.name
    exe = home / ".local/bin/eve-board-computer"
    installed = data / app_id
    assert icon.is_file() and exe.resolve() == installed / "eve-board-computer"
    run("desktop-file-validate", str(desktop))
    assert f"Icon={app_id}" in desktop.read_text().splitlines()
    assert not startup.exists()
    check_mcp([str(exe), "--mcp"], home, {**env, "EVEBC_DATA": str(data / "EVE Board Computer")})

    startup.parent.mkdir(parents=True)
    entry = "[Desktop Entry]\nType=Application\nName=EVE Board Computer\nExec="
    source_entry = entry + '/source/eve-board-computer "--desktop"\n'
    startup.write_text(source_entry)
    run(str(installed / "install.sh"), "uninstall", env=env)
    assert startup.read_text() == source_entry
    run(str(package / "install.sh"), env=env)
    assert startup.read_text() == source_entry
    # Match the entry written by the board's Start at login setting.
    executable = str(exe.resolve()).replace("%", "%%")
    startup.write_text(entry + f'"{executable}" "--desktop"\nIcon={app_id}\nTerminal=false\n')
    run("desktop-file-validate", str(startup))
    run(str(installed / "install.sh"), "uninstall", env=env)
    assert not (desktop.exists() or icon.exists() or exe.is_symlink() or installed.exists() or startup.exists())
    assert (data / "EVE Board Computer").is_dir()


def check_macos_bridge(contents, arch):
    framework = contents / "Frameworks" / "libeveboard-mac.dylib"
    resource = contents / "Resources" / framework.name
    assert framework.is_file() and resource.is_symlink() and resource.resolve() == framework
    run("codesign", "--verify", "--strict", str(framework))
    run("lipo", str(framework), "-verify_arch", arch)
    bridge = ctypes.CDLL(str(resource))
    for export in ("ebc_bundle", "ebc_login", "ebc_notify", "ebc_remove"):
        assert getattr(bridge, export)


def check_unix_archive(archive, workspace):
    digest = hashlib.sha256()
    with archive.open("rb") as stream:
        for block in iter(lambda: stream.read(1 << 20), b""):
            digest.update(block)
    assert archive.with_name(archive.name + ".sha256").read_text().strip() == f"{digest.hexdigest()}  {archive.name}"
    unpacked = workspace / "unpacked package"
    unpacked.mkdir()
    if archive.suffix == ".zip":
        run("ditto", "-x", "-k", str(archive), str(unpacked))
        bundle = unpacked / "EVE Board Computer.app"
        run("codesign", "--verify", "--deep", "--strict", str(bundle))
        contents = bundle / "Contents"
        metadata = plistlib.loads((contents / "Info.plist").read_bytes())
        assert metadata["CFBundleIdentifier"] == "io.github.beepometer.eve-board-computer"
        assert metadata["CFBundlePackageType"] == "APPL"
        executable = contents / "MacOS" / metadata["CFBundleExecutable"]
        arch = "arm64" if archive.stem.endswith("-arm64") else "x86_64"
        run("lipo", str(executable), "-verify_arch", arch)
        payload = contents / "Resources"
        assert (payload / metadata["CFBundleIconFile"]).is_file()
        check_macos_bridge(contents, arch)
    else:
        run("tar", "-xzf", str(archive), "-C", str(unpacked))
        payload = unpacked / "eve-board-computer-linux-x64"
        executable = payload / "eve-board-computer"
        check_linux_install(payload, workspace)
    assert "Version 3, 29 June 2007" in (payload / "COPYING").read_text(encoding="utf-8")
    assert "eSpeak NG" in (payload / "NOTICE.md").read_text(encoding="utf-8")
    assert (payload / "LICENSE").is_file()
    assert (payload / "configuration.md").is_file()
    return executable


def main():
    parser = argparse.ArgumentParser()
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--archive", type=Path, help="macOS ZIP or Linux tarball")
    source.add_argument("--executable", type=Path, help="Executable from a Windows package")
    parser.add_argument("--launcher", type=Path, help="Windows MCP launcher")
    parser.add_argument("--screenshots", type=Path)
    args = parser.parse_args()
    with TemporaryDirectory(prefix="evebc-package-") as temp:
        workspace = Path(temp).resolve()
        executable = check_unix_archive(args.archive.resolve(), workspace) if args.archive else args.executable.resolve()
        launcher = args.launcher.resolve() if args.launcher else None
        screenshots = args.screenshots.resolve() if args.screenshots else workspace / "screenshots"
        smoke(executable, launcher, workspace, screenshots)


if __name__ == "__main__":
    main()
