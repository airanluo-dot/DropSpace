"""Record a new CUDA build for review before freezing its publication contract."""
import json
import os
from pathlib import Path
import runpy
import shutil
import sys
from cuda_runtime_contract import MANIFEST, NOTICES, RUNTIME_ID

jobs = runpy.run_path(str(Path(__file__).with_name("package-cuda-runtime.py")))
build = Path(sys.argv[1]).resolve(strict=True)
payload = build / "payload"
manifest, info, raw = jobs["read_manifest"](payload)
notices = [jobs["identity"](build / name, 16 * 1024 * 1024) for name in NOTICES]
dest = Path("artifacts/cuda-distribution")
dest.mkdir()
inventory = Path("artifacts/build-inventory")
files = manifest["files"]
archives = jobs["write_archives"](dest, payload, build, files, info, notices)
report = dict(schemaVersion=1, runtimeId=RUNTIME_ID, componentSourceCommit=os.environ["GITHUB_SHA"],
              engineSourceCommit=manifest["sourceCommit"], workerSourceSha256=manifest["workerSourceSha256"],
              manifest=info, files=files, notices=notices, archive=archives[0], workerArchive=archives[1],
              librariesArchive=archives[2],
              producer=dict(runId=int(os.environ["GITHUB_RUN_ID"]),runAttempt=int(os.environ["GITHUB_RUN_ATTEMPT"])))
(inventory / "producer.json").write_text(json.dumps(report, indent=2)+"\n", encoding="utf8", newline="\n")
(inventory / MANIFEST).write_bytes(raw)
shutil.copyfile(inventory / MANIFEST, dest / MANIFEST)
print(json.dumps(archives))
