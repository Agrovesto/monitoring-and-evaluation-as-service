#!/usr/bin/env python3
"""Print the findings from a Trivy SARIF report, grouped by severity.

GitHub code scanning needs Advanced Security, which is not available on the
private repository this pipeline runs against, so the SARIF is published as a
build artifact and summarised here instead. Keeps the same information visible
in the job log that would otherwise show up in the Security tab.
"""

from __future__ import annotations

import json
import sys
from collections import Counter


def main(argv: list[str]) -> int:
    if len(argv) != 2:
        print(f"usage: {argv[0]} <report.sarif>", file=sys.stderr)
        return 2

    with open(argv[1], encoding="utf-8") as handle:
        doc = json.load(handle)

    rows: list[tuple[str, str, str]] = []
    for run in doc.get("runs", []):
        for result in run.get("results", []):
            level = result.get("level", "warning")
            rule = result.get("ruleId") or "unknown"
            message = (result.get("message") or {}).get("text", "").strip()
            location = ""
            for place in result.get("locations", []):
                uri = place.get("physicalLocation", {}).get("artifactLocation", {}).get("uri")
                if uri:
                    location = uri
                    break
            detail = f"{message} ({location})" if location else message
            rows.append((level, rule, detail))

    if not rows:
        print("0 findings at the configured severity threshold")
        return 0

    counts = Counter(level for level, _, _ in rows)
    summary = ", ".join(f"{count} {level}" for level, count in sorted(counts.items()))
    print(f"{len(rows)} finding(s): {summary}")
    for level, rule, detail in rows:
        print(f"  [{level}] {rule}: {detail}")

    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
