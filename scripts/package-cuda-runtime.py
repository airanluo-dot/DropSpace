"""Package actual CUDA producer files without loading a worker or model.

No tests, inference, network requests, publication, or source/version edits occur here.
The ZIP and component descriptor belong to an immutable component release. The same
metadata is embedded unchanged by stage-reviewed-cuda-metadata.py. This tool
does not authenticate a reviewer.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import stat
import tempfile
import zipfile


from cuda_runtime_contract import (
    ARCHIVE_NAME, COMPONENT_DESCRIPTOR, COMPONENTS, ENGINE_COMMIT, HASH, MANIFEST,
    NOTICES, PROFILE, RUNTIME_ID, WORKER_NAME, component_descriptor, libraries_name, require, reviewed_metadata,
)

CHUNK = 1024 * 1024


def ordinary_path(path, directory=False):
    """Reject symlinks and Windows reparse traversal before opening producer files."""
    path = Path(os.path.abspath(path))
    for ancestor in (path, *path.parents):
        info = ancestor.lstat()
        require(not stat.S_ISLNK(info.st_mode) and
                not getattr(info, "st_file_attributes", 0) & 0x400,
                "CUDA packaging paths must not traverse symlinks/reparse points")
    require(path.is_dir() if directory else path.is_file(), "Expected an ordinary producer path")
    return path


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        require(key not in result, "Duplicate CUDA manifest property")
        result[key] = value
    return result


def identity(path, maximum):
    path = ordinary_path(path)
    require(0 < path.stat().st_size <= maximum, "CUDA packaging file exceeds its bound")
    digest = hashlib.sha256()
    count = 0
    with path.open("rb") as source:
        while chunk := source.read(CHUNK):
            count += len(chunk)
            require(count <= maximum, "CUDA packaging file grew beyond its bound")
            digest.update(chunk)
    require(count > 0, "CUDA packaging file became empty")
    return {"name": path.name, "sha256": digest.hexdigest(), "bytes": count}


def read_manifest(payload):
    path = ordinary_path(payload / MANIFEST)
    require(0 < path.stat().st_size <= 16_384, "Invalid CUDA component manifest size")
    with path.open("rb") as source:
        raw = source.read(16_385)
    require(0 < len(raw) <= 16_384, "Invalid CUDA component manifest size")
    require(not raw.startswith(b"\xef\xbb\xbf"), "CUDA component manifest must be UTF-8 without BOM")
    value = json.loads(raw.decode("utf-8"), object_pairs_hook=unique_object)
    require(isinstance(value, dict) and type(value.get("schemaVersion")) is int and
            value["schemaVersion"] == 1, "Unsupported CUDA component schema")
    require(value.get("runtimeId") == RUNTIME_ID and value.get("backend") == "cuda" and
            type(value.get("protocol")) is int and value["protocol"] == 1 and value.get("profile") == PROFILE and
            value.get("sourceRepository") == "https://github.com/ggml-org/llama.cpp" and
            value.get("sourceCommit") == ENGINE_COMMIT and
            HASH.fullmatch(value.get("workerSourceSha256", "")), "CUDA component provenance mismatch")
    files = value.get("files")
    require(isinstance(files, list) and len(files) == len(COMPONENTS), "Unexpected CUDA component count")
    total = 0
    for name, entry in zip(COMPONENTS, files):
        require(isinstance(entry, dict) and entry.get("name") == name and
                isinstance(entry.get("sha256"), str) and HASH.fullmatch(entry["sha256"]) and
                type(entry.get("bytes")) is int and 0 < entry["bytes"] <= (805_306_368 if name == "cublasLt64_13.dll" else 536_870_912),
                "Invalid CUDA file integrity record")
        total += entry["bytes"]
    require(total <= 1_073_741_824, "CUDA component payload exceeds its bound")
    return value, {"name": MANIFEST, "sha256": hashlib.sha256(raw).hexdigest(), "bytes": len(raw)}, raw


def write_member(archive, path, expected):
    path = ordinary_path(path)
    entry = zipfile.ZipInfo(expected["name"], date_time=(1980, 1, 1, 0, 0, 0))
    entry.create_system = 3
    entry.external_attr = (stat.S_IFREG | 0o644) << 16
    entry.compress_type = zipfile.ZIP_DEFLATED
    digest = hashlib.sha256()
    count = 0
    with path.open("rb") as source, archive.open(entry, "w") as output:
        while chunk := source.read(CHUNK):
            count += len(chunk)
            require(count <= expected["bytes"], "CUDA producer file changed while packaging")
            digest.update(chunk)
            output.write(chunk)
    require(count == expected["bytes"] and digest.hexdigest() == expected["sha256"],
            "CUDA producer file differs from its pinned integrity record")


def write_archives(staging, payload, notices, files, manifest, licenses):
    outputs = []
    for name, entries in (
        (ARCHIVE_NAME, [*files, manifest, *licenses]),
        (WORKER_NAME, [files[0], manifest, *licenses]),
        (libraries_name(files), [*files[1:], licenses[1]]),
    ):
        with zipfile.ZipFile(staging / name, "w", compression=zipfile.ZIP_DEFLATED,
                             compresslevel=6, allowZip64=False) as archive:
            for entry in entries:
                directory = notices if entry["name"] in NOTICES else payload
                write_member(archive, directory / entry["name"], entry)
        outputs.append(identity(staging / name, 1_073_741_824))
    return outputs


def package(args):
    payload = ordinary_path(args.payload, directory=True)
    notices = ordinary_path(args.license_directory, directory=True)
    require({p.name for p in payload.iterdir()} == {*COMPONENTS, MANIFEST},
            "CUDA payload must contain only its three components and manifest; no models")
    manifest, manifest_identity, manifest_bytes = read_manifest(payload)
    notice_identities = [identity(notices / name, 16 * 1024 * 1024) for name in NOTICES]
    output = Path(os.path.abspath(args.output))
    ordinary_path(output.parent, directory=True)
    require(not os.path.lexists(output), "Output must be fresh; existing artifacts are preserved")
    staging = Path(tempfile.mkdtemp(prefix=".dropspace-cuda-package-", dir=output.parent))
    try:
        archives = write_archives(staging, payload, notices, manifest["files"], manifest_identity, notice_identities)
        descriptor = component_descriptor(manifest, manifest_identity, *archives, notice_identities)
        download = descriptor["download"]
        reviewed, descriptor_bytes = reviewed_metadata()
        require(reviewed == manifest_bytes and json.loads(descriptor_bytes) == descriptor,
                "Changed payloads must be reviewed and versioned before publication")
        (staging / COMPONENT_DESCRIPTOR).write_bytes(descriptor_bytes)
        # Only tiny metadata is copied for the App build. CUDA binary files stay in the ZIP.
        (staging / MANIFEST).write_bytes(manifest_bytes)
        # mkdir fails atomically if another process created the target; never replace
        # an existing artifact directory. Failed publication stays a failed operation.
        output.mkdir()
        for artifact in staging.iterdir():
            artifact.rename(output / artifact.name)
    finally:
        if staging.exists():
            shutil.rmtree(staging)
    print(json.dumps({"output": str(output), "archive": download,
                      "descriptor": COMPONENT_DESCRIPTOR, "componentRelease": descriptor["componentRelease"]}, indent=2))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--payload", type=Path, required=True)
    parser.add_argument("--license-directory", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    package(parser.parse_args())


if __name__ == "__main__":
    main()
