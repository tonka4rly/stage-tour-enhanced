#!/usr/bin/env python3
"""Install Stage Tour Enhanced into the native Linux build of Stage Tour.

    python3 install.py [--game "<.../STAGE TOUR>"] [--mod StageTourEnhanced.dll] [--bepinex <zip>]

It downloads BepInEx 6.0.0-be.794 (or takes the zip you give it), fixes a bug in its libdobby.so, and copies
the mod. New files are all checked and written to a temporary folder before the game's own folder is touched.
The mod's settings and your songs are left alone, and files it replaces go to ste-backup-<date> in the game
folder. Run it again to update, to repair, or to finish an install that was interrupted.

The libdobby.so fix is the one from CSL (https://github.com/MarcDufresne/CSL-Custom-Song-Loader, Linux/):
Dobby maps its hook pages with MAP_FIXED, which can silently replace memory .NET has reserved, and the game then
crashes at random while songs load. The fix adds MAP_FIXED_NOREPLACE, so that Dobby tries the next gap instead.
Copyright (c) 2026 ray-ray123, MIT License: https://github.com/MarcDufresne/CSL-Custom-Song-Loader/blob/main/LICENSE
"""
import argparse
import hashlib
import http.client
import io
import os
import re
import shutil
import struct
import sys
import time
import urllib.request
import zipfile
from pathlib import Path, PurePosixPath

APP_ID = "4452700"
BEPINEX_URL = ("https://builds.bepinex.dev/projects/bepinex_be/794/"
               "BepInEx-Unity.IL2CPP-linux-x64-6.0.0-be.794%2B54792c7.zip")
BEPINEX_SHA256 = "c6ad2a5e26135a683cb80d277ff0e0087784add040c86f27779031211dcb7f7a"
DOBBY = "BepInEx/core/libdobby.so"
DOBBY_SHA256 = "143207e7797d859dafe4d3d0b56ae2cf1a165b392968538afb7ae0af186bb8d5"
DOBBY_FIXED_SHA256 = "97a14fbe8ec064d3876bf34b2a3f6328bf1f3127fd9512bd1c09ac08381779c6"
MOD = "BepInEx/plugins/StageTourEnhanced/StageTourEnhanced.dll"
CONFIG = "BepInEx/config/com.reuben.stagetourenhanced.cfg"
# What a BepInEx for Windows leaves behind: it can't be mixed with the Linux one.
WINDOWS_MARKS = ("winhttp.dll", "dotnet/coreclr.dll")
# The marks go last: if the move is interrupted, the next run still knows there is something to move.
WINDOWS_PARTS = ("BepInEx/core", "BepInEx/interop", "BepInEx/unity-libs", "BepInEx/cache", "dotnet",
                 "doorstop_config.ini", "winhttp.dll")
NEW_FILES = ".ste-new"


class Refused(Exception):
    pass


def sha256(data):
    return hashlib.sha256(data).hexdigest()


def find_game():
    home = Path.home()
    for steam in (".local/share/Steam", ".steam/steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam"):
        vdf = home / steam / "steamapps/libraryfolders.vdf"
        if not vdf.is_file():
            continue
        for lib in re.findall(r'"path"\s+"([^"]+)"', vdf.read_text(errors="replace")):
            manifest = Path(lib) / "steamapps" / f"appmanifest_{APP_ID}.acf"
            if not manifest.is_file():
                continue
            m = re.search(r'"installdir"\s+"([^"]+)"', manifest.read_text(errors="replace"))
            if m:
                return Path(lib) / "steamapps/common" / m.group(1)
    raise Refused('Stage Tour wasn\'t found in your Steam libraries. Give its folder with --game "<.../STAGE TOUR>".')


def check_game(game):
    if (game / "StageTour").is_file() and (game / "GameAssembly.so").is_file():
        return
    if (game / "StageTour.exe").is_file():
        raise Refused(f"{game} has the Windows build, which runs through Proton. In Steam, turn off the forced "
                      "compatibility tool (Properties > Compatibility) to get the native one, or use the launcher.")
    raise Refused(f"{game} isn't the native Linux build of Stage Tour.")


def game_is_running():
    for proc in Path("/proc").glob("[0-9]*"):
        try:
            if (proc / "comm").read_text().strip() in ("StageTour", "StageTour.exe"):
                return True
        except OSError:
            pass
    return False


def has_windows_bepinex(game):
    return any((game / mark).exists() for mark in WINDOWS_MARKS)


def read_file(path):
    try:
        return path.read_bytes()
    except OSError as e:
        raise Refused(f"{path} couldn't be read ({e}).")


def read_mod(path):
    if not path.is_file():
        raise Refused(f"Mod not found: {path}. Give StageTourEnhanced.dll with --mod.")
    data = read_file(path)
    if data[:2] != b"MZ" or "Facepunch.Steamworks.Posix".encode("utf-16-le") not in data:
        raise Refused(f"{path} doesn't support the native Linux build of the game.")
    return data


def read_bepinex(path):
    if path:
        if not path.is_file():
            raise Refused(f"BepInEx zip not found: {path}")
        data = read_file(path)
    else:
        print("Downloading BepInEx...")
        # The site turns away Python's default User-Agent.
        request = urllib.request.Request(BEPINEX_URL, headers={"User-Agent": "stage-tour-enhanced-installer"})
        try:
            with urllib.request.urlopen(request, timeout=60) as r:
                data = r.read()
        except (OSError, http.client.HTTPException) as e:
            raise Refused(f"BepInEx couldn't be downloaded ({e}). Get it from {BEPINEX_URL} and pass it with --bepinex.")
    if sha256(data) != BEPINEX_SHA256:
        raise Refused("This isn't the expected BepInEx zip (linux-x64, 6.0.0-be.794).")
    files = {}
    with zipfile.ZipFile(io.BytesIO(data)) as z:
        for info in z.infolist():
            name = PurePosixPath(info.filename)
            if name.is_absolute() or ".." in name.parts:
                raise Refused(f"Unexpected path in the BepInEx zip: {info.filename}")
            if not info.is_dir():
                files[str(name)] = (z.read(info), bool(info.external_attr >> 16 & 0o111))
    return files


def fix_dobby(data):
    if sha256(data) != DOBBY_SHA256:
        raise Refused("Unexpected libdobby.so in BepInEx.")
    data = bytearray(data)
    call, mmap_plt, cave = 0xFF11, 0xBE60, 0x11600  # call mmap@plt in OSMemory::Allocate; free space after the code
    stub = bytes([
        0xF6, 0xC1, 0x10,                    # test cl, 0x10       ; MAP_FIXED?
        0x74, 0x06,                          # je   +6
        0x81, 0xC9, 0x00, 0x00, 0x10, 0x00,  # or   ecx, 0x100000  ; MAP_FIXED_NOREPLACE
        0xE9,                                # jmp  mmap@plt
    ]) + struct.pack("<i", mmap_plt - (cave + 16))
    data[cave:cave + 16] = stub
    data[call + 1:call + 5] = struct.pack("<i", cave - (call + 5))
    # Grow the code segment so that the stub is part of it.
    phoff = struct.unpack_from("<Q", data, 0x20)[0]
    phentsize, phnum = struct.unpack_from("<HH", data, 0x36)
    for i in range(phnum):
        o = phoff + i * phentsize
        p_type, p_flags, p_offset = struct.unpack_from("<IIQ", data, o)
        if p_type == 1 and p_flags == 5:
            struct.pack_into("<QQ", data, o + 32, cave + 16 - p_offset, cave + 16 - p_offset)
    if sha256(data) != DOBBY_FIXED_SHA256:
        raise Refused("libdobby.so couldn't be fixed.")
    return bytes(data)


def new_backup(game):
    name = time.strftime("ste-backup-%Y%m%d-%H%M%S")
    backup, n = game / name, 1
    while backup.exists():
        n += 1
        backup = game / f"{name}-{n}"
    return backup


def stage(game, files, folder):
    """Writes the files that differ from the game folder's to this folder. Returns their names."""
    windows = has_windows_bepinex(game)
    names = []
    for rel, (data, executable) in files.items():
        path = game / rel
        executable = executable or rel == "run_bepinex.sh"
        for parent in PurePosixPath(rel).parents:
            if os.path.lexists(game / parent) and not (game / parent).is_dir():
                raise Refused(f"A file is in the way of a folder: {game / parent}")
        if path.is_dir():
            raise Refused(f"A folder is in the way of a file: {path}")
        moves_away = windows and any(rel.startswith(part + "/") for part in WINDOWS_PARTS)
        usable = not executable or os.access(path, os.X_OK)
        if path.is_file() and not moves_away and usable and path.read_bytes() == data:
            continue
        new = folder / rel
        new.parent.mkdir(parents=True, exist_ok=True)
        new.write_bytes(data)
        new.chmod(0o755 if executable else 0o644)
        names.append(rel)
    return names


def put_in_place(game, folder, names, backup):
    def set_aside(rel):
        (backup / rel).parent.mkdir(parents=True, exist_ok=True)
        shutil.move(game / rel, backup / rel)

    if has_windows_bepinex(game):
        for part in WINDOWS_PARTS:
            if (game / part).exists():
                set_aside(part)
    for rel in names:
        (game / rel).parent.mkdir(parents=True, exist_ok=True)
        if (game / rel).exists():
            set_aside(rel)
        shutil.move(folder / rel, game / rel)


def has_windows_folders(config):
    try:
        text = config.read_text(errors="replace")
    except OSError:
        return False
    return re.search(r"(?m)^Folders\s*=(?:.*;)?\s*[A-Za-z]:[/\\]", text) is not None


def main():
    parser = argparse.ArgumentParser(description="Install Stage Tour Enhanced into the native Linux build of Stage Tour.")
    parser.add_argument("--game", type=Path, help="the game folder (found through Steam if not given)")
    parser.add_argument("--mod", type=Path, default=Path(__file__).resolve().parent / "StageTourEnhanced.dll",
                        help="StageTourEnhanced.dll (next to this script if not given)")
    parser.add_argument("--bepinex", type=Path, help="the BepInEx zip (downloaded if not given)")
    args = parser.parse_args()

    game = args.game or find_game()
    check_game(game)
    if game_is_running():
        raise Refused("Stage Tour is running. Close it first.")
    mod = read_mod(args.mod)
    files = read_bepinex(args.bepinex)
    files[DOBBY] = (fix_dobby(files[DOBBY][0]), files[DOBBY][1])
    files[MOD] = (mod, False)

    backup = new_backup(game)
    folder = game / NEW_FILES
    try:
        try:
            shutil.rmtree(folder, ignore_errors=True)  # left by a run that was killed
            folder.mkdir()
            names = stage(game, files, folder)
        except OSError as e:
            raise Refused(f"The new files couldn't be written to {game} ({e}).")
        if game_is_running():
            raise Refused("Stage Tour is running. Close it first.")
        try:
            put_in_place(game, folder, names, backup)
        except (OSError, KeyboardInterrupt) as e:
            why = "interrupted" if isinstance(e, KeyboardInterrupt) else e
            where = f" Files already replaced are in {backup}." if backup.exists() else ""
            sys.exit(f"The install stopped halfway ({why}). Fix that if needed, then run it again to finish.{where}")
    finally:
        shutil.rmtree(folder, ignore_errors=True)

    print(f"Installed in {game}")
    if backup.exists():
        print(f"Replaced files are in {backup}")
    if has_windows_folders(game / CONFIG):
        print(f"Your song folders are still Windows paths: change the Folders line in {game / CONFIG}")
    print("In Steam, set Stage Tour's Launch Options (Properties > General) to:\n\n    ./run_bepinex.sh %command%\n")


if __name__ == "__main__":
    try:
        main()
    except Refused as e:
        sys.exit(f"Nothing was changed. {e}")
    except KeyboardInterrupt:
        sys.exit("Interrupted. Run it again to finish the install.")
