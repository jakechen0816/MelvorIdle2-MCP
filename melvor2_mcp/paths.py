"""Cross-platform locations and process checks for Melvor Idle 2.

Windows keeps the original behaviour (``%APPDATA%``, ``tasklist``).
Linux follows Godot's ``user://`` rule: ``$XDG_DATA_HOME`` (default
``~/.local/share``) / "Games By Malcs" / "Melvor Idle 2".

``MELVOR2_DATA_DIR`` overrides the data directory on every platform. It must
point at the folder that contains ``logs/`` and ``<platform>/<id>/saves/``.
The in-game bridge honours the same variable, so both sides always agree.
"""

from __future__ import annotations

import os
import subprocess
import sys
from pathlib import Path

GAME_DIR_NAME = "Games By Malcs"
GAME_NAME = "Melvor Idle 2"

# Process names of the game executable per platform.
WINDOWS_PROCESS = "Melvor2.exe"
LINUX_PROCESS = "MelvorIdle2.x86_64"
# Linux truncates /proc/<pid>/comm to 15 characters.
_LINUX_COMM = LINUX_PROCESS[:15]


def is_windows() -> bool:
    return os.name == "nt"


def is_linux() -> bool:
    return sys.platform.startswith("linux")


def data_dir_candidates() -> list[Path]:
    """Possible data directories, most likely first."""
    env = os.environ.get("MELVOR2_DATA_DIR")
    if env:
        return [Path(env).expanduser()]
    sub = Path(GAME_DIR_NAME) / GAME_NAME
    home = Path.home()
    if is_windows():
        appdata = os.environ.get("APPDATA")
        base = Path(appdata) if appdata else home / "AppData" / "Roaming"
        return [base / sub]
    if sys.platform == "darwin":
        return [home / "Library" / "Application Support" / sub]
    xdg = os.environ.get("XDG_DATA_HOME")
    cands = [Path(xdg) / sub] if xdg else []
    cands.append(home / ".local" / "share" / sub)
    # Flatpak Steam keeps Godot's user dir inside its sandbox home.
    cands.append(home / ".var" / "app" / "com.valvesoftware.Steam" / ".local" / "share" / sub)
    cands.append(home / ".var" / "app" / "com.valvesoftware.Steam" / "data" / sub)
    return cands


def data_dir() -> Path:
    """The game's user-data directory (saves, logs, melvor2_plan.json).

    Returns the first existing candidate, otherwise the primary candidate.
    """
    cands = data_dir_candidates()
    for c in cands:
        if c.is_dir():
            return c
    return cands[0]


def _linux_game_running() -> bool:
    proc = Path("/proc")
    try:
        entries = list(proc.iterdir())
    except OSError:
        return False
    for entry in entries:
        if not entry.name.isdigit():
            continue
        try:
            if (entry / "comm").read_text().strip() == _LINUX_COMM:
                return True
            exe = os.readlink(entry / "exe")
            if os.path.basename(exe) == LINUX_PROCESS:
                return True
        except OSError:
            continue
    return False


def is_game_running() -> bool:
    """True when the Melvor Idle 2 process is alive on this machine."""
    if is_windows():
        out = subprocess.run(
            ["tasklist", "/fi", f"imagename eq {WINDOWS_PROCESS}", "/fo", "csv"],
            capture_output=True,
            text=True,
        ).stdout
        return WINDOWS_PROCESS in out
    if is_linux():
        return _linux_game_running()
    try:
        r = subprocess.run(["pgrep", "-f", "Melvor"], capture_output=True, text=True)
        return r.returncode == 0
    except OSError:
        return False
