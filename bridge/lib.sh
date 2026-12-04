#!/usr/bin/env bash
# Shared helpers for the Linux install/uninstall scripts. Source this file.

# Succeeds when a Melvor Idle 2 process is alive (matches the real executable,
# not just any command line that mentions the name).
game_running() {
    local e t
    for e in /proc/[0-9]*/exe; do
        t="$(readlink "$e" 2>/dev/null)" || continue
        [ "${t##*/}" = "MelvorIdle2.x86_64" ] && return 0
    done
    return 1
}

# Echo candidate Steam root directories, one per line.
steam_roots() {
    printf '%s\n' \
        "$HOME/.local/share/Steam" \
        "$HOME/.steam/steam" \
        "$HOME/.steam/root" \
        "$HOME/.var/app/com.valvesoftware.Steam/.local/share/Steam" \
        "$HOME/snap/steam/common/.local/share/Steam"
}

# find_game_dir <explicit-dir-or-empty> <project-root>
# Echo the resolved game directory (the one containing MelvorIdle2.x86_64).
find_game_dir() {
    local explicit="$1" project_root="$2" root lib cand
    if [ -n "$explicit" ]; then
        if [ -f "$explicit/MelvorIdle2.x86_64" ]; then
            (cd "$explicit" && pwd -P)
            return 0
        fi
        echo "MelvorIdle2.x86_64 not found under specified --game-dir: $explicit" >&2
        return 1
    fi

    # Placed under <GameDir>/Tools/<this project>?
    cand="$project_root/../.."
    if [ -f "$cand/MelvorIdle2.x86_64" ]; then
        (cd "$cand" && pwd -P)
        return 0
    fi

    local libs=()
    while IFS= read -r root; do
        [ -d "$root" ] || continue
        libs+=("$root")
        if [ -f "$root/steamapps/libraryfolders.vdf" ]; then
            while IFS= read -r lib; do
                [ -n "$lib" ] && [ -d "$lib" ] && libs+=("$lib")
            done < <(grep -oP '"path"\s+"\K[^"]+' "$root/steamapps/libraryfolders.vdf" 2>/dev/null || true)
        fi
    done < <(steam_roots)

    for lib in "${libs[@]}"; do
        cand="$lib/steamapps/common/Melvor Idle 2"
        if [ -f "$cand/MelvorIdle2.x86_64" ]; then
            (cd "$cand" && pwd -P)
            return 0
        fi
    done
    return 1
}

# find_data_dir <game-dir>: the data_* folder that holds libhostfxr.so
find_data_dir() {
    local d
    for d in "$1"/data_*; do
        if [ -d "$d" ] && [ -e "$d/libhostfxr.so" -o -e "$d/libhostfxr_clr.so" ]; then
            echo "$d"
            return 0
        fi
    done
    return 1
}

# Echo the path of a usable `dotnet` executable.
find_dotnet() {
    local c
    if command -v dotnet >/dev/null 2>&1; then command -v dotnet; return 0; fi
    for c in "${DOTNET_ROOT:-}/dotnet" "$HOME/.dotnet/dotnet" /usr/share/dotnet/dotnet /usr/lib/dotnet/dotnet; do
        [ -x "$c" ] && { echo "$c"; return 0; }
    done
    return 1
}
