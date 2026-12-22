// Adapted to DropSpace's three sizes from Cult UI's Dynamic Island (d71b142),
// using the same spring and preserving focus on the persistent header button.
// The keyed transition is Motion Primitives' TransitionPanel (120f64f).
// MIT notices for both components are in ../assets/credits.txt.
import { AnimatePresence, motion, useReducedMotion } from "motion/react";
import { RippleButton, RippleButtonRipples } from "@animate-ui/react/primitives/buttons/ripple";

const presets = {
  compact: { width: 330, height: 68, borderRadius: 34 },
  ready: { width: 352, height: 82, borderRadius: 36 },
  open: { width: 402, height: "auto", borderRadius: 30 }
};
const spring = { type: "spring", stiffness: 400, damping: 30 };

function TransitionPanel({ activeIndex, children, still }) {
  return (
    <span className="shelf-status" aria-hidden="true">
      <AnimatePresence initial={false} mode="sync">
        <motion.span
          key={activeIndex}
          variants={{
            enter: { opacity: 0, y: still ? 0 : 7 },
            center: { opacity: 1, y: 0 },
            exit: { opacity: 0, display: "none", transition: { duration: 0 } }
          }}
          initial="enter"
          animate="center"
          exit="exit"
          transition={{ duration: still ? 0 : 0.19, ease: "easeOut" }}
        >
          {children[activeIndex]}
        </motion.span>
      </AnimatePresence>
    </span>
  );
}

export function Glyph({ name }) {
  const paths = {
    plus: "M12 5v14M5 12h14",
    minus: "M5 12h14",
    close: "m6 6 12 12M18 6 6 18",
    tick: "m4.5 12.5 5 5L20 7",
    reset: "M3 10a9 9 0 1 1 2.1 8M3 4v6h6",
    pause: "M8 5v14M16 5v14",
    play: "M6 4v16l13-8z",
    folder: "M3 7V5a1 1 0 0 1 1-1h6l3 3h7q1 0 1 1v10q0 2-2 2H5q-2 0-2-2V7ZM3 9h18"
  };
  return (
    <svg className="icon" viewBox="0 0 24 24" aria-hidden="true">
      <path
        d={paths[name]}
        strokeWidth={name === "pause" ? 3.6 : 1.8}
        fill={name === "play" ? "currentColor" : "none"}
      />
    </svg>
  );
}

export function Island({ root, toggle, files, onOpen, onRemove, onPreview, open, ready, paused, t }) {
  const reduce = useReducedMotion();
  const state = open ? "open" : ready ? "ready" : "compact";
  const dimensions = presets[state];
  return (
    <div className="shelf-anchor">
      <motion.div
        ref={root}
        className="drop-shelf"
        data-state={state}
        data-beam="drop"
        data-active={ready || open ? "" : undefined}
        data-paused={paused || reduce ? "" : undefined}
        initial={false}
        animate={dimensions}
        transition={reduce ? { duration: 0 } : spring}
      >
        <ds-glass kind="shelf" aria-hidden="true" />
        <RippleButton
          ref={toggle}
          type="button"
          className="shelf-face"
          onClick={() => onOpen(!open)}
          aria-expanded={open}
          aria-controls="staged-photos"
          aria-label={`${t(ready && !open ? "ui.drop.ready" : "ui.temporary.space")} ${files.length} · ${t(open ? "stage.close" : "stage.contents")}`}
          tapScale={0.987}
        >
          <span className="photo-stack" aria-hidden="true">
            {files.length ? (
              files.slice(-2).map((file, slot) => <img alt="" draggable="false" src={file.url} key={slot} />)
            ) : (
              <Glyph name="folder" />
            )}
          </span>
          <TransitionPanel activeIndex={ready && !open ? 1 : 0} still={reduce}>
            {t("ui.temporary.space")}
            {t("ui.drop.ready")}
          </TransitionPanel>{" "}
          <span className="shelf-count" aria-hidden="true">
            {files.length}
          </span>
          <span className="shelf-toggle">
            <Glyph name="plus" />
          </span>
          <RippleButtonRipples color="#ffffff45" scale={32} />
        </RippleButton>
        <div className="shelf-list" id="staged-photos" hidden={!open}>
          {files.length === 0 && <p>{t("stage.empty")}</p>}
          {open &&
            files.map((file, index) => (
              <motion.div
                key={file.name}
                className="shelf-item"
                initial={false}
                animate={{ opacity: 1, y: 0 }}
                layout={reduce ? false : "position"}
                transition={spring}
              >
                <button
                  onClick={(event) => onPreview({ index, trigger: event.currentTarget })}
                  type="button"
                  aria-label={t("stage.photo", { file: file.name })}
                >
                  <img src={file.url} alt="" draggable="false" />
                  <span>{file.name}</span>
                </button>
                <button
                  className="shelf-remove"
                  type="button"
                  onClick={(event) => onRemove(file, event)}
                  aria-label={t("stage.remove", { file: file.name })}
                >
                  <Glyph name="minus" />
                </button>
              </motion.div>
            ))}
        </div>
        <div data-beam-bloom="" />
      </motion.div>
    </div>
  );
}
