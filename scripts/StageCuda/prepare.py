from pathlib import Path
import json,runpy,sys,zipfile,hashlib
from contract import *
folder=Path("cuda")
inventory=Path("review")
inventory.mkdir()
report=json.loads(Path("scripts/StageCuda/input.json").read_bytes())
sys.path.insert(0,"scripts")
jobs=runpy.run_path("scripts/package-cuda-runtime.py")
ident=jobs["identity"]
def digest(e):
    path=folder/e['name']
    assert ident(path,1_073_741_824)==e
for e in [report['manifest'],report['archive'],report['workerArchive']]:digest(e)
files=report["files"]
licenses=report["notices"]
raw=(folder/MANIFEST).read_bytes()
inner=json.loads(raw)
assert inner["workerSourceSha256"]==report["workerSourceSha256"] and inner["files"]==files
assert [f['name'] for f in files]==list(COMPONENTS)
assert [f['name'] for f in licenses]==list(NOTICES)
for mode in ['archive','workerArchive']:
    with zipfile.ZipFile(folder/report[mode]['name']) as arc:
        entries=files if mode=='archive' else files[:1]
        wanted=[*entries,report['manifest'],*licenses]
        assert [f.filename for f in arc.infolist()]==[e['name'] for e in wanted]
        for e in wanted:
            assert arc.getinfo(e['name']).file_size==e['bytes']
            with arc.open(e['name']) as f:
                assert hashlib.file_digest(f,'sha256').hexdigest()==e['sha256']
            if mode=='archive' and (e in files[1:] or e==licenses[1]):
                arc.extract(e['name'],'scratch')
name=libraries_name(files)
with zipfile.ZipFile(folder/name,"w",compression=zipfile.ZIP_DEFLATED,compresslevel=6,allowZip64=False) as arc:
    for e in [*files[1:],licenses[1]]: jobs["write_member"](arc,Path('scratch')/e['name'],e)
report['librariesArchive']=ident(folder/name,1_073_741_824)
descriptor=component_descriptor(inner,report['manifest'],report['archive'],report['workerArchive'],report['librariesArchive'],licenses)
data=(json.dumps(descriptor,indent=2)+'\n').encode('utf8')
(folder/COMPONENT_DESCRIPTOR).write_bytes(data)
(inventory/COMPONENT_DESCRIPTOR).write_bytes(data)
(inventory/MANIFEST).write_bytes(raw)
(inventory/'producer.json').write_text(json.dumps(report,indent=2)+'\n',encoding='utf8',newline='\n')
print(descriptor['libraries'])
