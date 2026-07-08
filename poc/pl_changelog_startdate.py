# -*- coding: utf-8 -*-
"""start_date attend un DATE-TIME ISO8601. On confirme le filtre + la rétention."""
import os, json, time, urllib.request, urllib.error

BASE_V2, CID = "https://app.pennylane.com/api/external/v2", 100195
def load_token():
    tok = os.environ.get("PL_TOKEN")
    if tok: return tok
    for line in open(os.path.join(os.path.dirname(os.path.abspath(__file__)),"..",".env"),encoding="utf-8"):
        if line.strip().startswith("PL_TOKEN="): return line.split("=",1)[1].strip().strip('"').strip("'")
TOKEN = load_token()
def api(path):
    req = urllib.request.Request(BASE_V2+path, method="GET")
    req.add_header("Authorization","Bearer "+TOKEN); req.add_header("Accept","application/json")
    req.add_header("X-Company-Id", str(CID))
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, json.loads(r.read().decode("utf-8","replace"))
    except urllib.error.HTTPError as e:
        raw=e.read().decode("utf-8","replace")
        if e.code==429: time.sleep(int(e.headers.get("retry-after","3"))); return api(path)
        try: return e.code, json.loads(raw)
        except Exception: return e.code, raw
def dt_ago(n):
    t=time.gmtime(time.time()-n*86400); return f"{t.tm_year:04d}-{t.tm_mon:02d}-{t.tm_mday:02d}T00:00:00Z"

print("start_date en DATE-TIME ISO8601 (ressource: supplier_invoices, 257 events connus)")
for label,days in [("aujourd'hui-1s",7),("il y a 3 mois",90),("il y a 6 mois",180),("il y a 2 ans",730)]:
    sd=dt_ago(days)
    st,body=api(f"/changelogs/supplier_invoices?start_date={sd}")
    if isinstance(body,dict) and "items" in body:
        oldest=min((i.get("processed_at","") for i in body["items"]),default=None)
        print(f"   start_date={sd} ({label:<14}) → [{st}] page1={len(body['items'])} has_more={body.get('has_more')} oldest_p1={oldest}")
    else:
        print(f"   start_date={sd} ({label:<14}) → [{st}] {str(body)[:160]}")

# rétention : le plus vieux processed_at SANS filtre (crawl complet déjà fait = 2026-06-11)
# ici on vérifie qu'une start_date TRÈS ancienne ne fait pas remonter plus loin que ce plancher
print("\nInterprétation : si oldest_p1 ne descend jamais sous ~4 semaines glissantes,")
print("la rétention ~4 semaines est confirmée (start_date antérieure = borné au plus vieux dispo).")
print("\nDONE")
