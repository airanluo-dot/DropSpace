// Libraries.dev Distortion Waves. Sample only the local wallpaper at the
// screen's current crop. The controls never enter a canvas or screenshot.
import { WaveController } from "distortion-waves";
import { currentWallpaper, wallpaperFrame } from "../graphics.js";

const root = document.querySelector("[data-glass]");
const wallpaper = root.querySelector("img");
const still = matchMedia("(prefers-reduced-motion: reduce), (prefers-reduced-transparency: reduce), (prefers-contrast: more), (forced-colors: active)");
let wave;

function dispose() {
  wave?.destroy();
  wave = undefined;
}

function texture({ width, height, scale }) {
  const frame = document.createElement("canvas");
  frame.width = Math.round(width * scale);
  frame.height = Math.round(height * scale);
  const crop = wallpaper.naturalWidth && wallpaperFrame(wallpaper, frame.width, frame.height);
  if (!crop || !currentWallpaper(wallpaper)) {
    // A capture can be queued just before an appearance switch. Destroying
    // its controller prevents the old capture being submitted to the GPU.
    dispose();
    return frame;
  }
  frame.getContext("2d").drawImage(wallpaper, ...crop);
  return frame;
}

export async function ripple(source) {
  if (still.matches || document.hidden || !source?.isConnected || !currentWallpaper(wallpaper)) return;
  if (!wave) {
    const active = new WaveController(root, wallpaper);
    wave = active;
    active.update({
      type: "center",
      palette: "ocean",
      appearance: "dark",
      capture: texture,
      resolution: Math.min(1, 960 / root.clientWidth),
      live: false,
      prewarm: false,
      reducedMotion: "system",
      waveStyle: {
        anticipation: 0.06,
        travel: 0.94,
        linger: -0.2,
        rimFade: 0.36,
        hairlineLinger: 0.1,
        hairlineFade: 0.24,
        hairlineOpacity: 0.05,
        strength: 0.19,
        rimStrength: 0.15,
        pull: 3,
        inhale: 7,
        particleCount: 0,
        particleLife: 0.15,
        amplitude: 13,
        swell: 5,
        blur: 1.8
      }
    });
    await active.prepare();
    if (wave !== active || !currentWallpaper(wallpaper)) return;
  }
  wave?.play({ source });
}

// Never reuse a texture captured before the system appearance or source changed.
wallpaper.addEventListener("load", dispose);
matchMedia("(prefers-color-scheme: dark)").addEventListener("change", dispose);
still.addEventListener("change", dispose);
addEventListener("pagehide", dispose);
new IntersectionObserver(([entry]) => {
  if (!entry.isIntersecting) dispose();
}).observe(root);
