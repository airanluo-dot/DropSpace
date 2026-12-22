// Progressive material for the existing HTML controls. This is a React 19
// island per visual layer, independent of the Preact product demonstration.
import { createRoot } from "react-dom/client";
import { createPortal } from "react-dom";
import { GlassLens } from "./vendor/liquid-glass/glass-lens";
import { currentWallpaper } from "./graphics.js";
import { GlassLayer } from "./vendor/liquid-glass/glass-layer";
import { getGlassEngine } from "./vendor/liquid-glass/engine";

// Regular glass uses a softly resolved face and a clearer, refracting
// shoulder. Keep optical depth separate from both tint and label contrast.
const edge = {
  bendMode: "bezel", bendDepth: .54, refraction: 2.35, dispersion: .135, zoom: 1.022,
  transmission: .94, clearBlur: .54, clearBlurEdge: .14, rimWidth: .42, rimShine: .23, light: .91,
  rim: .70, fresnel: .72, inner: .26, caustic: .72, reflection: .81,
  saturation: 1.12, mirror: .43, shadow: .28, shadowSoftness: .68, shadowOffset: .41
};
const chrome = {
  blur: 0, tint: .115, slack: { y: 150 },
  except: ".site-header,.nav-curtain,.skip-link,dialog,form,input,.history-search,video,ds-glass,.wallpaper-layer canvas,.guide,.demo-fallback,.photo-check",
  optics: { ...edge, textOpacity: .21, refraction: 2.48, bendDepth: .48, zoom: 1.04, clearBlur: 1.1,
    shadow: 0, dark: { tint: .16 } }
};
// The mobile menu covers the page. Its controls see only the sheet,
// not a second copy of whatever is currently behind it.
const sheetButton = { ...chrome, backdrop: ".site-header", except: ".site-header > *", slack: 0, anchored: true };
const plain = {
  anchored: true,
  backdrop: ".clipboard-window,.history-tools,.section-copy,.whats-new,.history-empty,.not-found,.download-card,.download,.native-surface,.demo-dialog,.photo-viewer",
  except: "ds-glass,canvas,input,video,select,svg,img,.button > *, .mac-alternative > *, .segments button,.filter-row button,.viewer-strip button",
  blur: 0, tint: .095, optics: { ...edge, zoom: 1.012, pointerLight: false, inner: .14, reflection: .46 }
};
const actions = {
  // Both carry the reflected desktop, with no reflected text or icons.
  backdrop: ".actions", except: ".button > *", blur: 0, anchored: true,
  optics: { ...edge, bendDepth: .47, refraction: 1.8, zoom: 1.025, saturation: 1.11, mirror: .48 }
};
const wallpaperLayer = { backdrop: ".desktop-demo", except: ".playground,.wallpaper-layer canvas", anchored: true };
const track = { backdrop: ".lyrics-stage", except: ".song-copy,.song-art" };
// Only small media buttons are eligible for Clear. Use the more protective
// setting if Safari doesn't report the system transparency preference.
const mediaTint = matchMedia("(prefers-reduced-transparency: no-preference)").matches ? .29 : .41;
const layers = {
  bar: chrome,
  brand: chrome,
  language: chrome,
  "nav-icon": chrome,
  download: { ...chrome, tint: .22, optics: { ...chrome.optics, mirror: .45, dark: { tint: .26 } } },
  menu: {
    ...chrome, blur: 1.8, tint: .36, restHeight: 74, slack: 0,
    optics: { ...chrome.optics, bendDepth: .22, mirror: .18, zoom: 1.03, cursorLight: false, dark: { tint: .30 } }
  },
  primary: { ...actions, tint: .105 },
  secondary: { ...actions, tint: .22 },
  shelf: {
    ...wallpaperLayer, tint: .16, blur: 0, restHeight: 65, liveSize: true,
    optics: { ...edge, bendDepth: .54, refraction: -1.17, zoom: 1.025, saturation: 1.15, shadow: 0 }
  },
  stage: { ...wallpaperLayer, tint: mediaTint, blur: .8, optics: { ...edge, refraction: -1.95 } },
  photo: {
    backdrop: ".photo-viewer", except: ".viewer-close,.viewer-strip", blur: .8, tint: mediaTint,
    optics: { ...edge, refraction: -1.95 }
  },
  strip: { ...plain, tint: .25, optics: { ...edge, tintColor: "#626a79" } },
  video: { ...plain, tint: .29, optics: { ...edge, tintColor: "#686f7e" } },
  tools: { ...track, blur: 1.35, tint: .3, optics: { ...edge, pointerLight: false, refraction: -2 } },
  play: { ...track, blur: .4, tint: .22, trigger: "button", swell: true, optics: { ...edge, refraction: -2.3 } },
  action: plain,
  return: { ...plain, tint: .29, optics: { ...edge, tintColor: "#0554bb" } },
  alternative: plain,
  package: plain,
  filters: plain,
  tabs: {
    ...plain, backdrop: ".native-surface", except: ".native-surface > *",
    tint: .16, optics: { ...plain.optics, tintColor: "#ccd5e7" }
  },
  sound: { ...plain, tint: .28, optics: { ...edge, tintColor: "#818999" } },
  search: { ...plain, tint: .14 }
};
const inHeader = ":is(.nav,.nav-flyout)";
const compact = matchMedia("(max-width:980px)");
const icons = matchMedia("(max-width:660px)");
const scheme = matchMedia("(prefers-color-scheme: dark)");
const isHeader = host => host.closest(inHeader) !== null;

let enabled = false;
let sceneFrame = 0;
let menuReady = false;
const hosts = new Set();
const near = new IntersectionObserver(entries => {
  for (const entry of entries) {
    const host = entry.target;
    if (!host.isConnected) continue;
    host.near = entry.isIntersecting;
    host.update();
  }
}, { rootMargin: "80px" });
const wallpaper = document.querySelector(".desktop-wallpaper");
// Snapshot callbacks run after layout, sometimes just before a media change
// listener. Exclude the previous responsive source even from an old callback.
const staleBackdrop = element => element === wallpaper && !currentWallpaper(element);

// Check a tiny sample under the actual text / glyph, never the whole page.
// The rim and drop shadow live outside this area. Check at rest only, not
// in the animation or scroll loop. Nothing is stored or sent off the page.
const swatch = document.createElement("canvas");
swatch.width = 24;
swatch.height = 3;
const pixels = swatch.getContext("2d", { willReadFrequently: true });
function luminance(rgb) {
  const [r, g, b] = rgb.map(value => {
    const c = value / 255;
    return c <= .04045 ? c / 12.92 : ((c + .055) / 1.055) ** 2.4;
  });
  return .2126 * r + .7152 * g + .0722 * b;
}

// The limit is in relative luminance. Only exceptional highlights under
// light ink (or shadows under dark ink) need a correction as content moves.
function labelInk(host) {
  const style = getComputedStyle(host.parentElement);
  const label = style.color.match(/^rgb\((\d+), (\d+), (\d+)\)$/);
  return label ? label.slice(1).map(Number) : null;
}
function protectInk(ink) {
  if (!ink) return 0;
  const y = luminance(ink);
  return y > .4 ? (y + .05) / 5 - .05 : -Math.min(.95, (y + .05) * 5 - .05);
}

function readable(host) {
  const canvas = host.querySelector("canvas");
  if (!pixels || !canvas) return false;
  const box = host.getBoundingClientRect();
  const image = canvas.getBoundingClientRect();
  if (!box.width || !box.height || !image.width || !image.height) return true;
  const sx = canvas.width / image.width, sy = canvas.height / image.height;
  const inset = Math.min(box.height * .28, box.width / 3);
  pixels.clearRect(0, 0, swatch.width, swatch.height);
  pixels.drawImage(canvas, (box.left - image.left + inset) * sx, (box.top - image.top + inset) * sy,
    (box.width - 2 * inset) * sx, (box.height - 2 * inset) * sy, 0, 0, swatch.width, swatch.height);
  const data = pixels.getImageData(0, 0, swatch.width, swatch.height).data;
  const ink = labelInk(host);
  if (!ink) return false;
  const b = luminance(ink);
  for (let i = 0; i < data.length; i += 4) {
    if (data[i + 3] < 235) return false;
    const bg = [data[i], data[i + 1], data[i + 2]];
    const a = luminance(bg);
    if ((Math.max(a, b) + .05) / (Math.min(a, b) + .05) < 4.5) return false;
  }
  return true;
}

// Custom element lifecycle follows changing preview buttons and dialog
// photos without replacing the button, its label, handlers or keyboard focus.
class Material extends HTMLElement {
  connectedCallback() {
    hosts.add(this);
    this.state = new MutationObserver(() => this.check());
    this.state.observe(this, { attributeFilter: ["data-glass-ready", "data-glass-tone"] });
    near.observe(this);
  }

  disconnectedCallback() {
    hosts.delete(this);
    near.unobserve(this);
    this.state.disconnect();
    this.release();
  }

  check() {
    if (!this.root || !this.hasAttribute("data-glass-ready") || this.hasAttribute("data-glass-resizing") ||
        getComputedStyle(this).visibility === "hidden") return;
    try {
      if (readable(this)) return;
    } catch {
      // A driver may also reject canvas readback.
    }
    this.release();
  }

  release() {
    this.removeAttribute("data-glass-ready");
    this.root?.unmount();
    this.root = null;
    this.removeAttribute("data-glass-host");
    this.removeAttribute("data-sampled");
  }

  update() {
    if (!enabled || sceneFrame || !this.near) return this.release();
    const kind = this.getAttribute("kind");
    if (!Object.hasOwn(layers, kind)) return;
    let props = layers[kind];
    if (isHeader(this)) {
      const header = this.closest(".site-header");
      const sheet = compact.matches && header.classList.contains("menu-open");
      // Let CSS reveal an already drawn layer. Starting from the top,
      // reversing or bouncing at either boundary does not recreate it.
      if ((kind === "brand" && sheet) ||
          (compact.matches && (kind === "bar" || kind === "menu")) ||
          (kind === "menu" && !menuReady)) return this.release();
      if (kind === "download" && icons.matches) props = chrome;
      if (sheet) props = sheetButton;
    }
    if ((kind === "stage" || kind === "shelf" || kind === "primary" || kind === "secondary" || isHeader(this)) &&
        wallpaper && !currentWallpaper(wallpaper))
      return this.release();
    this.setAttribute("data-glass-host", "");
    this.dataset.sampled = scheme.matches ? "dark" : "light";
    this.root ??= createRoot(this, {
      onUncaughtError: () => this.removeAttribute("data-glass-host")
    });
    this.inkLimit = protectInk(labelInk(this));
    const host = this;
    // The existing view reads this limit at draw time. A cover crossing
    // can change the ink before React schedules another component render.
    const optics = { ...props.optics, get inkLimit() { return host.inkLimit; } };
    this.root.render(<GlassLayer key={this.generation} swell={false} {...props} optics={optics} pull={false} omit={staleBackdrop} />);
  }

  refreshSurface() {
    if (!this.root || !this.hasAttribute("data-glass-ready")) return this.update();
    this.inkLimit = protectInk(labelInk(this));
    // Use the same in-place handoff as a resized lens. The old bitmap
    // stays out of the frame, the local rim is still painted, and the
    // upstream drawn() callback restores the canvas after remeasurement.
    if (!scheme.matches) this.setAttribute("data-glass-resizing", "");
    this.dispatchEvent(new Event("glass-measure"));
  }

  invalidate() {
    if (!this.root) return this.update();
    // Restore the CSS surface synchronously. React will retire the previous
    // texture on its next commit and the new layer signals its own first frame.
    this.removeAttribute("data-glass-ready");
    this.generation = (this.generation || 0) + 1;
    this.update();
  }
}
customElements.define("ds-glass", Material);

// One portal per set of choices. The lens settles behind its HTML label.
// A release reaches the same HTML handler with or without a GPU.
const sliderOptics = {
  resting: true,
  travelWidth: .07, travelHeight: .16,
  shadow: .061, shadowSoftness: 19, shadowOffset: 9,
  tune: { transmission: .8, rimWidth: .48, rim: .58, fresnel: .52, inner: .32, reflection: .44, caustic: .54, mirror: .68, bendDepth: .65 },
  refract: 7, gridRefract: 3.5, magnify: .075, dispersion: .05, blurCenter: .1, blurEdge: .65
};
function mountLens(track) {
  let root;
  function connect(controller) {
    track.segmentLens = controller;
    track.toggleAttribute("data-glass-host", !!controller);
  }
  function sync() {
    if (!enabled || sceneFrame) {
      root?.unmount();
      root = null;
      connect(null);
      return;
    }
    root ??= createRoot(document.createDocumentFragment(), { onUncaughtError: () => connect(null) });
    root.render(createPortal(<GlassLens value={null} connect={connect} optics={sliderOptics} omit={staleBackdrop} />, track));
  }
  return sync;
}
const lenses = Array.from(document.querySelectorAll("[data-glide]"), mountLens);

export function enableGlass(allowed) {
  const next = allowed && !!getGlassEngine();
  if (next === enabled) return;
  enabled = next;
  hosts.forEach(host => host.update());
  lenses.forEach(sync => sync());
}

const header = document.querySelector(".site-header");
const refreshHeader = () => {
  for (const host of hosts) if (isHeader(host)) host.invalidate();
};
if (header) {
  const menu = header.querySelector('ds-glass[kind="menu"]');
  const flyout = header.querySelector(".nav-flyout");
  let sequence = 0;
  let sheet = false;
  // Keep the floating controls mounted through the whole scroll. The
  // engine reuses the extra rows in its local backdrop texture (slack).
  // Sample a menu once, at its final size, and discard cancelled openings.
  function syncMenu() {
    const request = ++sequence;
    menuReady = false;
    if (!menu || compact.matches || !header.classList.contains("sub-open")) return menu?.release();
    requestAnimationFrame(async () => {
      await Promise.allSettled(flyout.getAnimations().map(animation => animation.finished));
      if (request !== sequence || !header.classList.contains("sub-open")) return;
      menuReady = true;
      menu.update();
    });
  }
  syncMenu();
  new MutationObserver(changes => {
    if (changes.some(change => change.attributeName === "class")) syncMenu();
    const opened = compact.matches && header.classList.contains("menu-open");
    const coverChanged = changes.some(change => change.attributeName === "data-dark");
    // Only the sheet changes the backdrop source. The same canvases
    // can remeasure their ink and tint in place at a cover boundary.
    if (sheet !== opened) {
      sheet = opened;
      refreshHeader();
    } else if (coverChanged) {
      for (const host of hosts) if (isHeader(host)) host.refreshSurface();
    }
  }).observe(header, {
    attributeFilter: ["class", "data-dark"]
  });
  compact.addEventListener("change", refreshHeader);
  icons.addEventListener("change", refreshHeader);
  addEventListener("dropspace-language-change", refreshHeader);
  addEventListener("scrollend", () => {
    for (const host of hosts) if (isHeader(host)) host.check();
  });
}
scheme.addEventListener("change", () => {
  // The browser updates <picture> asynchronously. Retire the old engine
  // views immediately, and coalesce consecutive switches before sampling.
  cancelAnimationFrame(sceneFrame);
  hosts.forEach(host => host.release());
  sceneFrame = requestAnimationFrame(() => {
    sceneFrame = 0;
    hosts.forEach(host => host.update());
    lenses.forEach(sync => sync());
  });
  lenses.forEach(sync => sync());
});
document.querySelector(".hero-copy .actions")?.addEventListener("dropspace-reflection-change", () => {
  for (const host of hosts) if (host.matches('[kind="primary"],[kind="secondary"]')) host.invalidate();
});
document.addEventListener("load", event => {
  const image = event.target;
  if (!(image instanceof HTMLImageElement)) return;
  if (image === wallpaper) {
    for (const host of hosts)
      if (isHeader(host) || host.matches('[kind="stage"],[kind="shelf"],[kind="primary"],[kind="secondary"]')) host.invalidate();
  } else if (image.matches(".photo-zoom img")) {
    document.querySelector('ds-glass[kind="photo"]')?.invalidate();
  }
}, true);
