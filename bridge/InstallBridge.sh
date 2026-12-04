#!/usr/bin/env bash
# Installs the Melvor Idle 2 MCP bridge into the Linux (Steam) game directory.
# Linux counterpart of InstallBridge.ps1.
#
# Layout it creates (no game files besides libhostfxr.so are modified):
#   <game_root>/Melvor2BridgeHook.dll      managed bridge (HTTP API :17817 + embedded dashboard)
#   <data_dir>/libhostfxr_clr.so           original hostfxr, renamed in place
#   <data_dir>/libhostfxr.so               lightweight wrapper (bootstraps the hook)
#
# Usage:
#   ./bridge/InstallBridge.sh                         # auto-detect Steam Melvor Idle 2, use prebuilt binaries
#   ./bridge/InstallBridge.sh --game-dir "/path/to/Melvor Idle 2"
#   ./bridge/InstallBridge.sh --rebuild               # rebuild wrapper (gcc) and hook (dotnet SDK) first
#
# NOTE: run this while the game is CLOSED.
set -euo pipefail

bridge="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
project_root="$(dirname "$bridge")"
game_dir=""
rebuild=0

while [ $# -gt 0 ]; do
    case "$1" in
        --game-dir|-g) game_dir="${2:?--game-dir needs a path}"; shift 2 ;;
        --rebuild) rebuild=1; shift ;;
        -h|--help) sed -n '2,15p' "${BASH_SOURCE[0]}"; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

GAME_EXE="MelvorIdle2.x86_64"
MARKER="MELVOR2_MCP_HOSTFXR_WRAPPER"

# shellcheck source=lib.sh
. "$bridge/lib.sh"

resolved="$(find_game_dir "$game_dir" "$project_root")" || {
    cat >&2 <<EOF
Could not automatically locate Melvor Idle 2 ($GAME_EXE).
Please specify the game folder explicitly:
  ./bridge/InstallBridge.sh --game-dir "\$HOME/.local/share/Steam/steamapps/common/Melvor Idle 2"
EOF
    exit 1
}

data_dir="$(find_data_dir "$resolved")" || { echo "data_* directory with libhostfxr.so not found under $resolved" >&2; exit 1; }

if game_running; then
    echo "Melvor Idle 2 is currently running; please close the game first." >&2
    exit 1
fi

hook_built="$bridge/bin/Release/net8.0/Melvor2BridgeHook.dll"
wrapper_so="$bridge/libhostfxr_wrapper.so"

if [ "$rebuild" -eq 1 ] || [ ! -f "$hook_built" ]; then
    dotnet_bin="$(find_dotnet)" || { echo "dotnet SDK not found in PATH, \$DOTNET_ROOT or ~/.dotnet (required for --rebuild or when the prebuilt hook is missing)." >&2; exit 1; }
    echo "Building Melvor2BridgeHook ..."
    "$dotnet_bin" build "$bridge/Melvor2BridgeHook.csproj" -c Release | tail -n 6
fi
if [ "$rebuild" -eq 1 ] || [ ! -f "$wrapper_so" ]; then
    echo "Building libhostfxr_wrapper.so ..."
    "$bridge/linux/build.sh" "$wrapper_so"
fi
[ -f "$hook_built" ] || { echo "Missing $hook_built" >&2; exit 1; }
[ -f "$wrapper_so" ] || { echo "Missing $wrapper_so" >&2; exit 1; }
grep -q "$MARKER" "$wrapper_so" || { echo "$wrapper_so is not a Melvor2 MCP wrapper" >&2; exit 1; }

orig="$data_dir/libhostfxr.so"
real="$data_dir/libhostfxr_clr.so"

[ -f "$orig" ] || { echo "$orig not found" >&2; exit 1; }

if grep -q "$MARKER" "$orig"; then
    # Already wrapped: just refresh the wrapper. The renamed original must exist.
    [ -f "$real" ] || { echo "Wrapper is installed but $real is missing; run Steam 'Verify integrity of game files' and re-run this script." >&2; exit 1; }
else
    # $orig is a genuine hostfxr (fresh install, Steam verify, or a game update).
    # (Re)create the backup from it so the wrapper always forwards to the runtime
    # version the game currently ships.
    mv -f "$orig" "$real"
fi

# Replace atomically (same directory => rename(2) is atomic).
cp "$wrapper_so" "$orig.new"
chmod 755 "$orig.new"
mv -f "$orig.new" "$orig"
cp "$hook_built" "$resolved/Melvor2BridgeHook.dll"

echo
echo "[OK] Melvor2-MCP Bridge installed successfully!"
echo "  Game Dir : $resolved"
echo "  Wrapper  : $orig (original saved as libhostfxr_clr.so)"
echo "  Hook DLL : $resolved/Melvor2BridgeHook.dll"
echo
echo "Launch Melvor Idle 2 via Steam; the bridge & dashboard will listen on:"
echo "  http://127.0.0.1:17817/"
echo "Logs: ~/.local/share/Games By Malcs/Melvor Idle 2/logs/{hostfxr_wrapper,melvor2_bridge,melvor2_compat_report}.{log,json}"
