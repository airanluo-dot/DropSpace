"""Independent worker and cuBLAS identities. Producer provenance belongs in
review evidence. A compatible App never renames or rewrites these assets.
"""
import hashlib
import json
from pathlib import Path
import re

REPOSITORY = "airanluo-dot/DropSpace"
RUNTIME_ID = "llama-cpp-v0.5.0-cuda13-win-x64-v2"
COMPONENT_TAG = "cuda-" + RUNTIME_ID
ARCHIVE_NAME = "DropSpace-CUDA-" + RUNTIME_ID + ".zip"
WORKER_NAME = "DropSpace-CUDA-Worker-" + RUNTIME_ID + ".zip"
BASE = f"https://github.com/{REPOSITORY}/releases/download/{COMPONENT_TAG}/"
ENGINE_COMMIT = "7fe450e19305b828c199d602c23a8337aaa1f03b"  # producer input only
PROFILE = "hy-q8-plain-resident-v1"
MANIFEST = "cuda-runtime-manifest.json"
DESCRIPTOR = "cuda-runtime-download.json"
COMPONENT_DESCRIPTOR = "cuda-runtime-component.json"
COMPONENTS = ("plain-lyrics-worker-cuda.exe", "cublas64_13.dll", "cublasLt64_13.dll")
NOTICES = ("LICENSE-llama.cpp", "LICENSE-CUDA.txt")
HASH = re.compile(r"[a-f0-9]{64}\Z")
REVIEW = Path(__file__).resolve().parent / "ai-model-qa/evidence/cuda13-v2"


def require(condition, message):
    if not condition:
        raise ValueError(message)


def libraries_name(files):
    key = ":".join(file["sha256"] for file in files[1:]).encode("ascii")
    return "DropSpace-cuBLAS13-" + hashlib.sha256(key).hexdigest()[:16] + ".zip"


def component_descriptor(manifest, manifest_identity, archive, worker, libraries, notices):
    def checked(item, name, maximum=1_073_741_824):
        require(item["name"] == name and HASH.fullmatch(item["sha256"]) and
                type(item["bytes"]) is int and 0 < item["bytes"] <= maximum, "Invalid CUDA file: " + name)
        return {"name": name, "bytes": item["bytes"], "sha256": item["sha256"]}

    def download(item, name):
        return dict(checked(item, name), url=BASE + name)

    require(manifest["runtimeId"] == RUNTIME_ID and manifest["backend"] == "cuda" and
            type(manifest["protocol"]) is int and manifest["protocol"] == 1 and
            manifest["profile"] == PROFILE and HASH.fullmatch(manifest["workerSourceSha256"]),
            "CUDA component ABI or profile mismatch")
    files = manifest["files"]
    require(len(files) == 3 and len(notices) == 2, "Incorrect CUDA file set")
    for index, name in enumerate(COMPONENTS):
        checked(files[index], name, 805_306_368 if index == 2 else 536_870_912)
    require(sum(item["bytes"] for item in files) <= 1_073_741_824, "CUDA payload too large")
    return {
        "schemaVersion": 3, "repository": REPOSITORY, "componentRelease": {"tag": COMPONENT_TAG},
        "runtimeId": RUNTIME_ID, "backend": "cuda", "platform": "win-x64",
        "protocol": 1, "profile": PROFILE, "workerSourceSha256": manifest["workerSourceSha256"],
        "download": download(archive, ARCHIVE_NAME), "worker": download(worker, WORKER_NAME),
        "libraries": download(libraries, libraries_name(files)),
        "manifest": checked(manifest_identity, MANIFEST, 16_384), "files": files,
        "notices": [checked(item, name, 16_777_216) for item, name in zip(notices, NOTICES)],
    }


def reviewed_metadata():
    """Check reviewed manifest and both individual assets before embedding."""
    raw = (REVIEW / MANIFEST).read_bytes()
    descriptor = (REVIEW / COMPONENT_DESCRIPTOR).read_bytes()
    require(0 < len(raw) <= 16384 and 0 < len(descriptor) <= 16384, "CUDA metadata exceeds bounds")
    report = json.loads((REVIEW / "producer.json").read_bytes())
    inner = json.loads(raw)
    require(inner["schemaVersion"] == 1 and inner["files"] == report["files"] and
            inner["workerSourceSha256"] == report["workerSourceSha256"] and
            inner["sourceCommit"] == report["engineSourceCommit"] and
            report["manifest"] == dict(name=MANIFEST, bytes=len(raw), sha256=hashlib.sha256(raw).hexdigest()),
            "Component evidence does not match the producer")
    expected = component_descriptor(inner, report["manifest"], report["archive"], report["workerArchive"],
                                    report["librariesArchive"], report["notices"])
    require(json.loads(descriptor) == expected, "CUDA descriptor differs from the reviewed artifacts")
    return raw, descriptor
