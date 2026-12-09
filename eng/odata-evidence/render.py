#!/usr/bin/env python3
"""Renders real command output as an HTML evidence page for a screenshot (validation-screenshots/ convention).

Usage: python3 -I render.py OUT.html "Title" "Section heading=path/to/log" ["Heading=log" ...]
- `dotnet test` summary lines ("Passed!  - Failed: 0, Passed: N, ... - X.dll (net10.0)") become a table.
- Other lines are shown verbatim; OK/PASS/MATCH lines are green and FAIL/error lines are red.
Nothing is summarized or rewritten: the page shows what the logs say, with each log's path and timestamp.
"""
import datetime
import html
import os
import re
import sys

TEST = re.compile(r"^(Passed!|Failed!)\s+-\s+Failed:\s+(\d+),\s+Passed:\s+(\d+),\s+Skipped:\s+(\d+),\s+Total:\s+(\d+).*? - (\S+)\.dll \((\S+)\)")


def section(heading, path):
    with open(path, encoding="utf-8", errors="replace") as f:
        lines = [l.rstrip("\n") for l in f]
    stamp = datetime.datetime.fromtimestamp(os.path.getmtime(path)).strftime("%Y-%m-%d %H:%M")
    out = [f"<h2>{html.escape(heading)}</h2><div class='src'>{html.escape(os.path.relpath(path))} · {stamp}</div>"]
    tests = [m.groups() for m in map(TEST.match, lines) if m]
    if tests:
        out.append("<table><tr><th>Assembly</th><th>TFM</th><th>Passed</th><th>Failed</th><th>Skipped</th><th>Outcome</th></tr>")
        for outcome, failed, passed, skipped, total, asm, tfm in sorted(tests, key=lambda t: (t[5], t[6])):
            ok = outcome == "Passed!" and failed == "0"
            out.append(f"<tr><td>{html.escape(asm)}</td><td>{tfm}</td><td class='n'>{passed}</td><td class='n'>{failed}</td>"
                       f"<td class='n'>{skipped}</td><td class='{'ok' if ok else 'bad'}'>{'Passed' if ok else 'Failed'}</td></tr>")
        total_p = sum(int(t[2]) for t in tests)
        total_f = sum(int(t[1]) for t in tests)
        out.append(f"<tr class='sum'><td>All</td><td></td><td class='n'>{total_p}</td><td class='n'>{total_f}</td><td></td>"
                   f"<td class='{'ok' if total_f == 0 else 'bad'}'>{'Passed' if total_f == 0 else 'Failed'}</td></tr></table>")
        lines = [l for l in lines if not TEST.match(l)]
    body = []
    for l in lines:
        ok = re.search(r"\b(OK|PASS|MATCH)\b|^\s*0 bad responses\b", l)
        bad = re.search(r"\bFAIL(ED)?\b|^\s*error\b|: error\b|\berror [A-Z]{2,}\d+", l)
        cls = "ok" if ok else "bad" if bad else ""
        body.append(f"<span class='{cls}'>{html.escape(l)}</span>" if cls else html.escape(l))
    if any(x.strip() for x in lines):
        out.append("<pre>" + "\n".join(body) + "</pre>")
    elif not tests:
        out.append("<pre class='empty'>(empty file: nothing reported)</pre>")
    return "\n".join(out)


def main():
    out, title, *specs = sys.argv[1:]
    parts = [section(*s.split("=", 1)) for s in specs]
    page = f"""<!DOCTYPE html><html><head><meta charset="utf-8"><title>{html.escape(title)}</title><style>
body {{ background:#0f1115; color:#e6e6e6; font:14px -apple-system,BlinkMacSystemFont,'Segoe UI',sans-serif; margin:24px; }}
h1 {{ font-size:22px; margin:0 0 6px; }} h2 {{ font-size:16px; margin:22px 0 2px; }}
.src {{ color:#8b949e; font-size:12px; margin-bottom:8px; }}
pre {{ font:12px/1.45 ui-monospace,Menlo,monospace; background:#161b22; padding:10px 12px; border-radius:6px; white-space:pre-wrap; margin:0; }}
pre.empty {{ color:#8b949e; }}
table {{ border-collapse:collapse; font:13px ui-monospace,Menlo,monospace; margin-bottom:6px; }}
th, td {{ padding:4px 14px; border-bottom:1px solid #2d333b; text-align:left; }} th {{ color:#8b949e; font-weight:600; }}
td.n {{ text-align:right; }} tr.sum td {{ font-weight:700; }}
.ok {{ color:#3fb950; }} .bad {{ color:#f85149; }}
</style></head><body><h1>{html.escape(title)}</h1>
<div class="src">Rendered {datetime.datetime.now():%Y-%m-%d %H:%M} by eng/odata-evidence/render.py from the logs named below; nothing is summarized or rewritten.</div>
{''.join(parts)}</body></html>"""
    with open(out, "w", encoding="utf-8") as f:
        f.write(page)
    print(out)


if __name__ == "__main__":
    main()
