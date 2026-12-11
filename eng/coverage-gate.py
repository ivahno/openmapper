#!/usr/bin/env python3
"""Line-coverage gate over every Cobertura report under a directory.

Usage: eng/coverage-gate.py <results-dir> <minimum-percent>

Reports are merged, not summed: a line counts once, keyed by (assembly, file, line), and is
covered when any test run covered it. Summing per-run totals counted the same lines once per
target framework and counted modules as 0% in runs that skipped their tests (for example the
SQL integration tests outside their lane), which made the figure meaningless.
"""
import glob
import os
import sys
import xml.etree.ElementTree as ET
from collections import defaultdict


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    results_dir, minimum = sys.argv[1], float(sys.argv[2])
    files = glob.glob(os.path.join(results_dir, "**", "coverage.cobertura.xml"), recursive=True)
    if not files:
        print("::warning::No coverage files found, skipping gate")
        return 0

    lines = {}  # (package, filename, line) -> covered
    for path in files:
        # nosemgrep: use-defused-xml-parse -- parses the coverage files this run's tests wrote; ElementTree resolves no external entities and expat 2.4.1+ limits entity expansion
        root = ET.parse(path).getroot()
        for package in root.iterfind("packages/package"):
            name = package.get("name", "")
            for cls in package.iterfind("classes/class"):
                filename = cls.get("filename", "")
                for line in cls.iterfind("lines/line"):
                    key = (name, filename, int(line.get("number", "0")))
                    covered = int(line.get("hits", "0")) > 0
                    lines[key] = lines.get(key, False) or covered

    if not lines:
        print("::warning::No coverable lines found, skipping gate")
        return 0

    per_package = defaultdict(lambda: [0, 0])
    for (package, _, _), covered in lines.items():
        per_package[package][1] += 1
        per_package[package][0] += 1 if covered else 0
    for package, (covered, total) in sorted(per_package.items()):
        print(f"  {package}: {covered * 100 / total:.1f}% ({covered}/{total})")

    covered = sum(1 for c in lines.values() if c)
    percent = covered * 100 / len(lines)
    print(f"Overall line coverage: {percent:.1f}% ({covered}/{len(lines)}) from {len(files)} reports")
    if percent < minimum:
        print(f"::error::Line coverage {percent:.1f}% is below {minimum:g}% threshold")
        return 1
    return 0


if __name__ == "__main__":
    sys.exit(main())
