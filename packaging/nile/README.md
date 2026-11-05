# Nile build and safety changes

The LauncherLess build uses Nile v1.2.0 (`1ed408ab51709e294034be7b1662288da840ff7f`) with the changes in `harden_nile.py`. The upstream release and the patched source are both included in `engines/sources/`.

The patch rejects unsafe manifest paths and reparse points (including Nile's `.new` and `.patch` temporary files), propagates failed download workers and checksum/HTTP failures, and rejects failed or repeated entitlement pages before replacing the library. The tests run offline with `test_hardening.py` against the patched tree.

Build on Windows x64 with Python 3.10, PyInstaller 6.16.0, requests 2.32.5, protobuf 4.25.8, pycryptodome 3.23.0, zstandard 0.24.0, json5 0.12.1 and platformdirs 4.4.0. Extract the unmodified upstream archive, run `python packaging/nile/harden_nile.py <extracted-root>`, set `PYTHONPATH` to that root, then run `python packaging/nile/test_hardening.py`. Build the executable using `python -m PyInstaller --onefile --name nile --paths <extracted-root> <extracted-root>/nile/cli.py`. Record the binary hash in `engines/THIRD_PARTY.md`.

Passing the offline checks does not prove that installation or launch work with a real Amazon game entitlement; the validation account used during this integration has an empty library.
