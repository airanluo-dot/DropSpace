// Small scroll samples track the finger exactly. A notched wheel may move
// more than a whole header in one event. Fill in just those missing samples,
// in distance space, without ever queuing a tween or altering page scroll.
export function stepDistance(from, to, elapsed) {
  if (from == null || from === to) return to;
  // A slow compositor can catch up without consuming the entire trip
  // at once. The lower bound keeps tiny wheel steps and touch in lockstep.
  const travel = Math.max(.07, Math.min(.27, elapsed / 120));
  if (Math.abs(to - from) <= travel) return to;
  return from + Math.sign(to - from) * travel;
}

// The optical curve has zero slope at both ends. The same curve runs
// backwards immediately on reversal, with no momentum or scroll timer.
export function navigationProgress(offset, extent, rowHeight, move = value => value) {
  if (extent <= 0) return { glass: 0, veil: 0 };
  const distance = Math.max(44, Math.min(72, rowHeight - 8));
  const y = Math.max(0, Math.min(extent, offset));
  const ease = t => t * t * (3 - 2 * t);
  const glass = ease(move(Math.min(1, y / distance, (extent - y) / distance)));
  return {
    glass,
    // Keep type legible as the two translucent surfaces cross. The local
    // label backing reaches strength before the glass fully recedes.
    veil: y > extent / 2 ? ease(Math.min(1, y / distance)) * (1 - glass ** 3) : 0
  };
}

export function mountHeaderMaterial(header, navigation, reduced) {
  const document = header.ownerDocument;
  const window = document.defaultView;
  const dark = document.querySelector(".hero, .mac-hero");
  // A keyboard user can tab back to a link that is partially covered.
  // Leave the normal scroll and pointer behaviour of every link intact.
  dark?.addEventListener("focusin", event => {
    const item = event.target;
    if (!item.matches(":focus-visible") || !item.closest(".hero-copy,.shelf-anchor")) return;
    const rect = item.getBoundingClientRect();
    if (rect.top < header.offsetHeight && rect.bottom > 0)
      item.scrollIntoView({ block: "center", behavior: "instant" });
  });
  const themes = document.querySelectorAll('meta[name="theme-color"][data-surface]');
  let boundary = -Infinity;
  function setTone() {
    const night = window.scrollY < boundary;
    if (header.hasAttribute("data-dark") === night) return;
    header.toggleAttribute("data-dark", night);
    for (const theme of themes) theme.content = night ? "#040405" : theme.dataset.surface;
  }
  function measureCover() {
    if (dark) boundary = dark.getBoundingClientRect().bottom + window.scrollY - header.offsetHeight * .55;
    setTone();
  }
  let frame = 0, lastTime = 0, position, lastGlass, lastVeil;
  const request = () => { if (!frame) frame = window.requestAnimationFrame(apply); };
  const apply = (time = 0) => {
    frame = 0;
    const page = document.scrollingElement || document.documentElement;
    const extent = page.scrollHeight - page.clientHeight;
    const { glass, veil } = navigationProgress(window.scrollY, extent, navigation.offsetHeight, target => {
      const elapsed = lastTime ? time - lastTime : 1000 / 60;
      position = reduced.matches ? target : stepDistance(position, target, elapsed);
      if (position !== target) request();
      return position;
    });
    // An idle gap between wheel ticks is never animation time.
    lastTime = frame ? time : 0;
    if (extent <= 0) position = undefined;
    if (glass !== lastGlass) {
      header.style.setProperty("--nav-glass", String(glass));
      header.toggleAttribute("data-scrolled", glass > 0);
      lastGlass = glass;
    }
    if (veil !== lastVeil) {
      header.style.setProperty("--nav-end-ink", String(veil));
      header.toggleAttribute("data-near-end", veil > 0);
      lastVeil = veil;
    }
    header.toggleAttribute("data-end", extent > 0 && window.scrollY >= extent);
  };
  const reflow = () => { measureCover(); request(); };
  measureCover();
  apply();
  // Set the new foreground before the engine's scroll repaint. The
  // boundary is layout-dependent but checking it costs no layout read.
  window.addEventListener("scroll", () => { setTone(); request(); }, { passive: true, capture: true });
  window.addEventListener("pageshow", event => { if (event.persisted) position = undefined; reflow(); });
  window.addEventListener("resize", reflow);
  window.addEventListener("dropspace-language-change", reflow);
  reduced.addEventListener("change", request);
  if (window.ResizeObserver) {
    const layout = new window.ResizeObserver(reflow);
    layout.observe(document.body);
    layout.observe(header);
    if (dark) layout.observe(dark);
  }
}

// Adapted from HOYOPRO public/navigation.mjs. Only Features has a second level.
export function mountNavigation(navigation, i18n) {
  const compact = matchMedia('(max-width:980px)');
  const reduced = matchMedia('(prefers-reduced-motion:reduce)');
  const finePointer = matchMedia('(hover:hover) and (pointer:fine)');
  const header = navigation.closest('.site-header');
  mountHeaderMaterial(header, navigation, reduced);
  const dialog = navigation.closest('.nav-container');
  const nav = navigation.querySelector('.nav-links');
  const menu = navigation.querySelector('[data-nav-toggle]');
  const flyout = navigation.querySelector('.nav-flyout');
  const inner = flyout.querySelector('.flyout-content');
  const back = navigation.querySelector('.nav-back');
  const drill = nav.querySelector('.nav-drill');
  const features = nav.querySelector('a[aria-controls="feature-menu"]');
  const curtain = document.querySelector('.nav-curtain');
  const brand = navigation.querySelector(".brand");
  const regions = document.querySelectorAll("main, .site-footer, .skip-link, .nav-actions");
  let expanded = false;
  let panel = false;
  let hoverTimer, motionTimer;
  let guardFocus = false;

  // Navigation is already localized in the shared header on both routes.
  for (const [list, name] of [
    [nav, '--items'],
    [inner, '--group-count']
  ]) {
    const items = list.querySelectorAll(list === nav ? '.nav-row' : 'a');
    list.style.setProperty(name, items.length);
    items.forEach((item, i) => item.style.setProperty('--i', i));
  }

  function cancelMotion() {
    clearTimeout(motionTimer);
    delete header.dataset.navMotion;
  }

  function transitionTo(direction) {
    cancelMotion();
    if (reduced.matches) return;
    header.dataset.navMotion = direction;
    motionTimer = setTimeout(cancelMotion, direction === 'enter' ? 650 : 410);
  }

  function moveFocus(el) {
    if (!el) return;
    guardFocus = true;
    el.focus({ preventScroll: true });
    guardFocus = false;
  }

  function measure() {
    const mobile = compact.matches;
    const opened = mobile ? expanded : panel;
    if (!opened) {
      header.style.setProperty('--flyout-height', '0px');
      return;
    }
    const viewportHeight = window.visualViewport?.height || window.innerHeight;
    const height = mobile ? Math.max(0, viewportHeight - header.offsetHeight) : inner.offsetHeight;
    const duration = Math.min(480, Math.max(240, (mobile ? viewportHeight : height) / 2));
    header.style.setProperty('--flyout-rate', (reduced.matches ? 0 : duration) + 'ms');
    header.style.setProperty('--flyout-height', height + 'px');
  }

  function setState() {
    const mobile = compact.matches;
    const opened = mobile ? expanded : panel;
    header.classList.toggle('menu-open', mobile && expanded);
    header.classList.toggle('sub-open', panel);
    curtain.classList.toggle('active', opened && !mobile);
    document.documentElement.classList.toggle('nav-locked', opened && mobile);
    nav.inert = mobile && (!expanded || panel);
    flyout.inert = !panel;
    back.inert = !mobile || !panel;
    brand.inert = mobile && panel;
    for (const region of regions) {
      if (region.inert !== expanded) region.inert = expanded;
    }
    drill.setAttribute('aria-expanded', String(panel));
    if (mobile) features.removeAttribute('aria-expanded');
    else features.setAttribute('aria-expanded', String(panel));
    menu.setAttribute('aria-expanded', String(mobile && expanded));
    menu.setAttribute(
      'aria-label',
      mobile && expanded ? i18n.t('nav.close') : navigation.getAttribute('aria-label')
    );
    if (mobile && expanded) {
      dialog.setAttribute('role', 'dialog');
      dialog.setAttribute('aria-modal', 'true');
      dialog.setAttribute('aria-label', navigation.getAttribute('aria-label'));
    } else {
      dialog.removeAttribute('role');
      dialog.removeAttribute('aria-modal');
      dialog.removeAttribute('aria-label');
    }
    measure();
  }

  function reset(restoreFocus = false) {
    clearTimeout(hoverTimer);
    cancelMotion();
    const previous = compact.matches ? menu : features;
    panel = false;
    expanded = false;
    setState();
    if (restoreFocus) moveFocus(previous);
  }

  function showSections(focusFirst = false) {
    if (compact.matches && !expanded) return;
    clearTimeout(hoverTimer);
    if (!panel) {
      transitionTo(compact.matches ? 'forward' : 'enter');
      panel = true;
      flyout.scrollTop = 0;
      setState();
    }
    if (focusFirst) moveFocus(inner.querySelector('a'));
  }

  function closeDrill() {
    transitionTo('back');
    panel = false;
    setState();
    moveFocus(drill);
  }

  menu.addEventListener('click', () => {
    if (expanded) {
      reset(true);
      return;
    }
    cancelMotion();
    menu.classList.add('was-open');
    expanded = true;
    panel = false;
    nav.scrollTop = 0;
    setState();
    moveFocus(features);
  });
  back.addEventListener('click', closeDrill);
  // A short right swipe mirrors Back on the phone submenu. Leave native
  // edge-navigation and every predominantly vertical gesture to the browser.
  let touchOrigin = null;
  flyout.addEventListener('touchstart', event => {
    const finger = event.touches[0];
    touchOrigin = compact.matches && panel && event.touches.length === 1 && finger.clientX > 28
      ? { x: finger.clientX, y: finger.clientY } : null;
  }, { passive: true });
  flyout.addEventListener('touchend', event => {
    if (!touchOrigin || !panel || event.touches.length) return;
    const finger = event.changedTouches[0];
    const dx = finger.clientX - touchOrigin.x;
    const dy = Math.abs(finger.clientY - touchOrigin.y);
    touchOrigin = null;
    if (dx > 75 && dx > dy * 2) closeDrill();
  }, { passive: true });
  features.addEventListener('pointerleave', () => clearTimeout(hoverTimer));

  nav.addEventListener('pointerover', e => {
    if (compact.matches || !finePointer.matches || e.pointerType === 'touch') return;
    const row = e.target.closest('.nav-row');
    if (!row || row.contains(e.relatedTarget)) return;
    clearTimeout(hoverTimer);
    if (row.contains(features)) hoverTimer = setTimeout(() => showSections(), 120);
    else if (panel) reset();
  });
  for (const region of navigation.querySelectorAll('.brand, .nav-actions')) {
    region.addEventListener('pointerenter', () => {
      if (!compact.matches) reset();
    });
  }
  document.addEventListener('focusin', e => {
    if (compact.matches || guardFocus) return;
    if (e.target === features && features.matches(':focus-visible')) showSections();
    else if (panel && e.target !== features && !flyout.contains(e.target)) reset();
  });
  drill.addEventListener('click', () => showSections(true));
  header.addEventListener('click', e => {
    if (e.target.closest('a[href]') && !e.ctrlKey && !e.metaKey && !e.shiftKey && !e.altKey) reset();
  });
  header.addEventListener('pointerleave', e => {
    if (compact.matches || e.pointerType === 'touch') return;
    clearTimeout(hoverTimer);
    if (!inner.contains(document.activeElement)) reset();
  });
  curtain.addEventListener('click', () => reset());
  header.addEventListener('keydown', e => {
    if (e.key === 'ArrowDown' && e.target === features) {
      e.preventDefault();
      showSections(true);
    }
  });
  document.addEventListener('keydown', e => {
    if (!(panel || expanded)) return;
    if (e.key === 'Escape') {
      e.preventDefault();
      reset(true);
      return;
    }
    if (e.key !== 'Tab' || !compact.matches || !expanded) return;
    const stops = [...header.querySelectorAll('a[href],button')].filter(
      el => !el.closest('[inert]') && el.offsetWidth > 0 && getComputedStyle(el).visibility !== 'hidden'
    );
    const first = stops[0],
      last = stops.at(-1);
    if (e.shiftKey && document.activeElement === first) {
      e.preventDefault();
      moveFocus(last);
    }
    if (!e.shiftKey && document.activeElement === last) {
      e.preventDefault();
      moveFocus(first);
    }
  });
  compact.addEventListener('change', () => reset());
  reduced.addEventListener('change', () => {
    cancelMotion();
    setState();
  });
  const resize = () => {
    if (expanded || panel) measure();
  };
  window.addEventListener('resize', resize);
  window.visualViewport?.addEventListener('resize', resize);
  window.addEventListener('dropspace-language-change', setState);
  window.addEventListener('pagehide', () => reset());
  navigation.setAttribute('data-interactive', '');
  setState();
}
