# Maintainer Documentation

This folder holds the documentation for the maintainers of Silverback: the architecture decision records (`adr/`), the
descriptions of the flows, state machines and other internals that the code alone doesn't make obvious, and the rules of the
maintenance tasks.

Start with [architecture.md](architecture.md), the overview of the packages and their pipelines. The maintenance tasks are covered by:

- [release-lines.md](release-lines.md): the release lines of the major versions, the forward-ports between them and the dependency
  updates.
- [release-notes.md](release-notes.md): how to write the release notes entries.
- [investigation-reports.md](investigation-reports.md): how to write and keep the investigation reports in `temp/`.

The user documentation (guides, samples, API reference and release notes) is the DocFX site in [`site/`](../site), published to
[silverback-messaging.net](https://silverback-messaging.net).
