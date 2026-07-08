import os, json, urllib.request, urllib.error

BASE = "https://app.pennylane.com/api/external/firm/v1"
TOKEN = os.environ["PL_TOKEN"]

def api(method, path, body=None):
    url = BASE + path
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url, data=data, method=method)
    req.add_header("Authorization", "Bearer " + TOKEN)
    req.add_header("Accept", "application/json")
    if body is not None:
        req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")
    except Exception as e:
        return -1, f"{type(e).__name__}: {e}"

def show(label, method, path):
    st, body = api(method, path)
    print(f"\n===== {label} =====\n{method} {path}  -> HTTP {st}")
    try:
        print(json.dumps(json.loads(body), indent=2, ensure_ascii=False)[:2500])
    except Exception:
        print(body[:2000])

CID = 100195
show("companies (sample)", "GET", "/companies?page=1&per_page=1")
show("fiscal_years du dossier", "GET", f"/companies/{CID}/fiscal_years")
# Y a-t-il un GET list des exports FEC deja faits ? (pour voir le schema de reponse)
show("exports/fecs (list?)", "GET", f"/companies/{CID}/exports/fecs")
