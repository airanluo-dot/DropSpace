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
stock = model['upstream']['url']
assert stock.startswith("https://huggingface.co/tencent/Hy-MT3-")
with Path("weights.gguf").open("xb") as out:
    start = 0
    for entry in model["parts"]:
        digest=hashlib.sha256()
        for pos in range(start, start + entry["bytes"], 160_000_000):
            end = min(pos+160_000_000,start+entry["bytes"])-1
            temp = Path("stagepart")
            subprocess.run(["curl.exe","--fail","--silent","--show-error","--proto","=https","--proto-redir","=https",
                "--location","--retry","3","--retry-all-errors","--max-filesize",str(end-pos+1),
                "--range",str(pos)+"-"+str(end),"--output",str(temp),stock],check=True)
            assert temp.stat().st_size==end-pos+1
            with temp.open("rb") as stream:
                while block:=stream.read(2**22):
                    digest.update(block)
                    out.write(block)
            temp.unlink()
        assert digest.hexdigest()==entry["sha256"]
        start+=entry["bytes"]
        print("Verified part",entry["order"],flush=True)
