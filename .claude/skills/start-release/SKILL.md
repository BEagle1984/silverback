---
name: start-release
description: Open a new Silverback release (for example 5.7.0) by bumping the version in Directory.Build.props and adding its chapter at the top of the release notes. Use when asked to start, open or begin a new release or version.
metadata:
  internal: "true"
---

# Start a new release

Opening a release touches two files. Work on `main` from the repository root unless told otherwise: a release of the next major
goes on its release line (e.g. `release/6.x`, see the release lines in `AGENTS.md`).

Start with a patch version (5.6.1) when the release begins with a fix, and a minor version (5.7.0) when it begins with a feature. If a feature lands later in a patch release, promote it to the next minor version by repeating both steps on the existing chapter instead of adding a new one.

## 1. Bump the version

In `Directory.Build.props`, set `BaseVersion` to the new version, keeping the `$(BaseVersionSuffix)` reference:

```xml
<BaseVersion>5.7.0$(BaseVersionSuffix)</BaseVersion>
```

Leave `BaseVersionSuffix` as it is unless the user asks for a pre-release (for example `-beta.1`). On `main` a pre-release's chapter
is renamed for each pre-release, up to the final version, while on the next major's line each pre-release gets a chapter of its own
(for example `6.0.0-alpha.2` above `6.0.0-alpha.1`).

If the current version has no release notes date yet (see below) and its `v<version>` tag doesn't exist, it was never released
(the release workflow adds the date through a pull request, so a released version can still lack it on `main` for a while): ask whether to rename that chapter to the new version instead of adding another one.

## 2. Add the release notes chapter

The release notes live in `site/changelog/<major>00.md` (`500.md` for 5.x, `600.md` for 6.x). Insert the new chapter directly under the `# Silverback <major> Release Notes` title, above the previous release:

```markdown
## [5.7.0](https://github.com/BEagle1984/silverback/releases/tag/v5.7.0)

```

- Add only the heading. The `### What's New`, `### Fixes` and `### Breaking Changes` sections are added later, together with the first entry that needs them.
- Do not add the `<p class="release-date">...` line: it is added when the release is published.

### New major version

For a new major version, create `site/changelog/<major>00.md` following the previous file's front matter and title (`uid: releases-<major>00`, `# Silverback <major> Release Notes`), add it at the top of `site/changelog/toc.yml`, and update the links to the latest release notes (`<xref:releases-<major>00>` in `site/about.md`). Ask before changing references in the migration guides.

## 3. Commit

Do not create a dedicated commit for opening the release: include these changes in the commit of the first fix or feature of the release.
