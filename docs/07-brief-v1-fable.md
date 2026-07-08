# Brief de lancement V1 — run autonome (Fable + ultracode)

> **À coller comme prompt d'ouverture** dans une session Fable configurée en :
> modèle **Fable 5**, réflexion **high**, **ultracode activé**, permission **acceptEdits**,
> sur une **branche dédiée** (pas `main`).
> Ce document EST le cahier des charges. Fable travaille seul, sans l'humain sous la main.

---

## 0. Contexte obligatoire à lire AVANT de coder

Lis, dans l'ordre, puis considère ces faits comme **actés, non rediscutables** :
1. `CLAUDE.md`
2. `docs/03-poc-resultats.md` — **source de vérité technique** (tout est prouvé en réel)
3. `docs/04-architecture.md` — archi décidée
4. `docs/06-decisions-suite.md` — décisions + points ouverts

Faits techniques déjà prouvés (ne PAS re-tester, s'appuyer dessus) :
- **FEC** : `POST /api/external/firm/v1/companies/{id}/exports/fecs` `{period_start, period_end}`,
  asynchrone → poll `GET .../{jid}` jusqu'à `status: ready` + `file_url` (**expire 30 min**).
  Fichier texte 18 colonnes. Exercices via `GET /companies/{id}/fiscal_years`.
- **Justificatifs** : `GET /companies/{id}/ledger_entries` → `attachment { filename, url }` (PDF).
- **Jointure** : `ledger_entry.piece_number == PieceRef` (colonne FEC). **Lettrage** : `EcritureLet`.
- **Changelog (diff)** : **Company API v2** `GET /api/external/v2/changelogs/{resource}` +
  header **`X-Company-Id`**. Item `{id, operation, created_at, updated_at, processed_at}`.
  Pagination curseur `{items, has_more, next_cursor}`, ordre chrono croissant.
  `start_date` = **date-time ISO8601**. **Rétention 28 jours pile** (≥29 j → 422 `too old`).
  Ressources : customer_invoices, supplier_invoices, customers, suppliers, ledger_entry_lines,
  transactions (products = scope à part).
- **Rate limit** : **par token**, **25 req / 5 s**, 429 + `retry-after: 3`.
- **Deux bases API cohabitent** : Firm v1 (`/api/external/firm/v1`, FEC + ledger_entries) ET
  Company v2 (`/api/external/v2`, changelogs, header `X-Company-Id`). Même Bearer token.

---

## 1. Objectif du run

Livrer la **V1 fonctionnelle** de Keltech PennySaver : un agent .NET auto-hébergé qui sauvegarde
les données PennyLane d'un client vers un **S3 immuable**, piloté par une **UI Blazor Server**.

Périmètre exact de cette nuit :
1. **Backend .NET 10** : Worker de sauvegarde (backfill + diff changelog) + client PennyLane
   (Firm v1 **et** v2) + connecteur S3 + persistance + chiffrement des secrets.
2. **UI Blazor Server** : deux volets —
   - **Config** : gérer **plusieurs clients** (multi-tenant), pour chaque client attacher **N cabinets**
     (chacun avec son **token PennyLane**) et configurer un **accès S3** (endpoint, bucket, credentials,
     région). Déclencher une sauvegarde.
   - **Monitoring** : tableau de bord de l'état des sauvegardes (par client / cabinet / dossier) —
     dernier run OK/KO, date, nb pièces, volume, **alerte trou changelog** (>~3 sem), erreurs récentes.
3. **Tout testé** : unitaires + un **test d'intégration réel** (voir §5) contre le compte de test
   PennyLane et un **MinIO local** (Docker).

---

## 2. Décisions structurantes — FIGÉES (ne pas re-trancher)

| Sujet | Décision |
|---|---|
| Stack | **.NET 10**, C#, packaging **Docker** |
| Persistance | **EF Core + PostgreSQL** (Npgsql). Code **provider-agnostique** (SQLite doit rester possible sans toucher le métier). Migrations EF versionnées. |
| Secrets au repos | **AES-256-GCM applicatif**. Clé maître lue depuis **variable d'environnement** (`PENNYSAVER_MASTER_KEY`), **jamais** en base ni commitée. Tokens PennyLane + credentials S3 stockés **chiffrés** en base. |
| S3 | **AWSSDK.S3** avec **`ServiceURL` custom** (compatible OVH/Scaleway/MinIO) + `ForcePathStyle`. **Object Lock (WORM) + versioning**. Testé cette nuit contre **MinIO local** (docker-compose). |
| UI | **Blazor Server** (pas WASM). Non exposée publiquement par défaut (localhost/HTTPS). |
| Config | Tout piloté par **base + UI**, rien en dur. |
| Multi-tenant | Une instance porte **plusieurs clients configurables** (via l'UI). **Cloisonnement STRICT** entre clients : chaque client a ses tokens, son S3, ses données — aucune fuite inter-clients (contrainte sécurité docs/04). Ce n'est PAS une refonte multi-tenant du code : le modèle `Client → Cabinet → Dossier` est déjà multi-clients ; on l'expose et on garantit l'isolation. « 1 instance = 1 déploiement » reste vrai, mais un déploiement peut servir plusieurs clients. |
| Rate limit | Limiteur **par token** (25 req/5 s), backoff sur `retry-after`. Un limiteur par token, pas global. |

---

## 3. Modèle de données (cible, à raffiner par Fable)

```
Client            (id, nom, actif, créé_le)
  └─ Cabinet      (id, client_id, nom, token_chiffré, actif)          ← 1 token PennyLane / cabinet
       └─ Dossier (id, cabinet_id, pl_company_id, nom, dernier_backfill, dernier_cursor_changelog…)
S3Config          (id, client_id, endpoint, région, bucket, access_key_chiffré, secret_chiffré, path_style)
PieceIndex        (id, dossier_id, piece_ref, invoice_number, ecriture_num, date, journal, tiers,
                   montant, s3_key, sha256, filename)                  ← index des liens (docs/04)
Checkpoint        (dossier_id, ressource, dernier_processed_at, dernier_cursor, updated_at)
RunReport         (id, dossier_id, type[backfill|diff], début, fin, statut, nb_pièces, volume, erreurs)
```
- Secrets (`token_chiffré`, `*_chiffré`) : colonnes `bytea`, **jamais** de clair.
- `sha256` sur chaque pièce (intégrité). `s3_key` = clé de l'objet dans le bucket.

---

## 4. Découpage & architecture logicielle

Solution multi-projets (adapter les noms) :
- `Pennysaver.Core` — domaine, entités, interfaces (`IPennyLaneClient`, `IStorage`, `ISecretProtector`).
- `Pennysaver.PennyLane` — client HTTP : **client Firm v1** (FEC, ledger_entries, fiscal_years) +
  **client v2** (changelogs, header `X-Company-Id`). Limiteur par token, retry `retry-after`,
  gestion `file_url` expirant (télécharger dans la foulée, streamer).
- `Pennysaver.Storage.S3` — `IStorage` sur AWSSDK.S3, arborescence
  `{cabinet}/{dossier}/{exercice}/fec_*.txt` et `.../justificatifs/{PieceRef}__{invoice}__{tiers}.pdf`.
  **Streamer** PennyLane → S3 (ne pas écrire sur disque).
- `Pennysaver.Data` — EF Core + Npgsql, migrations, dépôts, `ISecretProtector` (AES-GCM).
- `Pennysaver.Worker` — orchestration : **backfill reprenable** (checkpoint par dossier/exercice)
  **et** consommation **changelog dès J1** en parallèle (curseur mémorisé). Job planifiable (nuit).
- `Pennysaver.Web` — **Blazor Server** :
  - **volet Config** : CRUD clients (multi-tenant) / cabinets+tokens / S3 par client, déclenchement.
  - **volet Monitoring** : dashboard temps quasi-réel basé sur `RunReport` + `Checkpoint` —
    statut par client/cabinet/dossier, dernier run, volumétrie, **alertes** (échec N nuits,
    trou changelog > ~3 sem avant le mur des 28 j), journal d'erreurs. Rafraîchissement live
    (Blazor Server rend ça naturel via SignalR).
- Tests : `*.Tests` (unitaires) + `Pennysaver.IntegrationTests` (réel, §5).

Points de vigilance à respecter (docs/06) :
- **Backfill dès J1 + changelog dès J1 en parallèle** (rétention 28 j → sinon trous).
- `file_url` expire en **30 min** → télécharger immédiatement.
- **Dédup** côté sauvegarde (clé = id ressource) — pas d'idempotency côté PennyLane.
- Breaking changes API PennyLane **juillet 2026** (offset→cursor) → isoler derrière le client, versionner.
- **Suppression** (`operation: delete`) → **tombstone** sur S3, on **garde** le fichier.

---

## 5. Vérification — OBLIGATOIRE (evidence before assertions)

Ne PAS conclure « ça marche » sans preuve exécutée. Au minimum :
1. **Unitaires** verts (client PennyLane mocké, chiffrement, index, dédup, limiteur).
2. **Test d'intégration réel** :
   - `docker-compose` up **PostgreSQL** + **MinIO** (avec Object Lock activé).
   - Charger le **token de test** depuis `.env` (`PL_TOKEN`), dossier **`100195`**.
   - Lancer un **backfill** d'un exercice (ex. 2023) → vérifier qu'un **vrai FEC** + de **vrais PDF**
     atterrissent dans MinIO, avec l'`PieceIndex` peuplé (sha256 non vide).
   - Lancer une **passe changelog v2** (`ledger_entry_lines`) → vérifier que le curseur avance et
     est persisté en `Checkpoint`.
   - Rendre ce test **reproductible** (`README` : `docker-compose up` puis `dotnet test`).
3. Consigner les résultats réels dans `docs/08-v1-resultats.md` (ce qui tourne / ce qui reste).

**Interdits de sécurité** (le run est autonome, sois strict) :
- Ne **jamais** committer de secret. `.env` reste gitignoré. Utiliser des **credentials MinIO factices**
  (`minioadmin/minioadmin`) pour les tests — **aucun** credential S3 de prod.
- Ne **pas** exposer l'UI publiquement. Ne pas toucher `main`.

---

## 6. Méthode attendue (ultracode)

1. **D'ABORD un plan écrit** (`docs/07b-plan-v1.md`) : structure de solution, schéma EF, contrats
   d'interface, ordre de fabrication, points de risque. **Ne fabrique pas avant d'avoir posé le plan.**
2. Puis **fabrication en parallèle** via sous-agents sur les morceaux **indépendants**
   (client PennyLane, storage S3, couche data/crypto, worker, UI) — chacun **avec ses tests**.
3. **Vérification adversariale** des morceaux critiques (crypto des secrets, streaming FEC/PDF,
   avance de curseur changelog, WORM S3) avant de les déclarer bons.
4. **Intègre**, lance le test réel (§5), **corrige jusqu'au vert**, documente.
5. Commits atomiques et lisibles sur la branche dédiée. **Pas de merge sur `main`.**
6. En fin de run : un **résumé** dans `docs/08-v1-resultats.md` — ce qui marche (preuves), ce qui
   reste, décisions prises en autonomie, et **questions laissées à l'humain**.

---

## 7. Definition of Done

- [ ] Solution .NET 10 compile, `dotnet build` + `dotnet test` **verts**.
- [ ] `docker-compose up` monte l'app + Postgres + MinIO.
- [ ] UI Blazor **Config** : créer **plusieurs clients** → pour chacun ajouter **cabinets + tokens** → configurer **S3** → **lancer** une sauvegarde. Isolation inter-clients vérifiée.
- [ ] UI Blazor **Monitoring** : dashboard montrant l'état des runs par client/cabinet/dossier + alertes (trou changelog, échecs).
- [ ] Secrets **chiffrés** en base (vérifiable : aucune valeur en clair).
- [ ] Backfill réel du dossier 100195 → FEC + PDF dans MinIO + `PieceIndex` peuplé (sha256).
- [ ] Passe changelog v2 → curseur persisté.
- [ ] `docs/08-v1-resultats.md` rédigé avec preuves d'exécution.
