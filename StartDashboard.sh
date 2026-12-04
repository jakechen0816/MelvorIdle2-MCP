#!/usr/bin/env bash
# Launches the standalone dashboard on http://127.0.0.1:17818 (usage: ./StartDashboard.sh [--port N] [--open])
root="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
cd "$root"
py="$root/.venv/bin/python"; [ -x "$py" ] || py="$(command -v python3)"
exec "$py" -m melvor2_mcp.dashboard "$@"
