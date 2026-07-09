# POC — résultats réels (source de vérité technique)

Tests exécutés le **08/07/2026** contre l'API PennyLane, sur le **compte de test/training**
(token Firm fourni par Samuel). Dossier de démonstration principal : **`100195`**
(« Dossier Test Kamal Choubrik », 1485 dossiers au total sur le compte).

Scripts reproductibles dans `../poc/`. Tout ce qui suit est **observé en vrai**, pas déduit de la doc.

---

## 0. Connexion & authentification ✅

- Base : `https://app.pennylane.com/api/external/firm/v1`
- Auth : header `Authorization: Bearer <token>`
- `GET /companies?per_page=1` → **HTTP 200**, `total_items: 1485`.
- Pagination **offset** (`current_page` / `total_pages` / `per_page`) — version pré-2026
  (bascule offset→cursor prévue mi-2026, cf. `02-faisabilite-api.md`).

---

## 1. FEC ✅ (chaîne complète prouvée)

**Créer l'export :** `POST /companies/{id}/exports/fecs`
```json
{ "period_start": "2023-01-01", "period_end": "2023-12-31" }
```
→ **HTTP 201** : `{ "id": ..., "status": "pending", ... }`

**Poller :** `GET /companies/{id}/exports/fecs/{jid}`
→ passe de `pending` à **`ready`** en ~3 s, puis expose **`file_url`** (URL Rails ActiveStorage, **expire après 30 min**).

**Télécharger :** le `file_url` → un **FEC texte normé**, séparateur tabulation, **18 colonnes réglementaires** :
```
JournalCode  JournalLib  EcritureNum  EcritureDate  CompteNum  CompteLib
CompAuxNum   CompAuxLib  PieceRef     PieceDate     EcritureLib  Debit  Credit
EcritureLet  DateLet     ValidDate    Montantdevise  Idevise
```
(exemple récupéré : 244 Ko pour l'exercice 2023 du dossier de test).

**Cibler un exercice :** `GET /companies/{id}/fiscal_years` renvoie les exercices
(`id`, `start`, `finish`, `status` = `closed`/`open`) → utiliser `start`/`finish` comme période.

⚠️ **Pas d'option « avec pièces jointes ».** L'API **valide strictement** le body : tout paramètre
inconnu (`with_attachments`, `include_attachments`, `attachments`, `with_appendices`, …) est
**rejeté en HTTP 400** `NotExistPropertyDefinition`. L'option « 1 clic » de l'UI PennyLane
**n'existe pas dans l'API**. Les justificatifs passent donc par un **autre canal** (§2).

Script : `poc/pl_poc_fec.py`, `poc/pl_poc_attach.py`.

---

## 2. Justificatifs ✅ (la découverte clé)

Les PDF **ne** viennent ni de l'export FEC, ni des endpoints factures
(`supplier_invoices` / `customer_invoices` → **HTTP 403**, scope absent sur le token de test).

Ils viennent de **`GET /companies/{id}/ledger_entries`** : chaque écriture porte un objet
**`attachment`** :
```json
"attachment": {
  "filename": "Facture-ArboréSens-Le Bureau des Offrandes-F-2026-257.pdf",
  "url": "https://app.pennylane.com/rails/active_storage/blobs/redirect/.../...pdf"
}
```
→ Sur 20 écritures du dossier test, **13 avaient une pièce → 13/13 PDF téléchargés** (vérifiés `%PDF`,
440 Ko). Voir `poc/sample_output/100195/justificatifs/`.

Champs utiles de `ledger_entries` : `id`, `date`, `label`, `invoice_number`, `piece_number`,
`due_date`, `status`, `journal`, `categories`, `attachment`.

> C'est **architecturalement idéal** : une seule ressource donne l'écriture **et** son justificatif,
> et c'est justement la base du FEC.

Script : `poc/pl_poc_pieces2.py`, `poc/pl_poc_pieces.py`.

---

## 3. Lien justificatif ↔ écriture ↔ FEC ✅ (jointure déterministe)

**`ledger_entry.piece_number` == colonne `PieceRef` du FEC.** Prouvé (3/3) :

| PDF | `piece_number` | Lignes FEC |
|---|---|---|
| Facture-…-257.pdf | `RH7GHONHJ9` | EcritureNum **437** → 3 lignes (Prestations 1540 C · Client 1848 D · TVA 308 C), toutes `PieceRef=RH7GHONHJ9` |
| Facture-…-256.pdf | `CYTBT6XCEK` | EcritureNum 436 → Ventes 3000 · Client 13200 · TVA 600 |

- **Granularité** : le justificatif est lié à **l'écriture entière** (toutes ses lignes partagent
  `EcritureNum` + `PieceRef`), pas à une ligne isolée. C'est la bonne granularité comptable.
- Deux clés : **`piece_number`** (= `PieceRef`, clé technique de jointure) et **`invoice_number`**
  (`F-2026-257`, numéro lisible, présent dans le nom de fichier).
- **Lettrage** (`EcritureLet` / `DateLet` dans le FEC) : permet de chaîner facture ↔ règlement.
  ✅ **Confirmé** (cf. §8) : un même code `EcritureLet` relie plusieurs écritures de journaux
  différents (achat ↔ banque). Chaînage déterministe.

**Convention de nommage retenue** pour la sauvegarde :
`{PieceRef}__{invoice_number}__{tiers}.pdf` + un **index** `index_pieces.csv`
(`piece_ref, invoice_number, ecriture_num, date, journal, tiers, montant, fichier, sha256`).
Le nom pour l'humain, l'index (dont le `sha256`) pour la machine et l'intégrité.

Script : `poc/pl_link.py`.

---

## 4. Rate limit ✅ (mesuré) — **par token, pas par IP**

Doc : *« rate limiting is applied at the token level »*, **25 req / 5 s**.
Test empirique (40 requêtes concurrentes, même token, même IP) :
```
25 requêtes → HTTP 200
15 requêtes → HTTP 429  (retry-after: 3s, ratelimit-limit: 25)
```
→ Plafond confirmé à la requête près. **Aucune limite par IP** (doc ni empirique).

**Conséquence archi majeure :** empiler N tokens sur un même VPS **multiplie le débit**
(N cabinets = N × 5 req/s). La vitesse du backfill dépend du **nombre de tokens**, pas du nombre
de dossiers. Un gros cabinet mono-token de 4000 dossiers = backfill long (plusieurs heures/nuits,
mais reprenable). → **limiteur par token** dans l'app, pas global.

Script : `poc/pl_ratelimit.py`.

---

## 5. Paramètres entreprise — partiel

**Accessible via API REST** (`GET /companies/{id}/...`) :
- Identité de base : `siren`, `name`, `address`, `city`, `postal_code`, `activity_code`.
- **Paramétrage comptable** : `journals` (code/libellé/type), `ledger_accounts` (plan comptable :
  n°, libellé, TVA, lettrable), `bank_accounts` (banque, devise, journal/compte liés), `fiscal_years`.

**NON accessible via API REST** :
- `GET /companies/{id}` ne renvoie **rien de plus** que le listing. `/settings` et `/details` → **404**.
- Régime fiscal, catégorie fiscale, régime/fréquence TVA, n° TVA, forme juridique
  → **seulement dans Data Sharing** (table `companies`, 29 colonnes) — donc **indisponible**
  tant que Data Sharing est bloqué.

Samuel a écrit « paramètres entreprise (**si possible**) » → **non bloquant**. On sauvegarde le
paramétrage comptable (API REST) ; les métadonnées fiscales sont un bonus conditionné au
déblocage de Data Sharing (ou à récupérer via le KBIS / les dossiers clients du cabinet).

Script : `poc/pl_settings.py`.

---

## 6. Data Sharing (Redshift) ❌ ABANDONNÉ

- Connexion **OK** (`u_526405` @ `prod`), métadonnées **OK** : **129 tables** cartographiées
  (bases `prod` / `ds_pennylane`, schémas `pennylane`, `etl`, `accounting`, `practice_management`,
  `private`, `factoring`). Modèles riches : `general_ledger` (quasi-FEC : `fec_pieceref`,
  `invoice_link`, débit/crédit, compte, journal, tiers, lettrage), `companies` (29 cols),
  `customer_invoices`, `supplier_invoices`, `trial_balance`, `tax_declarations`, etc.
- **MAIS tout scan de données part en timeout** : `select 1` et les métadonnées répondent en <2 s,
  mais un simple `count(*)` sur `companies` (1485 lignes) dépasse **70 s** et casse la socket.
  Ce n'est ni le réseau, ni un cold start (le `select 1` est instantané) → **blocage
  d'infra côté PennyLane** sur ce compte de test (le datashare est monté mais ne sert pas les données).
- **Décision : abandonné** pour l'instant. À remonter à PennyLane. Ne fournit de toute façon
  **pas les PDF** (données structurées uniquement). Scripts gardés dans `poc/_datasharing_ko/`.

---

## 7. Changelogs / synchro incrémentale ✅ (la dernière brique)

Testé le **08/07/2026** (scripts `poc/pl_changelog*.py`). C'était le dernier point non prouvé
(cf. `04-architecture.md` §« Diff quotidien »).

### 7.1 Le canal = **Company API v2**, pas la Firm API

Notre token Firm **fonctionne** sur la Company API v2. C'est **là** que vivent les changelogs :

```
GET https://app.pennylane.com/api/external/v2/changelogs/{resource}
Headers : Authorization: Bearer <token>   +   X-Company-Id: <company_id>
```

- Le header **`X-Company-Id`** est **obligatoire** (sans lui → `400 Missing company id`).
- Sous la **Firm API** (`/firm/v1/companies/{id}/changelogs/{resource}`), l'endpoint existe mais
  **partiel** : seul `ledger_entry_lines` répond 200 (scope `ledger_entries` qu'on a) ; les autres
  ressources sont **403 (scope)** ou **404 (non exposées)**. → **On utilise la v2**, qui couvre tout.

> Remarque scope notable : le changelog v2 de `customer_invoices` / `supplier_invoices` renvoie
> **200 avec des données** alors que l'accès **direct** à ces ressources est **403** sur le même token.
> Le changelog n'expose que des **métadonnées d'événement** (id + operation + timestamps), pas le
> contenu métier — d'où un contrôle de scope plus permissif.

### 7.2 Ressources couvertes (avec le token de test actuel)

| Ressource | v2 changelog | Note |
|---|---|---|
| `customer_invoices` | ✅ 200 | events `insert` vus |
| `supplier_invoices` | ✅ 200 | events `update` vus (257) |
| `customers` | ✅ 200 | 0 event sur ce dossier |
| `suppliers` | ✅ 200 | events `update` vus |
| `ledger_entry_lines` | ✅ 200 | events `insert` vus (le cœur : lignes d'écriture) |
| `transactions` | ✅ 200 | 0 event sur ce dossier |
| `products` | 🔒 403 | manque scope `products:readonly` |

→ **6/7 ressources accessibles** avec le token de test ; `products` nécessitera un scope en prod (P2).

### 7.3 Structure, opération, pagination, ordre

Chaque item d'événement :
```json
{ "id": 94742878007296, "operation": "insert",
  "created_at": "2026-06-11T03:06:38.330561Z",
  "updated_at": "2026-06-11T03:06:38.331394Z",
  "processed_at": "2026-06-11T03:06:39.645785Z" }
```
- **`operation`** : `insert` et `update` **observés en vrai**. (`delete` : champ prévu par le modèle
  mais aucun cas sur le compte test — à confirmer si une suppression survient en prod.)
- **`id`** = identifiant de la **ressource** concernée (pour aller la relire), pas de l'événement.
- **Pagination curseur** : réponse = `{ "items": [...], "has_more": bool, "next_cursor": "..." }`.
  Suivi validé sur **13 pages / 257 events** (supplier_invoices) sans accroc.
- **Ordre chronologique croissant** confirmé (`processed_at` croît de page en page) → on consomme
  jusqu'à `has_more=false` et on **mémorise le dernier `processed_at`/cursor** comme checkpoint.

### 7.4 Paramètre `start_date` + **rétention réelle : 28 jours pile** ⚠️

- `start_date` attend un **date-time ISO 8601 complet** (`2026-07-01T00:00:00Z`). Une **date seule**
  (`2026-07-01`) est **rejetée en 400** `InvalidDateTimeFormat`.
- **Rétention mesurée au jour près** (dichotomie sur `supplier_invoices`, le 08/07/2026) :

  | `start_date` (jours en arrière) | Réponse |
  |---|---|
  | −14 j, −21 j, −25 j, **−28 j** | **200 OK** |
  | **−29 j**, −30 j, −35 j, −45 j, −60 j | **422 `Start date is too old`** |

  → **Fenêtre = 28 jours glissants (exactement 4 semaines).** Au-delà, **l'API refuse elle-même**
  la requête (422). **Impossible de rattraper un trou de plus de 4 semaines.**

### 7.5 Conséquence architecturale — **validée** ✅

L'hypothèse de `04-architecture.md` est **confirmée en dur** : comme la fenêtre est bornée à 28 j
**côté serveur** (pas juste une convention), le job changelog **doit démarrer dès J1**, en parallèle
du backfill. Le mécanisme est **viable** :

1. **J1** : on lance le backfill (long, reprenable) **et** on consomme immédiatement le changelog de
   chaque ressource (curseur mémorisé) → aucun event ne peut « tomber » de la fenêtre pendant que le
   backfill tourne, même s'il dure plusieurs nuits.
2. **Régime permanent** : chaque nuit, on repart du dernier `next_cursor` (ou d'un `start_date` à
   J−2/J−3 par sécurité, toujours < 28 j) → diff incrémental `insert`/`update`/`delete`.
3. **Garde-fou** : alerte si le worker n'a pas tourné depuis > ~3 semaines (marge avant le mur des 28 j),
   pour éviter le trou irrécupérable. Au pire, un trou se **répare par re-backfill** de la ressource
   (le FEC + `ledger_entries` restent la source complète), le changelog n'étant qu'un **accélérateur**.

Scripts : `poc/pl_changelog.py` (localisation endpoint + lettrage), `poc/pl_changelog_probe2.py`
(V2 + X-Company-Id, scopes par ressource), `poc/pl_changelog_v2.py` (pagination/ordre/rétention),
`poc/pl_changelog_startdate.py` (format `start_date` + borne 28 j).

---

## 8. Lettrage ✅ (chaînage facture ↔ règlement)

Vérifié sur le **FEC** (colonnes `EcritureLet` / `DateLet`), dossier `100195`, **exercice 2022** :

- 835 lignes → **92 codes de lettrage**, dont **92 chaînages** reliant ≥ 2 écritures distinctes.
- Exemple : `EcritureLet = "A"`, `DateLet = 20220102` relie
  **écriture 2 (journal HA — achat) ↔ écriture 14 (journal BQ1 — banque)** — soit
  **une dette fournisseur et son règlement**.

→ **Un même code `EcritureLet` chaîne de façon déterministe la facture et son règlement**
(journaux différents). Combiné à `piece_number == PieceRef` (§3), on peut reconstituer le cycle
complet **pièce → écriture → lettrage → règlement**. (Note : l'exercice 2021 du même dossier n'avait
aucun lettrage — normal, dossier de démo peu mouvementé ; c'est 2022+ qui porte les cas.)

Script : `poc/pl_changelog.py` (fonction `analyse_lettrage`).

---

## 9. GED / DMS ✅ (sondé le 09/07/2026 — P3 résolu)

Le piège qui nous a coûté deux faux 404 : le chemin est **`dms/files`** (avec un slash),
pas `dms_files`. Prouvé en réel sur le dossier 100195 :

- **Lister les fichiers** : `GET /companies/{id}/dms/files?limit=&cursor=` → **200**.
  Items : `{ id, name, path, parent_folder{id}, url, created_at, updated_at }` —
  `path` = arborescence GED (ex. `/Dossier annuel/Exercice 2021/FEC`), `url` = présignée
  ActiveStorage (même canal que les pièces, à consommer immédiatement).
  Filtre `filter=[{"field":"parent_folder_id","operator":"eq","value":"..."}]` disponible.
- **Lister les dossiers** : `GET /companies/{id}/dms/folders` → **200** (arborescence complète,
  chaque dossier référence l'URL de listing filtré de ses fichiers).
- **Télécharger le binaire** : ✅ prouvé (GET sans Authorization sur l'`url` → 200, contenu intact).
- **Changelog GED** : `GET /companies/{id}/changelogs/dms_files` (Firm v1, curseur + `start_date`
  RFC3339, **même mur des 28 jours**, doc `firm-pennylane.readme.io`) → **403 avec le token de
  test actuel** (« requires scope dms_files:readonly ») alors que le listing passe — le scope du
  token couvre `dms/files` mais pas son changelog. → ajouter explicitement `dms_files:readonly`
  à la demande de token de prod (P2). En attendant, l'incrémental GED = re-balayage complet du
  listing (dédup par `id` + `updated_at`), volumétrie faible.

⚠️ Vigilance opérationnelle découverte au passage : le **token expire au bout de 6 mois**
(celui de test : 08/07/2026 → 08/01/2027). Prévoir le renouvellement + une alerte avant échéance.

---

## Synthèse : le périmètre AVEIA vs ce qui est prouvé

| Élément demandé | Faisable via API REST | Prouvé |
|---|---|---|
| FEC | ✅ export natif | ✅ |
| Justificatifs (factures) | ✅ via `ledger_entries.attachment` | ✅ (13/13) |
| Lien pièce ↔ écriture ↔ FEC | ✅ `piece_number` = `PieceRef` | ✅ |
| **Lettrage facture ↔ règlement** | ✅ `EcritureLet` du FEC | ✅ |
| **Synchro incrémentale (changelog)** | ✅ **Company API v2** `/changelogs/{res}` + `X-Company-Id` | ✅ |
| Paramétrage comptable | ✅ journals/comptes/banques/exercices | ✅ |
| Métadonnées fiscales (régime, TVA, forme jur.) | ❌ (Data Sharing seulement) | — |
| GED pure (docs hors écritures) | ✅ `GET /companies/{id}/dms/files` + `dms/folders` (§9) | ✅ (listing + download ; changelog = scope prod) |

> **Toute la chaîne technique est désormais prouvée** (FEC, justificatifs, jointure, lettrage,
> diff incrémental). Il ne reste **aucune brique technique bloquante** : le POC couvre l'intégralité
> du besoin AVEIA réalisable via l'API. Restent des points **non techniques** (scopes du token de
> prod, S3, contractuel) et un **bonus** (GED pure, métadonnées fiscales).
