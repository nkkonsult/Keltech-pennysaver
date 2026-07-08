# -*- coding: utf-8 -*-
"""
POC — Changelogs PennyLane (synchro incrémentale / "diff") + Lettrage.

Objectif : dérisquer la DERNIÈRE brique technique (cf. docs/06 P4 et P5).
100% lecture seule (seul POST = exports/fecs, déjà prouvé sans effet de bord).

Ce que le script cherche à PROUVER EN RÉEL :
  A. OÙ vivent les changelogs : Firm API (/companies/{id}/changelogs/{resource})
     et/ou Company API v2 (/v2/changelogs/{resource}) — avec NOTRE token Firm.
  B. Ressources couvertes, champ `operation`, `processed_at`, pagination curseur
     (next_cursor/has_more), ordre chronologique, paramètre start_date.
  C. Rétention réelle (attendu ~4 semaines) : plus vieux `processed_at` renvoyé.
  D. Lettrage : via le FEC, un même EcritureLet reliant ≥2 écritures (facture↔règlement).

Usage :
    python poc/pl_changelog.py
(le token est lu depuis l'env PL_TOKEN, sinon depuis ../.env)
"""
import os, re, json, time, urllib.request, urllib.error, urllib.parse

# --- config -----------------------------------------------------------------
BASE_FIRM = "https://app.pennylane.com/api/external/firm/v1"
BASE_V2   = "https://app.pennylane.com/api/external/v2"
CID       = 100195  # dossier de démo principal

RESOURCES = [
    "customer_invoices", "supplier_invoices", "customers", "suppliers",
    "products", "ledger_entry_lines", "transactions",
]
MAX_PAGES = 5          # borne anti rate-limit quand on suit le curseur
SCAN_COMPANIES = 40    # nb de dossiers balayés pour trouver de l'activité

# --- token : env, sinon .env ------------------------------------------------
def load_token():
    tok = os.environ.get("PL_TOKEN")
    if tok:
        return tok
    envp = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".env")
    if os.path.exists(envp):
        for line in open(envp, encoding="utf-8"):
            line = line.strip()
            if line.startswith("PL_TOKEN="):
                return line.split("=", 1)[1].strip().strip('"').strip("'")
    raise SystemExit("PL_TOKEN introuvable (env ni ../.env)")

TOKEN = load_token()

# --- client HTTP (gère 429 retry-after) -------------------------------------
def api(base, path, method="GET", body=None, timeout=60):
    """Retourne (status, parsed_or_text). Suit retry-after sur 429."""
    for attempt in range(4):
        req = urllib.request.Request(
            base + path,
            data=json.dumps(body).encode() if body is not None else None,
            method=method)
        req.add_header("Authorization", "Bearer " + TOKEN)
        req.add_header("Accept", "application/json")
        if body is not None:
            req.add_header("Content-Type", "application/json")
        try:
            with urllib.request.urlopen(req, timeout=timeout) as r:
                raw = r.read().decode("utf-8", "replace")
                return r.status, _parse(raw)
        except urllib.error.HTTPError as e:
            raw = e.read().decode("utf-8", "replace")
            if e.code == 429 and attempt < 3:
                wait = int(e.headers.get("retry-after", "3"))
                print(f"    429 → retry-after {wait}s", flush=True)
                time.sleep(wait)
                continue
            return e.code, _parse(raw)
        except Exception as e:
            return -1, f"{type(e).__name__}: {e}"
    return -1, "epuise"

def _parse(raw):
    try:
        return json.loads(raw)
    except Exception:
        return raw

def brief(obj, n=280):
    s = obj if isinstance(obj, str) else json.dumps(obj, ensure_ascii=False)
    return s[:n]

# ============================================================================
# A. LOCALISATION DE L'ENDPOINT CHANGELOG
# ============================================================================
def probe_endpoints():
    print("=" * 78)
    print("A. OÙ SONT EXPOSÉS LES CHANGELOGS ? (token Firm)")
    print("=" * 78)
    res = "customer_invoices"  # ressource témoin pour le sondage
    # (base_label, base_url, path) — on teste plusieurs formes plausibles
    candidates = [
        ("FIRM  /companies/{id}/changelogs/{res}", BASE_FIRM,
         f"/companies/{CID}/changelogs/{res}"),
        ("FIRM  /companies/{id}/changelogs?resource=", BASE_FIRM,
         f"/companies/{CID}/changelogs?resource={res}"),
        ("FIRM  /changelogs/{res}", BASE_FIRM,
         f"/changelogs/{res}"),
        ("V2    /changelogs/{res}", BASE_V2,
         f"/changelogs/{res}"),
        ("V2    /changelogs?resource=", BASE_V2,
         f"/changelogs?resource={res}"),
        ("V2    /companies/{id}/changelogs/{res}", BASE_V2,
         f"/companies/{CID}/changelogs/{res}"),
    ]
    working = []
    for label, base, path in candidates:
        st, body = api(base, path)
        ok = st == 200
        flag = "✅" if ok else ("🔒" if st in (401, 403) else "· ")
        print(f"\n{flag} [{st}] {label}")
        print(f"   {base}{path}")
        print(f"   → {brief(body)}")
        if ok:
            working.append((label, base, path, body))
    return working

# ============================================================================
# B+C. STRUCTURE, RESSOURCES, PAGINATION, RÉTENTION (sur l'endpoint qui répond)
# ============================================================================
def changelog_url(base, cid, res, start_date=None, cursor=None):
    """Construit l'URL selon le pattern découvert (Firm sous /companies)."""
    if base == BASE_FIRM:
        path = f"/companies/{cid}/changelogs/{res}"
    else:
        path = f"/changelogs/{res}"
    qs = []
    if start_date:
        qs.append(f"start_date={start_date}")
    if cursor:
        qs.append(f"cursor={urllib.parse.quote(str(cursor))}")
    if qs:
        path += "?" + "&".join(qs)
    return path

def inspect_resource(base, cid, res, start_date=None):
    """Récupère 1 page, décrit la structure, renvoie (items, page_obj)."""
    path = changelog_url(base, cid, res, start_date=start_date)
    st, body = api(base, path)
    if st != 200 or not isinstance(body, dict):
        print(f"   [{st}] {res:<20} → {brief(body, 160)}")
        return [], None
    items = body.get("items") or body.get("data") or body.get("changelogs") or []
    keys = list(body.keys())
    print(f"   [200] {res:<20} items={len(items):<4} clés_page={keys}")
    if items:
        it0 = items[0]
        print(f"        item[0] clés: {list(it0.keys())}")
        for k in ("operation", "processed_at", "id", "resource_id", "source_id"):
            if k in it0:
                print(f"          - {k} = {it0[k]!r}")
    return items, body

def explore(base, cid):
    print("\n" + "=" * 78)
    print(f"B. RESSOURCES + STRUCTURE  (base={'FIRM' if base==BASE_FIRM else 'V2'}, dossier={cid})")
    print("=" * 78)
    coverage = {}
    for res in RESOURCES:
        items, page = inspect_resource(base, cid, res)
        coverage[res] = {"items_page1": len(items),
                         "page_keys": list(page.keys()) if isinstance(page, dict) else None}
    # pagination + opérations + rétention sur la 1re ressource qui a des items
    active = next((r for r in RESOURCES if coverage[r]["items_page1"] > 0), None)
    if not active:
        print("\n(aucun item sur ce dossier — changelog vide, on balaiera d'autres dossiers)")
        return coverage, None
    print("\n" + "-" * 78)
    print(f"C. PAGINATION / OPÉRATIONS / RÉTENTION  (ressource active: {active})")
    print("-" * 78)
    ops = {}
    dates = []
    cursor = None
    pages = 0
    while pages < MAX_PAGES:
        path = changelog_url(base, cid, active, cursor=cursor)
        st, body = api(base, path)
        if st != 200 or not isinstance(body, dict):
            break
        items = body.get("items") or body.get("data") or body.get("changelogs") or []
        for it in items:
            op = it.get("operation")
            ops[op] = ops.get(op, 0) + 1
            pa = it.get("processed_at") or it.get("created_at")
            if pa:
                dates.append(pa)
        pages += 1
        nxt = body.get("next_cursor") or body.get("cursor")
        has_more = body.get("has_more")
        print(f"   page {pages}: items={len(items)}  has_more={has_more}  next_cursor={brief(nxt,30) if nxt else None}")
        if not nxt or has_more is False:
            break
        cursor = nxt
    print(f"\n   → operations vues : {ops}")
    if dates:
        dates.sort()
        print(f"   → processed_at le + ANCIEN : {dates[0]}")
        print(f"   → processed_at le + RÉCENT : {dates[-1]}")
        print(f"   → ordre chrono (1re<dernière ?) : {dates == sorted(dates)}")
    return coverage, active

# ============================================================================
# B-bis. START_DATE + test rétention (pousser une date ancienne)
# ============================================================================
def test_start_date(base, cid, res):
    print("\n" + "-" * 78)
    print(f"B-bis. PARAMÈTRE start_date + RÉTENTION  (ressource: {res})")
    print("-" * 78)
    for label, sd in [("il y a 1 semaine", _days_ago(7)),
                      ("il y a 3 mois", _days_ago(90)),
                      ("il y a 6 mois", _days_ago(180))]:
        path = changelog_url(base, cid, res, start_date=sd)
        st, body = api(base, path)
        n = len(body.get("items", [])) if isinstance(body, dict) else "?"
        print(f"   start_date={sd} ({label:<16}) → [{st}] items={n}"
              f"   {'' if st==200 else brief(body,120)}")

def _days_ago(n):
    # sans dépendance datetime lourde : approx via time
    t = time.gmtime(time.time() - n * 86400)
    return f"{t.tm_year:04d}-{t.tm_mon:02d}-{t.tm_mday:02d}"

# ============================================================================
# SCAN LARGE : trouver un dossier avec de l'activité changelog
# ============================================================================
def scan_for_activity(base):
    print("\n" + "=" * 78)
    print(f"SCAN : recherche d'un dossier avec activité changelog (max {SCAN_COMPANIES})")
    print("=" * 78)
    st, body = api(BASE_FIRM, f"/companies?page=1&per_page={SCAN_COMPANIES}")
    companies = body.get("items", []) if isinstance(body, dict) else []
    print(f"dossiers récupérés : {len(companies)}")
    res_probe = "customer_invoices"
    for c in companies:
        cid = c.get("id")
        path = changelog_url(base, cid, res_probe)
        st, b = api(base, path)
        n = len(b.get("items", [])) if isinstance(b, dict) else 0
        if n > 0:
            print(f"   ✅ dossier {cid} ({c.get('name','')[:30]}) → {n} items sur {res_probe}")
            return cid
    print("   (aucun dossier avec activité sur les N premiers)")
    return None

# ============================================================================
# D. LETTRAGE — via le FEC (EcritureLet reliant ≥2 écritures)
# ============================================================================
def poll_fec(cid, start, finish):
    st, body = api(BASE_FIRM, f"/companies/{cid}/exports/fecs", "POST",
                   {"period_start": start, "period_end": finish})
    if not isinstance(body, dict) or "id" not in body:
        return None
    jid = body["id"]
    for _ in range(25):
        st, d = api(BASE_FIRM, f"/companies/{cid}/exports/fecs/{jid}")
        if isinstance(d, dict) and d.get("file_url"):
            return d["file_url"]
        time.sleep(2)
    return None

def analyse_lettrage(cid):
    print("\n" + "=" * 78)
    print(f"D. LETTRAGE (EcritureLet / DateLet)  — dossier {cid}")
    print("=" * 78)
    st, fy = api(BASE_FIRM, f"/companies/{cid}/fiscal_years")
    years = fy.get("items", fy) if isinstance(fy, dict) else fy
    if not isinstance(years, list):
        years = []
    print(f"exercices trouvés : {[ (y.get('start'), y.get('finish')) for y in years ]}")
    # essaie chaque exercice jusqu'à trouver du lettrage
    for y in years:
        s, f = y.get("start"), y.get("finish")
        if not (s and f):
            continue
        url = poll_fec(cid, s, f)
        if not url:
            print(f"   exercice {s}..{f} : FEC indisponible")
            continue
        fec = urllib.request.urlopen(url, timeout=120).read().decode("utf-8", "replace")
        rows = [l.split("\t") for l in fec.splitlines() if l.strip()]
        if len(rows) < 2:
            continue
        h = rows[0]
        iLet = h.index("EcritureLet") if "EcritureLet" in h else 13
        iDate = h.index("DateLet") if "DateLet" in h else 14
        iNum = h.index("EcritureNum") if "EcritureNum" in h else 2
        iJrn = h.index("JournalCode") if "JournalCode" in h else 0
        iLib = h.index("EcritureLib") if "EcritureLib" in h else 10
        # regrouper par code de lettrage non vide
        groups = {}
        for r in rows[1:]:
            if len(r) <= iLet:
                continue
            code = (r[iLet] or "").strip()
            if code:
                groups.setdefault(code, []).append(r)
        # un vrai chaînage = code partagé par ≥2 écritures DISTINCTES
        chained = {c: rs for c, rs in groups.items()
                   if len({row[iNum] for row in rs}) >= 2}
        print(f"\n   exercice {s}..{f} : lignes={len(rows)-1}, "
              f"codes lettrés={len(groups)}, chaînages(≥2 écritures)={len(chained)}")
        if chained:
            code, rs = next(iter(chained.items()))
            ecrs = {}
            for row in rs:
                ecrs.setdefault(row[iNum], row)
            print(f"   ✅ EXEMPLE de chaînage — EcritureLet={code!r}, DateLet={rs[0][iDate]!r}")
            for num, row in list(ecrs.items())[:4]:
                print(f"        Ecriture {num:<6} | Journal {row[iJrn]:<4} | {row[iLib][:40]}")
            print("   → facture ↔ règlement chaînables via EcritureLet. PROUVÉ.")
            return True
    print("\n   ⚠️ Aucun lettrage trouvé sur ce dossier. (à réessayer sur autre dossier / prod)")
    return False

# ============================================================================
# MAIN
# ============================================================================
def main():
    working = probe_endpoints()
    if not working:
        print("\n⛔ Aucun endpoint changelog ne répond en 200 avec le token Firm.")
        print("   → décision : consigner les codes HTTP obtenus (scope/API manquant).")
    else:
        label, base, path, _ = working[0]
        print(f"\n➡️  Endpoint retenu : {label}")
        coverage, active = explore(base, CID)
        if active:
            test_start_date(base, CID, active)
        else:
            # changelog du 100195 vide → scan large
            found = scan_for_activity(base)
            if found:
                coverage, active = explore(base, found)
                if active:
                    test_start_date(base, found, active)

    # D. Lettrage (indépendant des changelogs)
    analyse_lettrage(CID)
    print("\nDONE")

if __name__ == "__main__":
    main()
