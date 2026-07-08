import os, ssl
import pg8000.native as pgn

HOST = "pennylane-external.csqwamh5pldr.eu-west-1.redshift.amazonaws.com"
PORT = 5439; DB = "prod"; USER = "u_526405"; PW = os.environ["PL_PW"]
ctx = ssl.create_default_context(); ctx.check_hostname = False; ctx.verify_mode = ssl.CERT_NONE
con = pgn.Connection(user=USER, host=HOST, port=PORT, database=DB, password=PW, ssl_context=ctx, timeout=30)
print("CONNECT_OK", flush=True)

PERIM = ["companies","customer_invoices","supplier_invoices","general_ledger",
         "suppliers","customers","fiscal_years","trial_balance"]
rows = con.run("""select table_name, column_name, data_type
                  from svv_all_columns
                  where database_name='prod' and schema_name='pennylane'
                  order by table_name, ordinal_position""")
bytab = {}
for t, c, dt in rows:
    bytab.setdefault(t, []).append(f"{c} ({dt})")
for t in PERIM:
    if t in bytab:
        print(f"\n### {t}  [{len(bytab[t])} colonnes]", flush=True)
        for col in bytab[t]:
            print("   -", col, flush=True)
con.close()
print("\nDONE", flush=True)
