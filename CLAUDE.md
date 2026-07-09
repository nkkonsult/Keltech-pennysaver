# Keltech PennySaver — instructions projet (contexte pour Claude)

Ce repo = **produit de sauvegarde externe des données PennyLane** pour cabinets comptables.
Porté par Keltech/AFID. Premier client : **AVEIA** (Julien Gentile).

## Lis d'abord

- `docs/03-poc-resultats.md` — **la source de vérité technique** : ce qui a été prouvé en vrai contre l'API PennyLane (endpoints, comportements, valeurs).
- `docs/04-architecture.md` — l'architecture décidée (et pourquoi).
- `docs/06-decisions-suite.md` — décisions actées + points encore ouverts + prochaines étapes.

## Faits établis à ne pas re-débattre

- **On sauvegarde via l'API REST « Firm » de PennyLane** (`https://app.pennylane.com/api/external/firm/v1`), en lecture seule. Auth = Bearer token, **un token par cabinet**.
- **Data Sharing (entrepôt Redshift) est ABANDONNÉ** : la connexion et les métadonnées marchent, mais tout scan de données part en timeout (blocage côté PennyLane sur le compte de test). Ne pas repartir dessus sans que PennyLane l'ait débloqué. Scripts gardés dans `poc/_datasharing_ko/` pour trace.
- **FEC** : `POST /companies/{id}/exports/fecs` avec `{period_start, period_end}`, asynchrone (poll `GET .../{jid}` → `status: ready` + `file_url` valable 30 min). Fichier texte normé 18 colonnes. **Aucune option « pièces jointes »** côté API (rejet strict des params inconnus).
- **Justificatifs** : via `GET /companies/{id}/ledger_entries` → chaque écriture porte `attachment { filename, url }`. C'est LE canal des pièces (pas l'export FEC, pas les endpoints factures qui sont en 403 sur le token de test).
- **Lien pièce ↔ FEC** : `ledger_entry.piece_number` == colonne `PieceRef` du FEC. Jointure déterministe. Granularité = l'écriture (toutes ses lignes).
- **Rate limit** : par **token** (pas par IP), **25 req / 5 s**, 429 + `retry-after: 3`. → N tokens sur 1 VPS = N× débit.
- **Paramètres entreprise** : API REST donne identité de base + paramétrage comptable (`journals`, `ledger_accounts`, `bank_accounts`, `fiscal_years`). Les métadonnées fiscales riches (régime fiscal, TVA, forme juridique) ne sont **que** dans Data Sharing (donc indispo tant qu'il est bloqué).

## Conventions

- Secrets (tokens) : **jamais commités**. Ils vont dans `.env` (gitignoré). `.env.example` documente les variables.
- Scripts POC : Python stdlib (urllib) pour l'API REST ; `pg8000` pour les scripts Data Sharing archivés.
- Compte utilisé jusqu'ici = **compte de test/training** PennyLane (dossier de démo `100195`, 1485 dossiers). Rien de sensible, « on ne peut rien casser » (dixit le client).

## État (09/07/2026) et prochaines étapes (voir docs/06 et docs/08)

- ✅ Changelogs, lettrage : prouvés (docs/03 §7-8). ✅ **V1 .NET livrée** (branche
  `v1-fable-autonome`, preuves : docs/08) : backfill réel + diff changelog + UI Blazor +
  chiffrement AES-GCM + S3 Object Lock (MinIO), 141 tests verts.
- ✅ **GED trouvée, prouvée ET sauvegardée** (docs/03 §9) : `GET /companies/{id}/dms/files` —
  attention, le chemin est `dms/files` AVEC un slash, `dms_files` → 404. La sauvegarde GED et le
  **grand livre analytique** (export xlsx par exercice) sont dans la V1, activables par client
  (`Client.SauvegarderGed` / `SauvegarderGrandLivre`, défaut activé).
- Décisions récentes : UI derrière **Caddy** ; **rétention Object Lock 10 ans, bucket au nom
  d'AVEIA** ; outil de rotation de clé maître reporté (docs/06 n° 9-11).
- ⚠️ Tokens PennyLane : **expiration 6 mois** (test : 08/01/2027) — prévoir renouvellement.
- Reste : proposition commerciale AVEIA (docs/05), P1/P2 (nb cabinets, scopes token prod —
  inclure `dms_files:readonly` explicitement), choix fournisseur S3 (P7).

## Style

Réponses en français, orthographe et accents corrects. Le porteur (Nathanaël) est développeur (.NET). Aller au concret, recommander plutôt que lister des options.
