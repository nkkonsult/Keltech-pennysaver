# Data Sharing (Redshift) — ABANDONNÉ

Scripts conservés **pour trace** uniquement. Data Sharing n'est **pas** le canal retenu.

## Pourquoi abandonné

Connexion et **métadonnées** fonctionnent parfaitement (129 tables cartographiées, schémas riches :
`general_ledger` quasi-FEC, `companies` 29 colonnes, `customer_invoices`, `trial_balance`, etc.).
**Mais tout scan de données part en timeout** : `select 1` répond en 0 s, un `count(*)` sur
`companies` (1485 lignes) dépasse 70 s et casse la connexion. Ce n'est ni le réseau ni un cold start
→ **blocage d'infra côté PennyLane** sur ce compte de test.

De plus, Data Sharing ne contient **que de la donnée structurée** — **aucun PDF/justificatif**.

## Ce qu'on y perdrait (si un jour débloqué)

Surtout les **métadonnées fiscales** absentes de l'API REST : `fiscal_regime`, `fiscal_category`,
`vat_number`, `vat_frequency`, `legal_form` (table `companies`). Non bloquant (« si possible »).

## Connexion (pour mémoire)

Host `pennylane-external.csqwamh5pldr.eu-west-1.redshift.amazonaws.com`, port `5439`, db `prod`,
user `u_526405`. Driver : `pg8000` (pur Python). Requiert `pip install pg8000`.

## Scripts

- `pl_redshift_explore.py` — cartographie bases/schémas/tables (métadonnée, marche).
- `pl_cols.py` — colonnes des tables du périmètre (métadonnée, marche).
- `pl_bench.py` — **le benchmark qui démontre le timeout** sur les scans de données.
- `pl_ds_company.py` — tentative de lecture des paramètres entreprise (timeout).

## Action

À **remonter à PennyLane** : « la connexion et les métadonnées répondent, mais tout SELECT/COUNT
sur les tables du datashare part en timeout ». Si débloqué + plan payant, à réévaluer comme
**complément** (données structurées en SQL), jamais comme source des fichiers.
