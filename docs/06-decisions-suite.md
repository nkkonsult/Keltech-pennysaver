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
8. **Stack .NET 10** pressentie. → ✅ confirmée et livrée (V1, cf. `08-v1-resultats.md`).
9. **(09/07/2026) Exposition de l'UI : Caddy en reverse proxy** devant l'app (authentification +
   HTTPS). L'app reste bindée sur 127.0.0.1 (compose) ; aucun changement côté code.
10. **(09/07/2026) Rétention Object Lock : 10 ans, bucket au nom d'AVEIA.** Mode COMPLIANCE,
    champ `RetentionJours` = 3650 dans la config S3 du client. Rappel important : le verrou joue
    au niveau de l'**API S3** (anti-ransomware, anti-erreur), pas au niveau du **contrat** — un
    compte fournisseur résilié/impayé est supprimé malgré le lock. Le client propriétaire du
    bucket porte donc son propre risque d'arrêt de paiement (responsabilité au bon endroit) ;
    si un jour Keltech héberge pour un client, prévoir la clause de résiliation (préavis,
    remise de copie, fermeture de l'espace).
11. **(09/07/2026) Outil de rotation de la clé maître : reporté (V1.x).** Le canari au démarrage
    détecte une clé qui ne correspond plus ; en cas de rotation, la procédure V1 = re-saisir les
    tokens/credentials dans l'UI (acceptable à faible volume). Consigne d'exploitation :
    conserver `PENNYSAVER_MASTER_KEY` dans un gestionnaire de mots de passe — clé perdue =
    secrets en base irrécupérables.

## Points ouverts (à lever)

| # | Question | Pour |
|---|---|---|
| P1 | Combien de cabinets (« firms ») dans le groupe AVEIA ? → nb de tokens | dimensionnement, débit |
| P2 | Scopes du **token de prod** : `exports:fec` + `ledger_entries:readonly` sûrs ; ajouter `products:readonly` (changelog produits), et `customer_invoices:readonly` / `supplier_invoices:readonly` **seulement si** on veut lire le contenu des factures (le changelog v2 de ces ressources marche déjà sans) ; `dms_files:readonly` si GED | accès |
| ~~P3~~ | ✅ **RÉSOLU (09/07/2026).** GED accessible sous Firm v1 : le chemin est **`dms/files`** (slash !), pas `dms_files` — d'où nos 404. `GET /companies/{id}/dms/files` (curseur) + `/dms/folders` (arborescence) + téléchargement binaire **prouvés en réel** sur 100195. Changelog `/changelogs/dms_files` → 403 avec le token de test (exige `dms_files:readonly` explicitement → à inclure dans P2). Détails : `03-poc-resultats.md` §9. **Sauvegarde GED livrée le 09/07** (miroir de l'arborescence vers S3 + `GedIndex`, option par client) ainsi que le **grand livre analytique** (xlsx/exercice) — prouvés par le test d'intégration réel (48/48 fichiers GED) | périmètre GED |
| ~~P4~~ | ✅ **RÉSOLU (08/07/2026).** Changelog = **Company API v2** `GET /v2/changelogs/{res}` + header `X-Company-Id`. `operation` insert/update (delete non observé, champ prévu) ; pagination **curseur** (`has_more`/`next_cursor`) ; ordre chrono croissant ; `start_date` = **date-time ISO8601** ; **rétention = 28 jours pile** (≥29 j → 422 `too old`). Détails : `03-poc-resultats.md` §7 | diff incrémental |
| ~~P5~~ | ✅ **RÉSOLU (08/07/2026).** `EcritureLet` du FEC chaîne facture ↔ règlement (dossier 100195, exercice 2022 : code `A` reliant journal HA ↔ BQ1). Détails : `03-poc-resultats.md` §8 | complétude lien |
| P6 | **Métadonnées fiscales** (régime, TVA, forme jur.) : dépendent du déblocage Data Sharing, ou source alternative (KBIS) | param. entreprise |
| P7 | **S3** : ✅ propriété tranchée (09/07/2026) — **au nom du client (AVEIA)**, rétention Object Lock 10 ans (décision n°10). Reste à choisir le fournisseur/région concret (OVH / Scaleway / AWS Paris) | RGPD, facturation, pitch |
| P8 | Cadre **contractuel** PennyLane : qualifier la sauvegarde comme « intended use » (CGU restreignent la copie massive ; pas de SLA ; resp. plafonnée 50 €) | juridique |

## Prochaines étapes

- ~~**A. Dérisquer le dernier point technique**~~ : ✅ **FAIT (08/07/2026)** — changelogs (P4) et
  lettrage (P5) prouvés en réel. **Plus aucune brique technique bloquante.** (`03` §7-8.)
- ~~**B. Cadrer la V1**~~ : ✅ **FAIT (08/07/2026)** — V1 fonctionnelle livrée en run autonome :
  plan `07b-plan-v1.md`, résultats et preuves `08-v1-resultats.md` (backfill réel + changelog v2
  + UI Blazor + chiffrement + WORM MinIO, 141 tests verts). Clients Firm v1 et Company v2 cohabitent
  comme prévu.
- **C. Proposition commerciale AVEIA** : concept + périmètre **prouvé par le POC** + devis (`05`).
- **D. Côté client** : poser P1 (nb de cabinets) et P7 (S3) à Samuel/Julien ; demander un token
  de prod avec les bons scopes (P2).

## Rappels de vigilance

- **Breaking changes API PennyLane : cleanup le 1er juillet 2026** (offset→cursor, refonte scopes,
  format des IDs d'écriture, retrait filtres `updated_at`). Construire d'emblée « v2 2026 ».
  → d'où l'importance du packaging Docker + MAJ centralisée.
- `file_url` (FEC et pièces) **expirent en 30 min** : télécharger dans la foulée.
- **Les tokens PennyLane expirent au bout de 6 mois** (constaté sur le token de test :
  08/07/2026 → 08/01/2027). Prévoir le renouvellement dans la procédure d'exploitation et une
  alerte avant échéance (V1.x : date d'expiration sur le Cabinet + alerte monitoring).
- Pas d'idempotency côté PennyLane sur les créations → **dédup** côté sauvegarde (clé = id ressource,
  attention au changement de format d'ID d'écriture en 2026).
