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
  **Pas encore vérifié** (les pièces test étaient des ventes non réglées) → à confirmer sur un cas lettré.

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

## Synthèse : le périmètre AVEIA vs ce qui est prouvé

| Élément demandé | Faisable via API REST | Prouvé |
|---|---|---|
| FEC | ✅ export natif | ✅ |
| Justificatifs (factures) | ✅ via `ledger_entries.attachment` | ✅ (13/13) |
| Lien pièce ↔ écriture ↔ FEC | ✅ `piece_number` = `PieceRef` | ✅ |
| Paramétrage comptable | ✅ journals/comptes/banques/exercices | ✅ |
| Métadonnées fiscales (régime, TVA, forme jur.) | ❌ (Data Sharing seulement) | — |
| GED pure (docs hors écritures) | ❓ endpoint à identifier | — |
