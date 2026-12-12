import { createHash } from "node:crypto";
import { macWebsiteRelease } from "../src/platform.js";
import { validateMacManifest, validateMacReleaseData, MAC_TAG } from "./macos-release-contract.mjs";

const base = "https://airanluo-dot.github.io/DropSpace/";
async function fetchBytes(url, limit, signal = AbortSignal.timeout(120000)) {
  let response;
  for (let count = 0; count < 6; count++) {
    const parsed = new URL(url);
    if (parsed.protocol !== "https:" || parsed.username || parsed.password || parsed.port ||
        !["airanluo-dot.github.io", "github.com", "release-assets.githubusercontent.com", "objects.githubusercontent.com"].includes(parsed.hostname)) {
      throw Error("Untrusted public verification URL");
    }
    response = await fetch(url, { redirect: "manual", signal });
    if (![301, 302, 303, 307, 308].includes(response.status)) break;
    await response.body?.cancel();
    if (!response.headers.get("location")) throw Error("Download redirect missing location");
    url = new URL(response.headers.get("location"), url).href;
  }
  if (!response?.ok) throw Error(`Public download returned HTTP ${response?.status}`);
  let size = 0; const hash = createHash("sha256"); const chunks = [];
  for await (const chunk of response.body) {
    size += chunk.length;
    if (size > limit) throw Error("Public artifact exceeds declared size");
    hash.update(chunk);
    if (limit <= 4 * 1024 ** 2) chunks.push(chunk);
  }
  return { size, sha256: hash.digest("hex"), text: chunks.length ? Buffer.concat(chunks).toString("utf8") : null };
}

async function verifyPages(manifest, attempt, signal) {
  const tag = manifest.tag;
  const site = (path, limit) => fetchBytes(`${base}${path}?verify=${Date.now()}-${attempt}`, limit, signal);
  const data = validateMacReleaseData(JSON.parse((await site("api/macos/v1/releases.json", 4 * 1024 ** 2)).text));
  const entry = data.releases.find(item => item.manifest.tag === tag);
  if (!entry) throw Error("Published Mac release is absent from the Mac API");
  if (JSON.stringify(entry.manifest) !== JSON.stringify(manifest)) throw Error("Website and release manifests differ");
  const windows = JSON.parse((await site("api/v1/releases.json", 4 * 1024 ** 2)).text);
  if (windows.releases.some(item => item.tagName?.startsWith("macos-"))) throw Error("Mac release leaked into the Windows update feed");
  const page = (await site("macos/", 4 * 1024 ** 2)).text;
  const selected = macWebsiteRelease(data);
  if (selected) {
    const homepage = (await site("", 4 * 1024 ** 2)).text;
    if (!homepage.includes('href="/DropSpace/macos/"') || !page.includes(selected.manifest.installer.url) ||
        !page.includes(selected.manifest.archive.url) || !page.includes(selected.checksumsURL) ||
        !page.includes("No Developer ID signature") || page.includes('data-download="installer"')) {
      throw Error("Check the Mac entry point, downloads and signature disclosure.");
    }
  } else if (!page.includes(`<meta http-equiv="refresh" content="0;url=${new URL(base).pathname}">`) || page.includes(manifest.installer.url)) {
    throw Error("The former Mac download page must send visitors to the homepage");
  }
  for (const channel of ["stable", "beta"]) {
    const feed = JSON.parse((await site(`api/macos/v1/${channel}.json`, 131072)).text);
    if (feed.platform !== "macos" || feed.channel !== channel ||
        JSON.stringify(feed.release) !== JSON.stringify(data[channel]?.manifest ?? null)) throw Error("Mac channel feed mismatch");
  }
  return entry;
}

export async function verifyPublishedMac(tag, waitSeconds = 0) {
  if (!MAC_TAG.test(tag ?? "")) throw Error("An exact macos-v… release tag is required");
  if (!Number.isInteger(waitSeconds) || waitSeconds < 0 || waitSeconds > 1200) throw Error("Invalid verification wait");
  const manifest = validateMacManifest(JSON.parse((await fetchBytes(`https://github.com/airanluo-dot/DropSpace/releases/download/${tag}/update-manifest-macos.json`, 131072)).text));
  if (manifest.tag !== tag) throw Error("Downloaded Mac manifest has the wrong release tag");

  // Only Pages can lag the deployment. Always validate the release manifest
  // and downloaded artifacts once, outside the bounded propagation window.
  const deadline = Date.now() + waitSeconds * 1000;
  let entry;
  for (let attempt = 0; ; attempt++) {
    try {
      const remaining = waitSeconds ? Math.max(1, deadline - Date.now()) : 120000;
      entry = await verifyPages(manifest, attempt, AbortSignal.timeout(Math.min(120000, remaining)));
      break;
    } catch (error) {
      const remaining = deadline - Date.now();
      if (remaining <= 0) throw error;
      console.warn("Waiting for Mac Pages deployment", error.message);
      await new Promise(resolve => setTimeout(resolve, Math.min(15000, remaining)));
    }
  }

  const downloaded = [];
  const checksumText = (await fetchBytes(entry.checksumsURL, 16384)).text;
  const checksums = new Map(checksumText.trim().split(/\r?\n/).map(line => {
    const match = /^([0-9a-f]{64}) {2}([A-Za-z0-9.-]+)$/.exec(line);
    if (!match) throw Error("Invalid published checksum line");
    return [match[2], match[1]];
  }));
  for (const asset of [manifest.archive, manifest.installer]) {
    const bytes = await fetchBytes(asset.url, asset.size);
    if (bytes.size !== asset.size || bytes.sha256 !== asset.sha256 || checksums.get(asset.name) !== bytes.sha256) throw Error(`Downloaded bytes disagree for ${asset.name}`);
    downloaded.push({ name: asset.name, size: bytes.size, sha256: bytes.sha256 });
  }
  return { tag, website: base + "macos/", downloaded, signing: "ad-hoc", notarized: false,
    scope: "Actual public HTTP downloads and platform isolation. Does not establish installation, launch, Gatekeeper or update acceptance." };
}

if (process.argv[1] && new URL(import.meta.url).pathname === process.argv[1]) {
  console.log(JSON.stringify(await verifyPublishedMac(process.argv[2], Number(process.argv[3] ?? 0)), null, 2));
}
