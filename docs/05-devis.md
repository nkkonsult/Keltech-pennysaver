# Chiffrage

**Hypothèses** : TJM **550 €/j** · archi **API-only** validée · stockage **S3 immuable** cloud.
Hors marge commerciale, hors abonnement PennyLane (l'API Firm est incluse dans le contrat cabinet).
À réajuster avec le TJM réel et le volume de pièces mesuré.

## Bloc 1 — Mise en place (forfait one-shot)

| # | Ligne | j/h | Montant |
|---|---|---|---|
| 1 | Cadrage + POC sandbox | 4 | 2 200 € |
| 2 | Conception archi + sécurité / RGPD + choix stockage | 4 | 2 200 € |
| 3 | Connecteur API (auth Firm, pagination, rate-limit/backoff, listing dossiers) | 6 | 3 300 € |
| 4 | Backfill reprenable (checkpoints, reprise) | 4 | 2 200 € |
| 5 | Export FEC (async + poll + download) | 3 | 1 650 € |
| 6 | Récupération pièces (justificatifs via `ledger_entries`) | 5 | 2 750 € |
| 7 | Synchro delta (changelogs + suppressions/tombstone) + régé FEC | 5 | 2 750 € |
| 8 | Stockage immuable (Object Lock, rétention, chiffrement, index) | 4 | 2 200 € |
| 9 | Supervision / monitoring / alerting | 4 | 2 200 € |
| 10 | Tests + recette (→ 4000) + doc + run-book | 5 | 2 750 € |
| 11 | Déploiement + backfill initial supervisé + coordination informaticien | 4 | 2 200 € |
| | **Total mise en place** | **48** | **≈ 26 400 €** |

Fourchette : **24 000 – 30 000 € HT**. Version **MVP** (FEC + pièces, GED reportée) ~30 j → **≈ 16 500 – 18 000 €**.

## Bloc 2 — Récurrent annuel

| # | Ligne | Base | Montant / an |
|---|---|---|---|
| 12 | Hébergement stockage immuable (S3 WORM, ~4-8 To) | infra | 1 500 – 4 000 € |
| 13 | MCO applicatif (corrections, MAJ, breaking changes API 2026) | 12 j × 550 | 6 600 € |
| 14 | Supervision quotidienne + alerting + support/SLA | 6 j × 550 | 3 300 € |
| | **Total récurrent** | | **≈ 11 500 – 14 000 €/an** |

→ soit **≈ 2,9 – 3,5 € / dossier / an** tout compris.

## Synthèse

| | Bas / MVP | Central | Haut |
|---|---|---|---|
| Mise en place (one-shot) | 16 500 € | **26 400 €** | 30 000 € |
| Récurrent (/an) | 11 500 € | **12 400 €** | 14 000 € |

**Total 3 ans** (setup + 3× MCO, central) ≈ **63 500 €**.

**Variante NAS** (chez le cabinet) : ligne 12 sort du récurrent (~-2 500 €/an → **≈ 9 900 €/an**),
+ matériel one-shot **1 500 – 3 000 €**.

## Leviers qui bougent le chiffre

1. **TJM réel** (ici 550 €).
2. **Volume de pièces** (mesuré au POC) → stockage (ligne 12) + durée du backfill (ligne 11).
3. **Nombre de cabinets/tokens** → vitesse du backfill (débit par token).
4. **Périmètre GED** (docs hors écritures) : +3-5 j si à couvrir.
