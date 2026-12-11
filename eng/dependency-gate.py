#!/usr/bin/env python3
"""The dependency gate: OWASP Dependency-Check findings and the age of each package version on nuget.org.

    dependency-gate.py collect <packages.json> <nuget-packages-root> <scan-dir>
        Copies the .nuspec of every package `dotnet package list --include-transitive --format json` resolved into
        <scan-dir>/shipped (the dependency trees of the projects under src/, build tools included) and
        <scan-dir>/dev (packages only tests, benchmarks and samples use). Dependency-Check reads each one as an exact
        pkg:nuget coordinate; it doesn't read central package management reliably.

    dependency-gate.py vulnerabilities <dependency-check-report.json> [--min-cvss 7.0]
        Lists the findings Dependency-Check didn't suppress; fails when one is High or Critical (CVSS 7.0 or more).

    dependency-gate.py age <packages.json> [--min-days 5]
        Fails when a resolved package version was published on nuget.org less than --min-days ago (a supply-chain
        cooldown: a compromised release is usually found and unlisted within days). A date that can't be read fails too.

Each command writes a Markdown section to $GITHUB_STEP_SUMMARY when it is set. Exit codes: 0 pass, 1 gate failure.
"""

import argparse
import datetime
import gzip
import json
import os
import shutil
import sys
import urllib.error
import urllib.request
from concurrent.futures import ThreadPoolExecutor

REGISTRATION = "https://api.nuget.org/v3/registration5-gz-semver2/{id}/{version}.json"


def resolved_packages(packages_json):
    """{(id, version): group} for every resolved package; 'shipped' wins over 'dev'."""
    data = json.load(open(packages_json, encoding="utf-8"))
    found = {}
    for project in data.get("projects", []):
        path = project["path"].replace("\\", "/")
        group = "shipped" if "/src/" in path else "dev"
        for framework in project.get("frameworks", []):
            for kind in ("topLevelPackages", "transitivePackages"):
                for package in framework.get(kind, []):
                    key = (package["id"], package["resolvedVersion"])
                    if found.get(key) != "shipped":
                        found[key] = group
    return found


def summary(markdown):
    path = os.environ.get("GITHUB_STEP_SUMMARY")
    if path:
        with open(path, "a", encoding="utf-8") as f:
            f.write(markdown + "\n")


def collect(args):
    packages = resolved_packages(args.packages_json)
    missing = []
    for (package_id, version), group in sorted(packages.items()):
        source = os.path.join(args.nuget_root, package_id.lower(), version.lower(), package_id.lower() + ".nuspec")
        if not os.path.exists(source):
            missing.append(f"{package_id} {version}")
            continue
        target = os.path.join(args.scan_dir, group)
        os.makedirs(target, exist_ok=True)
        shutil.copy(source, os.path.join(target, f"{package_id}.{version}.nuspec"))
    groups = {g: sum(1 for v in packages.values() if v == g) for g in ("shipped", "dev")}
    print(f"collected {len(packages)} packages: {groups['shipped']} shipped, {groups['dev']} dev")
    if missing:
        print("FAIL: no .nuspec in the NuGet cache (run dotnet restore first): " + ", ".join(missing))
        return 1
    return 0


def score(vulnerability):
    scores = [
        vulnerability.get("cvssv2", {}).get("score"),
        vulnerability.get("cvssv3", {}).get("baseScore"),
        vulnerability.get("cvssv4", {}).get("cvssData", {}).get("baseScore"),
    ]
    return max((float(s) for s in scores if s is not None), default=None)


def vulnerabilities(args):
    report = json.load(open(args.report, encoding="utf-8"))
    rows, high = [], 0
    for dependency in report.get("dependencies", []):
        group = "shipped" if "/shipped/" in dependency.get("filePath", "") else "dev"
        for vulnerability in dependency.get("vulnerabilities", []):
            severity = (vulnerability.get("severity") or "").upper()
            value = score(vulnerability)
            is_high = severity in ("HIGH", "CRITICAL") or (value is not None and value >= args.min_cvss)
            high += is_high
            rows.append((not is_high, dependency["fileName"], group, vulnerability["name"], severity, value))
    suppressed = sum(len(d.get("suppressedVulnerabilities", [])) for d in report.get("dependencies", []))
    rows.sort()
    for low, name, group, cve, severity, value in rows:
        print(f"{'HIGH' if not low else 'low '} [{group}] {name}: {cve} {severity} {value if value is not None else ''}")
    verdict = "FAIL" if high else "PASS"
    line = (f"{verdict}: {high} High or Critical finding(s) (CVSS {args.min_cvss} or more), "
            f"{len(rows) - high} lower, {suppressed} suppressed (eng/dependency-check-suppressions.xml).")
    print(line)
    table = "".join(f"| {'**High**' if not low else 'lower'} | {name} | {group} | {cve} | {severity} | {value if value is not None else ''} |\n"
                    for low, name, group, cve, severity, value in rows)
    summary(f"### OWASP Dependency-Check\n\n{line}\n"
            + (f"\n| | Package | Used by | Finding | Severity | CVSS |\n|---|---|---|---|---|---|\n{table}" if rows else ""))
    return 1 if high else 0


def published(key):
    package_id, version = key
    url = REGISTRATION.format(id=package_id.lower(), version=version.lower())
    request = urllib.request.Request(url, headers={"Accept-Encoding": "gzip", "User-Agent": "openmapper-dependency-gate"})
    for attempt in range(3):
        try:
            # nosemgrep: dynamic-urllib-use-detected -- a fixed https://api.nuget.org URL; only the package id and version, from the restore, vary
            with urllib.request.urlopen(request, timeout=30) as response:
                body = response.read()
                if response.headers.get("Content-Encoding") == "gzip" or body[:2] == b"\x1f\x8b":
                    body = gzip.decompress(body)
                value = json.loads(body).get("published")
                return key, datetime.datetime.fromisoformat(value.replace("Z", "+00:00")) if value else None, None
        except (urllib.error.URLError, TimeoutError, ValueError) as error:
            last = error
    return key, None, str(last)


def age(args):
    packages = resolved_packages(args.packages_json)
    now = datetime.datetime.now(datetime.timezone.utc)
    with ThreadPoolExecutor(max_workers=16) as pool:
        results = list(pool.map(published, packages))
    young, unknown = [], []
    for key, when, error in results:
        if when is None:
            unknown.append((key, error or "no publish date"))
        elif when.year > 1900 and (now - when) < datetime.timedelta(days=args.min_days):
            young.append((key, when))
    young.sort(key=lambda item: item[1], reverse=True)
    for (package_id, version), when in young:
        ready = when + datetime.timedelta(days=args.min_days)
        print(f"young [{packages[(package_id, version)]}] {package_id} {version}: published {when:%Y-%m-%d %H:%M} UTC, "
              f"{(now - when).total_seconds() / 86400:.1f} days ago; passes after {ready:%Y-%m-%d %H:%M} UTC")
    for (package_id, version), error in unknown:
        print(f"unknown {package_id} {version}: {error}")
    failed = bool(young or unknown)
    line = (f"{'FAIL' if failed else 'PASS'}: {len(packages)} package versions checked; {len(young)} published less than "
            f"{args.min_days} days ago, {len(unknown)} without a readable publish date.")
    print(line)
    table = "".join(f"| {package_id} | {version} | {packages[(package_id, version)]} | {when:%Y-%m-%d %H:%M} | "
                    f"{(when + datetime.timedelta(days=args.min_days)):%Y-%m-%d %H:%M} |\n"
                    for (package_id, version), when in young)
    summary(f"### Package age (at least {args.min_days} days on nuget.org)\n\n{line}\n"
            + (f"\n| Package | Version | Used by | Published (UTC) | Passes after (UTC) |\n|---|---|---|---|---|\n{table}" if young else "")
            + "".join(f"\n- No publish date for {i} {v}: {e}" for (i, v), e in unknown))
    return 1 if failed else 0


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    commands = parser.add_subparsers(dest="command", required=True)
    c = commands.add_parser("collect")
    c.add_argument("packages_json")
    c.add_argument("nuget_root")
    c.add_argument("scan_dir")
    v = commands.add_parser("vulnerabilities")
    v.add_argument("report")
    v.add_argument("--min-cvss", type=float, default=7.0)
    a = commands.add_parser("age")
    a.add_argument("packages_json")
    a.add_argument("--min-days", type=float, default=5)
    args = parser.parse_args()
    return {"collect": collect, "vulnerabilities": vulnerabilities, "age": age}[args.command](args)


if __name__ == "__main__":
    sys.exit(main())
