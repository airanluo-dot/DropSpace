// Presentation only. Accept the installation instructions used in official releases,
// leaving ambiguous requirements to the release notes.
export function windowsRequirement(body) {
  const pattern = /(?:\brequires|^[ \t]*for)\s+(?:(?:64-bit|x64)\s+)?Windows(?:\s+(10|11))?(?:\s+x64)?\s+build\s+(\d+)\s+or\s+later\b/gim;
  const requirements = new Map();
  for (const [, version = "", build] of String(body ?? "").matchAll(pattern)) {
    requirements.set(`${version}:${build}`, { version, build: Number(build) });
  }
  if (requirements.size !== 1) return null;
  const [requirement] = requirements.values();
  return Number.isSafeInteger(requirement.build) && requirement.build > 0 ? requirement : null;
}

export function stableRequirements(release, locale, translate, requirement = windowsRequirement(release.body)) {
  const channel = translate("release.stable");
  if (!requirement) return translate("requirements.unknown", { channel, tag: release.tagName, hint: translate("requirements.hint") });
  const windows = requirement.version ? `Windows ${requirement.version}` : "Windows";
  const build = new Intl.NumberFormat(locale, { useGrouping: false }).format(requirement.build);
  return translate("requirements.minimum", { channel, tag: release.tagName, windows, build });
}
