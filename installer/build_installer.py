#!/usr/bin/env python3
import os
import struct
import subprocess
import sys
import zipfile

MAGIC = b"STKINSTL"


def make_payload(repo_root, skip_files=()):
    names = []
    for dirpath, dirnames, filenames in os.walk(repo_root):
        dirnames[:] = [d for d in dirnames if d not in (".git", "bin", "obj")]
        for fn in filenames:
            if fn in skip_files or fn.endswith(".pdb"):
                continue
            full = os.path.join(dirpath, fn)
            rel = os.path.relpath(full, repo_root)
            if rel in skip_files or rel.replace(os.sep, "/") in skip_files:
                continue
            names.append((full, rel))
    names.sort(key=lambda t: t[1])
    buf = bytearray()
    import io
    bio = io.BytesIO()
    with zipfile.ZipFile(bio, "w", zipfile.ZIP_DEFLATED, compresslevel=9) as z:
        for full, rel in names:
            z.write(full, rel.replace(os.sep, "/"))
    return bio.getvalue(), [r for _, r in names]


def app_version(repo_root):
    import re
    csproj = os.path.join(repo_root, "src", "SarahsToolkit", "SarahsToolkit.csproj")
    try:
        m = re.search(r"<Version>([^<]+)</Version>", open(csproj).read())
        if m:
            return m.group(1).strip()
    except OSError:
        pass
    return "1.0.0"


def main(argv):
    args = argv[1:]
    payload_dir = None
    if "--payload-dir" in args:
        i = args.index("--payload-dir")
        payload_dir = args[i + 1]
        del args[i:i + 2]
    if len(args) != 3:
        print(__doc__.strip().splitlines()[-3])
        print("  [--payload-dir <dir>]: zip a publish folder instead of the source tree")
        return 2
    repo_root, zig, out_exe = args
    here = os.path.dirname(os.path.abspath(__file__))
    src_c = os.path.join(here, "installer.c")
    exe_tmp = os.path.join(here, "_installer_tmp.exe")

    if payload_dir:
        payload, names = make_payload(payload_dir, skip_files={
            "_installer_tmp.exe", "_installer_tmp.pdb",
            os.path.basename(out_exe), "SarahsToolkitInstaller_x64.exe",
        })
        print(f"payload: {len(payload)} bytes, {len(names)} files (self-contained app)")
        assert any(n == "SarahsToolkit.exe" for n in names), "app exe missing from payload!"
    else:
        payload, names = make_payload(repo_root, skip_files={
            "_installer_tmp.exe", "_installer_tmp.pdb",
            os.path.basename(out_exe), "SarahsToolkitInstaller_x64.exe",
        })
        print(f"payload: {len(payload)} bytes, {len(names)} files")
        assert any(n == "SarahsToolkit.sln" for n in names), "solution missing from payload!"
        assert any(n == "src/SarahsToolkit/SarahsToolkit.csproj" for n in names), "csproj missing!"

    version = app_version(repo_root)
    cmd = [zig, "cc", "-target", "x86_64-windows-gnu", "-O2",
           f'-DAPP_VERSION="{version}"',
           src_c, "-o", exe_tmp,
           "-lole32", "-lshell32", "-luuid", "-ladvapi32"]
    print("compiling:", " ".join(cmd))
    r = subprocess.run(cmd, capture_output=True, text=True)
    if r.returncode != 0:
        print(r.stdout)
        print(r.stderr)
        return 1
    if r.stderr.strip():
        print("compiler warnings:\n" + r.stderr)

    with open(exe_tmp, "rb") as f:
        exe = f.read()
    os.remove(exe_tmp)
    pdb_tmp = os.path.splitext(exe_tmp)[0] + ".pdb"
    if os.path.exists(pdb_tmp):
        os.remove(pdb_tmp)

    with open(out_exe, "wb") as f:
        f.write(exe)
        f.write(payload)
        f.write(struct.pack("<Q", len(payload)))
        f.write(MAGIC)

    with open(out_exe, "rb") as f:
        f.seek(-16, os.SEEK_END)
        footer = f.read(16)
    size = struct.unpack("<Q", footer[:8])[0]
    assert footer[8:] == MAGIC, "magic mismatch"
    assert size == len(payload), "size mismatch"
    total = os.path.getsize(out_exe)
    assert total == len(exe) + len(payload) + 16
    print(f"OK: {out_exe} ({total} bytes, exe={len(exe)} payload={len(payload)})")
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv))
