#!/usr/bin/env python3
"""Scoped coverage gate for the platform health/observability modules.

Reads the Cobertura report produced by coverlet and computes aggregate
line/branch coverage over ONLY the scoped files (newly owned operational
code), mirroring the reference's scoped coverage gate. Legacy business code
is deliberately out of scope.

Exit codes:
  0 — gate satisfied
  2 — report/scope problems (missing report, malformed XML, no scoped files)
  3 — coverage below the required thresholds

Usage:
  coverage_gate.py --cobertura artifacts/.../coverage.cobertura.xml \
      [--min-line 0.95] [--min-branch 0.95] [--summary-path FILE]
"""

from __future__ import annotations

import argparse
import os
import re
import sys
import xml.etree.ElementTree as ET

DEFAULT_SCOPES = (
    "Shared/Agrovesto.Backend.API/Observability/",
    "Shared/Agrovesto.Backend.API/Health/",
    "Shared/Agrovesto.Backend.API/Configuration/",
    "Shared/Agrovesto.Backend.API/Extensions/Platform",
)

# Folder fragments that identify scope even when the report stores absolute
# paths or paths rooted elsewhere (CI agents, containers).
SCOPE_MARKERS = ("/Observability/", "/Health/", "/Configuration/", "/Extensions/Platform")


def normalize(path: str) -> str:
    return path.replace("\\", "/")


def in_scope(filename: str, scopes: tuple[str, ...]) -> bool:
    norm = normalize(filename)
    for scope in scopes:
        if normalize(scope) in norm:
            return True
    return any(marker in norm for marker in SCOPE_MARKERS)


def parse_condition_coverage(value: str) -> tuple[int, int]:
    match = re.search(r"\((\d+)\s*/\s*(\d+)\)", value or "")
    if not match:
        return (0, 0)
    return (int(match.group(1)), int(match.group(2)))


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--cobertura", required=True, help="Path to coverage.cobertura.xml")
    parser.add_argument("--min-line", type=float, default=0.95)
    parser.add_argument("--min-branch", type=float, default=0.95)
    parser.add_argument("--scopes", nargs="*", default=list(DEFAULT_SCOPES))
    parser.add_argument("--summary-path", default=os.environ.get("GITHUB_STEP_SUMMARY", ""))
    args = parser.parse_args()

    report_path = args.cobertura
    if not os.path.isfile(report_path):
        print(f"::error::coverage report not found: {report_path}")
        return 2

    try:
        tree = ET.parse(report_path)
    except ET.ParseError as error:
        print(f"::error::coverage report is not valid XML: {error}")
        return 2

    state = {
        "lines": 0,
        "lines_covered": 0,
        "branches": 0,
        "branches_covered": 0,
    }
    per_file: list[tuple[str, float, float, bool]] = []
    scoped_files = 0

    for class_el in tree.getroot().iter("class"):
        filename = class_el.get("filename") or ""
        if not in_scope(filename, tuple(args.scopes)):
            continue
        scoped_files += 1

        lines_total = lines_covered = branches_total = branches_covered = 0
        for line_el in class_el.iter("line"):
            lines_total += 1
            if int(line_el.get("hits", "0")) > 0:
                lines_covered += 1
            if line_el.get("branch") == "true":
                covered, total = parse_condition_coverage(line_el.get("condition-coverage", ""))
                branches_covered += covered
                branches_total += total

        state["lines"] += lines_total
        state["lines_covered"] += lines_covered
        state["branches"] += branches_total
        state["branches_covered"] += branches_covered

        file_line = (lines_covered / lines_total) if lines_total else 1.0
        file_branch = (branches_covered / branches_total) if branches_total else 1.0
        per_file.append((
            filename,
            file_line,
            file_branch,
            file_line >= args.min_line and file_branch >= args.min_branch,
        ))

    if scoped_files == 0:
        print("::error::no files in the coverage scope were found in the report. "
              "The scoping gate cannot pass vacuously — check the runsettings include filters.")
        return 2

    line_rate = (state["lines_covered"] / state["lines"]) if state["lines"] else 1.0
    branch_rate = (state["branches_covered"] / state["branches"]) if state["branches"] else 1.0

    summary_lines = [
        "## Scoped coverage gate",
        "",
        f"Scope: `{', '.join(args.scopes)}`",
        "",
        f"- Scoped files: **{scoped_files}**",
        f"- Line coverage: **{line_rate:.2%}** ({state['lines_covered']}/{state['lines']}) — required {args.min_line:.0%}",
        f"- Branch coverage: **{branch_rate:.2%}** ({state['branches_covered']}/{state['branches']}) — required {args.min_branch:.0%}",
        "",
    ]
    failing = [row for row in per_file if not row[3]]
    if failing:
        summary_lines.append("Files below the gate:")
        summary_lines.append("")
        summary_lines.append("| file | line | branch |")
        summary_lines.append("| --- | --- | --- |")
        for filename, line, branch, _ in failing:
            summary_lines.append(f"| `{filename}` | {line:.1%} | {branch:.1%} |")

    summary = "\n".join(summary_lines)
    print(summary)
    if args.summary_path:
        with open(args.summary_path, "a", encoding="utf-8") as handle:
            handle.write(summary + "\n")

    if line_rate < args.min_line or branch_rate < args.min_branch:
        print(f"::error::scoped coverage gate failed: line {line_rate:.2%} >= {args.min_line:.0%}, "
              f"branch {branch_rate:.2%} >= {args.min_branch:.0%} required")
        return 3

    print("scoped coverage gate passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
