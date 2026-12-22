// Browser selection for the production website. The updater API schema
// and artifact URLs remain owned by the release contracts in scripts/.
const releaseArtifacts = Object.freeze({
  installer: "DropSpaceSetup.exe",
  portable: "DropSpace.exe",
  msix: "DropSpace-x64.msix",
  checksums: "SHA256SUMS.txt",
  manifest: "update-manifest.json"
});

function isValidRelease(release) {
  if (typeof release?.tagName !== "string" || release.tagName.length > 64 ||
      !/^v\d+\.\d+\.\d+(?:-(?:preview|beta)\.\d+)?$/.test(release.tagName) ||
      typeof release.name !== "string" || typeof release.body !== "string" || release.isDraft !== false ||
      release.isPrerelease !== release.tagName.includes("-") ||
      typeof release.publishedAt !== "string" || !Number.isFinite(Date.parse(release.publishedAt))) return false;
  if (release.htmlUrl !== `https://github.com/airanluo-dot/DropSpace/releases/tag/${release.tagName}`) return false;
  const names = new Set();
  return Array.isArray(release.assets) && release.assets.every((asset) =>
    typeof asset?.name === "string" && asset.name.length > 0 &&
    Number.isSafeInteger(asset.size) && asset.size > 0 &&
    (asset.kind === null || asset.kind === undefined ||
      (Object.hasOwn(releaseArtifacts, asset.kind) && releaseArtifacts[asset.kind] === asset.name)) &&
    !names.has(asset.name) && names.add(asset.name) &&
    asset.downloadUrl === `https://github.com/airanluo-dot/DropSpace/releases/download/${release.tagName}/${asset.name}`);
}

export function compareReleaseVersions(leftTag, rightTag) {
  const pattern = /^v(\d+)\.(\d+)\.(\d+)(?:-(?:preview|beta)\.(\d+))?$/;
  const left = pattern.exec(leftTag);
  const right = pattern.exec(rightTag);
  for (let index = 1; index <= 3; index++) {
    const a = BigInt(left[index]), b = BigInt(right[index]);
    if (a !== b) return a > b ? 1 : -1;
  }
  if (left[4] === undefined || right[4] === undefined) {
    return left[4] === right[4] ? 0 : left[4] === undefined ? 1 : -1;
  }
  const a = BigInt(left[4]), b = BigInt(right[4]);
  return a === b ? 0 : a > b ? 1 : -1;
}

function isValidLatestChange(payload) {
  const release = payload?.release;
  if (payload?.schemaVersion !== 1 || payload.source !== "github-releases" ||
      typeof payload.generatedAt !== "string" || !Number.isFinite(Date.parse(payload.generatedAt)) ||
      !/^v\d+\.\d+\.\d+(?:-(?:preview|beta)\.\d+)?$/.test(release?.tagName ?? "") ||
      release.htmlUrl !== `https://github.com/airanluo-dot/DropSpace/releases/tag/${release.tagName}` ||
      !Number.isFinite(Date.parse(release.publishedAt)) ||
      (release.channel === "preview" ? "beta" : release.channel) !== (/-(?:preview|beta)\./.test(release.tagName) ? "beta" : "stable") ||
      !isBoundedText(release.title, 160)) return false;
  return ["en", "zh-CN"].every(locale => isBoundedText(release.headline?.[locale], 80)) &&
    ["en", "zh-CN", "zh-TW"].every(locale =>
      Array.isArray(release.highlights?.[locale]) &&
      release.highlights[locale].length === release.highlights.en.length &&
      release.highlights[locale].length >= 1 && release.highlights[locale].length <= 6 &&
      release.highlights[locale].every((item) => isBoundedText(item, 500)));
}

function isBoundedText(value, maxLength) {
  return typeof value === "string" && value.length >= 1 && value.length <= maxLength &&
    value.trim() === value && !/[\u0000-\u001f]/.test(value);
}

// Never splice two CDN generations together. A homepage refresh commits
// only after both documents and all required asset URLs agree. The archive
// needs just the stable download, so it can validate its one feed alone.
export function selectWindowsBatch(api, latest, { generatedAt, stableTag }) {
  if (api?.schemaVersion !== 1 || api.source !== "github-releases" ||
      typeof api.generatedAt !== "string" || !Number.isFinite(Date.parse(api.generatedAt)) ||
      Date.parse(api.generatedAt) < Date.parse(generatedAt) ||
      !Array.isArray(api.releases) || api.releases.length > 20 ||
      !api.releases.every(isValidRelease) ||
      new Set(api.releases.map(r => r.tagName)).size !== api.releases.length) return null;
  const stable = api.releases.filter(r => !r.isPrerelease)
    .sort((a, b) => compareReleaseVersions(b.tagName, a.tagName))[0];
  if (!stable || compareReleaseVersions(stable.tagName, stableTag) < 0) return null;
  const assets = {};
  for (const [kind, name] of Object.entries(releaseArtifacts)) {
    const file = stable.assets.find(item => item.name === name);
    if (!file) return null;
    assets[kind] = file.downloadUrl;
  }
  if (latest !== undefined) {
    if (!isValidLatestChange(latest) || latest.generatedAt !== api.generatedAt) return null;
    const newest = [...api.releases].sort((a, b) => b.publishedAt.localeCompare(a.publishedAt))[0];
    if (latest.release.tagName !== newest.tagName || latest.release.publishedAt !== newest.publishedAt ||
        latest.release.htmlUrl !== newest.htmlUrl) return null;
  }
  return { generatedAt: api.generatedAt, stableTag: stable.tagName, stable, assets, change: latest?.release };
}

export async function releaseJson(endpoint) {
  const response = await fetch(endpoint, {
    headers: { Accept: "application/json" }, cache: "no-cache", credentials: "omit",
    redirect: "error", signal: AbortSignal.timeout(6000)
  });
  if (!response.ok) throw new Error("Release data unavailable");
  return response.json();
}

// One in-flight request per platform. Let a reconnection during a request
// schedule another check, without letting a late response win a race.
export function watchReleases(refresh) {
  let timer, pending = false, due = 0;
  async function check() {
    clearTimeout(timer);
    if (document.hidden || pending) return;
    if (Date.now() >= due) {
      pending = true;
      due = Date.now() + 300000;
      try { await refresh(); }
      catch { /* Keep the last verified snapshot and working links. */ }
      finally { pending = false; }
    }
    if (!document.hidden) timer = setTimeout(check, Math.max(0, due - Date.now()));
  }
  document.addEventListener("visibilitychange", check);
  addEventListener("online", () => { due = 0; void check(); });
  addEventListener("pageshow", event => { if (event.persisted) { due = 0; void check(); } });
  void check();
}
