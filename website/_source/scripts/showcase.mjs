// Build the demo in isolation. All navigation, copy, app links and release data
// keep working without its client bundle or access to a third-party origin.
import { build } from "esbuild";
import { createElement } from "react";
import { renderToStaticMarkup } from "react-dom/server";
import { BorderBeam } from "border-beam";
import { JSDOM } from "jsdom";
import { fileURLToPath } from "node:url";
import { createHash } from "node:crypto";

// Keep the upstream renderer and its React 19 style hoisting separate from
// the small Preact playground. Authorize only this exact vendor stylesheet.
export async function bundleGlass() {
  const options = {
    absWorkingDir: fileURLToPath(new URL("../src/", import.meta.url)),
    bundle: true, format: "esm", platform: "browser", target: "es2022",
    jsx: "automatic", write: false, minify: true, legalComments: "eof",
    define: { "process.env.NODE_ENV": '"production"' }
  };
  const layer = await build({
    ...options, entryPoints: ["liquid-glass.jsx"],
    banner: { js: "/*! Liquid Glass UI · MIT · Bilal Abdullah Gürşen · see ./credits.txt */" }
  });
  const css = await build({
    ...options,
    stdin: {
      resolveDir: options.absWorkingDir,
      contents: 'export { GLASS_CSS } from "./vendor/liquid-glass/glass-layer.tsx";'
    }
  });
  const { GLASS_CSS } = await import("data:text/javascript;base64," + Buffer.from(css.outputFiles[0].contents).toString("base64"));
  return {
    js: Buffer.from(layer.outputFiles[0].contents),
    styleHash: createHash("sha256").update(GLASS_CSS).digest("base64")
  };
}

export function renderBeamStyles() {
  // Libraries.dev normally emits an inline <style>. Extract just its generated
  // rules at build time to keep the existing style-src 'self' policy intact.
  const beam = JSDOM.fragment(
    renderToStaticMarkup(
      createElement(
        BorderBeam,
        {
          size: "sm",
          theme: "dark",
          colorVariant: "colorful",
          borderRadius: 36,
          strength: 0.7,
          duration: 5.2
        },
        createElement("span")
      )
    )
  );
  const instance = beam.querySelector("[data-beam]");
  if (!instance) throw new Error("Missing BorderBeam instance");
  const rules = beam.querySelector("style").textContent;
  const id = instance.dataset.beam;
  if (!id || !rules.includes(id) || !instance.querySelector("[data-beam-bloom]")) {
    throw new Error("Unexpected BorderBeam output");
  }
  return rules.replaceAll(id, "drop");
}

export async function bundleShowcase(entryPoint) {
  const result = await build({
    entryPoints: [fileURLToPath(new URL("../src/" + entryPoint, import.meta.url))],
    absWorkingDir: fileURLToPath(new URL("../", import.meta.url)),
    bundle: true,
    // Keep the React component APIs and limit the renderer to the one demo.
    // The build-time server renderer above uses the full React distribution.
    alias: {
      "react-dom/client": "preact/compat/client",
      "react-dom": "preact/compat",
      "react/jsx-runtime": "preact/jsx-runtime",
      react: "preact/compat"
    },
    format: "esm",
    platform: "browser",
    target: "es2022",
    write: false,
    jsx: "automatic",
    define: { "process.env.NODE_ENV": '"production"' },
    minify: true,
    legalComments: "eof",
    banner: { js: "/*! DropSpace demo · see ./credits.txt for third-party notices */" }
  });
  return Buffer.from(result.outputFiles[0].contents);
}
