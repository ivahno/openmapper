"""The native OData sample against Microsoft.AspNetCore.OData + EF Core on the same database and URLs
(docs/odata-benchmarks.md; run by eng/odata-bench.sh, which publishes the servers and starts the database).

  check  SETUPS.json          correctness first: the same rows (ids, counts, values) from the native sample and the
                              standard stack for every benchmark URL, on both tenants
  report OUT.json             the tables of docs/odata-benchmarks.md from a bench run
  alloc  SETUPS.json OUT.json  only the allocation pass, merged into OUT.json
  bench  SETUPS.json OUT.json [--rounds N]
                              per setup and round: cold start (spawn -> first DB-backed 200, 5 spawns), an unmeasured
                              k6 warm-up, throughput (k6, concurrent keep-alive), sequential keep-alive latency
                              (p50/p95/p99), RSS; then allocations per request (a startup hook reading
                              GC.GetTotalAllocatedBytes on the JIT servers; the EventPipe allocation counter on every
                              server when DOTNET_COUNTERS names dotnet-counters)

SETUPS.json: {"name": {"label": ..., "argv": [...], "cwd": ..., "env": {...}, "probe": "path to the hook assembly or null"}}.
Rounds interleave the setups (rotating the order), so noise from other work on the machine spreads over all of them.
"""
import http.client
import json
import os
import socket
import statistics
import subprocess
import sys
import time
import urllib.parse
from decimal import Decimal

HERE = os.path.dirname(os.path.abspath(__file__))
REPO = os.path.abspath(os.path.join(HERE, "../../.."))
sys.path.insert(0, os.path.join(REPO, "eng/odata-harness"))
from bench import EXPAND, TYPICAL  # noqa: E402  the sample's own benchmark URLs, unchanged

PORT = 5394
PROBE_PORT = 5395
DB = "Host=127.0.0.1;Port=35432;Database=odata_sample;Username=postgres;Password=odata;Maximum Pool Size=20"
HEADERS = {"X-Tenant": "1"}
Q = lambda path, d: path + "?" + urllib.parse.urlencode(d, quote_via=urllib.parse.quote, safe="")  # noqa: E731
URLS = {
    "typical": TYPICAL,
    "expand": EXPAND,
    "top10": Q("/odata/Orders", {"$top": "10"}),
    "count": Q("/odata/Orders/$count", {"$filter": "Status eq 'Paid' and Total gt 500"}),
    "select3": Q("/odata/Orders", {"$select": "Id,Number,Total"}),
    "orderby-skip": Q("/odata/Orders", {"$orderby": "CreatedAt desc", "$skip": "10", "$top": "10"}),
    "groupby": Q("/odata/Orders", {"$apply": "groupby((Status),aggregate(Total with sum as Sum,$count as Count))"}),
}
LAT_N = 1000             # sequential requests measured per URL
WARM_S = 4               # unmeasured k6 load per URL before measuring, seconds: brings the JIT servers to tier 1 (with
                         # PGO); a few seconds of sequential requests are not enough for the EF Core stack
SEQ_WARM_S = 0.5         # sequential requests per URL right before its latency run, seconds
LOAD_VUS = 16            # k6 virtual users (keep-alive connections)
LOAD_S = 8               # k6 duration per URL, seconds
ALLOC_N = 3000           # requests per URL in the allocation run
if os.environ.get("OAM_BENCH_QUICK"):   # a smoke test of the driver itself, not a measurement
    LAT_N, WARM_S, SEQ_WARM_S, LOAD_S, ALLOC_N = 50, 1, 0.2, 1, 100
K6_SCRIPT = os.path.join(HERE, "load.js")


def log(*a):
    print(*a, flush=True)


# ---------------------------------------------------------------- servers

def port_free(port):
    with socket.socket() as s:
        return s.connect_ex(("127.0.0.1", port)) != 0


def spawn(setup, probe=False):
    if not port_free(PORT):
        raise SystemExit(f"FAIL: port {PORT} is in use before starting {setup['label']}")
    env = dict(os.environ, ASPNETCORE_URLS=f"http://127.0.0.1:{PORT}", ConnectionStrings__postgres=DB,
               Database__Provider="postgres", Logging__LogLevel__Default="Warning")
    for k in ("ODATA_LOG_SQL", "Auth__Enabled", "DOTNET_STARTUP_HOOKS", "OAM_ALLOC_PROBE_PORT"):
        env.pop(k, None)
    env.update(setup.get("env", {}))
    if probe:
        env.update(DOTNET_STARTUP_HOOKS=setup["probe"], OAM_ALLOC_PROBE_PORT=str(PROBE_PORT))
    return subprocess.Popen(setup["argv"], cwd=setup["cwd"], env=env, stdout=subprocess.DEVNULL, stderr=subprocess.PIPE)


def stop(p):
    p.kill()
    p.wait()
    for _ in range(200):
        if port_free(PORT):
            return
        time.sleep(0.01)


def get(conn, path, headers=HEADERS):
    conn.request("GET", path, headers=headers)
    r = conn.getresponse()
    return r.status, r.read()


def cold_start(setup, timeout=30):
    """Spawn -> first 200 of the typical (database-backed) URL, in ms; (None, stderr) when the server dies."""
    t0 = time.perf_counter()
    p = spawn(setup)
    while time.perf_counter() - t0 < timeout:
        if p.poll() is not None:
            return None, p, p.stderr.read().decode(errors="replace")
        try:
            c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=10)
            status, body = get(c, TYPICAL)
            c.close()
            if status == 200:
                return (time.perf_counter() - t0) * 1000, p, None
            raise SystemExit(f"FAIL: {setup['label']} answered {status} to the typical URL: {body[:300]!r}")
        except (ConnectionRefusedError, ConnectionResetError, http.client.RemoteDisconnected, OSError):
            time.sleep(0.001)
    stop(p)
    return None, p, "no 200 within %ds" % timeout


def rss_mib(p):
    return int(subprocess.run(["ps", "-o", "rss=", "-p", str(p.pid)], capture_output=True, text=True).stdout.strip()) / 1024


def db_backends():
    """Client connections on this benchmark's own database container (proof the server talks to it, not another one)."""
    out = subprocess.run(["docker", "exec", "oam-bench-pg", "psql", "-U", "postgres", "-d", "odata_sample", "-tAc",
                          "SELECT count(*) FROM pg_stat_activity WHERE datname = 'odata_sample' AND backend_type = 'client backend' "
                          "AND pid <> pg_backend_pid()"], capture_output=True, text=True, check=True)
    return int(out.stdout.strip())


# ---------------------------------------------------------------- measurements

def pct(sorted_values, f):
    return sorted_values[min(len(sorted_values) - 1, int(f * len(sorted_values)))]


def warm(conn, path, seconds):
    end = time.perf_counter() + seconds
    n = 0
    while time.perf_counter() < end:
        status, body = get(conn, path)
        if status != 200:
            raise SystemExit(f"FAIL: {status} during warm-up of {path}: {body[:300]!r}")
        n += 1
    return n


def latency(conn, path, n=LAT_N):
    lat = []
    for _ in range(n):
        t = time.perf_counter()
        status, body = get(conn, path)
        lat.append((time.perf_counter() - t) * 1000)
        if status != 200:
            raise SystemExit(f"FAIL: {status} during the latency run of {path}: {body[:300]!r}")
    half = len(lat) // 2
    first, second = sorted(lat[:half]), sorted(lat[half:])
    lat.sort()
    return {"p50": pct(lat, 0.5), "p95": pct(lat, 0.95), "p99": pct(lat, 0.99), "mean": statistics.mean(lat),
            "p50_first_half": pct(first, 0.5), "p50_second_half": pct(second, 0.5)}


def throughput(path, out, seconds=LOAD_S):
    url = f"http://127.0.0.1:{PORT}{path}"
    r = subprocess.run(["k6", "run", "--quiet", "--no-color", "-e", f"URL={url}", "-e", f"VUS={LOAD_VUS}", "-e", f"DUR={seconds}s",
                        "-e", f"OUT={out}", K6_SCRIPT], capture_output=True, text=True)
    if r.returncode != 0 or not os.path.exists(out):
        raise SystemExit(f"FAIL: k6 on {path}: {r.stdout[-500:]} {r.stderr[-500:]}")
    with open(out) as f:
        m = json.load(f)["metrics"]
    os.remove(out)
    failed = m["http_req_failed"]["values"]["passes"]
    if failed:
        raise SystemExit(f"FAIL: {failed} non-200 responses under load on {path}")
    d = m["http_req_duration"]["values"]
    return {"rps": m["http_reqs"]["values"]["rate"], "requests": m["http_reqs"]["values"]["count"],
            "p50": d["med"], "p99": d["p(99)"]}


def probe_read():
    with socket.create_connection(("127.0.0.1", PROBE_PORT), timeout=5) as s:
        data = b""
        while not data.endswith(b"\n"):
            chunk = s.recv(64)
            if not chunk:
                break
            data += chunk
    return int(data.strip())


def measure_round(name, setup, work):
    res = {"label": setup["label"]}
    colds, err, p = [], None, None
    for i in range(5):
        ms, p, err = cold_start(setup)
        if ms is None:
            break
        colds.append(ms)
        if i < 4:
            stop(p)
            time.sleep(0.3)
    if err is not None:
        res["error"] = err.strip()
        log(f"  {name}: did not serve the typical URL: {err.strip().splitlines()[0] if err.strip() else '(no output)'}")
        return res
    res["cold_ms"] = colds
    backends = db_backends()
    if backends < 1:
        stop(p)
        raise SystemExit(f"FAIL: {setup['label']} has no connection on oam-bench-pg (35432): is it using another database?")
    res["db_backends"] = backends
    res["warmup_requests"] = {k: throughput(u, os.path.join(work, f"k6-{name}-{k}.json"), WARM_S)["requests"] for k, u in URLS.items()}
    res["throughput"] = {k: throughput(u, os.path.join(work, f"k6-{name}-{k}.json")) for k, u in URLS.items()}
    res["rss_after_load_mib"] = rss_mib(p)
    conn = http.client.HTTPConnection("127.0.0.1", PORT, timeout=30)
    res["latency"] = {}
    for k, u in URLS.items():
        warm(conn, u, SEQ_WARM_S)
        res["latency"][k] = latency(conn, u)
    res["rss_after_latency_mib"] = rss_mib(p)
    conn.close()
    stop(p)
    log(f"  {name}: cold {statistics.median(colds):.0f} ms; p50 " +
        ", ".join(f"{k} {v['p50']:.2f}" for k, v in res["latency"].items()) +
        f"; rps typical {res['throughput']['typical']['rps']:.0f}; RSS {res['rss_after_load_mib']:.0f}/{res['rss_after_latency_mib']:.0f} MiB")
    return res


def measure_allocations(name, setup, counters=None):
    """
    Bytes allocated per request, all threads, over ALLOC_N sequential requests per URL after a k6 warm-up, two ways:
    - "hook": GC.GetTotalAllocatedBytes(precise: true) read through the startup hook before and after (JIT only);
    - "counters": the runtime's dotnet.gc.heap.total_allocated counter through EventPipe (dotnet-counters), which also
      works in a native binary: the per-second rates are summed over the window with idle gaps on both sides, minus
      the idle rate measured first. With both on a JIT server, the two must agree (the driver prints the difference).
    """
    hook = bool(setup.get("probe"))
    p = spawn(setup, probe=hook)
    t0 = time.perf_counter()
    while True:
        if p.poll() is not None:
            raise SystemExit(f"FAIL: {name} exited during the allocation run: {p.stderr.read().decode(errors='replace')[:500]}")
        try:
            c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=10)
            if get(c, TYPICAL)[0] == 200:
                break
        except OSError:
            time.sleep(0.01)
        if time.perf_counter() - t0 > 30:
            raise SystemExit(f"FAIL: {name} did not start for the allocation run")
    if hook:
        try:
            probe_read()
        except OSError as e:
            stop(p)
            raise SystemExit(f"FAIL: the allocation probe of {name} does not answer on :{PROBE_PORT} ({e})")
    work = os.environ.get("TMPDIR", "/tmp")
    for k, u in URLS.items():
        throughput(u, os.path.join(work, f"k6-alloc-{name}-{k}.json"), WARM_S)
    gap = 3.5 if counters else 0
    collector, trace = None, os.path.join(work, f"counters-{name}-{os.getpid()}.json")
    if counters:
        duration = int(12 + len(URLS) * (2 * gap + 1 + ALLOC_N * 0.003))   # dotnet-counters stops only at --duration
        # nosemgrep: dangerous-subprocess-use-tainted-env-args -- an argument list without a shell; TMPDIR only names the output file of a local benchmark run
        collector = subprocess.Popen([counters, "collect", "-p", str(p.pid), "--counters", "System.Runtime[dotnet.gc.heap.total_allocated]",
                                      "--refresh-interval", "1", "--format", "json", "-o", trace,
                                      "--duration", time.strftime("%H:%M:%S", time.gmtime(duration))],
                                     stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        time.sleep(2)
    idle = (time.time(), None)
    time.sleep(6 if counters else 0)
    idle = (idle[0], time.time())
    windows, out = {}, {}
    for k, u in URLS.items():
        warm(c, u, SEQ_WARM_S)
        time.sleep(gap)
        before = probe_read() if hook else 0
        ts = time.time()
        for _ in range(ALLOC_N):
            status, _body = get(c, u)
            if status != 200:
                raise SystemExit(f"FAIL: {status} during the allocation run of {u}")
        windows[k] = (ts, time.time())
        out[k] = {"hook": (probe_read() - before) / ALLOC_N} if hook else {}
        time.sleep(gap)
    c.close()
    if collector:
        if collector.wait() != 0 or not os.path.exists(trace):
            stop(p)
            raise SystemExit(f"FAIL: dotnet-counters did not record {name}")
        with open(trace) as f:
            events = json.load(f)["Events"]
        os.remove(trace)
        from datetime import datetime
        rates = [(datetime.fromisoformat(e["timestamp"]).timestamp(), e["value"]) for e in events
                 if e["name"].startswith("dotnet.gc.heap.total_allocated")]
        idle_rates = sorted(v for t, v in rates if idle[0] + 1 < t <= idle[1])
        if not idle_rates:
            stop(p)
            raise SystemExit(f"FAIL: no counter values for {name} (is EventPipe available in this build?)")
        if max(t for t, _ in rates) < windows[list(URLS)[-1]][1] + 2.5:
            stop(p)
            raise SystemExit(f"FAIL: the counter recording of {name} ended before the last window (raise its --duration)")
        base = idle_rates[len(idle_rates) // 2]
        for k, (ts, te) in windows.items():
            sel = [v for t, v in rates if ts - 1.5 < t <= te + 2.5]
            out[k]["counters"] = (sum(sel) - base * len(sel)) / ALLOC_N
    stop(p)
    log(f"  {name}: bytes/request " + ", ".join(
        f"{k} " + " / ".join(f"{v:,.0f} ({m})" for m, v in r.items()) for k, r in out.items()))
    return out


# ---------------------------------------------------------------- correctness

def norm(v):
    """Representation-neutral form of a JSON value: numbers as Decimal, times as UTC instants or canonical time."""
    if isinstance(v, bool) or v is None:
        return v
    if isinstance(v, (int, float, Decimal)):
        return Decimal(str(v)).normalize()
    if isinstance(v, str):
        s = v
        if len(s) >= 20 and s[4] == "-" and s[10] == "T":
            from datetime import datetime
            try:
                return datetime.fromisoformat(s.replace("Z", "+00:00")).isoformat()
            except ValueError:
                return s
        if len(s) >= 8 and s[2] == ":" and s[5] == ":":   # Edm.TimeOfDay: 09:07:13 vs 09:07:13.0000000
            whole, _, frac = s.partition(".")
            frac = frac.rstrip("0")
            return whole + ("." + frac if frac else "")
        if ", " in s:                                    # flags enum: "Gift, Fragile" vs "Gift,Fragile"
            return s.replace(", ", ",")
        return s
    if isinstance(v, list):
        return [norm(x) for x in v]
    if isinstance(v, dict):
        return {k: norm(x) for k, x in v.items() if k not in ("@odata.context", "@odata.id")}
    return v


def representation_notes(a, c, path="", notes=None):
    """Members whose text differs while the value is the same (after norm), and members only one side writes."""
    notes = set() if notes is None else notes
    if isinstance(a, list) and isinstance(c, list):
        for x, y in zip(a, c):
            representation_notes(x, y, path, notes)
    elif isinstance(a, dict) and isinstance(c, dict):
        for k in sorted((set(a) | set(c)) - {"@odata.context"}):
            if k not in a or k not in c:
                side = "native" if k in a else "standard"
                notes.add(f"{path}{k}: written only by the {side} service ({json.dumps(a.get(k, c.get(k)))})")
            elif isinstance(a[k], (dict, list)):
                representation_notes(a[k], c[k], f"{path}{k}.", notes)
            elif a[k] != c[k] and norm(a[k]) == norm(c[k]):
                notes.add(f"{path}{k}: {json.dumps(a[k])} (native) vs {json.dumps(c[k])} (standard)")
    return notes


def tie_only(rows_a, rows_c):
    """True when the rows differ only in which expanded Lines a nested $top kept among lines with equal Quantity (the
    nested $orderby key): OData leaves the order of ties unspecified. The native composer breaks ties by the key."""
    for ra, rc in zip(rows_a, rows_c):
        if ra == rc:
            continue
        if {k: v for k, v in ra.items() if k != "Lines"} != {k: v for k, v in rc.items() if k != "Lines"}:
            return False
        if [line["Quantity"] for line in ra.get("Lines", [])] != [line["Quantity"] for line in rc.get("Lines", [])]:
            return False
    return True


def check(setups):
    native, standard = setups["a"], setups["c"]
    bodies = {}
    for name, setup in (("a", native), ("c", standard), ("b", setups["b"])):
        ms, p, err = cold_start(setup)
        if ms is None:
            raise SystemExit(f"FAIL: {setup['label']} did not start: {err}")
        conn = http.client.HTTPConnection("127.0.0.1", PORT, timeout=30)
        for tenant in ("1", "2"):
            for k, u in URLS.items():
                status, body = get(conn, u, {"X-Tenant": tenant})
                bodies[(name, tenant, k)] = (status, body.decode())
        conn.close()
        stop(p)
    ok, any_ties = True, False
    log(f"{'URL':<14}{'tenant':>7}  {'native':>10}  {'standard':>10}  result")
    for tenant in ("1", "2"):
        for k in URLS:
            (sa, ba), (sc, bc), (sb, bb) = bodies[("a", tenant, k)], bodies[("c", tenant, k)], bodies[("b", tenant, k)]
            if sa != 200 or sc != 200:
                ok = False
                log(f"{k:<14}{tenant:>7}  {sa:>10}  {sc:>10}  STATUS DIFF: {ba[:200]} | {bc[:200]}")
                continue
            if (sb, norm(json.loads(bb)) if k != "count" else bb) != (sa, norm(json.loads(ba)) if k != "count" else ba):
                ok = False
                log(f"{k:<14}{tenant:>7}  JIT sample (b) differs from the native binary (a)")
            if k == "count":
                same = ba.strip() == bc.strip()
                log(f"{k:<14}{tenant:>7}  {ba.strip():>10}  {bc.strip():>10}  {'same count' if same else 'DIFF'}")
                ok &= same
                continue
            ja, jc = json.loads(ba), json.loads(bc)
            ids_a = [r.get("Id", r.get("Status")) for r in ja["value"]]
            ids_c = [r.get("Id", r.get("Status")) for r in jc["value"]]
            count = ""
            if "@odata.count" in ja or "@odata.count" in jc:
                count = f" count {ja.get('@odata.count')}/{jc.get('@odata.count')}"
            same_ids = ids_a == ids_c and ja.get("@odata.count") == jc.get("@odata.count")
            same_values = norm(ja) == norm(jc)
            ties = not same_values and same_ids and tie_only(norm(ja)["value"], norm(jc)["value"])
            verdict = ("same rows, same values" if same_values else
                       "same rows; nested $top picks a different line among equal $orderby keys (see below)" if ties else
                       "same ids/count, VALUES DIFFER") if same_ids else "ROWS DIFFER"
            ok &= same_values or ties
            any_ties |= ties
            log(f"{k:<14}{tenant:>7}  {len(ids_a):>6} rows  {len(ids_c):>6} rows  {verdict}{count}")
            if not same_ids:
                log(f"    native ids:   {ids_a}\n    standard ids: {ids_c}")
            if not same_values:
                for ra, rc in zip(norm(ja)["value"], norm(jc)["value"]):
                    if ra != rc:
                        log(f"    order {ra.get('Id')}:\n      native:   {ra}\n      standard: {rc}")
    notes = set()
    for tenant in ("1", "2"):
        for k in URLS:
            if k != "count":
                representation_notes(json.loads(bodies[("a", tenant, k)][1]), json.loads(bodies[("c", tenant, k)][1]), "", notes)
    log("Representation differences (same value, different text; @odata.context is ignored):")
    seen = {}
    for n in sorted(notes):
        member = n.split(":")[0]
        if member not in seen:   # one example per member
            seen[member] = n
            log(f"  {n}")
    log("CHECK " + ("FAIL: see the differences above" if not ok else
                    "PASS: the same rows and values for every URL" if not any_ties else
                    "PASS: the same rows for every URL; the only value differences are which expanded lines a nested $top keeps "
                    "among lines with equal $orderby keys (listed above)"))
    return ok


# ---------------------------------------------------------------- report

def report(results):
    """Markdown tables: per setup and URL, the median over rounds (min-max of the round values in brackets)."""
    rounds = results["rounds"]
    names = [n for n in rounds[0] if "error" not in rounds[0][n]]
    label = {n: rounds[0][n]["label"] for n in rounds[0]}
    med = statistics.median
    rng = lambda xs, f="{:.2f}": f"{f.format(med(xs))} ({f.format(min(xs))}-{f.format(max(xs))})"  # noqa: E731
    log(f"\n{len(rounds)} rounds; median over rounds, (min-max) of the round values\n")
    log("| Setup | Cold start to first DB-backed 200, ms | RSS after the k6 load, MiB | RSS after the latency runs, MiB |")
    log("|---|---|---|---|")
    for n in names:
        colds = [c for r in rounds for c in r[n]["cold_ms"]]
        per_round = [med(r[n]["cold_ms"]) for r in rounds]
        log(f"| {label[n]} | {med(colds):.0f} ({min(per_round):.0f}-{max(per_round):.0f}) | "
            f"{rng([r[n]['rss_after_load_mib'] for r in rounds], '{:.0f}')} | {rng([r[n]['rss_after_latency_mib'] for r in rounds], '{:.0f}')} |")
    for n in rounds[0]:
        if "error" in rounds[0][n]:
            log(f"| {label[n]} | did not start: {rounds[0][n]['error'].splitlines()[0]} | | |")
    for metric, title in (("p50", "p50"), ("p95", "p95"), ("p99", "p99")):
        log(f"\nSequential keep-alive latency, {title}, ms ({LAT_N} requests per URL, after the k6 warm-up and load)\n")
        log("| URL | " + " | ".join(label[n] for n in names) + " |")
        log("|---|" + "---|" * len(names))
        for k in results["urls"]:
            log(f"| {k} | " + " | ".join(rng([r[n]["latency"][k][metric] for r in rounds]) for n in names) + " |")
    log(f"\nThroughput, requests/s (k6, {results['params']['k6_vus']} keep-alive connections, {results['params']['k6_seconds']} s per URL)\n")
    log("| URL | " + " | ".join(label[n] for n in names) + " |")
    log("|---|" + "---|" * len(names))
    for k in results["urls"]:
        log(f"| {k} | " + " | ".join(rng([r[n]["throughput"][k]["rps"] for r in rounds], "{:.0f}") for n in names) + " |")
    log("\nLatency under that load, p50 / p99 ms (median over rounds)\n")
    log("| URL | " + " | ".join(label[n] for n in names) + " |")
    log("|---|" + "---|" * len(names))
    for k in results["urls"]:
        log(f"| {k} | " + " | ".join(f"{med([r[n]['throughput'][k]['p50'] for r in rounds]):.2f} / {med([r[n]['throughput'][k]['p99'] for r in rounds]):.2f}"
                                     for n in names) + " |")
    if results["allocations"]:
        alloc = results["allocations"]
        cols = [(n, m) for n in alloc for m in ("counters", "hook") if all(m in alloc[n][k] for k in results["urls"])]
        log(f"\nAllocated bytes per request ({results['params']['alloc_requests']} sequential requests per URL after a k6 warm-up; "
            "hook = GC.GetTotalAllocatedBytes(precise) through a startup hook, JIT only; counter = the runtime's "
            "dotnet.gc.heap.total_allocated through EventPipe)\n")
        log("| URL | " + " | ".join(f"{label[n]}, {'counter' if m == 'counters' else 'hook'}" for n, m in cols) + " |")
        log("|---|" + "---|" * len(cols))
        for k in results["urls"]:
            log(f"| {k} | " + " | ".join(f"{alloc[n][k][m]:,.0f}" for n, m in cols) + " |")
        both = [n for n in alloc if all("hook" in alloc[n][k] and "counters" in alloc[n][k] for k in results["urls"])]
        for n in both:
            worst = max(abs(alloc[n][k]["counters"] - alloc[n][k]["hook"]) / alloc[n][k]["hook"] for k in results["urls"])
            log(f"\nCounter against hook on {label[n]}: largest difference {worst * 100:.1f}%" +
                ("" if worst <= 0.02 else " -- WARNING: more than 2%, so the counter-only figures (the native binary) are not "
                 "reliable in this run (too few requests per window, or the idle rate moved)"))
    log("\nStationarity: median change of p50 from the first half of each latency run to the second (all URLs and rounds;")
    log("the native binary cannot tier, so its figure is the noise level; a clearly more negative JIT figure means the")
    log("warm-up was too short), with the most extreme single run in brackets:")
    for n in names:
        drift = sorted((r[n]["latency"][k]["p50_second_half"] - r[n]["latency"][k]["p50_first_half"]) / r[n]["latency"][k]["p50_first_half"]
                       for r in rounds for k in results["urls"])
        log(f"  {label[n]}: {med(drift) * 100:+.1f}% ({drift[0] * 100:+.1f}% to {drift[-1] * 100:+.1f}%)")


# ---------------------------------------------------------------- main

def main():
    cmd, setups_path = sys.argv[1], sys.argv[2]
    if cmd == "report":
        with open(setups_path) as f:
            report(json.load(f))
        return
    with open(setups_path) as f:
        setups = json.load(f)
    for k, u in URLS.items():
        log(f"url {k:<13} {u}")
    if cmd == "check":
        sys.exit(0 if check(setups) else 1)
    out_path = sys.argv[3]
    if cmd == "alloc":   # only the allocation pass, merged into an existing results file
        with open(out_path) as f:
            results = json.load(f)
        results["allocations"] = {}
        results["params"]["alloc_requests"] = ALLOC_N
        allocations(setups, [n for n in setups if setups[n].get("argv")], results)
        with open(out_path, "w") as f:
            json.dump(results, f, indent=1)
        return
    rounds = int(sys.argv[sys.argv.index("--rounds") + 1]) if "--rounds" in sys.argv else 3
    work = os.path.dirname(os.path.abspath(out_path))
    runnable = [n for n in setups if setups[n].get("argv")]
    results = {"urls": URLS, "rounds": [], "allocations": {}, "params": {
        "latency_requests": LAT_N, "warmup_seconds_per_url": WARM_S, "sequential_warmup_seconds_per_url": SEQ_WARM_S, "k6_vus": LOAD_VUS, "k6_seconds": LOAD_S, "alloc_requests": ALLOC_N}}
    for r in range(rounds):
        order = runnable[r % len(runnable):] + runnable[:r % len(runnable)]
        log(f"round {r + 1}/{rounds}: {' '.join(order)}")
        results["rounds"].append({n: measure_round(n, setups[n], work) for n in order})
        with open(out_path, "w") as f:
            json.dump(results, f, indent=1)
    allocations(setups, runnable, results)
    with open(out_path, "w") as f:
        json.dump(results, f, indent=1)


def allocations(setups, names, results):
    counters = os.environ.get("DOTNET_COUNTERS")
    log("allocations per request (startup hook on the JIT servers; EventPipe counter " +
        ("on every server)" if counters else "skipped: set DOTNET_COUNTERS to dotnet-counters)"))
    for n in names:
        if setups[n].get("probe") or counters:
            results["allocations"][n] = measure_allocations(n, setups[n], counters)


if __name__ == "__main__":
    main()
