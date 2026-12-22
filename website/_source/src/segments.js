// All segmented choices remain real buttons. The lens previews a gesture,
// while the existing click handlers own the selection and the page content.
const chosen = '[aria-selected="true"],[aria-checked="true"]';
const clamp = (v, min, max) => Math.max(min, Math.min(max, v));
function cells(buttons) {
  return buttons.map(button => {
    const r = button.getBoundingClientRect();
    return { button, x: r.left + r.width / 2, y: r.top + r.height / 2, w: r.width, h: r.height };
  });
}
function nearest(items, x, y) {
  // A point in the gap between options goes to the closest visible edge.
  const distance = item => Math.hypot(Math.max(0, Math.abs(x - item.x) - item.w / 2),
    Math.max(0, Math.abs(y - item.y) - item.h / 2));
  return items.reduce((best, item) => distance(item) < distance(best) ? item : best);
}

export function mountSegments(group, motion) {
  const document = group.ownerDocument;
  const window = document.defaultView;
  const { AbortController, ResizeObserver, MutationObserver } = window;
  const options = [...group.querySelectorAll('button[role=tab],button[role=radio]')];
  const checked = () => options.find(button => button.matches(chosen));
  const marker = document.createElement('i');
  marker.className = 'selection-marker';
  marker.setAttribute('aria-hidden', 'true');
  marker.setAttribute('data-glass-highlight', '');
  checked().append(marker);
  group.setAttribute('data-glide', '');

  let gesture;
  let suppressClick = false;
  let columns = options.length;
  function layout() {
    const row = options.findIndex(button => button.offsetTop > options[0].offsetTop + 1);
    columns = row < 0 ? options.length : row;
    group.toggleAttribute('data-grid', row > 0);
  }
  new ResizeObserver(layout).observe(group);
  const stopAnimation = () => marker.getAnimations().forEach(animation => animation.cancel());
  // The upstream spring advances in small time steps. Don't let missed GPU
  // frames hold an already committed choice open indefinitely.
  let landing;
  function settle() {
    clearTimeout(landing);
    const lens = group.segmentLens;
    if (lens) landing = setTimeout(() => {
      if (!gesture && lens === group.segmentLens) lens.settle();
    }, 540);
  }
  function sync() {
    const next = checked();
    if (!next || marker.parentElement === next) return;
    options.forEach(button => { button.tabIndex = button === next ? 0 : -1; });
    const animate = !motion.matches && !group.segmentLens && !gesture;
    const from = animate && marker.getBoundingClientRect();
    stopAnimation();
    next.append(marker);
    // Update the lens before the next paint. Nothing needs to wait for a
    // second React render or an animation callback to change the selection.
    group.segmentLens?.select();
    settle();
    if (!from?.width) return;
    const to = marker.getBoundingClientRect();
    if (!to.width || !to.height) return;
    const dx = from.left - to.left;
    const dy = from.top - to.top;
    marker.animate([
      { transform: `translate(${dx}px,${dy}px) scale(${from.width / to.width},${from.height / to.height})` },
      { transform: 'none' }
    ], { duration: 220, easing: 'cubic-bezier(.2,.8,.2,1)' });
  }
  new MutationObserver(sync).observe(group, { subtree: true, attributeFilter: ['aria-selected','aria-checked'] });
  motion.addEventListener('change', stopAnimation);

  // A single, movable HTML highlight also works when WebGL is absent, slow
  // to initialise or lost during a drag. Reduced motion tracks by whole cell.
  function preview(items, x, y) {
    const origin = items.find(item => item.button === marker.parentElement);
    const to = nearest(items, x, y);
    const cx = motion.matches ? to.x : clamp(x, items[0].x, items[columns - 1].x);
    const cy = motion.matches ? to.y : clamp(y, items[0].y, items.at(-1).y);
    group.setAttribute('data-preview', '');
    marker.style.transform = `translate(${cx - origin.x}px,${cy - origin.y}px) scale(${to.w / origin.w},${to.h / origin.h})`;
  }

  function move(event) {
    if (event.pointerId !== gesture?.id) return;
    const {clientX: x, clientY: y} = event;
    const dx = x - gesture.x, dy = y - gesture.y;
    if (!gesture.drag && Math.max(Math.abs(dx), Math.abs(dy)) < 4) return;
    gesture.drag = true;
    if (gesture.lens && gesture.lens === group.segmentLens) gesture.lens.move(event);
    else preview(gesture.items, x, y);
  }
  function end(event) {
    if (!gesture || (event?.pointerId !== undefined && event.pointerId !== gesture.id)) return;
    const {button, id, drag, lens, abort} = gesture;
    abort.abort();
    if (button.hasPointerCapture(id)) button.releasePointerCapture(id);
    const r = group.getBoundingClientRect();
    const inside = event?.type === 'pointerup' && event.clientX >= r.left && event.clientX <= r.right &&
      event.clientY >= r.top && event.clientY <= r.bottom;
    const target = inside && nearest(cells(options), event.clientX, event.clientY).button;
    if (lens && lens === group.segmentLens) lens.end(!inside);
    // A tap after a swipe may not generate a compatibility click. Commit
    // touch on release and discard any late click for that same gesture.
    suppressClick = !inside || drag || target !== button || event.pointerType === 'touch';
    if (inside && suppressClick && !target.disabled) {
      if (!target.matches(chosen)) target.click();
      if (group.contains(document.activeElement)) target.focus({ preventScroll: true });
      sync();
    }
    marker.style.removeProperty('transform');
    group.removeAttribute('data-preview');
    group.removeAttribute('data-scrubbing');
    gesture = null;
    settle();
  }
  function cancel() { end(); }
  group.addEventListener('pointerdown', event => {
    if (event.button !== 0 || !event.isPrimary || gesture) return;
    suppressClick = false;
    const button = event.target.closest('button');
    if (!options.includes(button) || button.disabled) return;
    layout();
    stopAnimation();
    clearTimeout(landing);
    const abort = new AbortController();
    const {signal} = abort;
    const lens = group.segmentLens;
    group.setAttribute('data-scrubbing', '');
    gesture = {
      id: event.pointerId, x: event.clientX, y: event.clientY, button, abort,
      items: cells(options), drag: false, lens: lens?.start(event) ? lens : null
    };
    if (event.isTrusted) button.setPointerCapture(event.pointerId);
    window.addEventListener('pointermove', move, {signal, passive: true});
    window.addEventListener('pointerup', end, {signal});
    window.addEventListener('pointercancel', end, {signal});
    button.addEventListener('lostpointercapture', end, {signal});
    window.addEventListener('blur', cancel, {signal});
    window.addEventListener('pagehide', cancel, {signal});
    window.addEventListener('keydown', event => { if (event.key === 'Escape') cancel(); }, {capture:true, signal});
    window.addEventListener('dropspace-language-change', cancel, {signal});
  });
  group.addEventListener('click', event => {
    if (!suppressClick || event.detail === 0) return;
    event.preventDefault();
    event.stopImmediatePropagation();
  }, true);
  group.addEventListener('keydown', event => {
    const i = options.indexOf(event.target);
    if (i === -1 || event.altKey || event.ctrlKey || event.metaKey) return;
    const radio = group.getAttribute('role') === 'radiogroup';
    const n = options.length;
    const rows = columns < n;
    let next;
    switch (event.key) {
      case 'Home': next = 0; break;
      case 'End': next = n - 1; break;
      case 'ArrowRight': next = i + 1; break;
      case 'ArrowLeft': next = i - 1; break;
      case 'ArrowUp': if (!radio && !rows) return; next = i - (rows ? columns : 1); break;
      case 'ArrowDown': if (!radio && !rows) return; next = i + (rows ? columns : 1); break;
      default: return;
    }
    event.preventDefault();
    cancel();
    const target = options[radio ? (next + n) % n : clamp(next, 0, n - 1)];
    target.focus();
    if (target !== checked()) target.click();
  });
}
