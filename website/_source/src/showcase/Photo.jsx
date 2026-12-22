// DropSpace adaptation of Aceternity UI's 3D Card. The nested CardItem has
// its own depth inside the rotating body. Pointer capture is shared by mouse,
// pen and touch. No HTML5 file drops and no file-system access.
import { useRef } from "react";
import Magnet from "./Magnet.jsx";
import { Glyph } from "./Island.jsx";

function CardItem({ file }) {
  return <img src={file.url} alt="" draggable="false" className="photo-print" />;
}

export default function Photo({ file, staged, onStage, setReady, shelf, muted, onBegin, t }) {
  const gesture = useRef(null);
  const skipClick = useRef(false);
  const move = (event) => {
    const { clientX, clientY, currentTarget: button } = event;
    const motion = button.firstElementChild;
    if (!gesture.current) {
      if (muted || event.pointerType === "touch") return;
      const { left, top, width, height } = button.getBoundingClientRect();
      const x = (clientX - left - width / 2) / 12,
        y = (clientY - top - height / 2) / 12;
      motion.style.transform = `rotateY(${x}deg) rotateX(${-y}deg)`;
      return;
    }
    const state = gesture.current;
    if (state.id !== event.pointerId) return;
    const dx = clientX - state.x,
      dy = clientY - state.y;
    if (!state.moved && Math.hypot(dx, dy) < 6) return;
    state.moved = true;
    button.dataset.dragging = "";
    const target = shelf.current.getBoundingClientRect();
    const over =
      clientX >= target.left - 14 &&
      clientX <= target.right + 14 &&
      clientY >= target.top - 26 &&
      clientY <= target.bottom + 22;
    if (over !== state.over) {
      setReady(over);
      state.over = over;
    }
    motion.style.transform = `translate3d(${dx}px,${dy}px,0) rotate(${muted ? 0 : over ? 0 : -5}deg) scale(${over ? 0.67 : 1.06})`;
  };
  const end = (event) => {
    const state = gesture.current;
    if (state?.id !== event.pointerId) return;
    const button = event.currentTarget;
    gesture.current = null;
    if (button.hasPointerCapture(state.id)) button.releasePointerCapture(state.id);
    skipClick.current = state.moved;
    setReady(false);
    delete button.dataset.dragging;
    const face = button.firstElementChild;
    if (state.over && event.type === "pointerup") onStage(file, face);
    face.style.removeProperty("transform");
  };
  return (
    <Magnet
      disabled={muted}
      maxOffset={6}
      scale={1.025}
      wrapperClassName="magnetic-file"
      innerClassName="magnet-body"
    >
      <button
        type="button"
        className="photo-file"
        aria-pressed={staged}
        aria-label={t(staged ? "stage.remove" : "stage.add", { file: file.name })}
        onPointerDown={(event) => {
          if (!event.isPrimary || event.button !== 0) return;
          onBegin();
          skipClick.current = false;
          gesture.current = {
            x: event.clientX,
            y: event.clientY,
            id: event.pointerId,
            moved: false,
            over: false
          };
          event.currentTarget.setPointerCapture(event.pointerId);
        }}
        onPointerMove={move}
        onPointerLeave={(event) => {
          if (!gesture.current) event.currentTarget.firstElementChild.style.removeProperty("transform");
        }}
        onPointerUp={end}
        onPointerCancel={end}
        onLostPointerCapture={end}
        onClick={(event) => {
          if (event.detail && skipClick.current) return;
          onStage(file, event.currentTarget.firstElementChild, true);
        }}
      >
        <span className="photo-body">
          <CardItem file={file} />
          {staged && (
            <span className="photo-check">
              <Glyph name="tick" />
            </span>
          )}
          <span className="photo-name">{file.name}</span>
        </span>
      </button>
    </Magnet>
  );
}
