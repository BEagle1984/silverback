# Investigation Reports

How to write and keep the reports of an investigation, such as a flaky test or a broker client behavior.

- Write the reports as human-readable Markdown, in the repository's top-level `temp/` directory. Keep one current summary per
  investigation, updating the findings, evidence and status instead of accumulating overlapping reports. Distinguish committed fixes,
  pending fixes and open issues.
- Give reports meaningful names including the creation date: `YYYY-MM-DD-description.md`, for example
  `2026-09-18-kafka-rebalance-findings.md`. Keep the filename stable when updating an existing summary; update the date inside it.
- Do not retain disposable editing scripts, scratch projects, build output or duplicate logs in `temp/`.
- Put test logs, TRX files and other generated evidence in the existing test/tool output directories. Retain only evidence needed for
  unresolved findings or meaningful verification, reference it from the report, and remove redundant outputs.
- Do not commit or force-add reports, add them as Solution Items, or create permanent documentation links to individual
  temporary files. Keep maintained documentation in its normal location.
