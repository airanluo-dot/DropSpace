// A single distance curve drives the four optical planes. Its slope is
// zero at both ends. Reversing direction retraces the very same values,
// without a timer or momentum that could lag behind the actual scroll.
export function navigationProgress(offset, extent, rowHeight) {
  if (extent <= 0) return { glass: 0, veil: 0 };
  const distance = Math.max(44, Math.min(72, rowHeight - 8));
  const y = Math.max(0, Math.min(extent, offset));
  const ease = pixels => {
    const t = Math.min(1, pixels / distance);
    return t * t * (3 - 2 * t);
  };
  const revealed = ease(y);
  const remaining = ease(extent - y);
  return {
    glass: Math.min(revealed, remaining),
    // Legibility at the foot of a list belongs to the controls alone.
    veil: revealed * (1 - remaining)
  };
}

function mountHeaderMaterial(header, navigation, reduced) {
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
  let pending = false;
  let lastGlass, lastVeil;
  let lastY = scrollY, lastTime = 0, settle;
  const apply = () => {
    const cover = dark?.getBoundingClientRect();
    const edge = header.offsetHeight;
    const night = cover && cover.bottom > edge * 0.55;
    const page = document.scrollingElement || document.documentElement;
    const extent = page.scrollHeight - page.clientHeight;
    const { glass, veil } = navigationProgress(scrollY, extent, navigation.offsetHeight);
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
    header.toggleAttribute("data-end", extent > 0 && scrollY >= extent);
    if (header.hasAttribute("data-dark") !== Boolean(night)) {
      header.toggleAttribute("data-dark", Boolean(night));
      for (const theme of themes) theme.content = night ? "#040405" : theme.dataset.surface;
    }
    pending = false;
  };
  const onScroll = (event) => {
    // Coasting pauses the decorative beam. The optical controls continue
    // sampling their backdrop throughout the scroll.
    if (event?.type === "scroll") {
      const distance = Math.abs(scrollY - lastY);
      const elapsed = event.timeStamp - lastTime;
      if (distance && (settle || distance > 28 || (elapsed > 36 && elapsed < 150))) {
        if (!settle) header.setAttribute("data-coasting", "");
        clearTimeout(settle);
        settle = setTimeout(() => {
          header.removeAttribute("data-coasting");
          settle = undefined;
        }, 130);
      }
      lastTime = event.timeStamp;
      lastY = scrollY;
    }
    if (!pending) requestAnimationFrame(apply);
    pending = true;
  };
  apply();
  addEventListener("scroll", onScroll, { passive: true });
  addEventListener("pageshow", onScroll);
  addEventListener("resize", onScroll);
  addEventListener("dropspace-language-change", onScroll);
  addEventListener("hashchange", () => {
    if (reduced.matches) apply();
  });
  if (window.ResizeObserver) {
    const layout = new ResizeObserver(onScroll);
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
