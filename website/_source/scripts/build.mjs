import { createHash } from "node:crypto";
import { mkdir, readFile, rm, writeFile } from "node:fs/promises";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { JSDOM } from "jsdom";
import { languageCatalog, resources, text } from "./i18n.mjs";
import { checkLocalization, checkBuiltWebsite } from "../../../scripts/check-localization.mjs";
import { createLatestChangeApi, validateWebsiteReleaseData } from "./release-contract.mjs";
import { createMacReleaseData, validateMacReleaseData, macChannelFeed } from "./macos-release-contract.mjs";
import { stableRequirements, windowsRequirement } from "../src/release-requirements.js";
import { macReleaseMarkup, macWebsiteRelease } from "../src/platform.js";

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

const assetSources = {
  css: "styles.css",
  requirementsJs: "release-requirements.js",
  navigationJs: "navigation.js",
  ...(showMacWebsite ? {
    platformJs: "platform.js", macMusic: "assets/mac-music.png", macIsland: "assets/mac-island.png"
  } : {}),
  localizationJs: "localization-runtime.js",
  js: "script.js",
  lyricsJs: "lyrics-demo.js",
  lyricsAudio: "assets/lyrics-demo.wav",
  logo: "assets/dropspace-logo.png",
  githubMark: "assets/github-mark.svg",
  favicon: "assets/favicon.png",
  og: "assets/og-image.png"
};
const assetUrls = {};
for (const [key, relative] of Object.entries(assetSources)) {
  let contents = await readFile(path.join(src, relative));
  if (key === "css") {
    const navigation = await readFile(path.join(src, "navigation.css"));
    contents = Buffer.concat([contents, navigation, Buffer.from("\n" + inkStyles)]);
  }
  if (key === "localizationJs") contents = Buffer.from(contents.toString().replace("__LOCALIZATION_PAYLOAD__", JSON.stringify({ catalog: languageCatalog, resources })));
  if (staticShowcase && key === "js") contents = Buffer.from(contents.toString().replace(/\/\/ BEGIN LIVE RELEASE RUNTIME[\s\S]*?\/\/ END LIVE RELEASE RUNTIME/g, ""));
  if (key === "js") contents = Buffer.from(contents.toString()
    .replace('"./release-requirements.js"', JSON.stringify(assetUrls.requirementsJs))
    .replace('"./navigation.js"', JSON.stringify(assetUrls.navigationJs)));
  const extension = path.extname(relative);
  const stem = path.basename(relative, extension);
  const outputName = `${stem}.${hash(contents)}${extension}`;
  await writeFile(path.join(dist, "assets", outputName), contents);
  assetUrls[key] = `${basePath}assets/${outputName}`;
}

for (const [key, relative] of Object.entries({
  screenshot: "assets/product-overview.webp",
  video: "assets/drag-demo.webm"
})) {
  try {
    const contents = await readFile(path.join(src, relative));
    const extension = path.extname(relative);
    const stem = path.basename(relative, extension);
    const outputName = `${stem}.${hash(contents)}${extension}`;
    await writeFile(path.join(dist, "assets", outputName), contents);
    assetUrls[key] = `${basePath}assets/${outputName}`;
  } catch {
    assetUrls[key] = assetUrls.og;
  }
}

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
    return `<article class="release-entry" data-release-tag="${escapeHtml(entry.tag)}">
      <div class="release-meta"><h2 class="brand-ink">${tag}</h2>${channelLabel}<time datetime="${entry.date}" data-localized-date="${entry.date}">${formatDate(entry.date, "en-US")}</time></div>
      <ol class="release-body" role="list" lang="en" data-i18n-exempt="release-body">${summaryItems(entry, true)}</ol>
    </article>`;
  }).join("\n");
}

function applyMetadata(document, kind) {
  const pageMeta = { title: text(`meta.${kind}.title`), description: text(`meta.${kind}.description`) };
  const canonical = `${siteOrigin}/${kind === "mac" ? "macos/" : kind === "changelog" ? "changelog/" : staticShowcase ? "index.html" : ""}`;
  document.documentElement.lang = "en-US";
  document.documentElement.dataset.page = kind;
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
    const csp = document.createElement('meta'); csp.httpEquiv = 'Content-Security-Policy';
    csp.content = `default-src 'self'; script-src 'self' 'sha256-${inlineHash}'; style-src 'self'; img-src 'self' data:; media-src 'self'; connect-src 'self' https://airanluo-dot.github.io; object-src 'none'; base-uri 'self'; form-action 'self'; upgrade-insecure-requests`;
    document.head.prepend(csp);
  }
}

function rewriteLinks(document, kind) {
  const home = basePath + (staticShowcase ? 'index.html' : '');
  const changelog = basePath + 'changelog/';
  const sources = {...assetSources, screenshot:'assets/product-overview.webp',video:'assets/drag-demo.webm'};
  for (const element of document.querySelectorAll('[href],[src],[poster]')) {
    for (const attribute of ['href','src','poster']) {
      const value = element.getAttribute(attribute); if (!value) continue;
      const basename = value.split('/').pop();
      const asset = Object.entries(sources).find(([,source]) => path.basename(source) === basename);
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
      node.textContent = 'Apple Silicon · macOS ' + manifest.minimumOS + '+';
    }
    return;
  }

  shortcut.href = '#download';
  const nav = document.querySelector('.nav-links');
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
  const localizationHead = document.createElement('script'); localizationHead.src = assetUrls.localizationJs; document.head.append(localizationHead);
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
<meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex">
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
    await writeFile(path.join(folder, "index.html"), `<!doctype html><html lang="${language}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><link rel="canonical" href="${staticShowcase && kind === "changelog" ? target : siteOrigin + '/' + (kind === "changelog" ? 'changelog/' : staticShowcase ? 'index.html' : '')}"><meta http-equiv="Content-Security-Policy" content="default-src 'self'; script-src 'sha256-${scriptHash}'; object-src 'none'; base-uri 'self'"><title>DropSpace</title><script>${redirect}</script></head><body><p><a href="${target}?ds-language=${language}">${language === 'en-US' ? 'Continue to DropSpace' : '继续访问 DropSpace'}</a></p></body></html>\n`);
  }
}
const missing = new JSDOM(`<!doctype html><html lang="en-US" data-page="error"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><meta name="robots" content="noindex"><title>${text('error.title')}</title><link rel="icon" href="${assetUrls.favicon}"><link rel="stylesheet" href="${assetUrls.css}"></head><body><main class="not-found shell"><div><img src="${assetUrls.logo}" width="96" height="96" alt="DropSpace"><p class="section-index">404</p><h1 data-i18n="error.heading">${text('error.heading')}</h1><p data-i18n="error.description">${text('error.description')}</p><a class="button button-primary" data-i18n="error.home" href="${basePath}${staticShowcase ? 'index.html' : ''}">${text('error.home')}</a></div></main><script src="${assetUrls.localizationJs}"></script></body></html>`);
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
await writeFile(path.join(dist, "robots.txt"), `User-agent: *\nAllow: /\nSitemap: ${siteOrigin}/sitemap.xml\n`);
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
