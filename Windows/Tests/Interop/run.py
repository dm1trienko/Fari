#!/usr/bin/env python3
"""Exercise Swift and Fari.Engine against freshly written, disposable v1 archives."""
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import select
import shutil
import subprocess
import sys
import tempfile
from urllib.parse import parse_qs, urlsplit

HERE = Path(__file__).resolve().parent
PROJECT = HERE.parents[2]
GUID = re.compile(r"^[0-9a-fA-F]{8}(?:-[0-9a-fA-F]{4}){3}-[0-9a-fA-F]{12}$")


def commands(base):
    local = PROJECT / ".build/win"
    dotnet = shutil.which("dotnet")
    if not dotnet and (local / "dotnet/dotnet").is_file():
        dotnet = str(local / "dotnet/dotnet")
        os.environ.update(DOTNET_ROOT=str(local / "dotnet"), NUGET_PACKAGES=str(local / "packages"))
    if not dotnet:
        raise SystemExit("Install the .NET 10 SDK and restore Fari.Engine dependencies first.")
    os.environ.setdefault("NUGET_PACKAGES", str(Path.home() / ".nuget/packages"))
    os.environ.update(DOTNET_CLI_HOME=str(base / "dotnet-home"),
                      DOTNET_CLI_TELEMETRY_OPTOUT="1", DOTNET_GENERATE_ASPNET_CERTIFICATE="false",
                      DOTNET_CLI_WORKLOAD_UPDATE_NOTIFY_DISABLE="true", DOTNET_NOLOGO="1")
    project = HERE / "Fari.Interop.csproj"
    offline = base / "NuGet.Config"
    offline.write_text("<configuration><packageSources><clear /></packageSources></configuration>")
    subprocess.run([dotnet, "restore", project, "--locked-mode", "--configfile", offline, "-p:NuGetAudit=false"], check=True)
    subprocess.run([dotnet, "build", project, "--no-restore", "-c", "Release", "-warnaserror"], check=True)
    cli = [dotnet, HERE / "bin/Release/net10.0/Fari.Interop.dll"]
    swiftc = ["/usr/bin/swiftc", "-swift-version", "5", "-target", platform.machine() + "-apple-macosx14.0"]
    source = PROJECT / "Sources/TinyDictation"
    swift = base / "exchange"
    helper = base / "fari-mcp"
    subprocess.run([*swiftc, "-parse-as-library", "RecorderModels.swift", "RecorderTree.swift", "RecorderStore.swift",
                    *sorted(source.glob("RecorderWriter*.swift")), "RecorderOutputDSP.swift", "RecorderMedia.swift",
                    "RecorderMediaIntegrity.swift", HERE / "Exchange.swift", "-o", swift], cwd=source, check=True)
    subprocess.run([*swiftc, "-DFARI_MCP_TEST", PROJECT / "Sources/FariMCP/main.swift", "-o", helper], check=True)
    return [swift], cli, [helper]


def normalize(value):
    # UUID casing and JSON object member order do not affect either decoder.
    if isinstance(value, dict):
        return {key: normalize(item) for key, item in value.items()}
    if isinstance(value, list):
        return [normalize(item) for item in value]
    if isinstance(value, str) and GUID.fullmatch(value):
        return value.lower()
    return value


def archive(root):
    def read(path):
        return normalize(json.loads(path.read_bytes()))

    tree = sorted(read(root / "folders.json"), key=lambda item: item["id"])
    records = {}
    for manifest in root.glob("*/*/*/session.json"):
        row = read(manifest)
        directory = manifest.parent
        assert row["id"] == directory.name and row["id"] not in records
        checksums = []
        for track in row["tracks"]:
            wav = directory / track["file"]
            assert wav.is_file() and wav.stat().st_size == track["bytes"]
            checksum = hashlib.sha256(wav.read_bytes()).hexdigest()
            if row["phrases"]:
                assert track["sha256"] == checksum
            else:
                assert "sha256" not in track
            checksums.append(checksum)
        transcript = None
        if row["phrases"]:
            assert read(directory / "transcript.json") == row["phrases"]
            transcript = (directory / "transcript.txt").read_bytes()
            assert row["model"] == "gigaam-v4" and row["pending"]["model"] == "gigaam-multilingual-v2"
            assert abs(row["date"] - 1790000123456.789) <= 0.0005
        records[row["id"]] = (str(directory.relative_to(root)), row, checksums, transcript)
    assert len(records) == 2 and len(tree) == 2
    return tree, records


def snapshot(root):
    return {p.relative_to(root): (p.stat().st_mtime_ns, hashlib.sha256(p.read_bytes()).digest())
            for p in root.rglob("*") if p.is_file()}


def read_mcp(command, env, root):
    tree, records = archive(root)
    item = next(data[1] for data in records.values() if data[1]["phrases"])
    before = snapshot(root)
    with subprocess.Popen(command, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE) as server:
        counter = 0

        def rpc(method, **params):
            nonlocal counter
            counter += 1
            query = dict(jsonrpc="2.0", id=counter, method=method, params=params)
            server.stdin.write(json.dumps(query).encode() + b"\n")
            server.stdin.flush()
            assert select.select([server.stdout], [], [], 15)[0], "MCP reply timed out"
            response = json.loads(server.stdout.readline())
            assert response.get("id") == counter and "result" in response, response
            return response["result"]

        def tool(name, **args):
            result = rpc("tools/call", name=name, arguments=args)
            assert not result.get("isError"), result
            data = result["structuredContent"]
            assert data == json.loads(result["content"][0]["text"])
            assert "fixture." not in json.dumps(data), "MCP exposed a private routing identifier"
            return data

        def link(url, when):
            parts = urlsplit(url)
            assert (parts.scheme, parts.netloc, parts.path) == ("fari", "recording", "/" + item["id"])
            assert abs(float(parse_qs(parts.query)["t"][0]) - when) < 1e-14, url

        rpc("initialize", protocolVersion="2025-11-25")
        folders = tool("list_recording_folders")["folders"]
        nested = next(folder for folder in folders if folder["id"] == item["folderID"])
        assert nested["parent_id"] == tree[0]["id"] and nested["path"] == tree[0]["name"] + " / Встречи"
        rows = tool("list_recordings", folder_id=tree[0]["id"])
        assert rows["skipped"] == 0 and {row["id"] for row in rows["recordings"]} == records.keys()
        match = tool("list_recordings", query="емкость", folder_id=tree[0]["id"])["recordings"]
        assert len(match) == 1 and match[0]["match"] == item["phrases"][0]["text"]
        link(match[0]["url"], item["phrases"][0]["start"])
        detail = tool("get_recording", id=item["id"])
        assert detail["notes"] == item["notes"] and detail["title"] == item["title"]
        assert detail["model"] in ("giga", "gigaam-v4")
        assert detail["date"] == "2026-09-21T14:15:23Z" and detail["mode"] == item["mode"]
        assert len(detail["phrases"]) == len(detail["tracks"]) == 2
        for track, original in zip(detail["tracks"], item["tracks"]):
            assert track["available"] and track["id"] == original["source"]["id"]
            assert Path(track["path"]) == root / records[item["id"]][0] / original["file"]
        for phrase, original in zip(detail["phrases"], item["phrases"]):
            assert phrase["source_id"] == original["sourceID"] and phrase["text"] == original["text"]
            link(phrase["url"], original["start"])
        link(detail["bookmarks"][0]["url"], item["bookmarks"][0]["time"])
        link(detail["events"][0]["url"], item["events"][0]["time"])
        server.stdin.close()
        assert server.wait(timeout=12) == 0
    assert before == snapshot(root), "MCP read modified a library"


def run(base):
    (base / ".fixture").touch()
    swift, dotnet, helper = commands(base)
    home = base / "isolated-home"
    pointer = home / "Library/Application Support/Fari/recorder-root.txt"
    pointer.parent.mkdir(parents=True)
    env = dict(os.environ, HOME=str(home), CFFIXED_USER_HOME=str(home), FARI_TEST_HOME=str(home),
               DOTNET_CLI_HOME=str(home))
    mac, windows = base / "mac", base / "windows"

    def action(command, verb, root):
        subprocess.run([*command, verb, root], check=True, env=env, timeout=60)

    action(swift, "create", mac)
    action(dotnet, "create", windows)
    original = archive(mac)
    assert original == archive(windows), "Swift and .NET wrote different v1 metadata or PCM"
    print("PASS independent writes, routing, dates, overlapping phrases, checksums and legacy WAV", flush=True)
    for edited in (False, True):
        for root in (mac, windows):
            pointer.write_text(str(root), encoding="utf-8")
            read_mcp(helper, env, root)
            read_mcp([*dotnet, "mcp", root], env, root)
        if not edited:
            action(dotnet, "rename", mac)
            action(swift, "rename", windows)
            action(swift, "verify", mac)
            action(dotnet, "verify", windows)
            print("PASS Swift to .NET to Swift and .NET to Swift to .NET, including links", flush=True)
    revised = archive(mac)
    assert revised == archive(windows), "different v1 metadata after cross-platform save"
    for key, (path, row, audio, transcript) in original[1].items():
        updated = dict(row, manuallyNamed=True, title=row["title"] + " · Проверено")
        assert revised[1][key] == (path, updated, audio, transcript), "unexpected field or audio changes"
    print("PASS both read-only MCP servers, before and after the edits", flush=True)


if __name__ == "__main__":
    if sys.platform != "darwin" or not __debug__:
        raise SystemExit("Run with a standard Python 3 interpreter on macOS, without -O.")
    with tempfile.TemporaryDirectory(prefix="fari-interop.") as folder:
        run(Path(folder).resolve())
