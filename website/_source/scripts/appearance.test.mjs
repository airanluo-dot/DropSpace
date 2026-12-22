import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import test from "node:test";
import { JSDOM } from "jsdom";
import { mountSegments } from "../src/segments.js";
import { mountHeaderMaterial, navigationProgress, stepDistance } from "../src/navigation.js";

test("navigation material follows scroll distance in either direction at both edges", () => {
  for (const height of [68, 72]) {
    const travel = height - 8;
    const at = y => navigationProgress(y, 1000, height);
    assert.deepEqual(at(-50), { glass: 0, veil: 0 });
    assert.deepEqual(at(1050), { glass: 0, veil: 1 });
    assert.equal(at(travel / 2).glass, .5);
    assert.equal(at(travel).glass, 1);
    assert.equal(at(500).glass, 1);
    const samples = Array.from({ length: 4 * travel + 1 }, (_, i) => at(i / 4).glass);
    assert.equal(samples[0], 0);
    for (let i = 1; i < samples.length; i++) {
      const step = samples[i] - samples[i - 1];
      assert.ok(step > 0 && step < .007);
      assert.equal(at(1000 - i / 4).glass, samples[i]);
      assert.equal(at(i / 4).veil, 0);
      const foot = at(1000 - i / 4);
      assert.ok(foot.veil + foot.glass >= 1 - Number.EPSILON);
    }
    assert.deepEqual(samples.map((_, i) => at(travel - i / 4).glass), samples.reverse());
    assert.deepEqual(navigationProgress(0, 0, height), { glass: 0, veil: 0 });
    assert.ok(navigationProgress(1, 2, height).glass < .001);
  }
});

test("a discrete wheel tick has intermediate frames and reverses without overshoot", () => {
  for (const dt of [8, 16, 33, 100]) {
    let position = 0;
    const frame = y => navigationProgress(y, 1200, 72, target =>
      position = stepDistance(position, target, dt)).glass;
    const a = frame(120), b = frame(120);
    assert.ok(a > 0 && a < b && b < 1);
    assert.ok(frame(0) < b);
    assert.equal(frame(0), 0);
    for (let y = 0; y <= 64; y += 4) assert.equal(frame(y), navigationProgress(y, 1200, 72).glass);
    for (const target of [1200, 1000, 0, 300]) {
      for (let i = 0; i < 16; i++) frame(target);
      assert.equal(frame(target), navigationProgress(target, 1200, 72).glass);
    }
  }
});

test("the cover updates header ink before the glass repaint, in either direction", () => {
  for (const kind of ["hero", "mac-hero"]) {
    const { window } = new JSDOM(`<meta name="theme-color" data-surface="#ffffff">
      <header><nav></nav></header><main><section class="${kind}">Title</section></main>`);
    const { document } = window;
    const header = document.querySelector("header");
    const cover = document.querySelector("section");
    const theme = document.querySelector("meta");
    let height = 840, reads = 0;
    const frames = [];
    window.requestAnimationFrame = callback => frames.push(callback);
    cover.getBoundingClientRect = () => { reads++; return {bottom:height-window.scrollY}; };
    Object.defineProperty(header, "offsetHeight", { value: 72 });
    mountHeaderMaterial(header, header.querySelector("nav"), new window.EventTarget());
    function jump(y, night) {
      window.scrollY = y;
      window.dispatchEvent(new window.Event("scroll"));
      assert.equal(header.hasAttribute("data-dark"), night);
      assert.equal(theme.content, night ? "#040405" : "#ffffff");
    }
    jump(800, true);
    jump(801, false);
    jump(320, true);
    jump(1120, false);
    assert.equal(frames.length, 1);
    assert.equal(reads, 1);
    height = 1400;
    window.dispatchEvent(new window.Event("resize"));
    jump(1120, true);
    assert.equal(reads, 2);
    assert.equal(cover.getAttribute("style"), null);
    window.close();
  }
});

test("scrolling the header cannot restyle the product underneath", async () => {
  for (const name of ["navigation", "showcase", "liquid-glass", "accessibility"]) {
    const sheet = await readFile(new URL(`../src/${name}.css`, import.meta.url), "utf8");
    assert.doesNotMatch(sheet, /\.site-header[^{]*[~+]\s*main\b/);
  }
  for (const name of ["styles", "downloads"]) {
    const sheet = await readFile(new URL(`../src/${name}.css`, import.meta.url), "utf8");
    assert.doesNotMatch(sheet, /contain-intrinsic-(block-)?size:\s*auto\s+\d+px/);
  }
});

async function page(route = "") {
  const html = await readFile(new URL(`../dist/${route}index.html`, import.meta.url), "utf8");
  return new JSDOM(html).window.document;
}

test("the desktop preloads only the candidates for the selected appearance", async () => {
  const doc = await page();
  const picture = doc.querySelector(".desktop-wallpaper").closest("picture");
  const preloads = [...doc.querySelectorAll('link[rel=preload][as=image]')];
  assert.equal(preloads.length, 2);
  for (const [scheme, scene] of [["light", "day"], ["dark", "night"]]) {
    const media = `(prefers-color-scheme: ${scheme})`;
    const preload = preloads.find(link => link.media === media);
    const sources = [...picture.querySelectorAll("source")].filter(el => !el.media || el.media === media);
    const first = sources.find(el => el.type === "image/avif");
    assert.equal(preload.getAttribute("imagesrcset"), first.srcset);
    assert.equal(preload.getAttribute("imagesizes"), first.sizes);
    assert.ok(first.srcset.split(",").every(src => src.includes(`big-sur-${scene}`)));
    const webp = sources.find(el => el.type === "image/webp")?.srcset || picture.querySelector("img").src;
    assert.ok(webp.includes(`big-sur-${scene}`));
  }
});

test("glass leaves navigation, links, search and their no-GPU fallback in the static document", async () => {
  const home = await page();
  const log = await page("changelog/");
  for (const doc of [home, log, await page("macos/")]) {
    assert.equal(doc.querySelectorAll(".site-header .nav-links > ds-glass[kind=bar]").length, 1);
    assert.equal(doc.querySelectorAll(".nav-row > a ds-glass, .nav-links .nav-aux ds-glass").length, 0);
    assert.ok(doc.querySelector(".site-header nav a[href]"));
    assert.equal(doc.querySelector("ds-glass ds-glass, input ds-glass, .release-entry ds-glass, .package-copy ds-glass"), null);
    assert.ok(doc.querySelector('script[type=module][src*="material-controls."]'));
    for (const layer of doc.querySelectorAll("ds-glass")) {
      assert.equal(layer.getAttribute("aria-hidden"), "true");
      assert.equal(layer.hasAttribute("tabindex"), false);
      assert.equal(layer.childNodes.length, 0);
    }
    const policy = doc.querySelector('meta[http-equiv="Content-Security-Policy"]').content;
    assert.match(policy, /style-src 'self' 'sha256-[A-Za-z0-9+/]{43}='/);
    assert.doesNotMatch(policy, /unsafe-inline|unsafe-eval/);
    assert.equal(doc.querySelectorAll('meta[name="theme-color"][media]').length, 2);
  }
  assert.ok(home.querySelector('.hero .button-primary[data-download="installer"][href] > ds-glass'));
  assert.ok(log.querySelector('[type="search"][aria-controls="release-results"]'));
  assert.ok(log.querySelector("#release-results article"));
  assert.ok(log.querySelector(".history-search > ds-glass"));
  assert.equal(home.querySelectorAll(".actions > .button > ds-glass").length, 2);
  assert.equal(home.querySelectorAll(".download-card > .package-action > ds-glass").length, 3);
  assert.equal(home.querySelectorAll(".download-card > ds-glass, .widget-tile ds-glass, .clip-row ds-glass").length, 0);
});

test("photo overlays participate in the glass texture without adding interactive content", async () => {
  const home = await page();
  for (const selector of [".desktop-demo", ".native-stage", ".lyrics-stage"]) {
    const stage = home.querySelector(selector);
    const shade = stage.querySelector(":scope > .scene-shade");
    assert.equal(shade.getAttribute("aria-hidden"), "true");
    assert.equal(shade.childNodes.length, 0);
    assert.equal(shade.hasAttribute("tabindex"), false);
    assert.ok(shade.previousElementSibling.matches("picture, .wallpaper-layer"));
  }
});

test("Island tab icons keep their strokes inside the traveling glass lens", async () => {
  const home = await page();
  const icons = home.querySelectorAll('.native-tabs [role="tab"] svg');
  assert.equal(icons.length, 4);
  for (const icon of icons) {
    // GlassLens removes the class when it serializes the icon for the GPU.
    const copy = icon.cloneNode(true);
    copy.removeAttribute("class");
    assert.equal(copy.getAttribute("fill"), "none");
    assert.equal(copy.getAttribute("stroke"), "currentColor");
    assert.ok(parseFloat(copy.getAttribute("stroke-width")) > 0);
  }
});

test("segmented controls expose one real, keyboard-reachable choice per track", async () => {
  const home = await page();
  const log = await page("changelog/");
  const mac = await page("macos/");
  const tracks = [home, log, mac].flatMap(doc => [...doc.querySelectorAll(".segments, .filter-row")]);
  assert.deepEqual(tracks.map(group => group.querySelectorAll("button").length), [4, 3, 6, 3]);
  assert.deepEqual(tracks.map(group => group.querySelector(":scope > ds-glass")?.getAttribute("kind")),
    ["tabs", "tools", "filters", "filters"]);
  for (const group of tracks) {
    assert.equal(group.querySelectorAll("ds-glass").length, 1, "one optical backing per group");
    assert.equal(group.querySelectorAll("button ds-glass").length, 0);
    const isTabs = group.getAttribute("role") === "tablist";
    assert.ok(isTabs || group.getAttribute("role") === "radiogroup");
    assert.ok(group.getAttribute("aria-label"));
    const state = isTabs ? "aria-selected" : "aria-checked";
    const buttons = [...group.querySelectorAll("button")];
    assert.equal(buttons.filter(button => button.getAttribute(state) === "true").length, 1);
    for (const button of buttons) {
      assert.equal(button.getAttribute("role"), isTabs ? "tab" : "radio");
      assert.equal(button.hasAttribute("aria-pressed"), false);
      assert.equal(button.tabIndex, button.getAttribute(state) === "true" ? 0 : -1);
    }
  }
});

test("clipboard grid commits once on release, cancels outside, and works without a renderer", async () => {
  const doc = await page();
  const win = doc.defaultView;
  const group = doc.querySelector(".filter-row");
  const choices = [...group.querySelectorAll("button")];
  // JSDOM supplies the real button events but has no layout or pointer capture.
  win.ResizeObserver = class {
    constructor(report) { this.report = report; }
    observe() { this.report(); }
  };
  win.Element.prototype.getAnimations = () => [];
  group.getBoundingClientRect = () => ({ left: 0, top: 0, right: 300, bottom: 88 });
  let commits = 0;
  for (const [i, button] of choices.entries()) {
    const top = Math.floor(i / 3) * 44;
    button.getBoundingClientRect = () => ({ left: (i % 3) * 100, top, width: 100, height: 44 });
    Object.defineProperty(button, "offsetTop", { value: top });
    button.hasPointerCapture = () => false;
    button.addEventListener("click", () => {
      commits++;
      for (const item of choices) item.setAttribute("aria-checked", String(item === button));
    });
  }
  mountSegments(group, { matches: true, addEventListener() {} });
  const chosen = () => group.querySelector('[aria-checked="true"]');
  const pointer = (type, x, y) => {
    const event = new win.MouseEvent(type, { bubbles: true, clientX: x, clientY: y });
    Object.assign(event, { pointerId: 1, isPrimary: true, pointerType: "touch" });
    chosen().dispatchEvent(event);
  };
  assert.ok(group.hasAttribute("data-grid"));
  pointer("pointerdown", 50, 22);
  pointer("pointermove", 250, 66);
  assert.ok(group.hasAttribute("data-preview"));
  assert.equal(chosen(), choices[0]);
  pointer("pointerup", 250, 66);
  choices[0].dispatchEvent(new win.MouseEvent("click", { bubbles: true, detail: 1 }));
  assert.equal(commits, 1);
  assert.equal(chosen(), choices[5]);
  assert.equal(group.querySelector("[data-glass-highlight]").parentElement, chosen());
  for (const [event, y] of [["pointerup", -10], ["pointercancel", 22]]) {
    pointer("pointerdown", 250, 66);
    pointer("pointermove", 250, 22);
    pointer(event, 250, y);
    assert.equal(group.hasAttribute("data-preview"), false);
    assert.equal(commits, 1);
  }
  chosen().dispatchEvent(new win.KeyboardEvent("keydown", { key: "ArrowUp", bubbles: true }));
  await Promise.resolve();
  assert.equal(chosen(), choices[2]);
  assert.equal(doc.activeElement, choices[2]);
  assert.equal(group.querySelectorAll("[data-glass-highlight]").length, 1);
  assert.equal(group.querySelector("[data-glass-highlight]").parentElement, chosen());
  win.close();
});
