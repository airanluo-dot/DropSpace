import { stableRequirements } from "./release-requirements.js";
import { mountNavigation } from "./navigation.js";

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
if (navigation) mountNavigation(navigation, i18n);

// HOYOPRO public/app.js — mountSectionHeadings. This site is static, so a single
// observer can retire each title, control group and set of cards after entry.
const reducedMotion = matchMedia('(prefers-reduced-motion: reduce)');
function mountSectionHeadings() {
  if (reducedMotion.matches || !window.IntersectionObserver || !Element.prototype.animate) return;
  const targets = document.querySelectorAll(
    'main > section h2, .native-tabs, .lyrics-demo-controls, .filter-row, .download-options, .reference-flow'
  );
  if (!targets.length) return;
  const frames = Array.from({length: 33}, (_, i) => {
    const x = i / 32;
    return x < .5 ? 2 * x * x : 1 - 2 * (1 - x) * (1 - x);
  });
  const fade = frames.map(value => ({opacity: value}));
  const rise = frames.map(value => ({transform: 'translateY(' + ((1 - value) * 30) + 'px)'}));
  const observer = new IntersectionObserver(entries => {
    for (const {target, isIntersecting} of entries) {
      if (!isIntersecting || !target.isConnected) continue;
      observer.unobserve(target);
      target.classList.remove('heading-pending');
      if (reducedMotion.matches || target.matches(':focus-within')) continue;
      if (target.matches('h2')) {
        target.animate(fade, {duration: 900});
        target.animate(rise, {duration: 700});
      } else {
        target.setAttribute('data-gallery-visible', 'true');
      }
    }
  }, {rootMargin: '0px 0px -' + Math.min(150, Math.round(innerHeight * .15)) + 'px 0px'});
  // Collect layout first, before applying any entry transforms. Controls that are
  // still awaiting their script have a zero rect and should also be observed.
  const pending = [...targets].filter(target => target.getBoundingClientRect().bottom >= 0);
  for (const target of pending) {
    target.classList.add('heading-pending');
    observer.observe(target);
  }
  reducedMotion.addEventListener('change', () => {
    observer.disconnect();
    for (const target of targets) {
      target.classList.remove('heading-pending');
      target.getAnimations().forEach(animation => animation.cancel());
    }
  }, {once: true});
}
// Both showcase modules have mounted by DOMContentLoaded, including on deep links.
addEventListener('DOMContentLoaded', mountSectionHeadings, {once: true});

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
  new IntersectionObserver(([entry]) => {
    if (!entry.isIntersecting) video.pause();
  }).observe(video);
  document.addEventListener('visibilitychange', () => { if (document.hidden) video.pause(); });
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

if (document.documentElement.dataset.page !== "mac") void refreshReleaseData();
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

// HOYOPRO public/gallery.mjs travel(). The two halves follow t² and 1 − (1 − t)².
// Only the two changing panels move. No clones, page-wide animation loop or automatic rotation.
function travelFrames(start, middle, end) {
  return [
    {transform: start, easing: 'cubic-bezier(.333333333,0,.666666667,.333333333)'},
    {transform: middle, easing: 'cubic-bezier(.333333333,.666666667,.666666667,1)'},
    {transform: end}
  ];
}

// Attach the highlight to the selected button. After travel it follows font changes,
// wrapped rows and window resizes entirely through layout.
for (const group of document.querySelectorAll('.segments, .filter-row')) {
  const current = () => group.querySelector('button:is([aria-selected="true"], [aria-pressed="true"])');
  const marker = document.createElement('i');
  marker.className = 'selection-marker';
  marker.setAttribute('aria-hidden', 'true');
  current().append(marker);
  group.setAttribute('data-glide', '');
  const observer = new MutationObserver(() => {
    const next = current();
    if (!next || marker.parentElement === next) return;
    const from = marker.getBoundingClientRect();
    marker.getAnimations().forEach(animation => animation.cancel());
    next.append(marker);
    if (reducedMotion.matches || !from.width) return;
    const to = marker.getBoundingClientRect();
    if (!to.width || !to.height) return;
    const offset = fraction => {
      const x = (from.left - to.left) * fraction;
      const y = (from.top - to.top) * fraction;
      const w = 1 + (from.width / to.width - 1) * fraction;
      const h = 1 + (from.height / to.height - 1) * fraction;
      return `translate(${x}px, ${y}px) scale(${w}, ${h})`;
    };
    marker.animate(travelFrames(offset(1), offset(.5), 'none'), {duration: 280});
  });
  observer.observe(group, {subtree: true, attributeFilter: ['aria-selected', 'aria-pressed']});
  reducedMotion.addEventListener('change', () => marker.getAnimations().forEach(animation => animation.cancel()));
}

// Explicit, keyboard-accessible exploration; never auto-rotate or play audio.
for (const showcase of document.querySelectorAll('[data-native-showcase]')) {
  const tabs = [...showcase.querySelectorAll('[role="tab"]')];
  const panels = tabs.map(tab => document.getElementById(tab.getAttribute('aria-controls')));
  let active = -1;
  let motion = [];
  function finishTravel() {
    for (const animation of motion) {
      animation.onfinish = null;
      animation.cancel();
    }
    motion = [];
    panels.forEach((panel, i) => {
      panel.hidden = i !== active;
      panel.inert = i !== active;
    });
  }
  const select = (tab, focus = false) => {
    const next = tabs.indexOf(tab);
    if (next === active) return;
    const previous = active;
    active = next;
    finishTravel();
    tabs.forEach((item, i) => {
      item.setAttribute('aria-selected', String(i === active));
      item.tabIndex = i === active ? 0 : -1;
    });
    if (focus) tab.focus();
    if (previous < 0 || reducedMotion.matches) return;
    const outgoing = panels[previous];
    const incoming = panels[active];
    const step = Math.sign(active - previous);
    const shift = amount => 'translateX(' + (step * amount) + '%)';
    // Both panels share one clipped grid cell. The leaving panel is already inert.
    outgoing.hidden = false;
    motion = [
      outgoing.animate(travelFrames('none', shift(-50), shift(-100)), {duration: 460, fill: 'both'}),
      incoming.animate(travelFrames(shift(100), shift(50), 'none'), {duration: 460, fill: 'both'})
    ];
    motion[1].onfinish = finishTravel;
  };
  reducedMotion.addEventListener('change', finishTravel);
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
