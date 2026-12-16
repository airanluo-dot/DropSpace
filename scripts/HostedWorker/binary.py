# Standalone ABI confirmation on an isolated host only. This is not admission
# through the App's CPU budget. Earlier app refusal remains in observation.json.
from pathlib import Path
import json,subprocess,time,uuid
timings=[]
for name in ["plain-lyrics-worker.exe","plain-lyrics-worker-avx2.exe"]:
    start=time.perf_counter()
    with subprocess.Popen([str(Path("runtime",name).resolve()),"--model",str(Path("weights.gguf").resolve()),"--mode","cpu","--model-profile","hy-mt3-7b-q8"],
                          stdout=subprocess.PIPE,stdin=subprocess.PIPE,stderr=subprocess.DEVNULL) as child:
        try:
            ready=json.loads(child.stdout.readline())
            assert ready["ready"] and ready["protocol"]==1 and ready["backend"]=="cpu" and ready["modelProfile"]=="hy-mt3-7b-q8"
            loaded=time.perf_counter()
            nonce=uuid.uuid4().hex
            child.stdin.write((json.dumps(dict(protocol=1,id=nonce,prompt="将以下文本翻译为简体中文，注意只需要输出翻译后的结果，不要额外解释：\nThe last train leaves at sunrise."))+"\n").encode("ascii"))
            child.stdin.flush()
            response=json.loads(child.stdout.readline())
            assert response["protocol"]==1 and response["complete"] and response["id"]==nonce and response["text"].strip()
            generated=time.perf_counter()
            child.stdin.close()
            assert child.wait(timeout=45)==0
            timings.append(dict(kind="standalone-abi-only",name=name,readyMs=int(1000*(loaded-start)),
               generatedMs=int(1000*(generated-loaded)),elapsedMs=int(1000*(time.perf_counter()-start)),replyChars=len(response["text"]),exited=child.returncode==0))
            Path('standalone.json').write_text(json.dumps(timings,indent=2),encoding="utf8")
            print(timings[-1],flush=True)
        finally:
            if child.poll() is None:child.kill()
