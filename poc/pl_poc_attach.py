import os, json, time, urllib.request, urllib.error

BASE  = "https://app.pennylane.com/api/external/firm/v1"
TOKEN = os.environ["PL_TOKEN"]
CID   = 100195
PERIOD = {"period_start": "2023-01-01", "period_end": "2023-12-31"}

def api(method, path, body=None):
    req = urllib.request.Request(BASE + path,
        data=json.dumps(body).encode() if body is not None else None, method=method)
    req.add_header("Authorization", "Bearer " + TOKEN)
    req.add_header("Accept", "application/json")
    if body is not None: req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, r.read().decode("utf-8", "replace")
    except urllib.error.HTTPError as e:
        return e.code, e.read().decode("utf-8", "replace")

def create_and_get_url(extra):
    body = dict(PERIOD); body.update(extra)
    st, raw = api("POST", f"/companies/{CID}/exports/fecs", body)
    if st not in (200, 201, 202):
        return None, f"create HTTP {st}: {raw[:150]}"
    jid = json.loads(raw).get("id")
    for _ in range(25):
        st, raw = api("GET", f"/companies/{CID}/exports/fecs/{jid}")
        d = json.loads(raw)
        if d.get("file_url"): return d["file_url"], None
        if d.get("status") in ("error", "failed"): return None, f"status={d.get('status')}"
        time.sleep(2)
    return None, "timeout"

def inspect(url):
    """Recupere nom, taille et magic bytes sans tout telecharger."""
    name = url.split("?")[0].rstrip("/").split("/")[-1]
    try:
        r = urllib.request.urlopen(url, timeout=60)
        clen = r.headers.get("Content-Length")
        magic = r.read(4); r.close()
    except Exception as e:
        clen, magic = "?", b""
    is_zip = magic[:2] == b"PK"
    return name, clen, is_zip

CANDIDATES = [
    {},                              # baseline
    {"with_attachments": True},
    {"include_attachments": True},
    {"attachments": True},
    {"with_appendices": True},
    {"include_appendices": True},
    {"with_documents": True},
    {"export_attachments": True},
]

print(f"{'PARAM':<28} {'FICHIER':<34} {'TAILLE':>10}  ZIP?", flush=True)
print("-" * 86, flush=True)
winner = None
for extra in CANDIDATES:
    label = ",".join(extra.keys()) or "(baseline)"
    url, err = create_and_get_url(extra)
    if err:
        print(f"{label:<28} ERROR: {err}", flush=True); continue
    name, clen, is_zip = inspect(url)
    flag = "  <-- ZIP (pieces jointes!)" if is_zip else ""
    print(f"{label:<28} {name:<34} {str(clen):>10}  {is_zip}{flag}", flush=True)
    if is_zip and not winner:
        winner = (label, url, name)

print("\n== CONCLUSION ==", flush=True)
if winner:
    print(f"  Parametre gagnant: '{winner[0]}' -> produit un ZIP ({winner[2]})", flush=True)
    print("  => l'export FEC AVEC pieces jointes est disponible via l'API.", flush=True)
else:
    print("  Aucun parametre teste ne change le resultat (toujours .txt FEC seul).", flush=True)
    print("  => l'option 'avec pieces jointes' n'est PAS exposee via ce POST FEC.", flush=True)
    print("     Plan B: recuperer les PDF via les endpoints factures (public_file_url).", flush=True)
print("\nDONE", flush=True)
