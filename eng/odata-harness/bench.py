"""Rough numbers per provider: binary size, cold start (spawn -> first DB-backed 200, 5 runs) and latency of 200
sequential keep-alive requests (after 20 warm-up) for a typical query and an $expand query; RSS at the end.
Usage: python3 -B eng/odata-harness/bench.py BINARY [postgres|sqlserver ...]"""
import http.client
import os
import statistics
import subprocess
import sys
import time
import urllib.parse

PORT = 5290
Q = lambda d: "/odata/Orders?" + urllib.parse.urlencode(d, quote_via=urllib.parse.quote, safe="")  # noqa: E731
TYPICAL = Q({"$filter": "Total gt 100 and contains(CustomerName,'a')", "$orderby": "Total desc", "$top": "10",
             "$count": "true", "$select": "Id,Number,Total,CustomerName"})
EXPAND = Q({"$filter": "Total gt 100", "$orderby": "Total desc", "$top": "10", "$count": "true", "$select": "Id,Number,Total",
            "$expand": "Lines($select=Product,Quantity;$orderby=Quantity desc;$top=3)"})
HEADERS = {"X-Tenant": "1"}


def get(conn, path):
    conn.request("GET", path, headers=HEADERS)
    r = conn.getresponse()
    r.read()
    return r.status


def spawn(binary, provider):
    env = dict(os.environ, Database__Provider=provider, ASPNETCORE_URLS=f"http://127.0.0.1:{PORT}", Logging__LogLevel__Default="Warning")
    env.pop("ODATA_LOG_SQL", None)
    env.pop("Auth__Enabled", None)
    return subprocess.Popen([binary], env=env, cwd=os.path.dirname(binary), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)


def cold_start(binary, provider):
    t0 = time.perf_counter()
    p = spawn(binary, provider)
    while True:
        try:
            c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=10)
            if get(c, TYPICAL) == 200:
                ms = (time.perf_counter() - t0) * 1000
                c.close()
                return ms, p
        except (ConnectionRefusedError, ConnectionResetError, http.client.RemoteDisconnected, OSError):
            time.sleep(0.001)


def latency(conn, path, n=200):
    for _ in range(20):
        assert get(conn, path) == 200
    lat = []
    for _ in range(n):
        t = time.perf_counter()
        assert get(conn, path) == 200
        lat.append((time.perf_counter() - t) * 1000)
    lat.sort()
    pct = lambda f: lat[min(len(lat) - 1, int(f * len(lat)))]  # noqa: E731
    return pct(0.5), pct(0.99), statistics.mean(lat)


def main():
    binary = os.path.abspath(sys.argv[1])
    providers = sys.argv[2:] or ["postgres", "sqlserver"]
    size = os.path.getsize(binary)
    print(f"binary {binary}: {size / 1048576:.1f} MiB ({size} bytes)")
    for provider in providers:
        colds = []
        for i in range(5):
            ms, p = cold_start(binary, provider)
            colds.append(ms)
            if i < 4:
                p.kill()
                p.wait()
                time.sleep(0.3)
        c = http.client.HTTPConnection("127.0.0.1", PORT, timeout=30)
        t50, t99, tmean = latency(c, TYPICAL)
        e50, e99, emean = latency(c, EXPAND)
        rss = int(subprocess.run(["ps", "-o", "rss=", "-p", str(p.pid)], capture_output=True, text=True).stdout.strip()) / 1024
        p.kill()
        p.wait()
        print(f"{provider}:")
        print(f"  cold start to first DB-backed 200: median {statistics.median(colds):.0f} ms  (runs: {', '.join(f'{x:.0f}' for x in colds)})")
        print(f"  typical  (filter+contains+orderby+$top=10+$count+$select), 200 keep-alive: p50 {t50:.2f} ms  p99 {t99:.2f} ms  mean {tmean:.2f} ms")
        print(f"  $expand  (Lines with nested select/orderby/top, + count), 200 keep-alive:  p50 {e50:.2f} ms  p99 {e99:.2f} ms  mean {emean:.2f} ms")
        print(f"  RSS after the runs: {rss:.1f} MiB")
    print("typical:", TYPICAL)
    print("expand: ", EXPAND)


if __name__ == "__main__":
    main()
