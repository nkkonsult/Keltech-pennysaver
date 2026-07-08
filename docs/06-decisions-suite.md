# Décisions actées, points ouverts, prochaines étapes

## Décisions actées

1. **API REST « Firm » uniquement.** Data Sharing (Redshift) **abandonné** (scans en timeout côté
   PennyLane, et pas de PDF de toute façon).
2. **Justificatifs via `ledger_entries.attachment`** (pas l'export FEC, pas les endpoints factures).
3. **App mono-tenant configurable, instanciée par client**, packagée Docker. Multi-client =
   déploiement, pas code. Pour AVEIA : une instance.
4. **Stockage S3 immuable** (Object Lock/WORM), Europe, **au nom du client** recommandé. NAS en variante.
5. **VPS jetable, source de vérité = S3** (SQLite mirroré sur S3).
6. **Backfill reprenable + diff via changelogs** ; changelog démarré dès J1 (rétention 4 semaines).
7. **Nommage** `{PieceRef}__{invoice_number}__{tiers}.pdf` + `index_pieces.csv` (avec sha256).
8. **Stack .NET 10** pressentie.

## Points ouverts (à lever)

| # | Question | Pour |
|---|---|---|
| P1 | Combien de cabinets (« firms ») dans le groupe AVEIA ? → nb de tokens | dimensionnement, débit |
| P2 | Scopes du **token de prod** : `exports:fec` + `ledger_entries:readonly` sûrs ; ajouter `dms_files:readonly` / `*_invoices:readonly` si GED/factures | accès |
| P3 | Endpoint de la **GED pure** (docs non rattachés à une écriture) — `dms_files` en 404 sous Firm, à chercher (peut-être Company API v2) | périmètre GED |
| P4 | **Changelog** : comportement réel (insert/update/delete, fenêtre 4 sem, pagination) | diff incrémental |
| P5 | **Lettrage** (`EcritureLet`) : chaînage facture ↔ règlement sur un cas réel | complétude lien |
| P6 | **Métadonnées fiscales** (régime, TVA, forme jur.) : dépendent du déblocage Data Sharing, ou source alternative (KBIS) | param. entreprise |
| P7 | **S3** : possédé par Keltech ou par le client ? Où (Europe) ? | RGPD, facturation, pitch |
| P8 | Cadre **contractuel** PennyLane : qualifier la sauvegarde comme « intended use » (CGU restreignent la copie massive ; pas de SLA ; resp. plafonnée 50 €) | juridique |

## Prochaines étapes

- **A. Dérisquer le dernier point technique** : tester les **changelogs** en réel (script à écrire,
  sur le compte de test) + confirmer le **lettrage**.
- **B. Cadrer la V1** : squelette .NET (Worker + SQLite + client PennyLane + connecteur S3 + UI mini),
  format du fichier de config, arborescence S3, planning.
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
