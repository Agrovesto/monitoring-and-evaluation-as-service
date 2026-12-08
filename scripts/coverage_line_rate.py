#!/usr/bin/env python3
"""Print the line rate of one assembly from a Cobertura report.

The legacy CI measured coverage across the whole solution, where most of the
shared projects are untested, so the number was meaningless (0.1%). This reads
the single assembly the workflow actually guards.
"""
import sys
import xml.etree.ElementTree as ET

ASSEMBLY = "Agrovesto.Backend.MonitoringEvaluation.API"


def main() -> int:
    if len(sys.argv) != 2:
        print(f"usage: {sys.argv[0]} coverage.cobertura.xml", file=sys.stderr)
        return 2

    root = ET.parse(sys.argv[1]).getroot()
    package = next(
        (p for p in root.iter("package") if p.get("name", "") == ASSEMBLY), None)

    if package is None:
        print(f"assembly {ASSEMBLY} not found in {sys.argv[1]}", file=sys.stderr)
        return 1

    print(f"{float(package.get('line-rate', '0')) * 100:.2f}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
