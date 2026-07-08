import os, json, urllib.request, urllib.error

BASE  = "https://app.pennylane.com/api/external/firm/v1"
TOKEN = os.environ["PL_TOKEN"]
CID   = 100195
NAS   = os.path.join(os.path.dirname(os.path.abspath(__file__)), "nas_poc")

def api(path):
    req = urllib.request.Request(BASE + path, method="GET")
    req.add_header("Authorization", "Bearer " + TOKEN)
    req.add_header("Accept", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")

CANDIDATES = ["supplier_invoices", "customer_invoices", "invoices",
              "dms_files", "documents", "attachments", "ledger_entries"]

print("== DECOUVERTE DES SOUS-RESSOURCES (dossier %d) ==" % CID, flush=True)
found_items = {}
for res in CANDIDATES:
    st, raw = api(f"/companies/{CID}/{res}?page=1&per_page=2")
    if st != 200:
        print(f"  [{st}] {res}", flush=True); continue
    d = json.loads(raw)
    items = d.get("items", d if isinstance(d, list) else [])
    n = d.get("total_items", len(items))
    print(f"  [200] {res}: total_items={n}", flush=True)
    if items:
        keys = list(items[0].keys())
        urlish = {k: v for k, v in items[0].items()
                  if any(t in k.lower() for t in ("url", "file", "attach", "pdf", "filename"))}
        print(f"        cols: {', '.join(keys)}", flush=True)
        if urlish:
            print(f"        >>> champs fichier: {json.dumps(urlish, ensure_ascii=False)[:400]}", flush=True)
        found_items[res] = items

# --- tenter le telechargement d'un PDF ---
print("\n== TENTATIVE TELECHARGEMENT D'UN JUSTIFICATIF ==", flush=True)
dl_url = None; origin = None
for res, items in found_items.items():
    for it in items:
        for k, v in it.items():
            if isinstance(v, str) and v.startswith("http") and any(
                    t in k.lower() for t in ("url", "file")):
                dl_url = v; origin = f"{res}.{k}"; break
        if dl_url: break
    if dl_url: break

if not dl_url:
    print("  Aucun champ URL de fichier trouve dans les items -> justificatifs PDF non exposes", flush=True)
    print("     sur ces endpoints Firm (ou dossier de test sans piece).", flush=True)
else:
    print(f"  URL trouvee via {origin}", flush=True)
    try:
        data = urllib.request.urlopen(dl_url, timeout=120).read()
        magic = data[:5]
        kind = "PDF" if magic.startswith(b"%PDF") else f"autre ({magic!r})"
        dest = os.path.join(NAS, str(CID), "justificatifs")
        os.makedirs(dest, exist_ok=True)
        out = os.path.join(dest, "piece_1.pdf")
        with open(out, "wb") as f: f.write(data)
        print(f"  Telecharge: {len(data)} octets, type={kind}", flush=True)
        print(f"  -> {out}", flush=True)
    except Exception as e:
        print(f"  Echec download: {type(e).__name__}: {e}", flush=True)

print("\nDONE", flush=True)
