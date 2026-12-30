---
uid: ai-agents
title: Using AI Coding Agents
description: "Install the Silverback agent skill in GitHub Copilot, Codex, Claude Code and other AI coding agents, to help them write idiomatic Silverback code."
---

# Using AI Coding Agents

AI coding agents know Silverback only from their training data, which is mostly about older versions. Silverback therefore ships an [agent skill](https://agentskills.io): a set of instructions that the agent loads when it works with Silverback. It covers which API to use for each scenario, the common mistakes, the differences from v4 and where to find the default settings and the samples.

The skill follows the open Agent Skills standard, so it works with GitHub Copilot, Codex, Claude Code, Cursor, Gemini CLI and any other agent supporting it.

## Install the Skill

Install the skill in the repository of your application and commit it, so that it's available to the whole team and to the agents running in the cloud. Choose one of the following methods.

### From the NuGet Package

The skill is included in the `Silverback.Integration.Kafka` and `Silverback.Integration.MQTT` packages, starting with version 5.11.0. This method always installs the skill matching the version your application references.

The [dotnet-package-skills](https://www.nuget.org/packages/dotnet-package-skills) tool, currently in preview, installs the skills of all the packages that your projects reference directly:

```bash
dotnet tool install --global dotnet-package-skills --prerelease
dotnet-package-skills install
```

The skill is copied to `.agents/skills`, which is read by GitHub Copilot, Codex and most of the other agents. For Claude Code, add `--destination .claude/skills`.

Run `dotnet-package-skills install` again after updating Silverback, to update the skill too.

> [!Note]
> If your application references both the Kafka and the MQTT package, specify one of them with its exact version, since the tool doesn't install a skill that is found in multiple packages: `dotnet-package-skills install --package Silverback.Integration.Kafka@5.11.0`. Do the same if it references the package only indirectly (e.g. through `Silverback.Integration.Kafka.SchemaRegistry`), and specify the new version when updating.

### With the GitHub CLI

The [GitHub CLI](https://cli.github.com/) (version 2.90 or newer) installs the skill of the latest release from the Silverback repository:

```bash
gh skill install BEagle1984/silverback silverback --agent github-copilot
```

Replace `github-copilot` with `codex`, `claude-code` or the name of another agent. To install the skill of a specific version, add for example `--pin v5.11.0`.

### With the Skills CLI

With Node.js installed, the [skills](https://github.com/vercel-labs/skills) CLI detects the agents you use:

```bash
npx skills add BEagle1984/silverback --skill silverback
```

### Manually

Copy the [skills/silverback](https://github.com/BEagle1984/silverback/tree/main/skills/silverback) folder to the folder read by your agent:

| Agent | Folder |
| :-- | :-- |
| GitHub Copilot | `.agents/skills`, `.github/skills` or `.claude/skills` |
| Codex | `.agents/skills` |
| Claude Code | `.claude/skills` |

## Use the Skill

The agent loads the skill on its own when a task involves Silverback. To make sure that it does, mention it in the instructions of your repository (e.g. `AGENTS.md`, `CLAUDE.md` or `.github/copilot-instructions.md`):

```markdown
This project uses Silverback for Kafka. Use the `silverback` skill before writing or reviewing messaging code.
```

## Other Resources for the Agents

- [llms.txt](https://silverback-messaging.net/llms.txt) lists the guides, the samples and the release notes with a short description.
- [Context7](https://context7.com/beagle1984/silverback) serves the Silverback documentation to the agents via MCP.
- The XML documentation in the NuGet packages describes the whole public API, including the default settings.

## Additional Resources

- <xref:quickstart>
- <xref:setup>
- <xref:producing>
- <xref:consuming>
