// A missing GPU, blocked module or accessibility preference leaves every
// real HTML control in place. Keep this enhancement off the critical path.
if (window.customElements && window.WebGL2RenderingContext && window.IntersectionObserver &&
    window.ResizeObserver && CSS.supports("selector(:has(*))") && !navigator.connection?.saveData) {
  const plain = matchMedia("(prefers-reduced-motion: reduce), (prefers-reduced-transparency: reduce), (prefers-contrast: more), (forced-colors: active)");
  let module;
  async function updateGlass() {
    if (plain.matches && !module) return;
    try {
      if (!module) {
        const { hardwareGraphics, reflectDisplay } = await import("./graphics.js");
        reflectDisplay();
        if (plain.matches || !hardwareGraphics()) return;
        module = import("./liquid-glass.jsx");
      }
      (await module).enableGlass(!plain.matches);
    } catch {
      // The site's own opaque / translucent controls are the permanent fallback.
    }
  }
  plain.addEventListener("change", updateGlass);
  addEventListener("load", () => {
    if (window.requestIdleCallback) requestIdleCallback(updateGlass, { timeout: 1500 });
    else setTimeout(updateGlass, 100);
  }, { once: true });
}

// Move only the reflected rim. The label, hit area and focus stay fixed.
const quietLight = matchMedia("(prefers-reduced-motion: reduce), (forced-colors: active), (prefers-contrast: more), (prefers-reduced-transparency: reduce)");
function layerAt(target) {
  const owner = target.closest?.("a,button,.language-control,.history-search");
  if (!owner || owner.matches(':disabled,[aria-disabled="true"]')) return;
  return owner.querySelector(":scope > ds-glass, :scope > .package-action > ds-glass") ||
    owner.closest(".segments,.filter-row,.nav-links,.drop-shelf")?.querySelector(":scope > ds-glass");
}

// On touch devices :active can start only after the finger leaves the
// screen. The renderer has its own press light. Give the non-GL surface
// an immediate local glint without capturing the pointer or delaying a tap.
let contact;
function releaseContact(event) {
  if (!contact || (event.pointerId != null && event.pointerId !== contact.id)) return;
  const { layer } = contact;
  layer.removeAttribute("data-contact");
  layer.style.removeProperty("--contact-x");
  layer.style.removeProperty("--contact-y");
  contact = null;
}
document.addEventListener("pointerdown", event => {
  if (!event.isPrimary || event.pointerType === "mouse" || quietLight.matches) return;
  const layer = layerAt(event.target);
  if (!layer || layer.hasAttribute("data-glass-ready") || layer.closest("[data-glide]")) return;
  const r = layer.getBoundingClientRect();
  if (!r.width || !r.height) return;
  contact = { id: event.pointerId, layer };
  layer.style.setProperty("--contact-x", (event.clientX - r.left) + "px");
  layer.style.setProperty("--contact-y", (event.clientY - r.top) + "px");
  layer.setAttribute("data-contact", "");
}, { passive: true, capture: true });
for (const name of ["pointerup", "pointercancel", "lostpointercapture", "blur", "pagehide"])
  addEventListener(name, releaseContact, { passive: true, capture: name.startsWith("pointer") });
quietLight.addEventListener("change", releaseContact);

if (matchMedia("(any-hover: hover)").matches) {
  let active, frame = 0, point;
  function restore() {
    if (active) {
      active.style.removeProperty("--light-x");
      active.style.removeProperty("--light-y");
      active = null;
    }
  }
  function follow() {
    frame = 0;
    const layer = layerAt(point.target);
    if (layer !== active) restore();
    if (!layer || quietLight.matches || !layer.isConnected) return;
    const r = layer.getBoundingClientRect();
    if (!r.width || !r.height) return;
    active = layer;
    const x = Math.max(0, Math.min(1, (point.clientX - r.left) / r.width));
    const y = Math.max(0, Math.min(1, (point.clientY - r.top) / r.height));
    layer.style.setProperty("--light-x", Math.round(7 + x * 86) + "%");
    layer.style.setProperty("--light-y", Math.round(-16 + y * 34) + "%");
  }
  document.addEventListener("pointermove", event => {
    if (event.pointerType !== "mouse" || event.buttons || quietLight.matches) return;
    point = event;
    if (!frame) frame = requestAnimationFrame(follow);
  }, { passive: true });
  document.addEventListener("pointerleave", restore);
  addEventListener("blur", restore);
  quietLight.addEventListener("change", restore);
}
