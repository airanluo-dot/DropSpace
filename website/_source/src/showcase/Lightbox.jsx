// A native modal owns focus, Escape, and the inert background. The transition
// uses the actual thumbnail rectangle, including the current screen zoom.
import { useLayoutEffect, useRef, useState } from "react";
import { AnimatePresence, motion, useReducedMotion } from "motion/react";
import { Glyph } from "./Island.jsx";

export function Lightbox({ initial, files, close, t }) {
  const dialog = useRef(null);
  const picture = useRef(null);
  const swipe = useRef(null);
  const closing = useRef(false);
  const reduced = useReducedMotion();
  const [index, setIndex] = useState(initial.index);
  const file = files[index];

  const zoomFrames = () => {
    const origin = initial.trigger.querySelector("img").getBoundingClientRect();
    const target = picture.current.getBoundingClientRect();
    const x = origin.x + origin.width / 2 - target.x - target.width / 2;
    const y = origin.y + origin.height / 2 - target.y - target.height / 2;
    return [
      { transform: `translate(${x}px,${y}px) scale(${origin.width / target.width})`, opacity: 0.35 },
      { transform: "none", opacity: 1 }
    ];
  };
  useLayoutEffect(() => {
    const box = dialog.current;
    box.showModal();
    box.querySelector(".viewer-close").focus({ preventScroll: true });
    if (!reduced)
      picture.current.animate(zoomFrames(), {
        duration: 420,
        easing: "cubic-bezier(.16,.8,.19,1)"
      });
    return () => {
      box.close();
      initial.trigger.focus({ preventScroll: true });
    };
  }, []);

  function dismiss() {
    if (closing.current) return;
    closing.current = true;
    if (reduced) {
      close();
      return;
    }
    const art = picture.current;
    art.getAnimations().forEach((effect) => effect.cancel());
    dialog.current.dataset.closing = "";
    const exit = art.animate(zoomFrames().reverse(), {
      duration: 225,
      easing: "cubic-bezier(.4,0,.74,.3)",
      fill: "forwards"
    });
    exit.onfinish = exit.oncancel = close;
  }
  function step(delta) {
    if (closing.current) return;
    setIndex((current) => (current + delta + files.length) % files.length);
  }
  function key(event) {
    if (event.key === "ArrowRight" || event.key === "ArrowLeft") {
      event.preventDefault();
      step(event.key === "ArrowRight" ? 1 : -1);
    }
  }
  return (
    <dialog
      className="photo-viewer"
      aria-label={t("ui.temporary.space")}
      ref={dialog}
      onCancel={(event) => {
        event.preventDefault();
        dismiss();
      }}
      onKeyDown={key}
      onClick={(event) => {
        if (event.target === dialog.current) dismiss();
      }}
    >
      <figure>
        <div
          className="photo-zoom"
          ref={picture}
          onTouchStart={(event) => {
            swipe.current = event.touches.length === 1 ? event.touches[0] : null;
          }}
          onTouchEnd={(event) => {
            if (!swipe.current || event.touches.length) return;
            const from = swipe.current;
            const dx = event.changedTouches[0].clientX - from.clientX;
            const dy = event.changedTouches[0].clientY - from.clientY;
            if (Math.abs(dx) > 45 && Math.abs(dx) > Math.abs(dy) * 1.35) step(dx < 0 ? 1 : -1);
            swipe.current = null;
          }}
        >
          <AnimatePresence initial={false}>
            <motion.div
              key={file.name}
              initial={{ opacity: 0 }}
              animate={{ opacity: 1 }}
              exit={{ opacity: 0 }}
              transition={{ duration: reduced ? 0 : 0.21 }}
            >
              <img src={file.url} alt="" aria-hidden="true" />
              <img src={file.full} width="1440" height="1080" alt={file.name} />
            </motion.div>
          </AnimatePresence>
        </div>
        <figcaption aria-live="polite">{file.name}</figcaption>
      </figure>
      {files.length > 1 && (
        <div className="viewer-strip" role="group" aria-label={t("ui.temporary.space")}>
          {files.map((item, i) => (
            <button
              key={item.name}
              type="button"
              aria-pressed={index === i}
              aria-label={t("stage.photo", { file: item.name })}
              onClick={() => setIndex(i)}
            >
              <img src={item.url} alt="" />
            </button>
          ))}
          <ds-glass kind="strip" aria-hidden="true" />
        </div>
      )}
      <button
        className="viewer-close"
        type="button"
        onPointerUp={(event) => {
          // Mobile browsers can suppress the next synthesized click after a swipe.
          const hit = document.elementFromPoint(event.clientX, event.clientY);
          if (event.pointerType === "touch" && event.currentTarget.contains(hit)) dismiss();
        }}
        onClick={dismiss}
        aria-label={t("media.close")}
      >
        <ds-glass key={file.name} kind="photo" aria-hidden="true" />
        <Glyph name="close" />
      </button>
    </dialog>
  );
}
