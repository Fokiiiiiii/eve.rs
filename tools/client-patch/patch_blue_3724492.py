"""Apply or restore the local build 3724492 blue.dll compatibility patch."""
import argparse
import hashlib
import os
import tempfile
from pathlib import Path

ORIGINAL = "d6a352723e6bde36f4daf33ea8504a658b4ec58a5015b8d310a88055bbd95921"
OFFSET = 0x1F4DE9


def digest(data):
    return hashlib.sha256(data).hexdigest()


def replace_file(path, data):
    fd, temp_name = tempfile.mkstemp(prefix=".eve-rs-blue-", dir=path.parent)
    try:
        with os.fdopen(fd, "wb") as stream:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        os.replace(temp_name, path)
    finally:
        if os.path.exists(temp_name):
            os.unlink(temp_name)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--client-dir", type=Path, required=True, help="Client tq directory")
    parser.add_argument("--backup-dir", type=Path, required=True)
    parser.add_argument("--restore", action="store_true")
    args = parser.parse_args()
    target = args.client_dir / "bin64" / "blue.dll"
    backup = args.backup_dir / "blue.dll.build-3724492.original"
    current = target.read_bytes()
    if args.restore:
        original = backup.read_bytes()
        if digest(original) != ORIGINAL:
            raise SystemExit("Backup fingerprint mismatch; no file changed")
        patched = bytearray(original)
        if patched[OFFSET - 1:OFFSET + 1] != b"\x0f\x84":
            raise SystemExit("Unexpected original instruction")
        patched[OFFSET] = 0x85
        if current != original and current != patched:
            raise SystemExit("Current DLL is not the expected original or patched version")
        replace_file(target, original)
        if digest(target.read_bytes()) != ORIGINAL:
            raise SystemExit("Restore verification failed")
        print("Restored blue.dll; original backup retained:", backup)
        return
    if backup.exists():
        original = backup.read_bytes()
        if digest(original) != ORIGINAL:
            raise SystemExit("Existing backup fingerprint mismatch; no file changed")
    else:
        if digest(current) != ORIGINAL:
            raise SystemExit("DLL fingerprint mismatch; no file changed")
        original = current
        args.backup_dir.mkdir(parents=True, exist_ok=True)
        with backup.open("xb") as f:
            f.write(original)
        if digest(backup.read_bytes()) != ORIGINAL:
            raise SystemExit("Backup verification failed; DLL unchanged")
    patched = bytearray(original)
    if patched[OFFSET - 1:OFFSET + 1] != b"\x0f\x84":
        raise SystemExit("Unexpected original instruction; DLL unchanged")
    patched[OFFSET] = 0x85
    if current == patched:
        print("blue.dll already patched; backup verified")
        return
    if current != original:
        raise SystemExit("Current DLL fingerprint mismatch; no file changed")
    replace_file(target, patched)
    if target.read_bytes() != patched:
        raise SystemExit("Patch verification failed; restore from backup")
    print("Patched blue.dll; original backup:", backup)


if __name__ == "__main__":
    main()
