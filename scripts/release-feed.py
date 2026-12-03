#!/usr/bin/env python3
"""Validate the public assets of a Fari release."""

import base64
import hashlib
import json
import plistlib
import re
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

REPOSITORY = "dm1trienko/Fari"
RELEASES = f"https://github.com/{REPOSITORY}/releases"
FEED_URL = f"{RELEASES}/latest/download/appcast.xml"
SPARKLE = "{http://www.andymatuschak.org/xml-namespaces/sparkle}"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def plist(path):
    with path.open("rb") as stream:
        return plistlib.load(stream)


def validate_signer(signing, fingerprint):
    require(signing in {"project", "developer-id", "ad-hoc"}, "Unknown release signing mode.")
    if signing == "project":
        require(re.fullmatch(r"[A-F0-9]{64}", fingerprint), "Invalid pinned Fari certificate fingerprint.")
    else:
        require(not fingerprint, "Only project signing records a Fari certificate fingerprint.")


def bundle_metadata(bundle_info, project_info, tag, archive, source, signing, fingerprint):
    validate_signer(signing, fingerprint)
    app = plist(bundle_info)
    project = plist(project_info)
    version = app["CFBundleShortVersionString"]
    build = app["CFBundleVersion"]
    public_key = app.get("SUPublicEDKey", "")
    require(re.fullmatch(r"[0-9]+\.[0-9]+\.[0-9]+", version) and tag == f"v{version}",
            "The release tag must match the DMG version.")
    require(version == project["CFBundleShortVersionString"] and build == project["CFBundleVersion"],
            "The DMG version or build does not match the project. Rebuild the DMG.")
    require(re.fullmatch(r"[1-9][0-9]*", build), "CFBundleVersion must be a positive integer.")
    require(app["CFBundleIdentifier"] == project["CFBundleIdentifier"],
            "Use the distribution bundle, not the local development bundle.")
    require(app.get("SUFeedURL") == FEED_URL, f"The DMG must use the Fari release feed at {FEED_URL}.")
    require(app.get("SURequireSignedFeed") is True and app.get("SUVerifyUpdateBeforeExtraction") is True,
            "The app must require signed feeds and verify the archive before extraction.")
    if project.get("SUSignedFeedFailureExpirationInterval") == 0:
        require(app.get("SUSignedFeedFailureExpirationInterval") == 0,
                "The DMG uses a weaker signed-feed policy than the project.")
    require(len(base64.b64decode(public_key, validate=True)) == 32, "Invalid Sparkle public key in the DMG.")
    if project.get("SUPublicEDKey"):
        require(public_key == project["SUPublicEDKey"], "The DMG and project have different Sparkle public keys.")
    require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.-]*\.dmg", archive), "Invalid release archive filename.")
    require(re.fullmatch(r"[0-9]+(?:\.[0-9]+)+", app["LSMinimumSystemVersion"]), "Invalid minimum macOS.")
    metadata = {
        "tag": tag, "version": version, "build": int(build), "archive": archive,
        "minimumSystemVersion": app["LSMinimumSystemVersion"], "publicKey": public_key,
        "bundleIdentifier": app["CFBundleIdentifier"], "sourceCommit": source, "signing": signing,
    }
    if fingerprint:
        metadata["projectSignerSHA256"] = fingerprint
    return metadata


def appcast_entries(feed):
    tree = ET.parse(feed)
    require(tree.getroot().tag == "rss", "Expected an RSS appcast.")
    return tree.findall("channel/item")


def verify_appcast(directory, metadata):
    archive = directory / metadata["archive"]
    feed = directory / "appcast.xml"
    entries = appcast_entries(feed)
    require(len(entries) == 1, "The release appcast must contain exactly one update.")
    item = entries[0]
    require(item.findtext(SPARKLE + "version") == str(metadata["build"]), "Unexpected appcast build.")
    require(item.findtext(SPARKLE + "shortVersionString") == metadata["version"], "Unexpected appcast version.")
    minimum = item.findtext(SPARKLE + "minimumSystemVersion")
    require(minimum == metadata["minimumSystemVersion"], "Unexpected appcast minimum macOS version.")
    enclosures = item.findall("enclosure")
    require(len(enclosures) == 1, "Expected exactly one full update archive.")
    enclosure = enclosures[0]
    target = f"{RELEASES}/download/{metadata['tag']}/{archive.name}"
    require(enclosure.get("url") == target, "The appcast must link to the exact GitHub release tag and archive.")
    require(enclosure.get("length") == str(archive.stat().st_size), "The archive size does not match the appcast.")
    signature = enclosure.get(SPARKLE + "edSignature", "")
    require(len(base64.b64decode(signature, validate=True)) == 64, "The archive has no valid EdDSA signature.")
    return signature


def hashes(directory, metadata):
    results = {}
    for name in (metadata["archive"], "appcast.xml"):
        require(not (directory / name).is_symlink(), "Release assets must be regular files.")
        digest = hashlib.sha256()
        with (directory / name).open("rb") as stream:
            for block in iter(lambda: stream.read(1024 * 1024), b""):
                digest.update(block)
        results[name] = digest.hexdigest()
    return results


def read_metadata(directory):
    metadata = json.loads((directory / "release.json").read_text(encoding="utf-8"))
    require(re.fullmatch(r"v[0-9]+\.[0-9]+\.[0-9]+", metadata["tag"]), "Invalid prepared release tag.")
    require(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9.-]*\.dmg", metadata["archive"]), "Invalid prepared archive name.")
    validate_signer(metadata["signing"], metadata.get("projectSignerSHA256", ""))
    return metadata


def main(argv):
    command, *args = argv
    if command == "metadata":
        bundle_info, project_info, tag, archive, source, signing, fingerprint = args
        print(json.dumps(bundle_metadata(Path(bundle_info), Path(project_info), tag, archive, source, signing, fingerprint)))
    elif command in {"signature", "seal", "verify", "newer"}:
        directory = Path(args[0])
        metadata = read_metadata(directory)
        if command == "signature":
            print(verify_appcast(directory, metadata))
        elif command == "seal":
            verify_appcast(directory, metadata)
            metadata["sha256"] = hashes(directory, metadata)
            (directory / "release.json").write_text(json.dumps(metadata, indent=2) + "\n", encoding="utf-8")
        elif command == "verify":
            verify_appcast(directory, metadata)
            require(hashes(directory, metadata) == metadata.get("sha256"),
                    "Prepared assets changed. Prepare the release again.")
            print(json.dumps(metadata))
        else:
            previous = appcast_entries(Path(args[1]))
            require(previous, "The previous public appcast has no updates.")
            builds = [item.findtext(SPARKLE + "version") or item.find("enclosure").get(SPARKLE + "version")
                      for item in previous]
            require(all(re.fullmatch(r"[1-9][0-9]*", build or "") for build in builds),
                    "Could not read the previous public Sparkle build.")
            require(metadata["build"] > max(map(int, builds)), "The release build must increase.")
    else:
        raise ValueError("Unknown release-feed command.")


if __name__ == "__main__":
    try:
        main(sys.argv[1:])
    except (ValueError, KeyError, TypeError, AttributeError, OSError, ET.ParseError, plistlib.InvalidFileException) as error:
        raise SystemExit(f"Release validation failed: {error}") from None
