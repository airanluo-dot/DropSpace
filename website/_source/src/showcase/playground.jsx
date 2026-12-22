import { useEffect, useLayoutEffect, useRef, useState, useSyncExternalStore } from "react";
import { createRoot } from "react-dom/client";
import { MotionConfig } from "motion/react";
import { RippleButton, RippleButtonRipples } from "@animate-ui/react/primitives/buttons/ripple";
import { Island, Glyph } from "./Island.jsx";
import Photo from "./Photo.jsx";
import { Lightbox } from "./Lightbox.jsx";

const stage = document.querySelector("[data-demo]");
const player = stage.querySelector("[data-playground]");
const language = window.DropSpaceI18n;
const t = language.t;
const photos = [
  ["pines", "Pines.jpg"],
  ["lake", "Lago.jpg"],
  ["ridge", "Dawn.jpg"]
].map(([id, name]) => {
  const image = player.querySelector(`[data-shot="${id}"]`);
  return { name, url: image.src, full: image.dataset.full };
});
const initialPhotos = [photos[0], photos[2]];
const lightEffect = "__WAVE_ASSET__";
const reducedMotion = matchMedia("(prefers-reduced-motion: reduce)");
const plain = matchMedia("(prefers-reduced-transparency: reduce), (prefers-contrast: more), (forced-colors: active)");
const graphics = "__GRAPHICS_ASSET__";

async function reflectLight(target) {
  if (plain.matches || reducedMotion.matches) return;
  const trace = () => {
    if (plain.matches || reducedMotion.matches || !stage.isConnected) return;
    stage
      .querySelector("[data-glass]")
      .animate(
        [
          { filter: "brightness(1)" },
          { filter: "brightness(1.14)", offset: 0.28 },
          { filter: "brightness(1)" }
        ],
        { duration: 510, easing: "ease-out" }
      );
  };
  try {
    if (matchMedia("(pointer: coarse)").matches && !navigator.gpu) return trace();
    const { hardwareGraphics } = await import(graphics);
    if (!hardwareGraphics()) return trace();
    const { ripple } = await import(lightEffect);
    await ripple(target);
  } catch {
    trace();
  }
}

function motionChange(fn) {
  reducedMotion.addEventListener("change", fn);
  return () => reducedMotion.removeEventListener("change", fn);
}

function subscribeLanguage(fn) {
  window.addEventListener("dropspace-language-change", fn);
  return () => window.removeEventListener("dropspace-language-change", fn);
}

// All geometry is relative to the screen. Stop the one compositor timeline as
// soon as it leaves the viewport, or when the visitor starts using the demo.
function useGuide(ref, enabled, running, onPhase) {
  const animation = useRef(null);
  useLayoutEffect(() => {
    if (!enabled) return;
    const node = ref.current;
    const frames = [
      { offset: 0, transform: "translate3d(0,0,0) rotate(-5deg)", opacity: 1 },
      {
        offset: 0.2,
        transform: "translate3d(0,-5px,0) rotate(-5deg)",
        opacity: 1,
        easing: "cubic-bezier(.4,0,.2,1)"
      },
      { offset: 0.4, transform: "translate3d(-35%,var(--guide-top),0) rotate(1deg) scale(.92)", opacity: 1 },
      { offset: 0.47, transform: "translate3d(-42%,var(--guide-end),0) rotate(0) scale(.48)", opacity: 0 },
      { offset: 0.67, transform: "translate3d(-42%,var(--guide-end),0) scale(.4)", opacity: 0 },
      {
        offset: 0.68,
        transform: "translate3d(38%,68%,0) rotate(-8deg) scale(.9)",
        opacity: 0,
        easing: "cubic-bezier(.17,.6,.24,1)"
      },
      { offset: 0.84, transform: "translate3d(0,0,0) rotate(-5deg)", opacity: 1 },
      { offset: 1, transform: "translate3d(0,0,0) rotate(-5deg)", opacity: 1 }
    ];
    const handle = node.animate(frames, { duration: 8200, iterations: Infinity });
    animation.current = handle;
    return () => {
      handle.cancel();
      animation.current = null;
    };
  }, [ref, enabled]);
  useEffect(() => {
    const handle = animation.current;
    if (!enabled || !handle) {
      onPhase(0);
      return;
    }
    if (!running) {
      handle.pause();
      return;
    }
    handle.play();
    const marks = [
      [0.32, 1],
      [0.45, 2],
      [0.7, 0],
      [1, 0]
    ];
    let timer;
    const tick = () => {
      const p = ((handle.currentTime || 0) % 8200) / 8200;
      const next = marks.findIndex(([boundary]) => p < boundary);
      onPhase(next > 0 ? marks[next - 1][1] : 0);
      timer = setTimeout(tick, Math.max(35, (marks[next][0] - p) * 8200 + 10));
    };
    tick();
    return () => clearTimeout(timer);
  }, [running, enabled, onPhase]);
}

function Playground() {
  useSyncExternalStore(subscribeLanguage, () => language.language);
  const reduced = useSyncExternalStore(motionChange, () => reducedMotion.matches);
  const [visible, setVisible] = useState(false);
  const [auto, setAuto] = useState(true);
  const [paused, setPaused] = useState(false);
  const [phase, setPhase] = useState(0);
  const [caught, setCaught] = useState(false);
  const hand = useRef(null);
  const [files, setFiles] = useState(initialPhotos);
  const [open, setOpen] = useState(false);
  const [ready, setReady] = useState(false);
  const [message, setMessage] = useState(null);
  const [preview, setPreview] = useState(null);
  const root = useRef(null),
    toggle = useRef(null),
    guide = useRef(null);
  const running = visible && !paused && !reduced && !preview;
  const guided = auto && !reduced;
  useGuide(guide, guided, running && !caught, setPhase);
  useEffect(() => {
    if (!message) return;
    const resetText = setTimeout(() => setMessage(null), 4200);
    return () => clearTimeout(resetText);
  }, [message]);
  const contents = guided && phase === 2 ? [...initialPhotos, photos[1]] : files;

  useEffect(() => {
    let inView = false;
    const main = stage.closest("main");
    const check = () => setVisible(inView && !document.hidden && !main.inert);
    const observer = new IntersectionObserver(([entry]) => {
      inView = entry.isIntersecting;
      check();
    });
    const inertObserver = new MutationObserver(check);
    observer.observe(stage);
    inertObserver.observe(main, { attributes: true, attributeFilter: ["inert"] });
    document.addEventListener("visibilitychange", check);
    return () => {
      observer.disconnect();
      inertObserver.disconnect();
      document.removeEventListener("visibilitychange", check);
    };
  }, []);
  // Restore the shelf's Escape handler in the same commit that returns
  // focus from a preview, including when reduced motion skips the exit.
  useLayoutEffect(() => {
    if (!open || preview) return;
    const outside = (event) => {
      // showModal moves focus before the previous effect has been cleaned up.
      if (event.target.closest("dialog")) return;
      if (!root.current.contains(event.target)) setOpen(false);
    };
    const escape = (event) => {
      if (event.key === "Escape" && !event.target.closest("dialog")) {
        setOpen(false);
        toggle.current.focus({ preventScroll: true });
      }
    };
    document.addEventListener("pointerdown", outside);
    document.addEventListener("focusin", outside);
    document.addEventListener("keydown", escape);
    return () => {
      document.removeEventListener("pointerdown", outside);
      document.removeEventListener("focusin", outside);
      document.removeEventListener("keydown", escape);
    };
  }, [open, preview]);

  function interact() {
    if (auto) {
      setFiles(contents);
      setAuto(false);
      setPaused(false);
    }
    setOpen(false);
  }

  function remove(file, event) {
    setFiles((list) => list.filter((item) => item !== file));
    setMessage({ key: "stage.returned", file: file.name });
    if (event) {
      const row = event.currentTarget.closest(".shelf-item");
      const next = row.nextElementSibling || row.previousElementSibling;
      (next?.querySelector(".shelf-remove") || toggle.current).focus({ preventScroll: true });
    }
  }
  function place(file, face, click = false) {
    interact();
    if (click && contents.includes(file)) {
      remove(file);
      return;
    }
    setFiles((list) => [...list.filter((item) => item !== file), file]);
    setMessage({ key: "stage.staged", file: file.name });
    if (!reduced) {
      const from = face.getBoundingClientRect(),
        to = root.current.getBoundingClientRect();
      // Load the optional GPU effect only after a deliberate action. The
      // spring, file movement, list, and announcement are independent of it.
      reflectLight(root.current);
      const frame = player.getBoundingClientRect();
      const token = document.createElement("img");
      token.src = file.url;
      token.alt = "";
      token.className = "transfer-print";
      token.style.left = from.left + from.width / 2 - frame.left + "px";
      token.style.top = from.top + from.height / 2 - frame.top + "px";
      player.append(token);
      const dx = to.left + to.width / 2 - from.left - from.width / 2;
      const dy = to.top + to.height / 2 - from.top - from.height / 2;
      const flight = token.animate(
        [
          { transform: "translate3d(0,0,0) rotate(-5deg)", opacity: 1 },
          { transform: `translate3d(${dx}px,${dy}px,0) rotate(5deg) scale(.3)`, opacity: 0.12 }
        ],
        { duration: click ? 440 : 255, easing: "cubic-bezier(.22,.7,.15,1)", fill: "forwards" }
      );
      flight.onfinish = flight.oncancel = () => token.remove();
    }
    setOpen(true);
  }
  // Let a visitor catch the file in flight as well as use its desktop original.
  function catchFile(event) {
    if (event.button || !event.isPrimary) return;
    hand.current = { id: event.pointerId, x: event.clientX, y: event.clientY, moved: false };
    event.currentTarget.setPointerCapture(event.pointerId);
    setCaught(true);
  }
  function follow(event) {
    const start = hand.current;
    if (start?.id !== event.pointerId) return;
    const dx = event.clientX - start.x,
      dy = event.clientY - start.y;
    if (Math.hypot(dx, dy) < 5 && !start.moved) return;
    start.moved = true;
    event.currentTarget.style.translate = dx + "px " + dy + "px";
    const target = root.current.getBoundingClientRect();
    const over =
      event.clientX >= target.left - 14 &&
      event.clientX <= target.right + 14 &&
      event.clientY >= target.top - 26 &&
      event.clientY <= target.bottom + 22;
    if (start.over !== over) {
      start.over = over;
      setReady(over);
    }
  }
  function releaseFile(event) {
    const start = hand.current;
    if (start?.id !== event.pointerId) return;
    hand.current = null;
    setCaught(false);
    setReady(false);
    if (event.type === "pointerup" && (!start.moved || start.over)) {
      place(photos[1], event.currentTarget);
    }
    event.currentTarget.style.removeProperty("translate");
  }
  function reset() {
    setOpen(false);
    setMessage(null);
    setFiles(initialPhotos);
    setAuto(true);
    setPaused(false);
    setPhase(0);
  }
  return (
    <MotionConfig reducedMotion="user">
      <Island
        files={contents}
        ready={ready || (guided && phase === 1)}
        root={root}
        toggle={toggle}
        open={open}
        onOpen={(value) => {
          interact();
          setOpen(value);
        }}
        onRemove={remove}
        onPreview={setPreview}
        paused={!running}
        t={t}
      />
      {auto && (
        <div className="guide" ref={guide} data-arrived={(guided && phase === 2) || undefined}>
          <button
            type="button"
            tabIndex={-1}
            className="guide-file"
            aria-label={t("stage.add", { file: photos[1].name })}
            onPointerDown={catchFile}
            onPointerMove={follow}
            onPointerUp={releaseFile}
            onPointerCancel={releaseFile}
            onLostPointerCapture={releaseFile}
            onClick={(event) => {
              if (!event.detail) place(photos[1], event.currentTarget);
            }}
          >
            <img alt="" src={photos[1].url} draggable="false" />
            <span>{photos[1].name}</span>
            <svg
              className="file-pointer"
              viewBox="0 0 32 36"
              fill="#111"
              stroke="white"
              strokeWidth="2"
              strokeLinejoin="round"
            >
              <path d="M5 2V28L12 22L17 33L22 30.5L17 20H26Z" />
            </svg>
          </button>
        </div>
      )}
      <div className="sample-photos" role="group" aria-label={t("ui.desktop")}>
        {photos.map((file) => (
          <Photo
            key={file.name}
            file={file}
            t={t}
            shelf={root}
            staged={contents.includes(file)}
            muted={!running}
            onBegin={interact}
            onStage={place}
            setReady={setReady}
          />
        ))}
      </div>
      <p className="stage-invite" role="status">
        {message ? t(message.key, { file: message.file }) : t("stage.invite")}
      </p>
      <div className="stage-controls">
        {!auto && (
          <RippleButton type="button" className="glass-button" onClick={reset} aria-label={t("stage.reset")}>
            <ds-glass kind="stage" aria-hidden="true" />
            <Glyph name="reset" />
            <RippleButtonRipples color="#fff3" />
          </RippleButton>
        )}
        {auto && !reduced && (
          <RippleButton
            type="button"
            className="glass-button"
            data-animation-toggle=""
            onClick={() => setPaused((value) => !value)}
            aria-label={t(paused ? "stage.show" : "stage.stop")}
          >
            <ds-glass kind="stage" aria-hidden="true" />
            <Glyph name={paused ? "play" : "pause"} />
            <RippleButtonRipples color="#fff3" />
          </RippleButton>
        )}
      </div>
      {preview && <Lightbox initial={preview} files={files} t={t} close={() => setPreview(null)} />}
    </MotionConfig>
  );
}
createRoot(player).render(<Playground />);
