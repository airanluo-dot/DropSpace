import { compareReleaseVersions, releaseJson, watchReleases } from "./release-client.js";

export function suggestedPlatform(navigatorLike) {
  const platform = navigatorLike.userAgentData?.platform || navigatorLike.platform || "";
  if (/mac/i.test(platform) && (navigatorLike.maxTouchPoints || 0) <= 1) return "macos";
  if (/win/i.test(platform)) return "windows";
  return null;
}

const escapeHtml = (value = "") => String(value).replaceAll("&", "&amp;").replaceAll("<", "&lt;")
  .replaceAll(">", "&gt;").replaceAll('"', "&quot;").replaceAll("'", "&#39;");
const macPrefix = "https://github.com/airanluo-dot/DropSpace/releases/";
const macNames = { installer: "DropSpace-macOS-arm64.dmg", archive: "DropSpace-macOS-arm64.zip" };
function compareMacTags(left, right) {
  return compareReleaseVersions(left.slice(6), right.slice(6));
}

// The first public beta predates the current installer and remains available in the archive.
export function macWebsiteRelease(feed) {
  const entry = feed.stable ?? feed.beta;
  return entry && compareMacTags(entry.manifest.tag, "macos-v0.1.0-beta.2") >= 0 ? entry : null;
}

// Channel pointers may arrive with JSON object keys in a different order.
function sameEntry(a, b) {
  if (a === b) return true;
  if (!a || !b || typeof a !== "object" || typeof b !== "object" || Array.isArray(a) !== Array.isArray(b)) return false;
  return Object.keys(a).length === Object.keys(b).length &&
    Object.keys(a).every(key => Object.hasOwn(b, key) && sameEntry(a[key], b[key]));
}

export function validMacFeed(feed) {
  if (feed?.schemaVersion !== 1 || feed.platform !== "macos" || typeof feed.generatedAt !== "string" || !Number.isFinite(Date.parse(feed.generatedAt)) ||
      !Array.isArray(feed.releases) || feed.releases.length > 20) return false;
  const seen = new Set();
  for (const entry of feed.releases) {
    const m = entry?.manifest;
    if (typeof m?.tag !== "string" || m.tag.length > 80 || !/^macos-v\d+\.\d+\.\d+(?:-beta\.[1-9]\d*)?$/.test(m?.tag ?? "") || seen.has(m.tag) ||
        m.schemaVersion !== 1 || typeof m.bundleVersion !== "string" || !/^[1-9]\d*$/.test(m.bundleVersion) ||
        m.platform !== "macos" || m.architecture !== "arm64" ||
        m.bundleID !== "io.github.airanluo-dot.DropSpace.macOS" || m.signing !== "ad-hoc" || m.notarized !== false ||
        m.channel !== (m.tag.includes("-beta.") ? "beta" : "stable") ||
        !/^\d+\.\d+(?:\.\d+)?$/.test(m.minimumOS ?? "") || Number(m.minimumOS.split(".")[0]) < 26 ||
        m.releaseURL !== `${macPrefix}tag/${m.tag}` || typeof m.releaseNotes !== "string" || m.releaseNotes.length > 65536 ||
        !Number.isFinite(Date.parse(entry.publishedAt)) || entry.checksumsURL !== `${macPrefix}download/${m.tag}/SHA256SUMS-macos.txt`) return false;
    for (const [kind, name] of Object.entries(macNames)) {
      const asset = m[kind];
      if (asset?.name !== name || asset.url !== `${macPrefix}download/${m.tag}/${name}` ||
          !Number.isSafeInteger(asset.size) || asset.size <= 0 || asset.size > 2 * 1024 ** 3 ||
          !/^[a-f0-9]{64}$/.test(asset.sha256 ?? "")) return false;
    }
    seen.add(m.tag);
  }
  const releases = [...feed.releases].sort((a, b) => compareMacTags(b.manifest.tag, a.manifest.tag));
  return sameEntry(feed.stable, releases.find(e => e.manifest.channel === "stable") ?? null) &&
    sameEntry(feed.beta, releases[0] ?? null);
}

export function selectMacUpdate(feed, current) {
  if (!validMacFeed(feed) || Date.parse(feed.generatedAt) < Date.parse(current.macSync)) return null;
  const selected = macWebsiteRelease(feed);
  if (!selected) return null;
  const tag = selected.manifest.tag;
  const stable = !current.macVersionTag.includes("-beta.");
  if (stable && selected.manifest.channel !== "stable") return null;
  if (compareMacTags(tag, current.macVersionTag) < 0) return null;
  return selected;
}

// The hardware and OS identifiers are the same in every locale.
export function macSystemLabel(minimumOS) {
  return `Apple Silicon · macOS ${minimumOS}+`;
}

export function macReleaseMarkup(entry, t) {
  const m = entry.manifest;
  const [version, beta] = m.tag.slice(6).split("-beta.");
  const channel = beta ? "release.beta" : "release.stable";
  const link = (key, url, style = "text-link", details = "") =>
    `<a class="${style}" href="${escapeHtml(url)}"><span data-i18n="${key}">${escapeHtml(t(key))}</span>${details}</a>`;
  const size = Math.ceil(m.installer.size / 1_000_000);
  return `<p class="mac-version" data-mac-tag="${escapeHtml(m.tag)}">
      <span>${escapeHtml(version)} <span data-i18n="${channel}">${escapeHtml(t(channel))}</span>${beta ? " " + escapeHtml(beta) : ""}</span>
      <time datetime="${entry.publishedAt.slice(0,10)}" data-localized-date="${entry.publishedAt.slice(0,10)}">${entry.publishedAt.slice(0,10)}</time>
    </p>
    <div class="actions">${link("mac.download", m.installer.url, "button button-primary", `<small>${size} MB</small><ds-glass kind="primary" aria-hidden="true"></ds-glass>`)}${link("mac.archive", m.archive.url, "button button-secondary", '<ds-glass kind="secondary" aria-hidden="true"></ds-glass>')}</div>
    <div class="mac-release-links">${link("release.notes", m.releaseURL)}${link("ui.sha.256.checksums", entry.checksumsURL)}</div>`;
}

function watchMacRelease() {
  const state = document.documentElement.dataset;
  const download = document.querySelector("[data-mac-release]");
  if (!state.macVersionTag || (!download && !document.querySelector("[data-mac-channel]"))) return;
  state.macReleaseApi = "build-snapshot";
  watchReleases(async () => {
    const feed = await releaseJson(new URL("../api/macos/v1/releases.json", import.meta.url));
    const selected = selectMacUpdate(feed, state);
    if (!selected) return;
    if (state.macSync !== feed.generatedAt) {
      const { tag, channel, minimumOS, installer } = selected.manifest;
      const i18n = window.DropSpaceI18n;
      if (download && state.macVersionTag !== tag) {
        download.innerHTML = macReleaseMarkup(selected, i18n.t);
        i18n.localizeReleases(download);
      }
      const size = download?.querySelector(".button-primary small");
      if (size) size.textContent = Math.ceil(installer.size / 1_000_000) + " MB";
      for (const node of document.querySelectorAll("[data-mac-channel]")) {
        node.dataset.i18n = "release." + channel;
        node.textContent = i18n.t(node.dataset.i18n);
      }
      for (const node of document.querySelectorAll("[data-mac-system]")) {
        node.textContent = macSystemLabel(minimumOS);
      }
      for (const node of document.querySelectorAll("[data-mac-requirements]")) {
        const args = { version: minimumOS };
        node.dataset.i18nArgs = JSON.stringify(args);
        node.textContent = i18n.t("mac.requirementsVersion", args);
      }
      state.macSync = feed.generatedAt;
      state.macVersionTag = tag;
    }
    state.macReleaseApi = "current";
  });
}

if (typeof document !== "undefined") {
  watchMacRelease();
  const platform = suggestedPlatform(navigator);
  // Unknown devices, including iPads identifying as Macs, keep the package chooser.
  const shortcut = document.querySelector("[data-windows-shortcut]");
  if (platform === "windows" && shortcut) {
    shortcut.href = document.querySelector('.hero [data-download="installer"]')?.href ?? shortcut.dataset.windowsShortcut;
    shortcut.dataset.download = "installer";
    shortcut.dataset.i18nAttrs = JSON.stringify({ "aria-label": "ui.download.for.windows" });
    window.DropSpaceI18n.apply();
  }
}
