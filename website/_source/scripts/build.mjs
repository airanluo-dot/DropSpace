import { createHash } from "node:crypto";
import { mkdir, readFile, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { JSDOM } from "jsdom";
import { transform } from "esbuild";
import { bundleGlass, bundleShowcase, renderBeamStyles } from "./showcase.mjs";
import { languageCatalog, resources, text } from "./i18n.mjs";
import { checkLocalization, checkBuiltWebsite } from "../../../scripts/check-localization.mjs";
import { createLatestChangeApi, validateWebsiteReleaseData } from "./release-contract.mjs";
import { createMacReleaseData, validateMacReleaseData, macChannelFeed } from "./macos-release-contract.mjs";
import { stableRequirements, windowsRequirement } from "../src/release-requirements.js";
import { macReleaseMarkup, macSystemLabel, macWebsiteRelease } from "../src/platform.js";

const root = path.dirname(path.dirname(fileURLToPath(import.meta.url)));
await checkLocalization({ root: path.resolve(root, "../.."), scopes: ["website"] });
const src = path.join(root, "src");
const staticShowcase = process.env.SITE_VARIANT === "static";
const dist = path.join(root, staticShowcase ? "dist-static" : "dist");
const releases = validateWebsiteReleaseData(JSON.parse(await readFile(path.join(root, "data/releases.json"), "utf8")));
const archive = JSON.parse(await readFile(path.join(root, "../../localization/release-history.json"), "utf8"));
const candidateTag = (await readFile(path.join(root, "../../RELEASE_VERSION"), "utf8")).trim();
const candidatePublished = releases.api.releases.some(release => release.tagName === candidateTag);
const history = archive.filter(entry => entry.date && (entry.tag !== candidateTag || candidatePublished));
const ramps = JSON.parse(await readFile(path.join(root, "../../branding/text-gradients.json"), "utf8"));
const gradients = ramps.flatMap(colors => [colors, [...colors].reverse()]);
const inkStyles = gradients.map(([start, middle, end], i) =>
  `[data-ink="${i}"] { --brand-ink: linear-gradient(90deg, ${start}, ${middle}, ${end}); }`).join("\n");

const stable = releases.stable;
const stableRelease = releases.api.releases.find((release) => release.tagName === stable.tag);
const latestChange = createLatestChangeApi(releases.api, history);
const macReleases = validateMacReleaseData(releases.macos ?? createMacReleaseData([], new Map(), releases.syncedAt));
const macRelease = macWebsiteRelease(macReleases);
const macVersion = (await readFile(path.join(root, "../../macos/RELEASE_VERSION"), "utf8")).trim();
const showMacWebsite = Boolean(macRelease);
const siteOrigin = (process.env.SITE_ORIGIN ?? (staticShowcase ? "https://dropspace-static.arenvox.chatgpt.site" : "https://airanluo-dot.github.io/DropSpace")).replace(/\/$/, "");
const basePath = new URL(`${siteOrigin}/`).pathname;
const preview = process.env.SITE_PREVIEW === "1";

const escapeHtml = (value = "") => String(value)
  .replaceAll("&", "&amp;")
  .replaceAll("<", "&lt;")
  .replaceAll(">", "&gt;")
  .replaceAll('"', "&quot;")
  .replaceAll("'", "&#39;");

const hash = (contents) => createHash("sha256").update(contents).digest("hex").slice(0, 12);
const formatDate = (value, locale) => new Intl.DateTimeFormat(locale, {
  dateStyle: "long",
  timeZone: "UTC"
}).format(new Date(value));

await rm(dist, { recursive: true, force: true });
await mkdir(path.join(dist, "assets"), { recursive: true });
if (!staticShowcase) await mkdir(path.join(dist, "api", "v1"), { recursive: true });

const glass = await bundleGlass();
const assetSources = {
  inter: "assets/inter.woff2",
  display: "assets/display-sc.woff2",
  ...Object.fromEntries([
    "lake", "pines", "ridge", "lake-thumb", "pines-thumb", "ridge-thumb", "album",
    "big-sur-day", "big-sur-night", "coast", "coast-small", "highlands", "highlands-small",
    "nav-mac", "nav-notch",
    ...["explorer", "island", "music", "clips", "files"].flatMap(name => ["nav-" + name, "nav-" + name + "-dark"])
  ].map(name => [name, "assets/" + name + ".webp"])),
  ...Object.fromEntries(["day", "night"].flatMap(time => [
    [time, "assets/big-sur-" + time + ".avif"],
    [time + "Compact", "assets/big-sur-" + time + "-compact.avif"]
  ])),
  css: "styles.css",
  graphics: "graphics.js",
  wave: "showcase/refraction.js",
  showcase: "showcase/playground.jsx",
  glass: "liquid-glass.jsx",
  materials: "material-controls.js",
  requirementsJs: "release-requirements.js",
  clientJs: "release-client.js",
  segmentsJs: "segments.js",
  storiesJs: "stories.js",
  navigationJs: "navigation.js",
  ...(showMacWebsite ? {
    silver: "assets/silver.webp", silverSmall: "assets/silver-small.webp", silverAvif: "assets/silver.avif",
    platformJs: "platform.js", macMusic: "assets/mac-music.webp", macIsland: "assets/mac-island.png"
  } : {}),
  localizationJs: "localization-runtime.js",
  js: "script.js",
  lyricsJs: "lyrics-demo.js",
  film: "assets/drag-demo.mp4",
  mobileFilm: "assets/drag-mobile.mp4",
  video: "assets/drag-demo.webm",
  screenshot: "assets/product-overview.webp",
  lyricsAudio: "assets/lyrics-demo.wav",
  logo: "assets/dropspace-logo.png",
  githubMark: "assets/github-mark.svg",
  favicon: "assets/favicon.png",
  og: "assets/og-image.png"
};
const assetUrls = {};
for (const [key, relative] of Object.entries(assetSources)) {
  let contents = key === "glass" ? glass.js :
    ["showcase", "wave"].includes(key) ? await bundleShowcase(relative) : await readFile(path.join(src, relative));
  if (key === "css") {
    const sheets = await Promise.all(["navigation", "showcase", "stories", "downloads", "liquid-glass", "accessibility"].map(
      name => readFile(path.join(src, name + ".css"), "utf8")
    ));
    let css = [contents.toString(), renderBeamStyles(), ...sheets, inkStyles].join("\n");
    for (const [id, url] of Object.entries(assetUrls)) {
      css = css.replaceAll("./" + assetSources[id], url);
    }
    contents = Buffer.from(css);
  }
  if (key === "localizationJs") contents = Buffer.from(contents.toString().replace("__LOCALIZATION_PAYLOAD__", JSON.stringify({ catalog: languageCatalog, resources })));
  if (staticShowcase && key === "js") contents = Buffer.from(contents.toString().replace(/\/\/ BEGIN LIVE RELEASE RUNTIME[\s\S]*?\/\/ END LIVE RELEASE RUNTIME/g, ""));
  if (key === "js" || key === "platformJs") contents = Buffer.from(contents.toString()
    .replace('"./release-client.js"', JSON.stringify(assetUrls.clientJs)));
  if (key === "js") contents = Buffer.from(contents.toString()
    .replace('"./release-requirements.js"', JSON.stringify(assetUrls.requirementsJs))
    .replace('"./segments.js"', JSON.stringify(assetUrls.segmentsJs))
    .replace('"./stories.js"', JSON.stringify(assetUrls.storiesJs))
    .replace('"./navigation.js"', JSON.stringify(assetUrls.navigationJs)));
  if (key === "materials") contents = Buffer.from(contents.toString()
    .replace('"./liquid-glass.jsx"', JSON.stringify(assetUrls.glass))
    .replace('"./graphics.js"', JSON.stringify(assetUrls.graphics)));
  if (key === "showcase") {
    const js = contents.toString();
    if (!js.includes("__WAVE_ASSET__") || !js.includes("__GRAPHICS_ASSET__"))
      throw new Error("The optional graphics imports are missing from the demo bundle.");
    contents = Buffer.from(js.replace("__WAVE_ASSET__", assetUrls.wave).replace("__GRAPHICS_ASSET__", assetUrls.graphics));
  }
  if (key === "css" || (relative.endsWith(".js") && !["localizationJs", "wave"].includes(key))) {
    const loader = key === "css" ? "css" : "js";
    const result = await transform(contents.toString(), { loader, minify: true, target: "es2022", charset: "utf8" });
    contents = Buffer.from(result.code);
  }
  const extension = relative.endsWith(".jsx") ? ".js" : path.extname(relative);
  const stem = path.parse(relative).name;
  const outputName = `${stem}.${hash(contents)}${extension}`;
  await writeFile(path.join(dist, "assets", outputName), contents);
  assetUrls[key] = `${basePath}assets/${outputName}`;
}

await writeFile(path.join(dist, "assets", "credits.txt"), await readFile(path.join(src, "assets", "credits.txt")));

const replacements = {
  "{{MAC_PROFILE}}": "~/Library/Application Support/DropSpace/macOS",
  "{{STABLE_TAG}}": stable.tag,
  "{{STABLE_TITLE}}": stable.title,
  "{{STABLE_DATE}}": formatDate(stable.publishedAt, "en-US"),
  "{{STABLE_URL}}": stable.url,
  "{{INSTALLER_URL}}": stable.assets.installer,
  "{{PORTABLE_URL}}": stable.assets.portable,
  "{{MSIX_URL}}": stable.assets.msix,
  "{{CHECKSUM_URL}}": stable.assets.checksums
};

function replaceTokens(value) {
  let result = value;
  for (const [token, replacement] of Object.entries(replacements)) {
    result = result.split(token).join(replacement ?? stable.url);
  }
  return result;
}

function summaryItems(entry, numbered = false) {
  return entry.en.map((line, index) => {
    const note = `<span data-summary-cn="${escapeHtml(entry["zh-CN"][index])}" data-summary-tw="${escapeHtml(entry["zh-TW"][index])}">${escapeHtml(line)}</span>`;
    if (!numbered) return note;
    const number = index + 1;
    return `<li><span class="brand-ink" aria-hidden="true" data-ordinal="${number}">${number}:</span> ${note}</li>`;
  }).join("");
}

function releaseEntries(entries) {
  return entries.map(entry => {
    const macBeta = entry.tag.match(/^macos-(v[\d.]+)-beta\.(\d+)$/);
    const tag = escapeHtml(macBeta?.[1] ?? entry.tag.replace(/^macos-/, ""));
    const channel = entry.tag.includes("-beta.") ? "release.beta" : "release.stable";
    const channelLabel = entry.tag.includes("-preview.") ? "<span>Preview</span>" :
      macBeta ? `<span><span data-i18n="${channel}">${text(channel)}</span> ${macBeta[2]}</span>` :
      `<span data-i18n="${channel}">${text(channel)}</span>`;
    return `<article class="release-entry" data-release-tag="${escapeHtml(entry.tag)}" data-channel="${entry.tag.includes("-") ? "beta" : "stable"}">
      <div class="release-meta"><h2 class="brand-ink">${tag}</h2>${channelLabel}<time datetime="${entry.date}" data-localized-date="${entry.date}">${formatDate(entry.date, "en-US")}</time></div>
      <ol class="release-body" role="list" lang="en" data-i18n-exempt="release-body">${summaryItems(entry, true)}</ol>
    </article>`;
  }).join("\n");
}

// Browser chrome and native controls must have the correct colors even
// before the page module loads, on deep links, and with scripts disabled.
function appearanceMetadata(document) {
  const initial = document.querySelector('meta[name="theme-color"]');
  const scheme = document.createElement("meta");
  scheme.name = "color-scheme";
  scheme.content = "light dark";
  document.querySelector("meta[charset]").after(scheme);
  const onCover = document.querySelector(".site-header[data-dark]");
  for (const [mode, surface] of [["light", "#ffffff"], ["dark", "#101012"]]) {
    const meta = document.createElement("meta");
    meta.name = "theme-color";
    meta.setAttribute("media", "(prefers-color-scheme: " + mode + ")");
    meta.dataset.surface = surface;
    meta.content = onCover ? "#040405" : surface;
    scheme.after(meta);
  }
  initial?.remove();
}

function applyMetadata(document, kind) {
  appearanceMetadata(document);
  const pageMeta = { title: text(`meta.${kind}.title`), description: text(`meta.${kind}.description`) };
  const canonical = `${siteOrigin}/${kind === "mac" ? "macos/" : kind === "changelog" ? "changelog/" : staticShowcase ? "index.html" : ""}`;
  document.documentElement.lang = "en-US";
  document.documentElement.dataset.page = kind;
  if (!staticShowcase) {
    const data = document.documentElement.dataset;
    data.releaseSync = releases.api.generatedAt;
    data.stableRelease = stable.tag;
    if (macRelease) {
      data.macSync = macReleases.generatedAt;
      data.macVersionTag = macRelease.manifest.tag;
    }
  }
  if (preview && !document.querySelector('meta[name="robots"]')) {
    const robots = document.createElement("meta");
    robots.name = "robots";
    robots.content = "noindex";
    document.head.append(robots);
  }
  document.title = pageMeta.title;
  document.querySelector('meta[name="description"]')?.setAttribute("content", pageMeta.description);
  document.querySelector('link[rel="canonical"]')?.setAttribute("href", canonical);
  document.querySelector('meta[property="og:title"]')?.setAttribute("content", pageMeta.title);
  document.querySelector('meta[property="og:description"]')?.setAttribute("content", kind !== "home" ? pageMeta.description : text("meta.home.ogDescription"));
  document.querySelector('meta[property="og:url"]')?.setAttribute("content", canonical);
  const publicOrigin = new URL(siteOrigin).origin;
  const publicOg = new URL(assetUrls.og, publicOrigin).href;
  document.querySelector('meta[property="og:image"]')?.setAttribute("content", publicOg);
  document.querySelector('meta[name="twitter:title"]')?.setAttribute("content", pageMeta.title);
  document.querySelector('meta[name="twitter:description"]')?.setAttribute("content", kind !== "home" ? pageMeta.description : text("meta.home.ogDescription"));
  document.querySelector('meta[name="twitter:image"]')?.setAttribute("content", publicOg);

  for (const link of document.querySelectorAll('link[rel="alternate"]')) link.remove();
  const structured = document.querySelector('script[type="application/ld+json"]');
  if (structured) {
    const data = JSON.parse(structured.textContent);
    data.url = canonical;
    data.inLanguage = "en-US";
    if (kind === 'home') {
      if (!staticShowcase) data.softwareVersion = stable.tag;
      else delete data.softwareVersion;
      data.downloadUrl = staticShowcase ? 'https://github.com/airanluo-dot/DropSpace/releases/latest/download/DropSpaceSetup.exe' : stable.assets.installer;
    } else {
      data.name = pageMeta.title;
      data.isPartOf = {'@type':'WebSite',name:'DropSpace',url:siteOrigin+'/'};
    }
    structured.textContent = JSON.stringify(data);
    const inlineHash = createHash('sha256').update(structured.textContent).digest('base64');
    // Hold a non-English first frame only while the deferred local catalog
    // binds. A blocked script or disabled JS must leave the English page usable.
    const guard = document.createElement("script");
    guard.textContent = `(()=>{let l;try{l=localStorage.getItem("dropspace.interfaceLanguage")}catch{}if(!/^en(-|$)/i.test(new URLSearchParams(location.search).get("ds-language")||history.state?.["dropspace.interfaceLanguageFallback"]||l||navigator.language)){let r=document.documentElement;r.dataset.i18nPending="";setTimeout(()=>r.removeAttribute("data-i18n-pending"),1500)}})()`;
    const guardHash = createHash("sha256").update(guard.textContent).digest("base64");
    document.head.insertBefore(guard, document.head.querySelector('link[rel="stylesheet"]'));
    const csp = document.createElement('meta'); csp.httpEquiv = 'Content-Security-Policy';
    csp.content = `default-src 'self'; script-src 'self' 'sha256-${inlineHash}' 'sha256-${guardHash}'; style-src 'self' 'sha256-${glass.styleHash}'; img-src 'self' data:; media-src 'self'; connect-src 'self' https://airanluo-dot.github.io; object-src 'none'; base-uri 'self'; form-action 'self'; upgrade-insecure-requests`;
    document.head.prepend(csp);
  }
}

function rewriteLinks(document, kind) {
  const home = basePath + (staticShowcase ? 'index.html' : '');
  const changelog = basePath + 'changelog/';
  for (const element of document.querySelectorAll('[href],[src],[poster],[srcset],[data-full]')) {
    for (const attribute of ['href','src','poster','srcset','data-full','data-poster','data-mobile','data-webm']) {
      const value = element.getAttribute(attribute); if (!value) continue;
      const basename = value.split('/').pop();
      const asset = Object.entries(assetSources).find(([,source]) => path.basename(source) === basename);
      if (asset) element.setAttribute(attribute, assetUrls[asset[0]]);
      else if (basename === 'site.webmanifest') element.setAttribute(attribute, basePath + 'site.webmanifest');
    }
  }
  for (const link of document.querySelectorAll('a[href]')) {
    const value = link.getAttribute('href');
    if (/^(https?:|mailto:|#)/.test(value)) continue;
    if (kind === 'home' && value.startsWith('./index.html#')) link.setAttribute('href', value.slice(value.indexOf('#')));
    else if (value.includes('macos/')) link.href = basePath + 'macos/' + (staticShowcase ? 'index.html' : '') + (value.includes('#') ? value.slice(value.indexOf('#')) : '');
    else if (value.includes('changelog')) link.href = changelog;
    else if (value.includes('index.')) link.href = home + (value.includes('#') ? '#' + value.split('#')[1] : '');
  }
}

const [siteHeader, siteFooter] = await Promise.all(["header", "footer"].map(async name =>
  (await readFile(path.join(src, name + ".html"), "utf8")).trimEnd()));

function configurePlatforms(document, kind) {
  if (!macRelease) {
    document.querySelectorAll('[data-mac-link]').forEach(link => link.remove());
    return;
  }

  const { manifest } = macRelease;
  const shortcut = document.querySelector('.nav-download');
  shortcut.removeAttribute('data-download');
  shortcut.dataset.i18nAttrs = JSON.stringify({ 'aria-label': kind === 'mac' ? 'mac.downloadTitle' : 'nav.packages' });
  shortcut.setAttribute('aria-label', text(kind === 'mac' ? 'mac.downloadTitle' : 'nav.packages'));
  if (kind !== 'mac') {
    shortcut.dataset.windowsShortcut = staticShowcase
      ? 'https://github.com/airanluo-dot/DropSpace/releases/latest/download/DropSpaceSetup.exe' : stable.assets.installer;
    shortcut.href = kind === 'home' ? '#download' : '../index.html#download';
    for (const channel of document.querySelectorAll('[data-mac-channel]')) channel.dataset.i18n = 'release.' + manifest.channel;
    for (const node of document.querySelectorAll('[data-mac-system]')) {
      node.textContent = macSystemLabel(manifest.minimumOS);
    }
    return;
  }

  shortcut.href = '#download';
  const nav = document.querySelector('.nav-links');
  nav.querySelector('.nav-aux [data-mac-link]')?.remove();
  nav.querySelector('a[aria-controls="feature-menu"]').href = '#features';
  const sections = [['#files', 'mac.features'], ['#island', 'ui.03.native.island'], ['#music', 'ui.music']];
  const flyout = document.querySelector('.flyout-content');
  flyout.querySelectorAll('a').forEach(link => link.remove());
  for (const [href, key] of sections) {
    const link = document.createElement('a');
    link.href = href;
    link.dataset.i18n = key;
    flyout.append(link);
  }
  for (const [original, href, key] of [
    ['nav.packages', '#install', 'mac.install'],
    ['ui.changelog', '#history', 'ui.changelog'],
    ['ui.good.to.know', '../index.html#download', 'ui.download.for.windows']
  ]) {
    const label = nav.querySelector('[data-i18n="' + original + '"]');
    label.closest('a').href = href;
    label.dataset.i18n = key;
  }
  const windowsLink = nav.querySelector('[data-i18n="ui.download.for.windows"]').closest('a');
  windowsLink.dataset.i18nAttrs = JSON.stringify({ 'aria-label': 'ui.download.for.windows' });
  windowsLink.setAttribute('aria-label', text('ui.download.for.windows'));
  windowsLink.classList.add('windows-route');
  const shortName = document.createElement('span');
  shortName.setAttribute('aria-hidden', 'true');
  shortName.textContent = 'Windows';
  windowsLink.append(shortName);
  document.querySelector('[data-mac-release]').innerHTML = macReleaseMarkup(macRelease, text);
  document.querySelector('[data-mac-requirements]').dataset.i18nArgs = JSON.stringify({ version: manifest.minimumOS });
  // A dated entry can land on main before the release has been published.
  const latestMacTag = macReleases.beta.manifest.tag;
  const currentMacTag = 'macos-' + macVersion;
  document.querySelector('[data-mac-history]').innerHTML = releaseEntries(history.filter(entry =>
    entry.tag.startsWith('macos-') && (entry.tag !== currentMacTag || entry.tag === latestMacTag)));
}

async function render(templatePath, kind) {
  const change = latestChange.release;
  const page = await readFile(path.join(src, templatePath), 'utf8');
  const template = replaceTokens(page.replace('{{SITE_HEADER}}', siteHeader).replace('{{SITE_FOOTER}}', siteFooter))
    .replace('{{RELEASE_ENTRIES}}',releaseEntries(history.filter(entry => !entry.tag.startsWith('macos-'))))
    .replace('{{LATEST_CHANGE_TAG}}',escapeHtml(change.tagName))
    .replaceAll('{{LATEST_CHANGE_PUBLISHED}}',escapeHtml(change.publishedAt))
    .replace('{{LATEST_CHANGE_DATE}}',escapeHtml(formatDate(change.publishedAt,'en-US')))
    .replace('{{LATEST_CHANGE_URL}}',escapeHtml(change.htmlUrl))
    .replace('{{LATEST_CHANGE_HIGHLIGHTS}}',summaryItems(change.highlights));
  const {document} = new JSDOM(template).window;
  configurePlatforms(document, kind);
  if (kind === "home" || kind === "mac") document.querySelector(".site-header").setAttribute("data-dark", "");
  if (showMacWebsite) {
    const script = document.createElement('script');
    script.type = 'module';
    script.src = assetUrls.platformJs;
    document.body.append(script);
  }
  for (const selector of document.querySelectorAll('[data-language-selector]')) for (const item of languageCatalog.languages) {
    const option = document.createElement('option'); option.value = item.code; option.textContent = item.nativeName; selector.append(option);
  }
  for (const node of document.querySelectorAll('[data-i18n]')) node.textContent = text(node.dataset.i18n, JSON.parse(replaceTokens(node.dataset.i18nArgs || '{}')));
  document.querySelectorAll('[data-stable-requirements]').forEach(node => {
    node.textContent = staticShowcase ? text('requirements.hint') : stableRequirements(stableRelease,'en-US',text);
    if (!staticShowcase) node.dataset.requirementRelease = JSON.stringify({
      tagName: stableRelease.tagName,
      minimum: windowsRequirement(stableRelease.body)
    });
  });
  if (kind === 'changelog') {
    document.querySelector('.nav-links a[href="./changelog/index.html"]').setAttribute('aria-current', 'page');
  }
  rewriteLinks(document, kind);
  const materials = document.createElement("script");
  materials.type = "module";
  materials.src = assetUrls.materials;
  materials.setAttribute("fetchpriority", "low");
  document.body.append(materials);
  const styles = document.head.querySelector('link[rel="stylesheet"]');
  function preload(as, href, options = {}) {
    const link = document.createElement("link");
    link.rel = "preload";
    link.href = href;
    for (const [name, value] of Object.entries({ as, ...options })) link.setAttribute(name, value);
    styles.before(link);
  }
  if (kind === "home") {
    // Each appearance gets a single responsive, browser-selected download.
    // The fallback <img> and media conditions also work without JavaScript.
    const sizes = "(max-width: 660px) max(420px, 100vw), (max-width: 1350px) 90vw, 1240px";
    for (const source of document.querySelectorAll('[data-glass] source[type="image/avif"]')) {
      const key = source.media ? "night" : "day";
      const candidates = assetUrls[key + "Compact"] + " 1280w, " + assetUrls[key] + " 2480w";
      source.srcset = candidates;
      source.sizes = sizes;
      preload("image", assetUrls[key], {
        type: "image/avif", fetchpriority: "high", imagesrcset: candidates, imagesizes: sizes,
        media: source.media || "(prefers-color-scheme: light)"
      });
    }
  }
  preload("font", assetUrls.inter, { type: "font/woff2", crossorigin: "" });
  const localizationHead = document.createElement("script");
  localizationHead.src = assetUrls.localizationJs;
  localizationHead.defer = true;
  localizationHead.setAttribute("fetchpriority", "high");
  document.head.append(localizationHead);
  if (staticShowcase) {
    document.documentElement.dataset.siteVariant = 'static';
    document.querySelectorAll('.stable-line,[data-stable-version],[data-latest-change]').forEach(node => node.remove());
    const artifacts = {installer:'DropSpaceSetup.exe',portable:'DropSpace.exe',msix:'DropSpace-x64.msix',checksums:'SHA256SUMS.txt'};
    for (const link of document.querySelectorAll('a[href]')) {
      if (link.hasAttribute('data-download')) link.href = `https://github.com/airanluo-dot/DropSpace/releases/latest/download/${artifacts[link.dataset.download]}`;
      else if (link.hasAttribute('data-release-url') || link.href.includes('/changelog/')) link.href = 'https://github.com/airanluo-dot/DropSpace/releases';
    }
  }
  document.querySelectorAll(".brand-ink").forEach((node, index) => {
    const release = node.closest("[data-release-tag]")?.dataset.releaseTag;
    const identity = release ? release + node.tagName + (node.dataset.ordinal ?? "") : kind + index;
    node.dataset.ink = String(createHash("sha256").update(identity).digest().readUInt32LE(0) % gradients.length);
  });
  applyMetadata(document, kind);
  return '<!doctype html>\n' + document.documentElement.outerHTML + '\n';
}

await writeFile(path.join(dist, "index.html"), await render("index.html", "home"));
await mkdir(path.join(dist, "macos"), { recursive: true });
const macPagePath = path.join(dist, "macos", "index.html");
if (showMacWebsite) {
  await writeFile(macPagePath, await render("macos/index.html", "mac"));
} else {
  const home = escapeHtml(basePath + (staticShowcase ? "index.html" : ""));
  const canonical = escapeHtml(siteOrigin + (staticShowcase ? "/index.html" : "/"));
  await writeFile(macPagePath, `<!doctype html><html lang="en"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="light dark"><meta name="robots" content="noindex">
<link rel="canonical" href="${canonical}"><meta http-equiv="refresh" content="0;url=${home}">
<title>DropSpace</title></head><body><a href="${home}">DropSpace</a></body></html>\n`);
}
if (!staticShowcase) {
  await mkdir(path.join(dist, "changelog"), { recursive: true });
  await writeFile(path.join(dist, "changelog", "index.html"), await render("changelog/index.html", "changelog"));
}

// Compatibility documents preserve the old page, selected language, query and fragment.
for (const [route, language] of [["en", "en-US"], ["zh-cn", "zh-CN"]]) {
  for (const kind of ["home", "changelog"]) {
    const target = staticShowcase && kind === "changelog" ? "https://github.com/airanluo-dot/DropSpace/releases" : `${basePath}${kind === "changelog" ? "changelog/" : staticShowcase ? "index.html" : ""}`;
    const redirect = `const target=${JSON.stringify(target)};const query=new URLSearchParams(location.search);query.set("ds-language",${JSON.stringify(language)});try{localStorage.setItem("dropspace.interfaceLanguage",${JSON.stringify(language)})}catch{}location.replace(target+"?"+query.toString()+location.hash);`;
    const scriptHash = createHash("sha256").update(redirect).digest("base64");
    const folder = path.join(dist, route, ...(kind === "changelog" ? ["changelog"] : []));
    await mkdir(folder, { recursive: true });
    await writeFile(path.join(folder, "index.html"), `<!doctype html><html lang="${language}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="color-scheme" content="light dark"><meta name="robots" content="noindex"><link rel="canonical" href="${staticShowcase && kind === "changelog" ? target : siteOrigin + '/' + (kind === "changelog" ? 'changelog/' : staticShowcase ? 'index.html' : '')}"><meta http-equiv="Content-Security-Policy" content="default-src 'self'; script-src 'sha256-${scriptHash}'; object-src 'none'; base-uri 'self'"><title>DropSpace</title><script>${redirect}</script></head><body><p><a href="${target}?ds-language=${language}">${language === 'en-US' ? 'Continue to DropSpace' : '继续访问 DropSpace'}</a></p></body></html>\n`);
  }
}
const missing = new JSDOM(`<!doctype html><html lang="en-US" data-page="error"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><title>${text('error.title')}</title><link rel="icon" href="${assetUrls.favicon}"><link rel="stylesheet" href="${assetUrls.css}"></head><body><main class="not-found shell"><div><img src="${assetUrls.logo}" width="96" height="96" alt="DropSpace"><p class="section-index">404</p><h1 data-i18n="error.heading">${text('error.heading')}</h1><p data-i18n="error.description">${text('error.description')}</p><a class="button button-primary" href="${basePath}${staticShowcase ? 'index.html' : ''}"><ds-glass kind="return" aria-hidden="true"></ds-glass><span data-i18n="error.home">${text('error.home')}</span></a></div></main><script src="${assetUrls.localizationJs}"></script><script type="module" src="${assetUrls.materials}"></script></body></html>`);
appearanceMetadata(missing.window.document);
await writeFile(path.join(dist, "404.html"), '<!doctype html>\n' + missing.window.document.documentElement.outerHTML + '\n');
if (!staticShowcase) await writeFile(path.join(dist, "release-data.json"), `${JSON.stringify(releases, null, 2)}\n`);
if (!staticShowcase) await writeFile(path.join(dist, "api", "v1", "releases.json"), `${JSON.stringify(releases.api, null, 2)}\n`);
if (!staticShowcase) await writeFile(path.join(dist, "api", "v1", "latest-change.json"), `${JSON.stringify(latestChange, null, 2)}\n`);
if (!staticShowcase) {
  const macAPI = path.join(dist, "api", "macos", "v1");
  await mkdir(macAPI, { recursive: true });
  await writeFile(path.join(macAPI, "releases.json"), `${JSON.stringify(macReleases, null, 2)}\n`);
  for (const channel of ["stable", "beta"]) {
    await writeFile(path.join(macAPI, `${channel}.json`), `${JSON.stringify(macChannelFeed(macReleases, channel), null, 2)}\n`);
  }
}
await writeFile(path.join(dist, "robots.txt"), `User-agent: *\nAllow: /\n` + (preview ? "" : `Sitemap: ${siteOrigin}/sitemap.xml\n`));
const sitemapPaths = [staticShowcase ? "index.html" : ""];
if (!staticShowcase) sitemapPaths.push("changelog/");
if (showMacWebsite) sitemapPaths.push(staticShowcase ? "macos/index.html" : "macos/");
const sitemapEntries = sitemapPaths.map(route => `<url><loc>${escapeHtml(siteOrigin + "/" + route)}</loc></url>`).join("");
await writeFile(path.join(dist, "sitemap.xml"), `<?xml version="1.0" encoding="UTF-8"?><urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">${sitemapEntries}</urlset>\n`);
const manifest = JSON.parse(await readFile(path.join(src, "site.webmanifest"), "utf8"));
manifest.start_url = basePath;
manifest.icons = [{ src: assetUrls.favicon, sizes: "256x256", type: "image/png" }];
if (!staticShowcase) manifest.version = stable.tag;
else delete manifest.version;
await writeFile(path.join(dist, "site.webmanifest"), `${JSON.stringify(manifest)}\n`);
await checkBuiltWebsite(dist, { staticMode: staticShowcase, showMacWebsite });
console.log(staticShowcase ? "Built ten-language static DropSpace showcase at one address." : `Built atomic ten-language DropSpace website for ${stable.tag}.`);
