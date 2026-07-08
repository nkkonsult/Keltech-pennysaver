# Décisions actées, points ouverts, prochaines étapes

## Décisions actées

1. **API REST « Firm » uniquement.** Data Sharing (Redshift) **abandonné** (scans en timeout côté
   PennyLane, et pas de PDF de toute façon).
2. **Justificatifs via `ledger_entries.attachment`** (pas l'export FEC, pas les endpoints factures).
3. **App mono-tenant configurable, instanciée par client**, packagée Docker. Multi-client =
   déploiement, pas code. Pour AVEIA : une instance.
4. **Stockage S3 immuable** (Object Lock/WORM), Europe, **au nom du client** recommandé. NAS en variante.
5. **VPS jetable, source de vérité = S3** (SQLite mirroré sur S3).
6. **Backfill reprenable + diff via changelogs** ; changelog démarré dès J1 (rétention **28 j pile**,
   validée). Canal = **Company API v2** (`/v2/changelogs/{res}` + `X-Company-Id`), pas la Firm API.
7. **Nommage** `{PieceRef}__{invoice_number}__{tiers}.pdf` + `index_pieces.csv` (avec sha256).
8. **Stack .NET 10** pressentie.

## Points ouverts (à lever)

| # | Question | Pour |
|---|---|---|
| P1 | Combien de cabinets (« firms ») dans le groupe AVEIA ? → nb de tokens | dimensionnement, débit |
| P2 | Scopes du **token de prod** : `exports:fec` + `ledger_entries:readonly` sûrs ; ajouter `products:readonly` (changelog produits), et `customer_invoices:readonly` / `supplier_invoices:readonly` **seulement si** on veut lire le contenu des factures (le changelog v2 de ces ressources marche déjà sans) ; `dms_files:readonly` si GED | accès |
| P3 | Endpoint de la **GED pure** (docs non rattachés à une écriture) — `dms_files` en 404 sous Firm, à chercher côté Company API v2 (le token Firm y est accepté, cf. changelog) | périmètre GED |
| ~~P4~~ | ✅ **RÉSOLU (08/07/2026).** Changelog = **Company API v2** `GET /v2/changelogs/{res}` + header `X-Company-Id`. `operation` insert/update (delete non observé, champ prévu) ; pagination **curseur** (`has_more`/`next_cursor`) ; ordre chrono croissant ; `start_date` = **date-time ISO8601** ; **rétention = 28 jours pile** (≥29 j → 422 `too old`). Détails : `03-poc-resultats.md` §7 | diff incrémental |
| ~~P5~~ | ✅ **RÉSOLU (08/07/2026).** `EcritureLet` du FEC chaîne facture ↔ règlement (dossier 100195, exercice 2022 : code `A` reliant journal HA ↔ BQ1). Détails : `03-poc-resultats.md` §8 | complétude lien |
| P6 | **Métadonnées fiscales** (régime, TVA, forme jur.) : dépendent du déblocage Data Sharing, ou source alternative (KBIS) | param. entreprise |
| P7 | **S3** : possédé par Keltech ou par le client ? Où (Europe) ? | RGPD, facturation, pitch |
| P8 | Cadre **contractuel** PennyLane : qualifier la sauvegarde comme « intended use » (CGU restreignent la copie massive ; pas de SLA ; resp. plafonnée 50 €) | juridique |

## Prochaines étapes

- ~~**A. Dérisquer le dernier point technique**~~ : ✅ **FAIT (08/07/2026)** — changelogs (P4) et
  lettrage (P5) prouvés en réel. **Plus aucune brique technique bloquante.** (`03` §7-8.)
- **B. Cadrer la V1** : squelette .NET (Worker + SQLite + client PennyLane + connecteur S3 + UI mini),
  format du fichier de config, arborescence S3, planning. **← prochaine étape technique.**
  Prévoir le client v2 (base `/api/external/v2`, header `X-Company-Id`) **à côté** du client Firm v1
  (base `/firm/v1`) : les deux cohabitent (FEC/ledger_entries en Firm, changelogs en v2).
- **C. Proposition commerciale AVEIA** : concept + périmètre **prouvé par le POC** + devis (`05`).
- **D. Côté client** : poser P1 (nb de cabinets) et P7 (S3) à Samuel/Julien ; demander un token
  de prod avec les bons scopes (P2).

## Rappels de vigilance

- **Breaking changes API PennyLane : cleanup le 1er juillet 2026** (offset→cursor, refonte scopes,
  format des IDs d'écriture, retrait filtres `updated_at`). Construire d'emblée « v2 2026 ».
  → d'où l'importance du packaging Docker + MAJ centralisée.
- `file_url` (FEC et pièces) **expirent en 30 min** : télécharger dans la foulée.
- Pas d'idempotency côté PennyLane sur les créations → **dédup** côté sauvegarde (clé = id ressource,
  attention au changement de format d'ID d'écriture en 2026).
