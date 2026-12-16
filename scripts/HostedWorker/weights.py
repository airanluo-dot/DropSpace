from pathlib import Path
import json,hashlib,subprocess,sys
def check(path,sha):
    with path.open("rb") as file:assert hashlib.file_digest(file,"sha256").hexdigest()==sha
payload=Path("runtime")
files=json.loads(Path("scripts/HostedWorker/files.json").read_bytes())
for e in files:check(payload / e["path"],e["sha256"])
manifest=Path("scripts/StageModel/release/manifest.json")
check(manifest,"26180c8c5ecaf83fec6b39aff170c0bcecb29227a240b35ddcf8e7ff9f24c718")
model=json.loads(manifest.read_bytes())["models"][int(sys.argv[1]=="7b")]
draft=json.loads(subprocess.check_output(["gh","api","repos/airanluo-dot/DropSpace/releases/485251530"]))
assert draft["tag_name"]=="models-hy-mt3-q8-v1" and draft["prerelease"]
assets={a["name"]:a for a in draft["assets"]}
with Path("weights.gguf").open("xb") as out:
    for entry in model["parts"]:
        asset=assets[entry["name"]]
        assert asset["digest"]=="sha256:"+entry['sha256'] and asset["size"]==entry["bytes"]
        temp=Path("stagepart")
        with temp.open("wb") as dest:
            subprocess.run(["gh","api","-H","Accept: application/octet-stream","repos/airanluo-dot/DropSpace/releases/assets/"+str(int(asset["id"]))],stdout=dest,check=True)
        check(temp,entry["sha256"])
        with temp.open("rb") as stream:
            while block:=stream.read(2**22):out.write(block)
        temp.unlink()
        print("Verified part",entry["order"],flush=True)
