"""Stage only reviewed CUDA metadata. No app identity or inference is needed."""
import json
import os
from pathlib import Path

from cuda_runtime_contract import DESCRIPTOR, MANIFEST, require, reviewed_metadata


def stage(root):
    raw, data = reviewed_metadata()
    destination = root / 'artifacts/cuda-runtime/win-x64'
    require(not os.path.lexists(destination), 'Metadata destination must be fresh; existing files are preserved')
    destination.mkdir(parents=True)
    (destination / MANIFEST).write_bytes(raw)
    (destination / DESCRIPTOR).write_bytes(data)
    outer = json.loads(data)
    return {'componentRelease': outer['componentRelease'], 'worker': outer['worker'],
            'libraries': outer['libraries'], 'metadataDirectory': str(destination)}


if __name__ == '__main__':
    print(json.dumps(stage(Path(__file__).resolve().parent.parent), indent=2))
