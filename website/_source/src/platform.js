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
  const version = tag => tag.slice(7).split(/\.|-beta\./).map(Number);
  const a = version(left), b = version(right);
  for (let i = 0; i < 4; i++) {
    const difference = (a[i] ?? Number.MAX_SAFE_INTEGER) - (b[i] ?? Number.MAX_SAFE_INTEGER);
    if (difference) return difference;
  }
  return 0;
}

// The first public beta predates the current installer and remains available in the archive.
export function macWebsiteRelease(feed) {
  const entry = feed.stable ?? feed.beta;
  return entry && compareMacTags(entry.manifest.tag, "macos-v0.1.0-beta.2") >= 0 ? entry : null;
}

export function validMacFeed(feed) {
  if (feed?.schemaVersion !== 1 || feed.platform !== "macos" || !Number.isFinite(Date.parse(feed.generatedAt)) ||
      !Array.isArray(feed.releases) || feed.releases.length > 20) return false;
  const seen = new Set();
  for (const entry of feed.releases) {
    const m = entry?.manifest;
    if (!/^macos-v\d+\.\d+\.\d+(?:-beta\.[1-9]\d*)?$/.test(m?.tag ?? "") || seen.has(m.tag) ||
        m.schemaVersion !== 1 || m.platform !== "macos" || m.architecture !== "arm64" ||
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
  return JSON.stringify(feed.stable) === JSON.stringify(releases.find(e => e.manifest.channel === "stable") ?? null) &&
    JSON.stringify(feed.beta) === JSON.stringify(releases[0] ?? null);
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
    <div class="actions">${link("mac.download", m.installer.url, "button button-primary", `<small>${size} MB</small>`)}${link("mac.archive", m.archive.url, "button button-secondary")}</div>
    <div class="mac-release-links">${link("release.notes", m.releaseURL)}${link("ui.sha.256.checksums", entry.checksumsURL)}</div>`;
}

async function refreshMacRelease() {
  const download = document.querySelector("[data-mac-release]");
  if (!download || document.documentElement.dataset.siteVariant === "static") return;
  document.documentElement.dataset.macReleaseApi = "build-snapshot";
  try {
    const response = await fetch(new URL("../api/macos/v1/releases.json", import.meta.url),
      { headers: { Accept: "application/json" }, cache: "no-cache", signal: AbortSignal.timeout(6000) });
    if (!response.ok) return;
    const feed = await response.json();
    if (!validMacFeed(feed)) return;
    const selected = macWebsiteRelease(feed);
    const current = download.querySelector("[data-mac-tag]")?.dataset.macTag;
    if (!selected || (current && compareMacTags(selected.manifest.tag, current) < 0)) return;
    const t = key => window.DropSpaceI18n.t(key);
    if (current !== selected.manifest.tag) download.innerHTML = macReleaseMarkup(selected, t);
    for (const requirements of document.querySelectorAll("[data-mac-requirements]"))
      requirements.dataset.i18nArgs = JSON.stringify({ version: selected.manifest.minimumOS });
    window.DropSpaceI18n.apply();
    document.documentElement.dataset.macReleaseApi = "current";
  } catch { /* The validated build snapshot remains usable offline. */ }
}

if (typeof document !== "undefined") {
  void refreshMacRelease();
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
