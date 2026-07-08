import os, json, time, urllib.request, urllib.error

BASE, TOKEN, CID = "https://app.pennylane.com/api/external/firm/v1", os.environ["PL_TOKEN"], 100195

def api(method, path, body=None):
    req = urllib.request.Request(BASE + path,
        data=json.dumps(body).encode() if body is not None else None, method=method)
    req.add_header("Authorization", "Bearer " + TOKEN); req.add_header("Accept", "application/json")
    if body is not None: req.add_header("Content-Type", "application/json")
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, r.read().decode("utf-8","replace")
    except urllib.error.HTTPError as e: return e.code, e.read().decode("utf-8","replace")

# 1) MAPPING ecriture -> justificatif
st, raw = api("GET", f"/companies/{CID}/ledger_entries?page=1&per_page=50")
items = json.loads(raw).get("items", [])
withp = [it for it in items if it.get("attachment") and it["attachment"].get("url")]
print("== 1. A QUOI EST LIE CHAQUE JUSTIFICATIF ==")
print(f"{'date':<11}{'journal':<8}{'piece_number':<16}{'invoice_number':<16}{'thirdparty':<22}fichier")
for it in withp[:13]:
    j = (it.get("journal") or {})
    tp = it.get("label","")
    print(f"{str(it.get('date','')):<11}{str(j.get('code','')):<8}"
          f"{str(it.get('piece_number','')):<16}{str(it.get('invoice_number','')):<16}"
          f"{tp[:20]:<22}{it['attachment']['filename'][:38]}")

# 2) DETAIL d'une ecriture (structure complete du lien)
eid = withp[0]["id"]
st, raw = api("GET", f"/companies/{CID}/ledger_entries/{eid}")
print(f"\n== 2. DETAIL ECRITURE {eid} (HTTP {st}) ==")
try:
    det = json.loads(raw); det = det.get("ledger_entry", det)
    print("  cles:", ", ".join(det.keys()))
    print("  extrait:", json.dumps(det, ensure_ascii=False)[:900])
except Exception:
    print("  ", raw[:400])

# 3) CROISEMENT avec le FEC 2026 (les factures sont F-2026-xxx)
print("\n== 3. LIEN AVEC LE FEC (export 2026) ==")
st, raw = api("POST", f"/companies/{CID}/exports/fecs", {"period_start":"2026-01-01","period_end":"2026-12-31"})
jid = json.loads(raw).get("id")
url = None
for _ in range(25):
    st, raw = api("GET", f"/companies/{CID}/exports/fecs/{jid}")
    d = json.loads(raw)
    if d.get("file_url"): url = d["file_url"]; break
    time.sleep(2)
fec = urllib.request.urlopen(url, timeout=120).read().decode("utf-8","replace")
lines = [l.split("\t") for l in fec.splitlines() if l.strip()]
header = lines[0]
print("  colonnes FEC:", " | ".join(header))
idx_piece = header.index("PieceRef") if "PieceRef" in header else 8
# pour 3 justificatifs, chercher leur piece_number / invoice_number dans le FEC
for it in withp[:3]:
    pn, inv = str(it.get("piece_number","")), str(it.get("invoice_number",""))
    hits = [r for r in lines[1:] if len(r) > idx_piece and (r[idx_piece]==pn or inv in "\t".join(r))]
    print(f"\n  Justif '{it['attachment']['filename'][:40]}'  (piece={pn}, invoice={inv})")
    print(f"     -> {len(hits)} ligne(s) FEC correspondantes")
    for r in hits[:3]:
        print(f"        EcritureNum={r[2]} | Compte={r[4]} {r[5][:18]} | PieceRef={r[idx_piece]} | Debit={r[11]} Credit={r[12]}")
print("\nDONE")
