#!/usr/bin/env bash
# Cleanly uninstalls the Melvor Idle 2 MCP bridge (Linux) and restores the
# original libhostfxr.so. Linux counterpart of UninstallBridge.ps1.
#
# Usage:
#   ./bridge/UninstallBridge.sh
#   ./bridge/UninstallBridge.sh --game-dir "/path/to/Melvor Idle 2"
#
# NOTE: run this while the game is CLOSED.
set -euo pipefail

bridge="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
project_root="$(dirname "$bridge")"
game_dir=""

while [ $# -gt 0 ]; do
    case "$1" in
        --game-dir|-g) game_dir="${2:?--game-dir needs a path}"; shift 2 ;;
        -h|--help) sed -n '2,10p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

MARKER="MELVOR2_MCP_HOSTFXR_WRAPPER"
# shellcheck source=lib.sh
. "$bridge/lib.sh"

resolved="$(find_game_dir "$game_dir" "$project_root")" || { echo "Could not locate Melvor Idle 2. Pass --game-dir explicitly." >&2; exit 1; }

if game_running; then
    echo "Melvor Idle 2 is currently running; please close the game first." >&2
    exit 1
fi

if data_dir="$(find_data_dir "$resolved")"; then
    orig="$data_dir/libhostfxr.so"
    real="$data_dir/libhostfxr_clr.so"
    if [ -f "$real" ]; then
        if [ ! -f "$orig" ] || grep -q "$MARKER" "$orig"; then
            mv -f "$real" "$orig"
            echo "[OK] Restored original $orig"
        else
            # libhostfxr.so is already a genuine original (Steam verify / game
            # update replaced the wrapper): the renamed copy is stale, drop it.
            rm -f "$real"
            echo "[INFO] $orig is already the original; removed stale libhostfxr_clr.so"
        fi
    else
        echo "[INFO] libhostfxr_clr.so not found (bridge wrapper may already be uninstalled)."
    fi
fi

if [ -f "$resolved/Melvor2BridgeHook.dll" ]; then
    rm -f "$resolved/Melvor2BridgeHook.dll"
    echo "[OK] Removed $resolved/Melvor2BridgeHook.dll"
fi

echo "Melvor2-MCP bridge uninstalled cleanly."
