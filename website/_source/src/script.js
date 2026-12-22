import { stableRequirements } from "./release-requirements.js";
import { mountSegments } from "./segments.js";
import { mountStories } from "./stories.js";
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

const navigation = document.querySelector("[data-navigation]");
if (navigation) mountNavigation(navigation, i18n);

// Each entrance shows the action of that section. Layout is complete before
// observation, and deep links and keyboard users always get the final view.
const reducedMotion = matchMedia("(prefers-reduced-motion: reduce)");
function mountSectionMotion() {
  if (!window.IntersectionObserver || !Element.prototype.animate || reducedMotion.matches) return;
  const running = new Set();
  const ease = "cubic-bezier(.18,.77,.22,1)";
  function animate(node, frames, duration, delay = 0) {
    const effect = node.animate(frames, {duration, delay, easing:ease, fill:"backwards"});
    running.add(effect);
    effect.onfinish = effect.oncancel = () => running.delete(effect);
  }
  const entries = {
    ".reference-flow": scene => {
      animate(scene.querySelector(".explorer-window"),
        [{opacity:.25, translate:"0 20px"}, {opacity:1, translate:"0 0"}], 600);
      animate(scene.querySelector(".reference-card"),
        [{opacity:0, translate:"-18% -125%", scale:.88, rotate:"6deg"},
         {opacity:1, offset:.55}, {opacity:1, translate:"none", scale:1, rotate:"0deg"}],680,220);
    },
    ".native-stage": scene => {
      const surface = scene.querySelector(".native-surface");
      animate(surface, [
        {clipPath:"inset(4% 32% 79% round 48px)", scale:.95},
        {clipPath:"inset(0% 0% 0% round 32px)", scale:1}
      ],650);
      scene.querySelectorAll(".widget-tile").forEach((tile, i) => {
        animate(tile,[{opacity:0,scale:.94},{opacity:1,scale:1}],370,100+i*36);
      });
    },
    ".song-art": art => {
      animate(art.querySelector(".record"), [
        {translate:"-44% 0",rotate:"-28deg"},
        {translate:"0% 0",rotate:"0deg"}
      ],1100,60);
      animate(art.querySelector(".lyrics-island-wrap"),
        [{translate:"6% 0"},{translate:"0% 0"}],800);
    },
    ".clipboard-window": board => {
      board.querySelectorAll(".clip-row").forEach((row,i) =>
        animate(row,[{opacity:0,translate:"0 12px"},{opacity:1,translate:"none"}],420,65*i));
    },
    ".download-brand": mark => animate(mark,[
      {scale:.82,rotate:"-12deg",opacity:.2},{scale:1,rotate:"0deg",opacity:1}
    ],560)
  };
  const scenes = new Map();
  const observer = new IntersectionObserver(changes => {
    for (const {target, isIntersecting, intersectionRatio} of changes) {
      if (!isIntersecting) continue;
      observer.unobserve(target);
      if (intersectionRatio > .38 || !target.isConnected || target.matches(":focus-within") || target.closest(":target") ||
          target.querySelector(":target") || reducedMotion.matches) continue;
      scenes.get(target)(target);
    }
  },{rootMargin:"0px 0px -6% 0px"});
  for (const [selector,enter] of Object.entries(entries)) {
    const scene = document.querySelector(selector);
    if (!scene) continue;
    scenes.set(scene,enter);
    observer.observe(scene);
    function settle() {
      observer.unobserve(scene);
      for (const animation of running) {
        if (scene.contains(animation.effect?.target)) animation.finish();
      }
    }
    scene.addEventListener("pointerdown",settle,{once:true,passive:true});
    scene.addEventListener("focusin",settle,{once:true});
  }
  reducedMotion.addEventListener("change",()=>{
    observer.disconnect();
    for (const effect of running) effect.finish();
  },{once:true});
}
window.addEventListener("DOMContentLoaded", mountSectionMotion, {once:true});

mountStories();

const showLinkedDetail = () => {
  if (!location.hash) return;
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
import { releaseJson, selectWindowsBatch, watchReleases } from "./release-client.js";

const root = document.documentElement;
if (root.dataset.page !== "mac") {
  const feeds = [new URL("../api/v1/", import.meta.url)];
  if (!location.hostname.endsWith("github.io") && !location.hostname.endsWith(".chatgpt.site") &&
      !["localhost", "127.0.0.1", "[::1]"].includes(location.hostname)) {
    feeds.push(new URL("https://airanluo-dot.github.io/DropSpace/api/v1/"));
  }
  const withChange = !!document.querySelector("[data-latest-change]");
  let current = { generatedAt: root.dataset.releaseSync, stableTag: root.dataset.stableRelease };
  root.dataset.releaseApi = "build-snapshot";
  if (withChange) root.dataset.latestChangeApi = "build-snapshot";
  watchReleases(async () => {
    for (const base of feeds) {
      const [api, latest] = await Promise.all([
        releaseJson(new URL("releases.json", base)).catch(() => null),
        withChange ? releaseJson(new URL("latest-change.json", base)).catch(() => null) : undefined
      ]);
      const batch = selectWindowsBatch(api, latest, current);
      if (!batch) continue;
      if (current.generatedAt !== batch.generatedAt) {
        applyCurrentReleases(batch);
        if (batch.change) applyLatestChange(batch.change);
        current = batch;
      }
      root.dataset.releaseApi = "current";
      if (withChange) root.dataset.latestChangeApi = "current";
      break;
    }
  });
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

function applyCurrentReleases({ stable, assets }) {
  document.documentElement.dataset.stableRelease = stable.tagName;
  for (const shortcut of document.querySelectorAll("[data-windows-shortcut]")) {
    shortcut.dataset.windowsShortcut = assets.installer;
  }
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

for (const group of document.querySelectorAll('.segments, .filter-row')) mountSegments(group, reducedMotion);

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
  const select = tab => {
    const next = tabs.indexOf(tab);
    if (next === active) return;
    const previous = active;
    active = next;
    finishTravel();
    tabs.forEach((item, i) => {
      item.setAttribute('aria-selected', String(i === active));
      item.tabIndex = i === active ? 0 : -1;
    });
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
    if (!location.hash) return false;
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
  for (const tab of tabs) tab.addEventListener('click', () => select(tab));
}
