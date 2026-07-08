import os, time, urllib.request, urllib.error
from concurrent.futures import ThreadPoolExecutor

BASE, TOKEN = "https://app.pennylane.com/api/external/firm/v1", os.environ["PL_TOKEN"]

def one(i):
    req = urllib.request.Request(BASE + "/companies?page=1&per_page=1", method="GET")
    req.add_header("Authorization", "Bearer " + TOKEN)
    t = time.time()
    try:
        with urllib.request.urlopen(req, timeout=30) as r:
            h = r.headers
            return (i, t, r.status, h.get("ratelimit-remaining"), h.get("ratelimit-limit"), h.get("retry-after"))
    except urllib.error.HTTPError as e:
        h = e.headers
        return (i, t, e.code, h.get("ratelimit-remaining"), h.get("ratelimit-limit"), h.get("retry-after"))
    except Exception as e:
        return (i, t, -1, None, None, str(e)[:40])

N = 40
print(f"Rafale de {N} requetes concurrentes (meme token, meme IP)...\n", flush=True)
start = time.time()
with ThreadPoolExecutor(max_workers=20) as ex:
    results = list(ex.map(one, range(N)))
results.sort(key=lambda r: r[1])
t0 = results[0][1]
codes = {}
first_429 = None
for i, t, st, rem, lim, ra in results:
    codes[st] = codes.get(st, 0) + 1
    if st == 429 and first_429 is None:
        first_429 = t - t0
    print(f"  +{t-t0:5.2f}s  HTTP {st}  remaining={rem}  limit={lim}  retry-after={ra}", flush=True)

print(f"\nRESUME: {codes}  en {round(time.time()-start,2)}s", flush=True)
if first_429 is not None:
    print(f"  1er 429 apres ~{round(first_429,2)}s  ({codes.get(200,0)} requetes OK avant blocage)", flush=True)
else:
    print("  Aucun 429 (plafond non atteint sur cette rafale)", flush=True)
