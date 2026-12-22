// These enhancements use the same static content as the no-script view.
const motion = matchMedia("(prefers-reduced-motion: reduce)");
const t = window.DropSpaceI18n.t;
function walkthrough(trigger) {
  if (!window.HTMLDialogElement) return;
  // One persistent player. Reparenting video while it is fetching can cause
  // WebKit to abort the request when a sheet opens or closes.
  const video = document.createElement("video");
  video.controls = true;
  video.muted = true;
  video.defaultMuted = true;
  video.playsInline = true;
  // There are no source elements until the visitor asks to watch.
  video.preload = "auto";
  const dialog = document.createElement("dialog");
  const labels = document.querySelector("[data-film-caption]").content.cloneNode(true);
  const cuts = [...labels.querySelectorAll(".film-caption span")];
  function updateChapter() {
    const index = video.currentTime < 1.75 ? 0 : video.currentTime < 4.45 ? 1 : 2;
    for (const [i, cut] of cuts.entries()) cut.toggleAttribute("data-active", i === index);
  }
  video.addEventListener("timeupdate", updateChapter);
  // Some WebKit media backends enter waiting just after the first frame
  // despite having enough buffered data. Resume once only if the playback
  // clock really stopped, and never undo an explicit pause, seek or close.
  let retry,
    resumed = false;
  const play = () =>
    video.play().catch(() => {
      // The browser's native controls remain available if autoplay is restricted.
    });
  video.addEventListener("waiting", () => {
    const position = video.currentTime;
    if (resumed || position <= 0 || position > 0.35) return;
    clearTimeout(retry);
    retry = setTimeout(() => {
      if (
        !dialog.open ||
        document.hidden ||
        video.paused ||
        video.seeking ||
        video.readyState > 2 ||
        Math.abs(video.currentTime - position) > 0.015
      )
        return;
      for (let i = 0; i < video.buffered.length; i++) {
        if (video.buffered.start(i) > position || video.buffered.end(i) < position + 1) continue;
        resumed = true;
        video.pause();
        void play();
        break;
      }
    }, 320);
  });
  video.addEventListener("pause", () => clearTimeout(retry));
  const close = document.querySelector("[data-close-template]").content.firstElementChild.cloneNode(true);
  dialog.className = "demo-dialog";
  dialog.append(video, labels, close);
  document.body.append(dialog);
  const translate = () => {
    dialog.querySelectorAll("[data-i18n]").forEach((node) => {
      node.textContent = t(node.dataset.i18n);
    });
    close.setAttribute("aria-label", t("media.close"));
    dialog.setAttribute("aria-label", trigger.textContent.trim());
    video.setAttribute("aria-label", t("ui.drop.a.file.at.the.top"));
  };
  translate();
  addEventListener("dropspace-language-change", translate);
  trigger.setAttribute("aria-haspopup", "dialog");
  trigger.addEventListener("click", (event) => {
    if (event.metaKey || event.ctrlKey || event.altKey || event.shiftKey) return;
    event.preventDefault();
    resumed = false;
    dialog.showModal();
    close.focus({ preventScroll: true });
    if (!video.firstElementChild) {
      video.poster = trigger.dataset.poster;
      const compact = matchMedia("(max-width: 640px)").matches || navigator.connection?.saveData;
      for (const [type, url] of [
        ["video/mp4", compact ? trigger.dataset.mobile : trigger.href],
        ["video/webm", trigger.dataset.webm]
      ]) {
        const source = document.createElement("source");
        source.type = type;
        source.src = url;
        video.append(source);
      }
    } else if (video.readyState > 0) {
      video.currentTime = 0;
    }
    updateChapter();
    document.querySelectorAll("audio").forEach((track) => track.pause());
    void play();
  });
  close.addEventListener("click", () => dialog.close());
  dialog.addEventListener("click", (event) => {
    if (event.target === dialog) dialog.close();
  });
  dialog.addEventListener("close", () => {
    clearTimeout(retry);
    video.pause();
    trigger.focus({ preventScroll: true });
  });
  document.addEventListener("visibilitychange", () => {
    if (document.hidden) video.pause();
  });
}

// Separate depth planes, adapted from Aceternity's 3D Card. Measure the
// stationary parent instead of the tilted window to avoid pointer feedback.
function fileStory(flow) {
  const depth = flow.querySelector(".explorer-depth");
  const chip = flow.querySelector(".reference-card");
  const rows = [...flow.querySelectorAll(".explorer-row")];
  flow.setAttribute("role", "group");
  flow.querySelector(".files").dataset.choose = "";
  const choose = (row) => {
    if (row.getAttribute("aria-pressed") === "true") return;
    for (const item of rows) item.setAttribute("aria-pressed", String(item === row));
    chip.querySelector(".file-type").replaceWith(row.querySelector(".file-type").cloneNode(true));
    chip.querySelector("strong").textContent = row.children[1].textContent;
    if (motion.matches) return;
    const from = row.getBoundingClientRect(),
      to = chip.getBoundingClientRect();
    const y = from.top - to.top;
    const x = from.left + from.width * 0.5 - to.left - to.width * 0.5;
    chip.getAnimations().forEach((animation) => animation.cancel());
    chip.animate(
      [
        { translate: x + "px " + y + "px", opacity: 0, scale: 0.88, rotate: "5deg" },
        { opacity: 1, offset: 0.42 },
        { translate: "0 0", opacity: 1, scale: 1, rotate: "0deg" }
      ],
      { duration: 540, easing: "cubic-bezier(.22,.85,.18,1)" }
    );
  };
  for (const [index, row] of rows.entries()) {
    row.tabIndex = 0;
    row.setAttribute("role", "button");
    row.setAttribute("aria-pressed", String(!index));
    row.addEventListener("click", () => choose(row));
    row.addEventListener("keydown", (event) => {
      if (!["Enter", " "].includes(event.key)) return;
      event.preventDefault();
      choose(row);
    });
  }
  const clear = () => {
    depth.style.removeProperty("--pitch");
    depth.style.removeProperty("--yaw");
  };
  flow.addEventListener(
    "pointermove",
    (event) => {
      if (event.pointerType !== "mouse" || motion.matches) return;
      const { left, top, width, height } = flow.getBoundingClientRect();
      const x = (event.clientX - left - width / 2) / 48;
      const y = (event.clientY - top - height / 2) / 48;
      depth.style.setProperty("--pitch", 4 - y + "deg");
      depth.style.setProperty("--yaw", x - 2 + "deg");
    },
    { passive: true }
  );
  flow.addEventListener("pointerleave", clear);
  motion.addEventListener("change", clear);
}

// Announce a change once, near the control that made it. Making the whole
// list live would re-read sample clipboard contents when scrolling or tabbing.
function announcement(container) {
  const status = document.createElement("span");
  status.className = "spoken-feedback";
  status.setAttribute("role", "status");
  container.after(status);
  return value => {
    if (status.textContent !== value) status.textContent = value;
  };
}

function widgetStory(board) {
  const tiles = Array.from(board.children);
  const say = announcement(board);
  const help = document.createElement("span");
  help.className = "spoken-feedback";
  help.id = "widget-instructions";
  board.after(help);
  board.setAttribute("aria-describedby", help.id);
  let pair = null,
    drag = null,
    didDrag = false;
  board.setAttribute("role", "group");
  const calendar = board.querySelector(".widget-calendar");
  const label = calendar.querySelector("strong");
  const month = calendar.lastElementChild;
  const clock = board.querySelector(".widget-clock strong");
  function describeWidgets() {
    help.textContent = t("widget.instructions");
    board.setAttribute("aria-label", t("ui.widgets"));
  }
  describeWidgets();
  addEventListener("dropspace-language-change", describeWidgets);
  function updateClock() {
    const now = new Date();
    const locale = document.documentElement.lang;
    const day = new Intl.DateTimeFormat(locale, { month: "short", day: "numeric" });
    label.textContent = day.format(now);
    month.hidden = true;
    clock.textContent = new Intl.DateTimeFormat(locale, {
      hour: "2-digit",
      minute: "2-digit",
      hourCycle: "h23"
    }).format(now);
  }
  updateClock();
  addEventListener("dropspace-language-change", updateClock);
  let clockTimer;
  new IntersectionObserver(([entry]) => {
    clearInterval(clockTimer);
    if (entry.isIntersecting) {
      updateClock();
      clockTimer = setInterval(updateClock, 15000);
    }
  }).observe(clock);
  const select = (focus) => {
    pair = focus;
    if (focus) say("");
    tiles.forEach((tile) => tile.setAttribute("aria-pressed", String(tile === pair)));
  };
  const swap = (a, b) => {
    select(null);
    if (!a || !b || a === b) return;
    const from = [a, b].map((tile) => tile.getBoundingClientRect());
    const spacer = document.createComment("");
    a.replaceWith(spacer);
    b.replaceWith(a);
    spacer.replaceWith(b);
    const label = tile => tile.querySelector("[data-i18n]").textContent;
    say(t("widget.swapped", { first: label(a), second: label(b) }));
    if (motion.matches) return;
    for (const [index, tile] of [a, b].entries()) {
      const to = tile.getBoundingClientRect();
      tile.animate(
        [{ translate: from[index].x - to.x + "px " + (from[index].y - to.y) + "px" }, { translate: "none" }],
        { duration: 320, easing: "cubic-bezier(.26,.81,.23,1)" }
      );
    }
  };
  const click = (tile) => {
    if (pair) {
      swap(pair, tile);
      tile.focus({ preventScroll: true });
    } else select(tile);
  };
  const end = (event) => {
    if (!drag || drag.id !== event.pointerId) return;
    const { from, over } = drag;
    drag = null;
    from.style.removeProperty("transform");
    delete from.dataset.lifted;
    if (over) delete over.dataset.target;
    if (didDrag && event.type === "pointerup") swap(from, over);
  };
  board.addEventListener("pointermove", (event) => {
    if (!drag || drag.id !== event.pointerId) return;
    const dx = event.clientX - drag.x,
      dy = event.clientY - drag.y;
    if (Math.hypot(dx, dy) < 6 && !didDrag) return;
    didDrag = true;
    drag.from.dataset.lifted = "";
    drag.from.style.transform = `translate3d(${dx}px,${dy}px,0)`;
    const over = document.elementFromPoint(event.clientX, event.clientY)?.closest(".widget-tile");
    if (drag.over === over) return;
    if (drag.over) delete drag.over.dataset.target;
    drag.over = over;
    if (over) over.dataset.target = "";
  });
  for (const type of ["pointerup", "pointercancel", "lostpointercapture"]) board.addEventListener(type, end);
  for (const tile of tiles) {
    tile.setAttribute("role", "button");
    tile.setAttribute("aria-pressed", "false");
    tile.tabIndex = 0;
    tile.addEventListener("pointerdown", (event) => {
      if (!event.isPrimary || event.button) return;
      didDrag = false;
      drag = { from: tile, id: event.pointerId, x: event.clientX, y: event.clientY };
      tile.setPointerCapture(event.pointerId);
    });
    tile.addEventListener("keydown", (event) => {
      if (event.key === "Escape") select(null);
      if (!["Enter", " "].includes(event.key)) return;
      event.preventDefault();
      click(tile);
    });
    tile.addEventListener("click", (event) => {
      if (event.detail && didDrag) return;
      click(tile);
    });
  }
}

function pinStory(preview) {
  const filters = [...preview.querySelectorAll("[data-filter]")];
  const rows = [...preview.querySelectorAll("[data-kind]")];
  const empty = preview.querySelector("[data-empty-clip]");
  const say = announcement(preview.querySelector("#clipboard-items"));
  const report = () => say(t("results.count", { shown: rows.filter(row => !row.hidden).length, total: rows.length }));
  const pin = preview.querySelector("[data-pinned] > svg");
  pin.remove();
  const refresh = () => {
    const active = filters.find((button) => button.ariaChecked === "true");
    const kind = active.dataset.filter;
    for (const row of rows) {
      const pinned = row.hasAttribute("data-pinned");
      const control = row.querySelector(".pin");
      const title = row.querySelector("strong").textContent;
      control.ariaPressed = String(pinned);
      control.setAttribute("aria-label", t(pinned ? "clip.unpin" : "clip.pin", { item: title }));
      row.hidden = kind === "pinned" ? !pinned : kind !== "all" && row.dataset.kind !== kind;
      if (row.hidden && control === document.activeElement) active.focus({ preventScroll: true });
    }
    empty.hidden = rows.some((row) => !row.hidden);
  };
  for (const row of rows) {
    const button = document.createElement("button");
    button.type = "button";
    button.className = "pin";
    button.append(pin.cloneNode(true));
    button.addEventListener("click", () => {
      row.toggleAttribute("data-pinned");
      refresh();
      if (row.hidden) report();
      if (!motion.matches && !row.hidden)
        button.firstElementChild.animate([{ scale: 1 }, { scale: 1.24, offset: 0.36 }, { scale: 1 }], {
          duration: 300,
          easing: "ease-out"
        });
    });
    row.append(button);
  }
  for (const filter of filters)
    filter.addEventListener("click", () => {
      filters.forEach((button) => (button.ariaChecked = String(filter === button)));
      refresh();
      report();
    });
  addEventListener("dropspace-language-change", refresh);
  refresh();
  preview.dataset.interactive = "";
}

function historySearch(toolbar) {
  const entries = Array.from(document.querySelectorAll("[data-release-entries] article"));
  const search = toolbar.querySelector("input");
  const filters = toolbar.querySelectorAll("[data-channel-choice]");
  const empty = document.querySelector("[data-history-empty]");
  const say = announcement(toolbar);
  let pending;
  let channel = "all";
  let index;
  const norm = (value) => value.toLocaleLowerCase(document.documentElement.lang).normalize("NFKC");
  function match() {
    const terms = norm(search.value).trim().split(/\s+/);
    let shown = 0;
    entries.forEach((entry, i) => {
      entry.hidden =
        !(channel === "all" || entry.dataset.channel === channel) ||
        !terms.every((term) => index[i].includes(term));
      if (!entry.hidden) shown++;
    });
    empty.hidden = shown !== 0;
    clearTimeout(pending);
    if (toolbar.contains(document.activeElement) && shown)
      pending = setTimeout(() => say(t("results.count", { shown, total: entries.length })), 300);
    else say("");
  }
  const reindex = () => {
    index = entries.map((entry) => norm(entry.textContent + " " + entry.querySelector("time").dateTime));
    match();
  };
  function select(next) {
    channel = next;
    for (const filter of filters) filter.ariaChecked = String(filter.dataset.channelChoice === next);
    match();
  }
  toolbar.hidden = false;
  for (const filter of filters) filter.addEventListener("click", () => select(filter.dataset.channelChoice));
  search.addEventListener("input", match);
  search.addEventListener("keydown", event => {
    if (event.key !== "Escape" || event.isComposing || !search.value) return;
    event.preventDefault();
    search.value = "";
    match();
  });
  empty.querySelector("button").addEventListener("click", () => {
    search.value = "";
    select("all");
    search.focus({ preventScroll: true });
  });
  reindex();
  addEventListener("dropspace-language-change", reindex);
  addEventListener("pageshow", match);
}

export function mountStories() {
  document.querySelectorAll("[data-walkthrough]").forEach(walkthrough);
  document.querySelectorAll(".reference-flow").forEach(fileStory);
  document.querySelectorAll(".widget-board").forEach(widgetStory);
  document.querySelectorAll("[data-clipboard-preview]").forEach(pinStory);
  document.querySelectorAll("[data-history-tools]").forEach(historySearch);
}
