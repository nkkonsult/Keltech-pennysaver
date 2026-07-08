import os, json, urllib.request, urllib.error

BASE, TOKEN, CID = "https://app.pennylane.com/api/external/firm/v1", os.environ["PL_TOKEN"], 100195

def api(path):
    req = urllib.request.Request(BASE + path, method="GET")
    req.add_header("Authorization", "Bearer " + TOKEN); req.add_header("Accept", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")

def show(label, path, full=False):
    st, raw = api(path)
    print(f"\n===== {label} =====  GET {path} -> HTTP {st}")
    if st != 200:
        print("  ", raw[:200]); return
    d = json.loads(raw)
    node = d.get("items", d)
    if isinstance(node, list) and node:
        print(f"  liste, total={d.get('total_items')} — cles item[0]:")
        print("   ", ", ".join(node[0].keys()))
        print("   ex:", json.dumps(node[0], ensure_ascii=False)[:400])
    else:
        print("  cles:", ", ".join(d.keys()))
        print("  contenu:", json.dumps(d, ensure_ascii=False)[:1200])

# 1) Detail d'un dossier (show) — plus riche que le listing ?
show("DETAIL dossier (show)", f"/companies/{CID}")
# 2) Endpoints de parametrage candidats
show("SETTINGS ?",   f"/companies/{CID}/settings")
show("DETAILS ?",    f"/companies/{CID}/details")
show("JOURNAUX",     f"/companies/{CID}/journals?page=1&per_page=3")
show("PLAN COMPTABLE",f"/companies/{CID}/ledger_accounts?page=1&per_page=3")
show("COMPTES BANC.", f"/companies/{CID}/bank_accounts?page=1&per_page=3")
