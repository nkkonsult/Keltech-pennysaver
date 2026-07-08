# -*- coding: utf-8 -*-
"""
Sondage complémentaire changelog (suite à pl_changelog.py) :
  1) V2 /changelogs/{res} AVEC le header X-Company-Id (400 réclamait ce header).
  2) Firm /companies/{id}/changelogs/{res} pour CHAQUE ressource : distinguer
     403 (scope manquant) de 404/200 → savoir quelles ressources notre token voit.
Lecture seule.
"""
import os, json, time, urllib.request, urllib.error

BASE_FIRM = "https://app.pennylane.com/api/external/firm/v1"
BASE_V2   = "https://app.pennylane.com/api/external/v2"
CID = 100195
RESOURCES = ["customer_invoices", "supplier_invoices", "customers", "suppliers",
             "products", "ledger_entry_lines", "transactions"]

def load_token():
    tok = os.environ.get("PL_TOKEN")
    if tok: return tok
    envp = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".env")
    for line in open(envp, encoding="utf-8"):
        if line.strip().startswith("PL_TOKEN="):
            return line.split("=",1)[1].strip().strip('"').strip("'")
    raise SystemExit("PL_TOKEN introuvable")
TOKEN = load_token()

def api(base, path, headers=None):
    req = urllib.request.Request(base + path, method="GET")
    req.add_header("Authorization", "Bearer " + TOKEN)
    req.add_header("Accept", "application/json")
    for k, v in (headers or {}).items():
        req.add_header(k, v)
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            raw = r.read().decode("utf-8", "replace")
            try: return r.status, json.loads(raw)
            except Exception: return r.status, raw
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8", "replace")
        if e.code == 429:
            time.sleep(int(e.headers.get("retry-after", "3")))
            return api(base, path, headers)
        try: return e.code, json.loads(raw)
        except Exception: return e.code, raw
    except Exception as e:
        return -1, f"{type(e).__name__}: {e}"

def brief(o, n=200):
    s = o if isinstance(o, str) else json.dumps(o, ensure_ascii=False)
    return s[:n]

print("="*78)
print("1) V2 /changelogs/{res}  AVEC header X-Company-Id =", CID)
print("="*78)
for res in RESOURCES:
    st, body = api(BASE_V2, f"/changelogs/{res}", headers={"X-Company-Id": str(CID)})
    n = len(body.get("items", [])) if isinstance(body, dict) and "items" in body else "-"
    flag = "✅" if st == 200 else ("🔒" if st in (401,403) else "· ")
    print(f"{flag} [{st}] {res:<20} items={n}")
    if st == 200 and isinstance(body, dict):
        print(f"        clés page: {list(body.keys())}")
        its = body.get("items") or []
        if its:
            print(f"        item[0] clés: {list(its[0].keys())}")
            print(f"        item[0]: {brief(its[0], 300)}")
    elif st != 200:
        print(f"        → {brief(body, 160)}")

print("\n" + "="*78)
print("2) FIRM /companies/{id}/changelogs/{res}  par ressource (403=scope, 404=absent)")
print("="*78)
for res in RESOURCES:
    st, body = api(BASE_FIRM, f"/companies/{CID}/changelogs/{res}")
    n = len(body.get("items", [])) if isinstance(body, dict) and "items" in body else "-"
    flag = "✅" if st == 200 else ("🔒" if st in (401,403) else "· ")
    print(f"{flag} [{st}] {res:<20} items={n}   {brief(body,130) if st!=200 else list(body.keys())}")

# 3) Bonus : quels scopes voit notre token ? (endpoints déjà connus comme OK)
print("\n" + "="*78)
print("3) Rappel scopes token (endpoints connus)")
print("="*78)
for label, path in [("ledger_entries (connu OK)", f"/companies/{CID}/ledger_entries?per_page=1"),
                    ("customer_invoices (connu 403)", f"/companies/{CID}/customer_invoices?per_page=1"),
                    ("supplier_invoices (connu 403)", f"/companies/{CID}/supplier_invoices?per_page=1")]:
    st, body = api(BASE_FIRM, path)
    print(f"   [{st}] {label}")
    if st != 200:
        print(f"        → {brief(body,140)}")

print("\nDONE")
