"""Locates Melvor Idle 2 save files and decodes them via the SaveDecompress tool."""

from __future__ import annotations

import json
import os
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

from .paths import GAME_DIR_NAME, GAME_NAME, data_dir, is_windows
from .save_parser import ParsedSave, parse_raw

_DECOMPRESS_BIN = Path(__file__).resolve().parent.parent / "tools" / "SaveDecompress" / "bin"
DECOMPRESS_EXE = _DECOMPRESS_BIN / "SaveDecompress.exe"
DECOMPRESS_DLL = _DECOMPRESS_BIN / "SaveDecompress.dll"


def saves_root() -> Path:
    """Directory that holds per-platform save folders."""
    return data_dir()


def find_save_files() -> list[Path]:
    root = saves_root()
    if not root.exists():
        return []
    return sorted(root.glob("*/*/saves/*.sav"))


def active_save() -> Path | None:
    """Pick the most recently modified save file."""
    saves = find_save_files()
    if not saves:
        return None
    return max(saves, key=lambda p: p.stat().st_mtime)


def _find_dotnet_root() -> str | None:
    if os.environ.get("DOTNET_ROOT"):
        return os.environ["DOTNET_ROOT"]
    candidates = [
        Path.home() / ".dotnet",
        Path("C:/Program Files/dotnet"),
        Path("C:/Program Files (x86)/dotnet"),
        Path("/usr/share/dotnet"),
        Path("/usr/lib/dotnet"),
    ]
    for cand in candidates:
        if (cand / "shared" / "Microsoft.NETCore.App").is_dir():
            return str(cand)
    return None


def _brotli_module():
    try:
        import brotli  # type: ignore

        return brotli
    except ImportError:
        try:
            import brotlicffi as brotli  # type: ignore

            return brotli
        except ImportError:
            return None


def _decompress_python(data: bytes) -> bytes:
    """Decode a save with the ``brotli`` package (no .NET runtime needed).

    The game's .NET BrotliStream is only flushed, never closed, so the stream
    has no final (ISLAST) meta-block. One-shot ``brotli.decompress`` rejects
    that, and ``Decompressor.process`` returns only part of the output unless
    pending output is drained after every input chunk. Draining until an empty
    result gives the complete payload regardless of chunking.
    """
    brotli = _brotli_module()
    if brotli is None:
        raise RuntimeError("the 'brotli' Python package is not installed")
    dec = brotli.Decompressor()
    out = bytearray()
    step = 1 << 16
    for i in range(0, len(data), step):
        out += dec.process(data[i : i + step])
        while True:
            more = dec.process(b"")
            if not more:
                break
            out += more
    return bytes(out)


def _decompress_dotnet(save_path: Path) -> bytes:
    """Fallback: run the bundled SaveDecompress tool (.exe on Windows, .dll via dotnet)."""
    env = os.environ.copy()
    dotnet_root = _find_dotnet_root()
    if dotnet_root:
        env["DOTNET_ROOT"] = dotnet_root
    if is_windows() and DECOMPRESS_EXE.exists():
        cmd = [str(DECOMPRESS_EXE)]
    elif DECOMPRESS_DLL.exists():
        dotnet = shutil.which("dotnet") or (
            str(Path(dotnet_root) / "dotnet") if dotnet_root else None
        )
        if not dotnet:
            raise FileNotFoundError("`dotnet` runtime not found for SaveDecompress.dll")
        cmd = [dotnet, str(DECOMPRESS_DLL)]
    else:
        raise FileNotFoundError(
            f"SaveDecompress tool not found under {_DECOMPRESS_BIN}. "
            "Build it with: dotnet build tools/SaveDecompress -c Release -o bin"
        )
    with tempfile.NamedTemporaryFile(suffix=".raw", delete=False) as tmp:
        tmp_path = Path(tmp.name)
    try:
        proc = subprocess.run(
            cmd + [str(save_path), str(tmp_path)],
            capture_output=True,
            text=True,
            env=env,
        )
        if proc.returncode != 0:
            raise RuntimeError(f"SaveDecompress failed: {proc.stderr or proc.stdout}")
        return tmp_path.read_bytes()
    finally:
        tmp_path.unlink(missing_ok=True)


def decompress(save_path: Path) -> bytes:
    """Return the raw (uncompressed) save payload.

    Windows keeps using the original .NET tool first; every other platform
    uses the pure-Python decoder first. Each path falls back to the other.
    """
    data = Path(save_path).read_bytes()
    order = ("dotnet", "python") if is_windows() else ("python", "dotnet")
    errors: list[str] = []
    for method in order:
        try:
            if method == "python":
                return _decompress_python(data)
            return _decompress_dotnet(Path(save_path))
        except Exception as e:  # noqa: BLE001 - try the next decoder
            errors.append(f"{method}: {e}")
    raise RuntimeError("Could not decompress save: " + " | ".join(errors))


def load_save(save_path: Path | None = None) -> ParsedSave:
    save_path = save_path or active_save()
    if save_path is None:
        raise FileNotFoundError(f"No save files found under {saves_root()}")
    raw = decompress(save_path)
    parsed = parse_raw(raw)
    return parsed


if __name__ == "__main__":
    save = sys.argv[1] if len(sys.argv) > 1 else None
    p = load_save(Path(save) if save else None)
    print("version:", p.version)
    h = p.header
    print("character:", h.character_name, "| gamemode:", h.gamemode)
    print("saved at:", h.timestamp)
    print("total level:", h.total_level, "| GP:", h.gp, "| Slayer coins:", h.slayer_coins)
    print("active:", h.active_entity_name, "->", h.active_action_name)
    print("entities:", len(p.entities))
    for eid, e in p.entities.items():
        comps = ",".join(e.components.keys())
        print(" ", eid, "=>", comps)
    print("active actions:", p.active_actions)
    print("currencies:", json.dumps(p.currencies(), indent=1))
    items = p.bank_items()
    print("bank items:", len(items))
    for it in items[:50]:
        print("  ", it["quantity"], it["item"])
