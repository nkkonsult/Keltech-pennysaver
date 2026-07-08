import os, re, json, urllib.request, urllib.error

BASE  = "https://app.pennylane.com/api/external/firm/v1"
TOKEN = os.environ["PL_TOKEN"]
CID   = 100195
NAS   = os.path.join(os.path.dirname(os.path.abspath(__file__)), "nas_poc")

def api(path):
    req = urllib.request.Request(BASE + path, method="GET")
    req.add_header("Authorization", "Bearer " + TOKEN)
    req.add_header("Accept", "application/json")
    with urllib.request.urlopen(req, timeout=60) as r:
        return r.status, json.loads(r.read().decode("utf-8", "replace"))

def safe_name(s):
    return re.sub(r'[\\/:*?"<>|]', "_", s)[:120]

dest = os.path.join(NAS, str(CID), "justificatifs")
os.makedirs(dest, exist_ok=True)

st, d = api(f"/companies/{CID}/ledger_entries?page=1&per_page=50")
items = d.get("items", [])
print(f"ledger_entries recuperees: {len(items)} (total={d.get('total_items')})", flush=True)

with_piece = [it for it in items if it.get("attachment") and it["attachment"].get("url")]
print(f"ecritures AVEC piece jointe: {len(with_piece)}", flush=True)

ok, total_bytes = 0, 0
for it in with_piece:
    att = it["attachment"]
    url, fn = att["url"], safe_name(att.get("filename", f"piece_{it['id']}.pdf"))
    try:
        data = urllib.request.urlopen(url, timeout=120).read()
    except Exception as e:
        print(f"  ECHEC {fn}: {type(e).__name__}", flush=True); continue
    is_pdf = data[:5].startswith(b"%PDF")
    with open(os.path.join(dest, fn), "wb") as f: f.write(data)
    ok += 1; total_bytes += len(data)
    print(f"  OK  {fn:<60} {len(data):>8} o  {'PDF' if is_pdf else '??'}"
          f"  [ecriture {it.get('piece_number') or it.get('invoice_number') or it['id']}]", flush=True)

print(f"\nRESUME justificatifs: {ok}/{len(with_piece)} PDF telecharges, {total_bytes} octets, dossier: {dest}", flush=True)

# mise a jour checkpoint
cp = os.path.join(NAS, "checkpoint.json")
try:
    man = json.load(open(cp, encoding="utf-8"))
except Exception:
    man = {}
man["justificatifs"] = {"ecritures": len(items), "avec_piece": len(with_piece),
                        "pdf_telecharges": ok, "octets": total_bytes}
json.dump(man, open(cp, "w", encoding="utf-8"), indent=2, ensure_ascii=False)
print("checkpoint mis a jour:", cp, flush=True)
print("\nDONE", flush=True)
