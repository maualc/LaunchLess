"""Apply LauncherLess safety fixes to an extracted, unmodified Nile v1.2.0 tree."""
from pathlib import Path
import sys

root = Path(sys.argv[1])


def replace(path, old, new):
    file = root / path
    content = file.read_text(encoding="utf-8")
    if content.count(old) != 1:
        raise RuntimeError(f"Unexpected upstream source: {path}")
    file.write_text(content.replace(old, new, 1), encoding="utf-8")


replace("nile/api/library.py", "        next_token = None\n        while True:\n", "        next_token = None\n        seen_tokens = set()\n        while True:\n")
replace("nile/api/library.py", "            json_data = response.json()\n            new_games = json_data[\"entitlements\"]", "            response.raise_for_status()\n            json_data = response.json()\n            new_games = json_data[\"entitlements\"]\n            if not isinstance(new_games, list):\n                raise ValueError('Invalid entitlement page')")
replace("nile/api/library.py", "                next_token = json_data[\"nextToken\"]\n", "                next_token = json_data[\"nextToken\"]\n                if not isinstance(next_token, str) or not next_token or next_token in seen_tokens or len(seen_tokens) >= 10000:\n                    raise ValueError('Invalid entitlement pagination')\n                seen_tokens.add(next_token)\n")
replace("nile/downloading/manager.py", "import os\n", "import os\nimport ntpath\n")
replace("nile/downloading/manager.py", "class DownloadManager:\n", '''def validate_manifest_path(root, relative):
    if not isinstance(relative, str) or not relative or "\\x00" in relative:
        raise ValueError("Invalid manifest path")
    path = relative.replace("\\\\", "/")
    if ntpath.isabs(path) or ntpath.splitdrive(path)[0] or any(part in ("", ".", "..") or ":" in part for part in path.split("/")):
        raise ValueError("Unsafe manifest path")
    base = os.path.abspath(root)
    ancestor = base
    while True:
        if os.path.lexists(ancestor):
            info = os.lstat(ancestor)
            if os.path.islink(ancestor) or getattr(info, "st_file_attributes", 0) & 0x400:
                raise ValueError("Installation path crosses a reparse point")
        parent = os.path.dirname(ancestor)
        if parent == ancestor:
            break
        ancestor = parent
    target = os.path.abspath(os.path.join(base, *path.split("/")))
    if os.path.normcase(os.path.commonpath((base, target))) != os.path.normcase(base):
        raise ValueError("Manifest path escapes installation")
    current = base
    for part in path.split("/"):
        current = os.path.join(current, part)
        if os.path.lexists(current):
            info = os.lstat(current)
            if os.path.islink(current) or getattr(info, "st_file_attributes", 0) & 0x400:
                raise ValueError("Manifest path crosses a reparse point")


class DownloadManager:
''')
replace("nile/downloading/manager.py", "        r_manifest = manifest.Manifest()\n", "        response.raise_for_status()\n        r_manifest = manifest.Manifest()\n")
replace("nile/downloading/manager.py", "        if len(comparison.new) == 0:\n", "        for entry in list(comparison.new) + list(comparison.removed):\n            # Validate temporary sibling files too; they are replaced during download.\n            for relative_path in (entry.path, entry.path + \".new\", entry.path + \".patch\"):\n                validate_manifest_path(game_location, relative_path)\n        if len(comparison.new) == 0:\n")
file = root / "nile/downloading/manager.py"
content = file.read_text(encoding="utf-8")
missing_manifest = "            self.logger.error(\"Unable to load manifest\")\n            return\n"
if content.count(missing_manifest) != 2:
    raise RuntimeError("Unexpected upstream source: nile/downloading/manager.py")
file.write_text(content.replace(missing_manifest, "            raise RuntimeError('Unable to load manifest')\n"), encoding="utf-8")
replace("nile/downloading/manager.py", "            self.logger.error(\"Not enough space available\")\n            return\n", "            raise RuntimeError('Not enough space available')\n")
replace("nile/downloading/manager.py", "        for f in comparison.removed:\n", "        try:\n            for thread in self.threads:\n                thread.result()\n        except Exception:\n            self.progress_bar.completed = True\n            raise\n\n        for f in comparison.removed:\n")
replace("nile/downloading/worker.py", "            print(f\"Checksum error for {file_path}\")\n", "            raise IOError('Downloaded file checksum mismatch')\n")
replace("nile/downloading/worker.py", "            total = response.headers.get(\"Content-Length\")\n", "            response.raise_for_status()\n            total = response.headers.get(\"Content-Length\")\n")
