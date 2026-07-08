import os, ssl, time
import pg8000.native as pgn

HOST = "pennylane-external.csqwamh5pldr.eu-west-1.redshift.amazonaws.com"
PORT = 5439; DB = "prod"; USER = "u_526405"
PW = os.environ["PL_PW"]

def connect(to=70):
    ctx = ssl.create_default_context(); ctx.check_hostname = False; ctx.verify_mode = ssl.CERT_NONE
    return pgn.Connection(user=USER, host=HOST, port=PORT, database=DB, password=PW,
                          ssl_context=ctx, timeout=to)

s = time.time(); con = connect(); print(f"[{time.time()-s:5.1f}s] CONNECTED", flush=True)

def bench(label, sql):
    global con
    s = time.time()
    try:
        r = con.run(sql)
        print(f"[{time.time()-s:5.1f}s] OK  {label} -> {r}", flush=True)
    except Exception as e:
        print(f"[{time.time()-s:5.1f}s] ERR {label} -> {type(e).__name__}: {str(e)[:70]}", flush=True)
        try: con.close()
        except Exception: pass
        try: con = connect()
        except Exception as e2:
            print("   reconnect failed:", repr(e2)[:60], flush=True)

bench("select 1                       (reveil compute)", "select 1")
bench("select 1 (2e fois)             (compute chaud?)", "select 1")
bench("count svv_all_tables           (metadata)",       "select count(*) from svv_all_tables")
bench("count pennylane.fiscal_years   (petite table)",   'select count(*) from pennylane.fiscal_years')
bench("count pennylane.companies      (data)",           'select count(*) from pennylane.companies')
bench("select limit 5 companies       (scan+fetch)",     'select company_id from pennylane.companies limit 5')

try: con.close()
except Exception: pass
print("DONE", flush=True)
