#!/usr/bin/env python3
"""Fail a CI lane whose tests were all skipped or never ran.

Usage: eng/assert-tests-ran.py <results-dir> <expected-trx-files>

Every TRX file under <results-dir> must contain run tests and no skipped ones, and there
must be at least <expected-trx-files> of them (one per target framework). A lane that silently
skips everything (e.g. a broken environment variable or trait filter) therefore fails.
"""
import glob
import os
import sys
import xml.etree.ElementTree as ET

NS = {"t": "http://microsoft.com/schemas/VisualStudio/TeamTest/2010"}


def main() -> int:
    if len(sys.argv) != 3:
        print(__doc__)
        return 2
    results_dir, expected = sys.argv[1], int(sys.argv[2])
    files = sorted(glob.glob(os.path.join(results_dir, "**", "*.trx"), recursive=True))
    ok = len(files) >= expected
    if not ok:
        print(f"FAIL: expected at least {expected} TRX files in {results_dir}, found {len(files)}")
    for path in files:
        # Count per-test outcomes: skipped tests are "NotExecuted" results, which the
        # summary counters don't report.
        # nosemgrep: use-defused-xml-parse -- parses the TRX files this run's tests wrote; ElementTree resolves no external entities and expat 2.4.1+ limits entity expansion
        outcomes = [r.get("outcome", "") for r in ET.parse(path).getroot().iterfind("t:Results/t:UnitTestResult", NS)]
        ran = sum(1 for o in outcomes if o in ("Passed", "Failed"))
        skipped = sum(1 for o in outcomes if o == "NotExecuted")
        status = "ok" if ran > 0 and skipped == 0 else "FAIL"
        print(f"{status}: {os.path.basename(path)} ran={ran} skipped={skipped}")
        ok = ok and status == "ok"
    return 0 if ok else 1


if __name__ == "__main__":
    sys.exit(main())
