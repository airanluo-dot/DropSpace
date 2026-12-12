import { stableRequirements } from "./release-requirements.js";

const i18n = window.DropSpaceI18n;
if (!document.documentElement.dataset.language) i18n.apply();

let currentStable;
function updateRequirementText() {
  for (const node of document.querySelectorAll("[data-stable-requirements]")) {
    if (currentStable) node.textContent = stableRequirements(currentStable, i18n.language, i18n.t);
    else if (node.dataset.requirementRelease) {
      const snapshot = JSON.parse(node.dataset.requirementRelease);
      node.textContent = stableRequirements(snapshot, i18n.language, i18n.t, snapshot.minimum);
    } else node.textContent = i18n.t("requirements.hint");
  }
}
updateRequirementText();
addEventListener("dropspace-language-change", updateRequirementText);

const releaseArtifacts = Object.freeze({
  installer: "DropSpaceSetup.exe",
  portable: "DropSpace.exe",
  msix: "DropSpace-x64.msix",
  checksums: "SHA256SUMS.txt",
  manifest: "update-manifest.json"
});

const navigation = document.querySelector("[data-navigation]");
const toggle = navigation?.querySelector("[data-nav-toggle]");
if (toggle) {
  const closeMenu = () => {
    if (toggle.getAttribute("aria-expanded") === "true") toggle.setAttribute("aria-expanded", "false");
  };
  toggle.addEventListener("click", () => {
    toggle.setAttribute("aria-expanded", String(toggle.getAttribute("aria-expanded") !== "true"));
  });
  document.addEventListener("click", event => {
    if (!toggle.contains(event.target)) closeMenu();
  });
  navigation.addEventListener("focusout", event => {
    if (event.relatedTarget && !navigation.contains(event.relatedTarget)) closeMenu();
  });
  navigation.addEventListener("keydown", event => {
    if (event.key !== "Escape" || toggle.getAttribute("aria-expanded") !== "true") return;
    closeMenu();
    toggle.focus();
  });
  matchMedia("(max-width: 980px)").addEventListener("change", closeMenu);
  navigation.setAttribute("data-interactive", "");
}

// A single CSS timeline keeps the file, Island and preview in sync, even when the
// tab is backgrounded. The static frame also works without script or animation.
const demo = document.querySelector("[data-demo]");
if (demo) {
  const pause = demo.querySelector("[data-animation-toggle]");
  pause.addEventListener("click", () => {
    pause.setAttribute("aria-pressed", String(pause.getAttribute("aria-pressed") !== "true"));
  });
  demo.dataset.animated = "";
  new IntersectionObserver(([entry]) => {
    demo.toggleAttribute("data-visible", entry.isIntersecting);
  }).observe(demo);
}

const walkthrough = document.querySelector("[data-walkthrough]");
if (walkthrough) {
  const video = walkthrough.querySelector("video");
  walkthrough.addEventListener("toggle", () => {
    if (!walkthrough.open) video.pause();
    else video.play().catch(() => { /* Native controls remain available. */ });
  });
}

const showLinkedDetail = () => {
  const detail = document.getElementById(location.hash.slice(1));
  if (detail?.matches("details.disclosure")) detail.open = true;
};
addEventListener("hashchange", showLinkedDetail);
showLinkedDetail();

const systemCheck = document.querySelector("[data-system-check]");
if (systemCheck) {
  const platform = navigator.userAgentData?.platform ?? navigator.platform ?? "";
  const isWindows = /windows|win32|win64/i.test(platform);
  systemCheck.textContent = isWindows ? systemCheck.dataset.windows : systemCheck.dataset.other;
  systemCheck.dataset.result = isWindows ? "windows" : "other";
}

// BEGIN LIVE RELEASE RUNTIME
// Release data is refreshed from the versioned GitHub Pages contract. The generated page already
// contains the last successfully deployed, validated snapshot; failed production syncs are not deployed.
const isGitHubPages = location.hostname.endsWith("github.io");
const isLocalPreview = ["localhost", "127.0.0.1", "::1"].includes(location.hostname);
const localReleaseApi = new URL("../api/v1/releases.json", import.meta.url).pathname;
const releaseApiPaths = isGitHubPages || isLocalPreview
  ? [localReleaseApi]
  : [localReleaseApi, "https://airanluo-dot.github.io/DropSpace/api/v1/releases.json"];
const latestChangeApiPaths = releaseApiPaths.map((path) => path.replace(/releases\.json$/, "latest-change.json"));

void refreshReleaseData();
if (document.querySelector("[data-latest-change]")) void refreshLatestChangeData();

async function refreshReleaseData() {
  const responses = await Promise.allSettled(releaseApiPaths.map(async (endpoint) => {
    try {
      const response = await fetch(endpoint, {
        headers: { Accept: "application/json" },
        cache: "no-cache",
        signal: AbortSignal.timeout(6000)
      });
      if (!response.ok) return [];
      const payload = await response.json();
      if (payload?.schemaVersion !== 1 || payload.source !== "github-releases" ||
          typeof payload.generatedAt !== "string" || !Number.isFinite(Date.parse(payload.generatedAt)) ||
          !Array.isArray(payload.releases) || payload.releases.length > 20) return [];
      const releases = payload.releases.filter(isValidRelease);
      return releases.length === payload.releases.length ? releases : [];
    } catch {
      return [];
    }
  }));
  const merged = new Map();
  for (const result of responses) {
    if (result.status !== "fulfilled") continue;
    for (const release of result.value) merged.set(release.tagName, release);
  }
  const releases = [...merged.values()].sort((left, right) => Date.parse(right.publishedAt) - Date.parse(left.publishedAt));
  if (releases.length > 0 && applyCurrentReleases(releases)) {
    document.documentElement.dataset.releaseApi = "current";
    return;
  }
  // The last successfully deployed snapshot remains usable when a runtime refresh is unavailable.
  document.documentElement.dataset.releaseApi = "build-snapshot";
}

function isValidRelease(release) {
  if (typeof release?.tagName !== "string" ||
      !/^v\d+\.\d+\.\d+(?:-(?:preview|beta)\.\d+)?$/.test(release.tagName) ||
      typeof release.name !== "string" || typeof release.body !== "string" || release.isDraft !== false ||
      typeof release.isPrerelease !== "boolean" ||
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

function compareReleaseVersions(leftTag, rightTag) {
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

async function refreshLatestChangeData() {
  for (const endpoint of latestChangeApiPaths) {
    try {
      const response = await fetch(endpoint, {
        headers: { Accept: "application/json" },
        cache: "no-cache",
        signal: AbortSignal.timeout(6000)
      });
      if (!response.ok) continue;
      const payload = await response.json();
      if (!isValidLatestChange(payload)) continue;
      applyLatestChange(payload.release);
      document.documentElement.dataset.latestChangeApi = "current";
      return;
    } catch {
      // Try the next official replica and retain the validated build snapshot on failure.
    }
  }
  document.documentElement.dataset.latestChangeApi = "build-snapshot";
}

function isValidLatestChange(payload) {
  const release = payload?.release;
  if (payload?.schemaVersion !== 1 || payload.source !== "github-releases" ||
      !Number.isFinite(Date.parse(payload.generatedAt)) ||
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

function applyLatestChange(release) {
  const section = document.querySelector("[data-latest-change]");
  if (!section) return;
  section.querySelector("[data-latest-change-tag]").textContent = release.tagName;
  section.querySelector("[data-latest-change-url]").href = release.htmlUrl;
  const date = section.querySelector("[data-latest-change-date]");
  date.dateTime = date.dataset.localizedDate = release.publishedAt;
  const list = section.querySelector("[data-latest-change-highlights]");
  if (list) {
    list.replaceChildren(...release.highlights.en.map((line, index) => {
      const item = document.createElement("span");
      item.textContent = line;
      item.dataset.summaryCn = release.highlights["zh-CN"][index];
      item.dataset.summaryTw = release.highlights["zh-TW"][index];
      return item;
    }));
  }
  i18n.localizeReleases(section);
}

function applyCurrentReleases(releases) {
  const stable = releases.filter((release) => !release.isDraft && !release.isPrerelease)
    .sort((left, right) => compareReleaseVersions(right.tagName, left.tagName))[0];
  if (!stable) return false;
  const assets = Object.fromEntries(
    Object.entries(releaseArtifacts).map(([kind, name]) =>
      [kind, stable.assets.find((asset) => asset.name === name)?.downloadUrl]));
  if (Object.values(assets).some((url) => !url)) return false;
  currentStable = stable;
  for (const kind of ["installer", "portable", "msix", "checksums"]) {
    for (const link of document.querySelectorAll(`[data-download="${kind}"]`)) {
      if (assets[kind]) link.href = assets[kind];
    }
  }
  document.querySelectorAll("[data-release-url]").forEach((link) => { link.href = stable.htmlUrl; });
  document.querySelectorAll("[data-stable-tag]").forEach((node) => { node.textContent = stable.tagName; });
  document.querySelectorAll("[data-stable-version]").forEach((node) => {
    node.dataset.i18nArgs = JSON.stringify({tag:stable.tagName});
    node.textContent = i18n.t("release.latestStable", {tag:stable.tagName});
  });
  updateRequirementText();

  return true;
}

// END LIVE RELEASE RUNTIME

// Explicit, keyboard-accessible exploration; never auto-rotate or play audio.
for (const showcase of document.querySelectorAll('[data-native-showcase]')) {
  const tabs = [...showcase.querySelectorAll('[role="tab"]')];
  const select = (tab, focus = false) => {
    for (const item of tabs) {
      const active = item === tab;
      item.setAttribute('aria-selected', String(active));
      item.tabIndex = active ? 0 : -1;
      document.getElementById(item.getAttribute('aria-controls')).hidden = !active;
    }
    if (focus) tab.focus();
  };
  // Keep existing links to the former standalone stories useful after merging them.
  const selectLinkedPanel = () => {
    const target = document.getElementById(location.hash.slice(1));
    const panel = target?.closest('[role="tabpanel"]');
    const tab = tabs.find(item => item.getAttribute('aria-controls') === panel?.id);
    if (!tab) return false;
    select(tab);
    showcase.scrollIntoView({ block: 'center', behavior: 'instant' });
    return true;
  };
  if (!selectLinkedPanel()) select(tabs[0]);
  showcase.setAttribute('data-interactive', '');
  addEventListener('hashchange', selectLinkedPanel);
  for (const [index, tab] of tabs.entries()) {
    tab.addEventListener('click', () => select(tab));
    tab.addEventListener('keydown', (event) => {
      let target;
      if (event.key === 'ArrowRight') target = Math.min(tabs.length - 1, index + 1);
      if (event.key === 'ArrowLeft') target = Math.max(0, index - 1);
      if (event.key === 'Home') target = 0;
      if (event.key === 'End') target = tabs.length - 1;
      if (target === undefined) return;
      event.preventDefault();
      select(tabs[target], true);
    });
  }
}

// Only the four sample rows are filtered. The page never reads the system clipboard.
for (const preview of document.querySelectorAll('[data-clipboard-preview]')) {
  const filters = preview.querySelectorAll('[data-filter]');
  const rows = preview.querySelectorAll('[data-kind]');
  for (const filter of filters) {
    filter.addEventListener('click', () => {
      for (const button of filters) button.setAttribute('aria-pressed', String(button === filter));
      const kind = filter.dataset.filter;
      for (const row of rows) {
        row.hidden = kind === 'pinned' ? !row.hasAttribute('data-pinned') : kind !== 'all' && row.dataset.kind !== kind;
      }
    });
  }
  preview.setAttribute('data-interactive', '');
}
