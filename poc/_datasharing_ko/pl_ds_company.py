import os, ssl, time
import pg8000.native as pgn

HOST = "pennylane-external.csqwamh5pldr.eu-west-1.redshift.amazonaws.com"
PORT, DB, USER = 5439, "prod", "u_526405"
PW = os.environ["PL_PW"]

def connect(to=300):
    ctx = ssl.create_default_context(); ctx.check_hostname = False; ctx.verify_mode = ssl.CERT_NONE
    return pgn.Connection(user=USER, host=HOST, port=PORT, database=DB, password=PW, ssl_context=ctx, timeout=to)

s = time.time(); con = connect(); print(f"[{time.time()-s:.1f}s] CONNECT_OK", flush=True)

def run(label, sql):
    s = time.time()
    try:
        r = con.run(sql); print(f"[{time.time()-s:6.1f}s] OK  {label} ({len(r)} lignes)", flush=True); return r
    except Exception as e:
        print(f"[{time.time()-s:6.1f}s] ERR {label}: {type(e).__name__}: {str(e)[:90]}", flush=True); return None

COLS = ("id, name, firm_id, firm_name, registration_number, vat_number, country_alpha2, city, "
        "postal_code, saas_plan, cash_based_accounting, vat_frequency, vat_day_of_month, "
        "fiscal_category, fiscal_regime, registration_date, activity_code, activity_sector, "
        "legal_form_code, legal_form, pa_mandate_status, pa_activated, created_at, updated_at")

print("\n>>> 1er scan (paie le reveil du compute, peut etre long)...", flush=True)
r = run("companies where id=100195", f"select {COLS} from pennylane.companies where id = 100195")

if r is None:
    print("\n=> Le datashare ne repond toujours pas au scan (timeout). Blocage cote PennyLane confirme.", flush=True)
    raise SystemExit(0)

colnames = [c["name"] for c in con.columns]
if not r:
    print("  Aucune ligne id=100195 -> echantillon de 3 dossiers:", flush=True)
    r = run("companies limit 3", f"select {COLS} from pennylane.companies limit 3")

print("\n===== PARAMETRES ENTREPRISE (Data Sharing) =====", flush=True)
for row in (r or [])[:3]:
    print("  " + "-"*50, flush=True)
    for name, val in zip(colnames, row):
        print(f"    {name:<22}: {val}", flush=True)

# bonus: la table est-elle grosse ? (mesure du volume expose)
n = run("count companies", "select count(*) from pennylane.companies")
if n: print(f"\n  Volume table companies (datashare): {n[0][0]} dossiers", flush=True)

con.close()
print("\nDONE", flush=True)
