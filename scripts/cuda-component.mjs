import assert from 'node:assert/strict';
import {createHash} from 'node:crypto';
import {readFileSync} from 'node:fs';

const evidence = new URL('./ai-model-qa/evidence/cuda13-v2/', import.meta.url);
const sha256 = bytes => createHash('sha256').update(bytes).digest('hex');

// Both promotion and live verification use the reviewed, independent artifact
// bytes. The App's own build identity remains covered by the bundle receipt.
export function verifyCudaComponent(data, manifest) {
  assert.ok(data.equals(readFileSync(new URL('cuda-runtime-component.json', evidence))), 'Unreviewed CUDA descriptor');
  assert.ok(manifest.equals(readFileSync(new URL('cuda-runtime-manifest.json', evidence))), 'Unreviewed CUDA manifest');
  const descriptor = JSON.parse(data);
  const inner = JSON.parse(manifest);
  assert.equal(descriptor.schemaVersion, 3);
  assert.equal(inner.schemaVersion, 1);
  assert.equal(descriptor.repository, 'airanluo-dot/DropSpace');
  assert.equal(descriptor.platform, 'win-x64');
  assert.equal(descriptor.appRelease, undefined);
  for (const item of [descriptor, inner]) {
    assert.equal(item.protocol, 1);
    assert.equal(item.profile, 'hy-q8-plain-resident-v1');
    assert.equal(item.backend, 'cuda');
  }
  assert.equal(descriptor.runtimeId, inner.runtimeId);
  assert.equal(descriptor.workerSourceSha256, inner.workerSourceSha256);
  assert.deepEqual(descriptor.files, inner.files);
  assert.deepEqual(inner.files.map(item => item.name), ['plain-lyrics-worker-cuda.exe','cublas64_13.dll','cublasLt64_13.dll']);
  assert.deepEqual(descriptor.notices.map(item => item.name), ['LICENSE-llama.cpp', 'LICENSE-CUDA.txt']);
  assert.deepEqual(descriptor.manifest, {name:'cuda-runtime-manifest.json', bytes:manifest.length, sha256:sha256(manifest)});
  const tag = 'cuda-' + inner.runtimeId;
  const url = 'https://github.com/' + descriptor.repository + '/releases/download/' + tag + '/';
  assert.equal(descriptor.componentRelease.tag, tag);
  const library = sha256(inner.files.slice(1).map(item => item.sha256).join(':')).slice(0,16);
  assert.equal(descriptor.download.name, 'DropSpace-CUDA-' + inner.runtimeId + '.zip');
  assert.equal(descriptor.worker.name, 'DropSpace-CUDA-Worker-' + inner.runtimeId + '.zip');
  assert.equal(descriptor.libraries.name, 'DropSpace-cuBLAS13-' + library + '.zip');
  const downloads = [descriptor.download, descriptor.worker, descriptor.libraries];
  for (const item of downloads) assert.equal(item.url, url + item.name);
  for (const item of [...downloads, ...inner.files, ...descriptor.notices]) {
    assert.match(item.sha256, /^[0-9a-f]{64}$/);
    assert.ok(Number.isSafeInteger(item.bytes) && item.bytes > 0 && item.bytes <= 1_073_741_824);
  }
  return {tag, url, assets: [...downloads, descriptor.manifest,
    {name:'cuda-runtime-component.json', bytes:data.length, sha256:sha256(data)}]};
}
