#!/usr/bin/env bash
# One-click setup for Melvor2-MCP on Linux (counterpart of Setup.ps1).
#   1. .venv + dependencies (fastmcp, brotli)
#   2. offline knowledge base extracted from your local game
#   3. in-game bridge install (game must be closed)
#   4. mcp_config.local.json for your MCP client
# Usage: ./Setup.sh [--game-dir DIR] [--skip-bridge] [--skip-extract]
set -euo pipefail
root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$root"
game_dir=""; skip_bridge=0; skip_extract=0
while [ $# -gt 0 ]; do
    case "$1" in
        --game-dir|-g) game_dir="${2:?--game-dir needs a path}"; shift 2 ;;
        --skip-bridge) skip_bridge=1; shift ;;
        --skip-extract) skip_extract=1; shift ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
done

echo "== Melvor2-MCP Setup ($(cat VERSION.txt)) =="
command -v python3 >/dev/null || { echo "python3 (3.10+) not found" >&2; exit 1; }
venv="$root/.venv"; py="$venv/bin/python"

echo "[1/4] Python environment"
if [ ! -x "$py" ]; then
    # Debian/Ubuntu may lack ensurepip (python3-venv); fall back to get-pip.
    python3 -m venv "$venv" 2>/dev/null || python3 -m venv --without-pip "$venv"
fi
if ! "$py" -m pip --version >/dev/null 2>&1; then
    "$py" -m ensurepip --upgrade >/dev/null 2>&1 || {
        tmp="$(mktemp -d)"; curl -fsSL https://bootstrap.pypa.io/get-pip.py -o "$tmp/get-pip.py"
        "$py" "$tmp/get-pip.py" --quiet; rm -rf "$tmp"
    }
fi
"$py" -m pip install --quiet -r requirements.txt

if [ "$skip_extract" -eq 0 ]; then
    echo "[2/4] Extracting offline knowledge base"
    args=(); [ -n "$game_dir" ] && args=(--exe "$game_dir/MelvorIdle2.x86_64")
    if "$py" knowledge/extract_offline.py "${args[@]}"; then
        "$py" knowledge/generate.py >/dev/null
    else
        echo "WARNING: extraction failed; pass --game-dir. Bundled indexes stay available." >&2
    fi
else echo "[2/4] skipped"; fi

if [ "$skip_bridge" -eq 0 ]; then
    echo "[3/4] Installing in-game bridge"
    args=(); [ -n "$game_dir" ] && args=(--game-dir "$game_dir")
    ./bridge/InstallBridge.sh "${args[@]}" || echo "WARNING: bridge install skipped; run ./bridge/InstallBridge.sh later." >&2
else echo "[3/4] skipped"; fi

echo "[4/4] Writing mcp_config.local.json"
"$py" - "$root" <<'PY'
import json, sys
root = sys.argv[1]
cfg = {"mcpServers": {"melvor-idle-2": {"command": f"{root}/.venv/bin/python", "args": ["-m", "melvor2_mcp"], "cwd": root, "env": {"MELVOR2_BRIDGE_PORT": "17817"}}}}
open(f"{root}/mcp_config.local.json", "w").write(json.dumps(cfg, indent=2) + "\n")
print(json.dumps(cfg, indent=2))
PY
echo
echo "Claude Code:  claude mcp add melvor-idle-2 --scope local -e MELVOR2_BRIDGE_PORT=17817 -- \"$root/.venv/bin/python\" -m melvor2_mcp"
echo "Dashboard: http://127.0.0.1:17817/ (in game)  |  ./StartDashboard.sh (offline, :17818)"
