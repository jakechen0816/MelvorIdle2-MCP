#!/usr/bin/env bash
# Builds bridge/libhostfxr_wrapper.so (Linux x86_64) from hostfxr_wrapper_linux.c.
# Only needs gcc. The result is committed as a prebuilt binary, so end users
# never have to run this; it is used by `InstallBridge.sh --rebuild`.
#
# The wrapper declares the original hostfxr (renamed libhostfxr_clr.so) as its
# DT_NEEDED dependency. A tiny empty stub library with that soname is linked
# only so the dependency gets recorded; the stub is NOT shipped.
set -euo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
out="${1:-$here/../libhostfxr_wrapper.so}"
cc="${CC:-gcc}"

command -v "$cc" >/dev/null || { echo "gcc not found (install build-essential)" >&2; exit 1; }

tmp="$(mktemp -d)"
trap 'rm -rf "$tmp"' EXIT

echo 'int melvor2_stub;' > "$tmp/stub.c"
"$cc" -shared -fPIC -o "$tmp/libhostfxr_clr.so" "$tmp/stub.c" -Wl,-soname,libhostfxr_clr.so

"$cc" -shared -fPIC -O2 -Wall -Wextra \
    -fvisibility=hidden -fno-stack-protector -U_FORTIFY_SOURCE \
    -o "$out" "$here/hostfxr_wrapper_linux.c" \
    -L"$tmp" -Wl,--no-as-needed -l:libhostfxr_clr.so \
    -Wl,-soname,libhostfxr.so \
    -Wl,--enable-new-dtags -Wl,-rpath,'$ORIGIN' \
    -Wl,-z,noexecstack -Wl,-z,relro -Wl,-z,now \
    -Wl,--no-undefined 2>&1 || {
        echo "link failed" >&2
        exit 1
    }

# Portability gate: refuse to produce a wrapper that needs a newer glibc than
# the Steam "soldier" runtime (2.28) ships.
max="$(objdump -T "$out" | grep -oE 'GLIBC_[0-9]+(\.[0-9]+)*' | sed 's/GLIBC_//' | sort -V | tail -1)"
echo "wrapper built: $out (highest GLIBC symbol version required: ${max:-none})"
if [ -n "$max" ] && [ "$(printf '%s\n2.28\n' "$max" | sort -V | tail -1)" != "2.28" ]; then
    echo "ERROR: requires GLIBC_$max > 2.28; would not load in older Steam runtimes" >&2
    exit 1
fi
