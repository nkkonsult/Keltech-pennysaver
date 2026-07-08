import os, sys, ssl
import pg8000.native as pgn

HOST = "pennylane-external.csqwamh5pldr.eu-west-1.redshift.amazonaws.com"
PORT = 5439
DB   = "prod"
USER = "u_526405"
PW   = os.environ.get("PL_PW")
if not PW:
    print("ERROR: PL_PW not set"); sys.exit(2)

ctx = ssl.create_default_context()
ctx.check_hostname = False
ctx.verify_mode = ssl.CERT_NONE

try:
    con = pgn.Connection(user=USER, host=HOST, port=PORT, database=DB,
                         password=PW, ssl_context=ctx, timeout=40)
except Exception as e:
    print("CONNECT_FAILED:", type(e).__name__, repr(e)); sys.exit(1)
print("CONNECT_OK")

def safe(label, sql, show=True):
    try:
        rows = con.run(sql)
        if show:
            print(f"\n== {label} ==")
            for r in rows:
                print("  ", r)
        return rows
    except Exception as e:
        print(f"\n== {label} ==\n  ERR: {repr(e)}")
        return None

safe("WHOAMI", "select current_user, current_database()")
safe("DATABASES", "select datname from pg_database order by 1")
safe("DATASHARES", "select * from svv_datashares")

# --- discover tables ---
tbls = None
r = safe("ALL SCHEMAS", "select database_name, schema_name from svv_all_schemas "
         "where schema_name not in ('information_schema','pg_catalog') order by 1,2")
r2 = con.run("select database_name, schema_name, table_name from svv_all_tables "
             "where schema_name not in ('information_schema','pg_catalog') order by 1,2,3") \
     if True else None
tbls = r2
if not tbls:
    tbls = con.run("select table_catalog, table_schema, table_name from information_schema.tables "
                   "where table_schema not in ('information_schema','pg_catalog') order by 1,2,3")

print(f"\n== TABLES ({len(tbls) if tbls else 0}) : schema.table  ->  row_count ==")
def fq(dbn, sch, tbl):
    return f'"{sch}"."{tbl}"' if dbn == DB else f'"{dbn}"."{sch}"."{tbl}"'

counts = {}
for row in (tbls or []):
    dbn, sch, tbl = row[0], row[1], row[2]
    try:
        n = con.run(f"select count(*) from {fq(dbn,sch,tbl)}")[0][0]
    except Exception as e:
        n = f"ERR {type(e).__name__}"
    counts[(dbn,sch,tbl)] = n
    print(f"   {dbn}.{sch}.{tbl}  ->  {n}")

# --- sample key tables ---
KEYS = ("invoice","ledger","fec","compan","supplier","customer","trial","balance",
        "attach","document","ged","fiscal","account","transaction","product")
print("\n============ ECHANTILLONS (colonnes + 2 lignes) ============")
seen = 0
for (dbn,sch,tbl), n in counts.items():
    low = tbl.lower()
    if not any(k in low for k in KEYS):
        continue
    if isinstance(n, str) or n == 0:
        continue
    if seen >= 12:
        break
    seen += 1
    try:
        rows = con.run(f"select * from {fq(dbn,sch,tbl)} limit 2")
        cols = [c["name"] for c in con.columns]
        print(f"\n--- {sch}.{tbl}  (rows={n}, cols={len(cols)}) ---")
        print("   COLS:", ", ".join(cols))
        for rr in rows:
            vals = []
            for v in rr:
                s = "NULL" if v is None else str(v)
                if len(s) > 40: s = s[:37] + "..."
                vals.append(s)
            print("   ROW :", " | ".join(vals))
    except Exception as e:
        print(f"\n--- {sch}.{tbl} : sample ERR {repr(e)}")

con.close()
print("\nDONE")
