"""Read only from the reviewed public Tencent revisions. Never execute model files."""
from pathlib import Path
import hashlib, json, re, subprocess, os
target=Path('scripts/StageModel/release')
manifest=(target/'manifest.json').read_bytes()
assert hashlib.sha256(manifest).hexdigest()=='26180c8c5ecaf83fec6b39aff170c0bcecb29227a240b35ddcf8e7ff9f24c718'
m=json.loads(manifest)
def fetch(url,tofile,size):
    assert url.startswith('https://huggingface.co/tencent/Hy-MT3-')
    subprocess.run(['curl.exe','--silent','--show-error','--fail','--proto','=https','--proto-redir','=https','--location','--max-filesize',str(size),'--retry','3','--retry-all-errors','--output',str(tofile),url],check=True)
    assert tofile.stat().st_size==size
def verify(file,sha):
    with file.open('rb') as stream:
        assert hashlib.file_digest(stream,'sha256').hexdigest()==sha
for model in m['models']:
    license_name=model['licenseFiles'][0]
    license_url=model['upstream']['url'].rsplit('/',1)[0]+'/LICENSE.txt'
    license_info=next(a for a in m['supportingAssets'] if a['name']==license_name)
    fetch(license_url,target/license_name,license_info['bytes'])
    verify(target/license_name,license_info['sha256'])
    digest=hashlib.sha256()
    stock=model['upstream']['url']
    for part in model['parts']:
        file=target/part['name']
        start=sum(v['bytes'] for v in model['parts'] if v['order']<part['order'])
        with file.open('wb') as out:
            for pos in range(start,start+part['bytes'],160_000_000):
                end=min(pos+160_000_000,start+part['bytes'])-1
                buf=target.parent/'chunk'
                subprocess.run(['curl.exe','--silent','--show-error','--fail','--proto','=https','--proto-redir','=https','--location','--max-filesize',str(end-pos+1),'--range',str(pos)+'-'+str(end),'--retry','3','--retry-all-errors','--output',str(buf),stock],check=True)
                assert buf.stat().st_size==end-pos+1
                with buf.open('rb') as data:
                    while b:=data.read(4*1024*1024):
                        digest.update(b);out.write(b)
                buf.unlink()
        verify(file,part['sha256'])
        print('Verified part',file.name,part['bytes'],flush=True)
    assert digest.hexdigest()==model['fullsha']
    print('Verified complete model',model['name'],model['fullsha'],flush=True)
for line in (target/'SHA256SUMS.txt').read_text().splitlines():
    sha,name=line.split('  ')
    verify(target/name,sha)
