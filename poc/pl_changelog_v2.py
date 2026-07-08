# -*- coding: utf-8 -*-
"""
Mesure fine du changelog sur LE BON CANAL : Company API v2 + header X-Company-Id.
  C1. Pagination curseur (next_cursor / has_more) : suivre plusieurs pages.
  C2. Ordre chronologique (processed_at croissant ?).
  C3. Rétention réelle : plus vieux processed_at atteignable en remontant le curseur.
  C4. Paramètre start_date : accepté ? filtre ? borne la rétention ?
Lecture seule.
"""
import os, json, time, urllib.request, urllib.error, urllib.parse

BASE_V2 = "https://app.pennylane.com/api/external/v2"
CID = 100195
MAX_PAGES = 30  # borne : ~30 pages de 20 = 600 events, large pour ce compte test

def load_token():
    tok = os.environ.get("PL_TOKEN")
    if tok: return tok
    envp = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".env")
    for line in open(envp, encoding="utf-8"):
        if line.strip().startswith("PL_TOKEN="):
            return line.split("=",1)[1].strip().strip('"').strip("'")
    raise SystemExit("PL_TOKEN introuvable")
TOKEN = load_token()

def api(path):
    req = urllib.request.Request(BASE_V2 + path, method="GET")
    req.add_header("Authorization", "Bearer " + TOKEN)
    req.add_header("Accept", "application/json")
    req.add_header("X-Company-Id", str(CID))
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, json.loads(r.read().decode("utf-8","replace"))
    except urllib.error.HTTPError as e:
        raw = e.read().decode("utf-8","replace")
        if e.code == 429:
            time.sleep(int(e.headers.get("retry-after","3"))); return api(path)
        try: return e.code, json.loads(raw)
        except Exception: return e.code, raw

def crawl(res, start_date=None, cap=MAX_PAGES):
    """Suit le curseur, agrège operations/dates. Retourne stats."""
    path0 = f"/changelogs/{res}"
    qs = []
    if start_date: qs.append(f"start_date={start_date}")
    base_qs = "&".join(qs)
    cursor, pages, total = None, 0, 0
    ops, dates = {}, []
    order_ok = True
    prev = None
    while pages < cap:
        q = base_qs
        if cursor:
            q = (q + "&" if q else "") + "cursor=" + urllib.parse.quote(str(cursor))
        path = path0 + ("?" + q if q else "")
        st, body = api(path)
        if st != 200 or not isinstance(body, dict):
            print(f"    [{st}] arrêt: {str(body)[:120]}")
            break
        items = body.get("items", [])
        total += len(items)
        for it in items:
            ops[it.get("operation")] = ops.get(it.get("operation"),0)+1
            pa = it.get("processed_at")
            if pa:
                dates.append(pa)
                if prev is not None and pa < prev:
                    order_ok = False
                prev = pa
        pages += 1
        has_more = body.get("has_more")
        cursor = body.get("next_cursor")
        if not cursor or has_more is False:
            break
    return {"pages": pages, "total": total, "ops": ops,
            "oldest": min(dates) if dates else None,
            "newest": max(dates) if dates else None,
            "order_chrono_croissant": order_ok, "n_dates": len(dates)}

print("="*78)
print(f"CHANGELOG V2 — mesure fine (dossier {CID})")
print("="*78)

# C1-C3 : crawl complet de ledger_entry_lines (ressource la + volumineuse)
print("\n-- ledger_entry_lines : crawl curseur complet --")
s = crawl("ledger_entry_lines")
print(json.dumps(s, indent=2, ensure_ascii=False))

# idem supplier_invoices (a des 'update' → intéressant pour operation)
print("\n-- supplier_invoices : crawl curseur complet --")
s2 = crawl("supplier_invoices")
print(json.dumps(s2, indent=2, ensure_ascii=False))

# C4 : start_date — accepté ? filtre ? (compare volumes)
print("\n-- start_date : effet du filtre (ledger_entry_lines) --")
def days_ago(n):
    t = time.gmtime(time.time() - n*86400)
    return f"{t.tm_year:04d}-{t.tm_mon:02d}-{t.tm_mday:02d}"
for label, sd in [("1 semaine", days_ago(7)), ("3 mois", days_ago(90)),
                  ("1 an", days_ago(365)), ("date invalide", "not-a-date")]:
    st, body = api(f"/changelogs/ledger_entry_lines?start_date={sd}")
    if isinstance(body, dict) and "items" in body:
        # ne compter que la 1re page ici (juste voir si filtre + validation)
        oldest = min((i.get("processed_at","") for i in body["items"]), default=None)
        print(f"   start_date={sd:<12} ({label:<13}) → [{st}] page1_items={len(body['items'])} "
              f"has_more={body.get('has_more')} oldest_p1={oldest}")
    else:
        print(f"   start_date={sd:<12} ({label:<13}) → [{st}] {str(body)[:120]}")

print("\nDONE")
