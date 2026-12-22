import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { JSDOM } from "jsdom";
import { normalizeGitHubReleases, validateWebsiteReleaseData } from "./release-contract.mjs";
import { selectWindowsBatch } from "../src/release-client.js";
import { macWebsiteRelease, selectMacUpdate } from "../src/platform.js";

test("homepage Windows download buttons open the stable installer", async () => {
  const releases = JSON.parse(await readFile(new URL("../data/releases.json", import.meta.url), "utf8"));
  const stable = releases.api.releases.find(release => !release.isDraft && !release.isPrerelease);
  const installer = stable.assets.find(asset => asset.name === "DropSpaceSetup.exe");
  const homepage = await readFile(new URL("../dist/index.html", import.meta.url), "utf8");
  const document = JSDOM.fragment(homepage);
  const buttons = Array.from(document.querySelectorAll('a[data-download="installer"]'));
  assert.ok(buttons.length > 0);
  for (const button of buttons) assert.equal(button.getAttribute("href"), installer.downloadUrl);
});

test("independent model and CUDA releases never enter the Windows feed", () => {
  const tags = ["models-hy-mt2-q8-v1", "models-hy-mt3-q8-v1",
    "cuda-llama-cpp-v0.5.0-cuda13-win-x64-v1", "cuda-llama-cpp-v0.5.0-cuda13-win-x64-v2"];
  const resources = tags.map(tag_name => ({ tag_name, draft: false, prerelease: true }));
  assert.deepEqual(normalizeGitHubReleases(resources).releases, []);
  assert.throws(() => normalizeGitHubReleases([{ tag_name: "models-unknown" }]));
});

test("the rendered website, app feeds and client agree on a single release snapshot", async () => {
  const api = await published("api/v1/releases.json");
  const latest = await published("api/v1/latest-change.json");
  const home = new JSDOM(await readFile(new URL("../dist/index.html", import.meta.url), "utf8")).window.document;
  const root = home.documentElement.dataset;
  assert.equal(home.querySelector("[data-mac-release]"), null);
  assert.equal(root.releaseSync, api.generatedAt);
  const current = selectWindowsBatch(api, latest, { generatedAt: root.releaseSync, stableTag: root.stableRelease });
  assert.equal(home.querySelector("[data-latest-change-tag]").textContent, current.change.tagName);
  for (const link of home.querySelectorAll("[data-download]"))
    assert.equal(link.getAttribute("href"), current.assets[link.dataset.download]);
  const mac = await published("api/macos/v1/releases.json");
  for (const channel of ["stable", "beta"]) {
    const pointer = await published("api/macos/v1/" + channel + ".json");
    assert.equal(pointer.generatedAt, mac.generatedAt);
    assert.deepEqual(pointer.release, mac[channel]?.manifest ?? null);
  }
  if (root.macVersionTag) {
    assert.equal(root.macVersionTag, selectMacUpdate(mac, root).manifest.tag);
    const page = JSDOM.fragment(await readFile(new URL("../dist/macos/index.html", import.meta.url), "utf8"));
    assert.equal(page.querySelector("[data-mac-release] [data-mac-tag]").dataset.macTag, root.macVersionTag);
  }
});

async function published(name) {
  return JSON.parse(await readFile(new URL("../dist/" + name, import.meta.url), "utf8"));
}

test("a partial, stale or mixed Windows refresh cannot replace usable downloads", async () => {
  const api = await published("api/v1/releases.json");
  const latest = await published("api/v1/latest-change.json");
  const snapshot = await published("release-data.json");
  const current = { generatedAt: api.generatedAt, stableTag: snapshot.stable.tag };
  const newer = new Date(Date.parse(api.generatedAt) + 1000).toISOString();
  const different = { ...latest, generatedAt: newer };
  assert.equal(selectWindowsBatch(api, different, current), null);
  assert.equal(selectWindowsBatch(api, null, current), null);
  assert.equal(selectWindowsBatch(api, latest, { ...current, generatedAt: newer }), null);
  assert.equal(selectWindowsBatch(api, latest, { ...current, stableTag: "v9999.0.0" }), null);
  assert.equal(selectWindowsBatch(api, { ...latest, release: { ...latest.release, publishedAt: newer } }, current), null);
  for (const mutate of [
    r => { r.isPrerelease = true; },
    r => { r.assets = r.assets.filter(asset => asset.name !== "SHA256SUMS.txt"); },
    r => { r.assets[0].downloadUrl = "https://example.org/not-a-package"; },
    r => { r.assets.push(r.assets[0]); }
  ]) {
    const changed = structuredClone(api);
    mutate(changed.releases.find(r => r.tagName === current.stableTag));
    assert.equal(selectWindowsBatch(changed, latest, current), null);
    assert.throws(() => validateWebsiteReleaseData({ ...snapshot, api: changed }));
  }
  assert.ok(selectWindowsBatch({ ...api, generatedAt: newer }, different, current));
});

test("Mac ignores stale or inconsistent channel pointers but accepts reordered JSON", async () => {
  const feed = await published("api/macos/v1/releases.json");
  const current = macWebsiteRelease(feed);
  if (!current) return;
  const state = { macVersionTag: current.manifest.tag, macSync: feed.generatedAt };
  const channel = feed.stable ? "stable" : "beta";
  const reordered = Object.fromEntries(Object.entries(current).reverse());
  assert.deepEqual(selectMacUpdate({ ...feed, [channel]: reordered }, state), current);
  assert.equal(selectMacUpdate({ ...feed, generatedAt: "1970-01-01T00:00:00Z" }, state), null);
  assert.equal(selectMacUpdate({ ...feed, [channel]: { ...current, checksumsURL: "" } }, state), null);
  assert.equal(selectMacUpdate(feed, { ...state, macVersionTag: "macos-v9999.0.0" }), null);
});
