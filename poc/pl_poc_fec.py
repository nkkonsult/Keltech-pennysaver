import os, json, time, io, zipfile, urllib.request, urllib.error

BASE  = "https://app.pennylane.com/api/external/firm/v1"
TOKEN = os.environ["PL_TOKEN"]
CID   = 100195
NAS   = os.path.join(os.path.dirname(os.path.abspath(__file__)), "nas_poc")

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
    except Exception as e:
        return -1, f"{type(e).__name__}: {e}"

def jp(s):
    try: return json.loads(s)
    except Exception: return None

print("== 1. CREATION EXPORT FEC (exercice 2023) ==", flush=True)
attempts = [
    ("/companies/%d/exports/fecs" % CID, {"period_start": "2023-01-01", "period_end": "2023-12-31"}),
    ("/companies/%d/exports/fecs" % CID, {"start": "2023-01-01", "finish": "2023-12-31"}),
    ("/companies/%d/exports/fecs" % CID, {"fiscal_year_id": 41520156672}),
]
job = None; used = None
for path, body in attempts:
    st, raw = api("POST", path, body)
    print(f"  POST {path}  body={body}\n     -> HTTP {st} : {raw[:400]}", flush=True)
    if st in (200, 201, 202):
        job = jp(raw); used = (path, body); break

if not job:
    print("\n!! Aucune creation reussie. Arret (voir codes ci-dessus : 403=scope manquant, 422=params).", flush=True)
    raise SystemExit(0)

jid = job.get("id") or (job.get("fec_export") or {}).get("id")
print(f"\n  Job cree : id={jid}\n  Schema reponse: {json.dumps(job, ensure_ascii=False)[:500]}", flush=True)

print("\n== 2. POLLING ==", flush=True)
file_url = None; last = None
for i in range(30):
    st, raw = api("GET", f"/companies/{CID}/exports/fecs/{jid}")
    d = jp(raw) or {}
    node = d.get("fec_export", d)
    status = node.get("status")
    file_url = node.get("file_url") or node.get("url")
    if status != last:
        print(f"  [{i*3:3d}s] HTTP {st} status={status} file_url={'oui' if file_url else 'non'}", flush=True)
        last = status
    if file_url or status in ("error", "failed"):
        print("  reponse finale:", json.dumps(node, ensure_ascii=False)[:600], flush=True)
        break
    time.sleep(3)

if not file_url:
    print("\n!! Pas de file_url obtenu (timeout ou erreur).", flush=True); raise SystemExit(0)

print("\n== 3. TELECHARGEMENT + DEPOT (NAS simule) ==", flush=True)
dest_dir = os.path.join(NAS, str(CID), "2023")
os.makedirs(dest_dir, exist_ok=True)
raw_bytes = urllib.request.urlopen(file_url, timeout=120).read()
print(f"  Telecharge : {len(raw_bytes)} octets", flush=True)

magic = raw_bytes[:4]
is_zip = magic[:2] == b"PK"
print(f"  Type : {'ZIP' if is_zip else 'fichier brut'} (magic={magic!r})", flush=True)

manifest = {"company_id": CID, "fiscal_year": "2023", "endpoint": used[0],
            "body": used[1], "bytes": len(raw_bytes), "is_zip": is_zip, "files": []}

if is_zip:
    z = zipfile.ZipFile(io.BytesIO(raw_bytes))
    names = z.namelist()
    pdfs = [n for n in names if n.lower().endswith(".pdf")]
    print(f"  Contenu ZIP ({len(names)} entrees, dont {len(pdfs)} PDF):", flush=True)
    for n in names[:25]:
        info = z.getinfo(n)
        print(f"     - {n}  ({info.file_size} o)", flush=True)
    manifest["files"] = names
    manifest["pdf_count"] = len(pdfs)
    z.extractall(dest_dir)
    print(f"  -> extrait dans {dest_dir}", flush=True)
else:
    out = os.path.join(dest_dir, "fec_2023.txt")
    with open(out, "wb") as f: f.write(raw_bytes)
    head = raw_bytes[:300].decode("utf-8", "replace").replace("\t", " | ")
    print(f"  Apercu FEC (300 1ers octets):\n     {head}", flush=True)
    manifest["files"] = ["fec_2023.txt"]
    print(f"  -> ecrit dans {out}", flush=True)

print("\n== 4. CHECKPOINT + RAPPORT ==", flush=True)
cp = os.path.join(NAS, "checkpoint.json")
with open(cp, "w", encoding="utf-8") as f: json.dump(manifest, f, indent=2, ensure_ascii=False)
print("  checkpoint:", cp, flush=True)
print("  RESUME:", json.dumps({k: manifest[k] for k in ("bytes","is_zip","pdf_count") if k in manifest}, ensure_ascii=False), flush=True)
print("\nDONE", flush=True)
