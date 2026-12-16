from pathlib import Path
import hashlib,json,subprocess,time
folder=Path('scripts/StageModel/release')
assert hashlib.sha256((folder/'manifest.json').read_bytes()).hexdigest()=='26180c8c5ecaf83fec6b39aff170c0bcecb29227a240b35ddcf8e7ff9f24c718'
tag='models-hy-mt3-q8-v1'
def inventory():
    release=json.loads(subprocess.check_output(['gh','api','repos/airanluo-dot/DropSpace/releases/485251530']))
    assert release['draft'] and release['prerelease'] and release['tag_name']==tag and release['target_commitish']=='e1dce3276933253e98826d45cb03a31318ae0044'
    return {i['name']:i for i in release['assets']}
expected={line.split('  ')[1]:line.split('  ')[0] for line in (folder/'SHA256SUMS.txt').read_text().splitlines()}
expected['SHA256SUMS.txt']=hashlib.sha256((folder/'SHA256SUMS.txt').read_bytes()).hexdigest()
assert len(expected)==11 and set(expected)=={f.name for f in folder.iterdir()}
for name,sha in expected.items():
    path=folder/name
    current=inventory()
    if name not in current:
        subprocess.run(['gh','release','upload',tag,str(path)],check=True)
    asset=inventory()[name]
    assert asset['state']=='uploaded' and asset['size']==path.stat().st_size and asset['digest']=='sha256:'+sha
    print('Verified staged asset',name,sha,flush=True)
assert set(inventory())==set(expected)
