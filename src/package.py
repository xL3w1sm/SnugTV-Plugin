#!/usr/bin/env python3
"""Package the SnugTV plugin for a Jellyfin plugin repository.

Run after a Release build:
    python3 plugin/package.py --base-url https://<where the zips live>/ [--changelog "..."]

Writes plugin/dist/snugtv_<version>.zip and plugin/dist/manifest.json. Upload both to the
same place; people then add <base-url>manifest.json under Dashboard > Plugins > Repositories.
Versions already in an existing dist/manifest.json are kept, so older versions stay installable.
"""
import argparse
import datetime
import hashlib
import json
import pathlib
import re
import zipfile

HERE = pathlib.Path(__file__).resolve().parent
PROJ = HERE / "Jellyfin.Plugin.SnugTV"
GUID = "5c1e7a2b-9f3d-4c61-8a2e-3b7d0e9f4a11"
TARGET_ABI = "12.4.0.0"

ap = argparse.ArgumentParser()
ap.add_argument("--base-url", required=True, help="URL of the folder the zip and manifest are served from")
ap.add_argument("--changelog", default="")
args = ap.parse_args()
base = args.base_url if args.base_url.endswith("/") else args.base_url + "/"

csproj = (PROJ / "Jellyfin.Plugin.SnugTV.csproj").read_text()
version = re.search(r"<AssemblyVersion>([\d.]+)</AssemblyVersion>", csproj).group(1)
dll = PROJ / "bin" / "Release" / "net10.0" / "Jellyfin.Plugin.SnugTV.dll"
if not dll.exists():
    raise SystemExit(f"Build first: {dll} is missing")

dist = HERE / "dist"
dist.mkdir(exist_ok=True)
zip_path = dist / f"snugtv_{version}.zip"
with zipfile.ZipFile(zip_path, "w", zipfile.ZIP_DEFLATED) as z:
    z.write(dll, dll.name)
checksum = hashlib.md5(zip_path.read_bytes()).hexdigest()

manifest_path = dist / "manifest.json"
old = json.loads(manifest_path.read_text()) if manifest_path.exists() else []
versions = [v for v in (old[0]["versions"] if old else []) if v["version"] != version]
versions.insert(0, {
    "version": version,
    "changelog": args.changelog,
    "targetAbi": TARGET_ABI,
    "sourceUrl": f"{base}{zip_path.name}",
    "checksum": checksum,
    "timestamp": datetime.datetime.now(datetime.timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ"),
})
manifest = [{
    "guid": GUID,
    "name": "SnugTV",
    "description": "Houses, profiles, invites and sign-in codes for the SnugTV app, plus optional Seerr requests and TMDB actor pages.",
    "overview": "Companion plugin for the SnugTV app",
    "owner": "SnugTV",
    "category": "General",
    "versions": versions,
}]
manifest_path.write_text(json.dumps(manifest, indent=2) + "\n")
print(f"{zip_path.name}  md5 {checksum}\n{manifest_path}")
