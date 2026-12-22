// Shared one-time capability check for both optional WebGL effects. Some
// software drivers expose WebGL2 but block input while compiling shaders.
let accelerated;
export function hardwareGraphics() {
  if (accelerated !== undefined) return accelerated;
  accelerated = false;
  if (!window.WebGL2RenderingContext || navigator.connection?.saveData) return false;
  let gl;
  try {
    gl = document.createElement("canvas").getContext("webgl2", { failIfMajorPerformanceCaveat: true });
    if (!gl || gl.isContextLost()) return false;
    const debug = gl.getExtension("WEBGL_debug_renderer_info");
    const renderer = gl.getParameter(debug?.UNMASKED_RENDERER_WEBGL ?? gl.RENDERER);
    accelerated = !/swiftshader|llvmpipe|softpipe|software rasterizer|software renderer/i.test(renderer);
  } catch {
    // Browsers can deny access to graphics contexts or their capabilities.
  } finally {
    gl?.getExtension("WEBGL_lose_context")?.loseContext();
  }
  return accelerated;
}

// A media query can change one frame before <picture> replaces currentSrc.
// Use the actual responsive candidates (including the WebP fallback), never
// a duplicate URL table or an assumption about the asset's build-time hash.
const night = "(prefers-color-scheme: dark)";
const appearance = matchMedia(night);
export function currentWallpaper(image) {
  if (!image.complete || !image.naturalWidth || !image.currentSrc) return false;
  const src = image.currentSrc;
  const darkSource = [...image.parentElement.querySelectorAll("source[media]")].some(source =>
    source.media === night && source.srcset.split(",").some(candidate =>
      new URL(candidate.trim().split(/\s+/)[0], image.baseURI).href === src
    )
  );
  // During a rapid WebKit switch, the live query and a newly resolved
  // style can briefly disagree. Don't submit a texture in that interval.
  return darkSource === appearance.matches && darkSource === matchMedia(night).matches && src === image.currentSrc;
}

// Small environment sample for controls in the otherwise black space above
// the display. It uses the visible part of the actual photograph, not a
// second image or a readback of the user's screen.
export function wallpaperFrame(image, width, height) {
  const fit = Math.max(width / image.naturalWidth, height / image.naturalHeight);
  const w = image.naturalWidth * fit;
  const h = image.naturalHeight * fit;
  const [x, y] = getComputedStyle(image).objectPosition.split(/\s+/).map(value => parseFloat(value) / 100);
  return [(width - w) * x, (height - h) * y, w, h];
}

let observing = false;
export function reflectDisplay() {
  const image = document.querySelector(".desktop-wallpaper, .mac-demo img.landscape");
  const actions = document.querySelector(".hero-copy .actions");
  if (observing || !image || !actions) return;
  observing = true;
  const swatch = document.createElement("canvas");
  swatch.width = 192;
  swatch.height = 80;
  const ctx = swatch.getContext("2d", { willReadFrequently: true });
  if (!ctx) return;
  const adaptive = image.matches(".desktop-wallpaper");
  let frame = 0;
  function sample() {
    frame = 0;
    const width = image.clientWidth, height = image.clientHeight;
    if (!image.complete || !image.naturalWidth || !width || !height) return;
    const [x, y, w, h] = wallpaperFrame(image, width, height);
    const kx = swatch.width / width, ky = swatch.height / height;
    if (adaptive && !currentWallpaper(image)) return;
    const property = adaptive ? (appearance.matches ? "--display-night" : "--display-day") : "--display-light";
    try {
      ctx.drawImage(image, x * kx, y * ky, w * kx, h * ky);
      // One continuous reflection extends across the two controls. Let
      // the GlassLayer shader refract it, just like the scene under the tray.
      const reflection = 'url("' + swatch.toDataURL() + '")';
      if (actions.style.getPropertyValue(property) !== reflection) {
        actions.style.setProperty(property, reflection);
        actions.dispatchEvent(new Event("dropspace-reflection-change"));
      }
    } catch {
      // Keep the neutral lighting if a browser disallows pixel inspection.
    }
  }
  function schedule() {
    if (!frame) frame = requestAnimationFrame(sample);
  }
  image.addEventListener("load", schedule);
  if (adaptive) appearance.addEventListener("change", schedule);
  new ResizeObserver(schedule).observe(image);
  schedule();
}
