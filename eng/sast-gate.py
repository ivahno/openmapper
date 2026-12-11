#!/usr/bin/env python3
"""The SAST gate: Semgrep Community Edition findings (eng/sast.sh runs the scan).

    sast-gate.py <semgrep.json> --root <repo> [--mode enforce|override|report] [--min-severity MEDIUM]

A finding blocks when its severity is --min-severity or above. Semgrep's levels map to ERROR = High,
WARNING = Medium, INFO = Low; Critical, High, Medium and Low pass through as they are. A finding is addressed by
fixing the code or by a suppression comment on the flagged line or the line above it, which names the rule and
gives the reason:

    // nosemgrep: csharp-sqli -- the only interpolated value is a bracket-quoted identifier

A suppression without a rule id hides every rule on its line, and one without a reason can't be reviewed: both block
like a finding. Error-level scan errors (a scan that didn't finish) block too; parse warnings are listed only.

--mode enforce fails (exit 1) on anything that blocks. override (a pull request with the sast-override label) and
report (pushes, the weekly run) list the same things as warnings and pass. Writes a Markdown section to
$GITHUB_STEP_SUMMARY and GitHub annotations when they are available. Exit codes: 0 pass, 1 gate failure.
"""

import argparse
import json
import os
import re
import sys

RANK = {"LOW": 1, "MEDIUM": 2, "HIGH": 3, "CRITICAL": 4}
LEGACY = {"INFO": "LOW", "WARNING": "MEDIUM", "ERROR": "HIGH", "INVENTORY": "LOW", "EXPERIMENT": "LOW"}

# Semgrep honours both spellings, with or without rule ids; the word is split so this file doesn't match itself.
WORD = "no" + "sem"
MARKER = re.compile(rf"\b{WORD}(?:grep)?\b(.*)", re.IGNORECASE)
VALID = re.compile(r"^:\s*[\w.-]+(?:\s*,\s*[\w.-]+)*\s+--\s+\S")


def severity(result):
    value = str(result["extra"].get("severity", "")).upper()
    return LEGACY.get(value, value if value in RANK else "LOW")


def escape(text, prop=False):
    text = str(text).replace("%", "%25").replace("\r", "%0D").replace("\n", "%0A")
    return text.replace(":", "%3A").replace(",", "%2C") if prop else text


def annotate(level, path, line, title, message):
    if os.environ.get("GITHUB_ACTIONS") == "true":
        print(f"::{level} file={escape(path, True)},line={line},title={escape(title, True)}::{escape(message)}")


def summary(markdown):
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as f:
            f.write(markdown + "\n")


def suppressions(root, paths):
    """(path, line, text, valid) for every suppression comment in the scanned files, except prose (Markdown) and this
    file, whose docstring shows the syntax."""
    found = []
    for path in sorted(paths):
        if path.lower().endswith(".md") or path == "eng/sast-gate.py":
            continue
        try:
            with open(os.path.join(root, path), encoding="utf-8") as f:
                lines = f.read().splitlines()
        except (OSError, UnicodeDecodeError):
            continue
        for number, line in enumerate(lines, 1):
            match = MARKER.search(line)
            if match:
                found.append((path, number, line.strip(), bool(VALID.match(match.group(1)))))
    return found


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("report")
    parser.add_argument("--root", required=True)
    parser.add_argument("--mode", choices=["enforce", "override", "report"], default="enforce")
    parser.add_argument("--min-severity", choices=list(RANK), default="MEDIUM")
    args = parser.parse_args()

    data = json.load(open(args.report, encoding="utf-8"))
    scanned = data.get("paths", {}).get("scanned", [])
    threshold = RANK[args.min_severity]
    level = "error" if args.mode == "enforce" else "warning"

    rows = sorted(((RANK[severity(r)], severity(r), r) for r in data.get("results", [])),
                  key=lambda row: (-row[0], row[2]["path"], row[2]["start"]["line"]))
    blocking = [row for row in rows if row[0] >= threshold]
    lower = [row for row in rows if row[0] < threshold]
    marks = suppressions(args.root, scanned)
    invalid = [m for m in marks if not m[3]]
    fatal = [e for e in data.get("errors", []) if str(e.get("level", "error")).lower() == "error"]
    warnings = [e for e in data.get("errors", []) if e not in fatal]

    for _, name, r in rows:
        rule = r["check_id"].rsplit(".", 1)[-1]
        line = r["start"]["line"]
        print(f"{name:8} {r['path']}:{line} {r['check_id']}")
        if RANK[name] >= threshold:
            annotate(level, r["path"], line, f"SAST {name}: {rule}",
                     f"{r['extra'].get('message', '')} Fix it, or suppress it on this line or the line above with "
                     f"'{WORD}grep: {rule} -- <reason>'. Rule: {r['extra'].get('metadata', {}).get('source', r['check_id'])}")
    for path, number, text, _ in invalid:
        print(f"SUPPRESSION {path}:{number} needs a rule id and a reason: {text}")
        annotate(level, path, number, "SAST suppression without a rule id or reason",
                 f"Write it as '{WORD}grep: <rule-id> -- <reason>'. Without a rule id it hides every rule on the line; "
                 "without a reason it can't be reviewed.")
    for e in fatal:
        print(f"SCAN ERROR {e.get('type')}: {e.get('message', '')[:300]}")
    if not scanned:
        print("SCAN ERROR: Semgrep scanned no files")

    failed = bool(blocking or invalid or fatal or not scanned)
    verdict = "PASS" if not failed else ("FAIL" if args.mode == "enforce" else "WARN")
    line = (f"{verdict}: {len(scanned)} files scanned; {len(blocking)} finding(s) at {args.min_severity} or above, "
            f"{len(lower)} lower; {len(marks)} suppression comment(s), {len(invalid)} without a rule id and a reason; "
            f"{len(fatal)} scan error(s), {len(warnings)} parse warning(s).")
    if failed and args.mode == "override":
        line += " The sast-override label lets this pull request through."
    print(line)

    table = "".join(f"| {name} | `{r['path']}:{r['start']['line']}` | [{r['check_id'].rsplit('.', 1)[-1]}]"
                    f"({r['extra'].get('metadata', {}).get('source', '')}) |\n" for _, name, r in rows)
    marked = "".join(f"| {'yes' if ok else '**no**'} | `{path}:{number}` | `{text[:160].replace('|', '/')}` |\n"
                     for path, number, text, ok in marks)
    summary(f"### SAST (Semgrep Community Edition)\n\n{line}\n"
            + (f"\n| Severity | Location | Rule |\n|---|---|---|\n{table}" if rows else "")
            + (f"\n<details><summary>Suppression comments ({len(marks)})</summary>\n\n"
               f"| Valid | Location | Comment |\n|---|---|---|\n{marked}\n</details>\n" if marks else "")
            + "".join(f"\n- Scan error: {e.get('message', '')[:300]}" for e in fatal))
    return 1 if failed and args.mode == "enforce" else 0


if __name__ == "__main__":
    sys.exit(main())
