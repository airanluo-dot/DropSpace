import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { JSDOM } from "jsdom";
import { normalizeGitHubReleases } from "./release-contract.mjs";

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
