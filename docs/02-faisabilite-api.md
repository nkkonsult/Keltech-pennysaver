# Étude de faisabilité — Sauvegarde externe des données PennyLane via API

**Client :** cabinet AVEIA · **Contexte :** suite de l'échange téléphonique avec Julien Gentile du 03/07/2026
**Objet :** sauvegarde externe **descendante** (lecture seule) des données PennyLane vers infra locale (NAS) ou stockage immuable S3
**Périmètre visé :** fichiers **FEC** + **justificatifs / pièces** · **~4000 dossiers** · premier tirage de masse puis **synchro différentielle** quotidienne + surveillance
**Sources :** documentation officielle PennyLane (`pennylane.readme.io`, `firm-pennylane.readme.io`, `help.pennylane.com`, `data-sharing.pennylane.com`, CGU API, status page). Statuts au niveau documentaire ; les points « à tester » exigent un POC sur compte sandbox.

---

## 1. Verdict global

**Le projet est faisable, mais l'architecture n'est pas « tout API ».** PennyLane sépare nettement deux mondes :

- **La donnée structurée** (écritures, FEC, balances, grand livre, factures, tiers) → **largement exposée**, et PennyLane recommande **son produit « Data Sharing » (entrepôt SQL)** pour l'extraction de masse.
- **Les fichiers/justificatifs (PDF)** → récupérables **via l'API** (pas via Data Sharing), mais soumis à un **rate limit bas (~4–5 req/s)** et avec un **périmètre à confirmer par test** (les PDF de factures sont exposés ; les justificatifs attachés aux transactions bancaires et les notes de frais ne le sont apparemment pas).

Trois points durs à lever **avant tout chiffrage ferme** : (1) le **périmètre réel de téléchargement des pièces**, (2) le **volume/débit** sur 4000 dossiers, (3) le **cadrage contractuel** (les CGU API restreignent la copie de données et n'offrent aucun SLA).

---

## 2. Tableau de synthèse

Légende : ✅ confirmé faisable · 🟡 faisable, réserve à tester · 🔴 point dur / angle mort · ⚫ hors périmètre API

| # | Point de faisabilité | Statut | En un mot |
|---|---|---|---|
| 1 | Authentification (Bearer / OAuth2) | ✅ | Token Bearer ou OAuth2 |
| 2 | Un seul jeu de credentials pour les 4000 dossiers | ✅ | **Firm API** = 1 token / cabinet |
| 3 | Scopes lecture seule | ✅ | `*:readonly`, `exports:fec`, `dms_files:readonly` |
| 4 | Lister les 4000 dossiers | ✅ | `GET firm/v1/companies` (max 1000/page) |
| 5 | Export FEC par société & exercice | ✅ | `POST .../exports/fecs`, async, `file_url` 30 min |
| 6 | Écritures / grand livre (reconstitution) | ✅ | `ledger_entry_lines` (préférer le FEC natif) |
| 7 | Télécharger les PDF de **factures** | 🟡 | `public_file_url` (30 min) — à confirmer en test |
| 8 | Télécharger la **GED / pièces hors factures** | 🟡 | Firm `dms_files:readonly` — périmètre à confirmer |
| 9 | Justificatifs des **transactions bancaires** | 🔴 | Aucun champ fichier sur `transactions` |
| 10 | **Notes de frais / relevés bancaires PDF** | 🔴 | Pas d'endpoint dédié trouvé |
| 11 | Rate limits | 🔴 | ~5 req/s (Entreprise) · ~4 req/s (Cabinet) |
| 12 | Pagination | ✅ | Curseur (`cursor`/`limit`, `has_more`) |
| 13 | Synchro différentielle | 🟡 | **Changelogs** insert/update/delete, **rétention 4 sem.** |
| 14 | Webhooks | 🔴 | Beta, quasi vides (`dms_file.created`) |
| 15 | Détection des suppressions | ✅ | Changelog `operation: "delete"` |
| 16 | Data Sharing (masse, données structurées) | 🟡 | SQL, cabinet global, **sans PDF**, plan/tarif à obtenir |
| 17 | Déclarations TVA / immobilisations | ⚫ | Absentes de l'API REST (TVA existe en Data Sharing) |
| 18 | CGU / droit d'extraction massive | 🔴 | Clause anti-copie, « intended use » à faire valider |
| 19 | SLA / disponibilité | 🔴 | **Aucun SLA**, « AS IS », resp. plafonnée 50 € |
| 20 | Versioning / dépréciation | 🟡 | v2 stable, **breaking changes 2026** (cleanup 01/07/2026) |
| 21 | Codes d'erreur / monitoring | ✅ | Codes documentés, rejeu 429/500/503 |

---

## 3. Détail par thème

### 3.1 Authentification & accès cabinet ✅
- **Deux API** : *Company API* (un dossier) et **Firm API / API Cabinet** (portefeuille multi-dossiers) — c'est la **Firm API** qui correspond au besoin.
- **Un token = un cabinet** : *« A token can only be linked to one firm »* ; un cabinet peut avoir plusieurs tokens avec des scopes différents. → **un seul jeu de credentials couvre les 4000 dossiers**, on itère par `company_id`.
- **Mécanismes** :
  - **Clé API (Bearer)** générée dans *Réglages cabinet > Firm Tokens*, durée choisie à la création (**1 / 6 / 12 mois ou illimitée**), pas de refresh (on régénère).
  - **OAuth 2.0** : access token **24 h**, refresh token **90 j** avec **rotation** (invalidé à chaque usage). **Non self-service** : nécessite une **validation par l'équipe Partenariats** de PennyLane (Client ID/Secret délivrés après approbation).
- **Recommandation** : si la sauvegarde est un **outil interne au cabinet** (pas une app distribuée), la voie **Firm Token en scopes `:readonly`** évite tout le circuit OAuth/homologation partenaire.
- **À tester** : mécanisme exact de sélection d'un dossier (`company_id` dans le path, confirmé côté endpoints Firm) ; qu'un token `exports:fec` seul n'autorise aucune écriture.

### 3.2 Lister les dossiers ✅
- `GET /api/external/firm/v1/companies` (base `https://app.pennylane.com`), scope `companies:readonly`.
- Pagination `page`/`per_page` (**1 à 1000**, défaut 20) → **~4 requêtes** pour 4000 dossiers.
- Champs par société : **`id`** (identifiant stable), `name`, `siren`, `activity_code` (NAF), `client_code`, `external_id`, adresse…
- ⚠️ Ne pas confondre avec `GET v2/customers` (= clients facturés d'**une** entreprise, pas les dossiers du cabinet).

### 3.3 Export FEC ✅ (cœur de la sauvegarde comptable)
- `POST /api/external/firm/v1/companies/{company_id}/exports/fecs`, scope `exports:fec`.
- **Asynchrone** : le POST renvoie un objet avec `id` + `status`, puis on **poll** `GET .../exports/fecs/{id}` jusqu'à l'état terminal, qui expose **`file_url`** (**expire après 30 min** → télécharger dans la foulée).
- **Ciblage période** via `period_start` / `period_end` (dates). Pour un exercice précis : récupérer ses bornes via `GET .../fiscal_years` (scope `fiscal_years:readonly`) puis passer les dates.
- Le FEC natif est **préférable** à une reconstitution depuis `ledger_entry_lines` : il garantit la conformité légale (colonnes réglementaires, dont date de validation).
- **À tester** : libellés exacts des états `status` (doc divergente `pending/ready/error` vs `pending/done/error`) ; format/MIME du fichier FEC.

### 3.4 Écritures comptables ✅ (complément)
- `ledger_entry_lines` (Firm) le plus granulaire : `debit`, `credit`, `label`, `date`, `ledger_account`, `journal`, lettrage, `created_at`/`updated_at`. Filtres `date`, `journal_id`, `ledger_account_id`.
- ⚠️ Certaines colonnes FEC (n° de pièce/`PieceRef`, tiers, devise, date de validation) **non visibles** dans la doc extraite → **à confirmer**, et raison de plus de privilégier l'export FEC natif.

### 3.5 Justificatifs / pièces / GED 🟡🔴 (le sujet le plus nuancé — voir §4)
- **PDF de factures** (achat & vente) : champ **`public_file_url`** (URL signée, **30 min**) + `filename`. **Pièces jointes** (appendices) de factures/documents commerciaux/devis : champ **`url`**. → le téléchargement des **pièces liées aux factures** est **documenté et faisable**.
- **GED / DMS globale** : la Firm API expose un scope **`dms_files:readonly`** = *« List Company's DMS Files »* et il existe un webhook `dms_file.created` → **un accès GED existe côté Firm**, mais son périmètre exact (types de fichiers, téléchargement du binaire) est **à confirmer en test**.
- **Angles morts probables** (voir §4) : justificatifs attachés aux **transactions bancaires** (le schéma `transactions` n'a **aucun champ fichier**, seulement `attachment_required`), **notes de frais**, **relevés bancaires PDF**.
- **Métadonnées riches** sur les factures : `id`, `invoice_number`, `date`, `amount`, `currency`, statuts, **`ledger_entry`** (rattachement à l'écriture), `supplier`/`customer`. Sur les appendices : plus léger (`id`, `url`, `filename`, dates).
- **Flux en 2 temps** obligatoire : lire l'objet pour obtenir l'URL, puis télécharger le binaire **dans les 30 min** (pas d'endpoint `/download` renvoyant directement les octets).

### 3.6 Volumétrie, rate limits, pagination 🔴 (risque central)
- **Rate limit** appliqué **au niveau du token** : Company API v2 = **25 req / 5 s (~5 req/s)** ; Firm API = **~4 req/s** (aide FR ; la page de réf. Firm évoque « retry in 60s »). Dépassement = **HTTP 429** + headers `retry-after`, `ratelimit-limit/remaining/reset` (ces trois présents aussi hors 429 → monitoring proactif).
- **Pas de quota horaire/journalier** documenté (seule la fenêtre de quelques secondes).
- **Pagination par curseur** : `cursor` + `limit`, réponse `items`/`has_more`/`next_cursor`. Max par page : **100** (factures), **1000** (changelogs, companies). ⚠️ Il faut **re-transmettre `filter` et `sort` à chaque page** avec le curseur ; curseurs temporaires (ne pas stocker).
- **Upload** de fichiers : jusqu'à **100 Mo**, PDF (concerne l'import, pas notre cas). **Timeouts/taille de download : non documentés.**
- **Conséquence dimensionnante** : tirer 4000 dossiers × N pièces **par la seule API** à ~4 req/s est **lent** et pousse au 429 → parallélisation prudente + backoff sur `retry-after`, fenêtre nocturne, et **Data Sharing pour la donnée structurée** (voir §5).

### 3.7 Synchro différentielle 🟡 (mécanisme officiel dédié, avec une contrainte forte)
- **Endpoints changelog** : `GET /api/external/v2/changelogs/{resource}` pour **7 ressources** (customer_invoices, supplier_invoices, customers, suppliers, products, ledger_entry_lines, transactions). Champ **`operation`** = `insert` / `update` / **`delete`**, ordre chronologique (oldest first), pagination curseur, checkpoint sur `processed_at`.
- ⚠️ **Rétention 4 semaines uniquement** : impossible de demander plus ancien → **backfill initial complet** (endpoints list) puis **delta quotidien** ; si le job ne tourne pas pendant >4 semaines = **trous**. Prévoir alerte + reprise.
- **Pas de filtre `updated_at`** sur les listes standards (et il est **retiré des endpoints ledger en 2026**) → la synchro incrémentale **doit** passer par les changelogs, pas par un polling timestamp.
- **Webhooks** : **Beta**, couverture quasi nulle (`dms_file.created`) → PennyLane recommande elle-même de se rabattre sur les changelogs.
- **Suppressions** : détectées via `operation: "delete"` (pas de `deleted_at` sur l'API REST).
- ⚠️ Migration 2026 : le **format des IDs d'écriture change** (perte du suffixe à 3 chiffres) → à intégrer dans la clé de déduplication.

### 3.8 Complétude, contractuel, exploitation
**Exposé par l'API v2** : factures clients/fournisseurs, avoirs, devis, bons de commande ; écritures + lignes (lettrage), plan comptable, journaux, **balance**, **export Grand Livre** (+ analytique), **FEC** ; clients, fournisseurs, contacts, produits, catégories analytiques ; comptes bancaires, transactions, rapprochements, mandats SEPA ; e-invoicing ; années fiscales ; `/me`.

**Contractuel (CGU API — à prendre au sérieux)** :
- **Extraction massive RESTREINTE** : interdiction de *« capture data, create databases, or make any other copies of the data… except to the extent necessary to implement an intended use scenario »*. Une sauvegarde systématique de 4000 dossiers est en **zone grise** → **à faire qualifier explicitement « intended use scenario » par PennyLane / juridique** avant industrialisation.
- **Propriété** des données = **au client** (bon), mais **à la résiliation** : *« you may no longer have access to any content… »* → **argument fort en faveur de la sauvegarde externe**.
- **RGPD** confirmé (DPA séparé, Privacy Policy).
- **Aucun SLA** : service *« AS IS / AS AVAILABLE »*, responsabilité **plafonnée à 50 €**, révocation d'intégration *« with or without cause, at any time, with or without notice »*.

**Disponibilité** : status page officielle `status.pennylane.com` (composant « API »), **sans % d'uptime affiché** ; un tiers (StatusGator) recense 56+ incidents depuis mai 2025.

**Calendrier / dépréciation** : **v2** est la version stable ; **breaking changes 2026** en 3 phases (Preview 14/01→07/04, Sunset 08/04→30/06, **Cleanup dès le 01/07/2026**, opt-in via header `X-Use-2026-API-Changes`). Changements : refonte des scopes (`ledger` → `journals`/`ledger_accounts`/`ledger_entries`/`file_attachments`), pagination **offset→cursor**, format des IDs, retrait du filtre/tri `updated_at`. → **Construire directement sur v2 avec le comportement 2026.**

**Monitoring — codes d'erreur** : rejeu **uniquement 429 / 500 / 503** (backoff, `retry-after`) ; 4xx (400/401/403/404/409/422) = ne pas rejouer. ⚠️ **Pas d'idempotency** sur les créations → dédup côté sauvegarde. Format d'erreur `{ error, message, details }`.

---

## 4. Point chaud à trancher : téléchargement des pièces

Les recherches se recoupent ainsi (réconciliation des sources) :

| Type de pièce | Récupérable ? | Voie |
|---|---|---|
| PDF de facture d'achat / de vente | ✅ oui (à confirmer test) | champ `public_file_url` (30 min) |
| Pièces jointes de factures / devis / doc. commerciaux | ✅ oui | champ `url` des `appendices` |
| Fichiers GED / DMS déposés (hors factures) | 🟡 probable | Firm `dms_files:readonly` (*List DMS Files*) + webhook `dms_file.created` |
| Justificatif attaché à une transaction bancaire | 🔴 non trouvé | schéma `transactions` sans champ fichier |
| Notes de frais / reçus | 🔴 non trouvé | aucun endpoint dédié |
| Relevés bancaires (PDF) | 🔴 non trouvé | aucun endpoint |

➡️ **Conclusion** : le téléchargement des pièces **liées aux factures** est solide ; la **GED globale via Firm** est très probable mais à valider ; les **justificatifs hors factures** (transactions, notes de frais) sont un **angle mort** qui, s'il est confirmé, laisse **une partie de la sauvegarde « justificatifs » hors couverture API**. À noter : **Data Sharing ne comble pas ce trou** (données structurées uniquement, aucun PDF).

---

## 5. Deux architectures possibles

**Option A — Tout API (Firm API)**
- FEC (async) + factures + GED via un token cabinet `:readonly`, synchro par changelogs.
- ➕ Un seul canal, pièces incluses. ➖ Rate limit ~4 req/s → tirage de masse lent sur 4000 dossiers ; zone grise CGU sur la copie massive.

**Option B — Hybride (recommandée à instruire)**
- **Donnée structurée** (écritures, FEC-équivalent, balances, tiers, TVA) → **Data Sharing** (entrepôt SQL, accès cabinet global, hors rate limit API).
- **Fichiers/PDF** (factures + GED) → **API Firm** (seul canal qui fournit les binaires).
- ➕ Débit de masse résolu pour la donnée ; ➖ nécessite un **plan Data Sharing spécifique** (activation + **tarif à obtenir**, non public), et le FEC **légal** reste à tirer via l'export FEC natif de l'API (Data Sharing fournit un `general_ledger` proche mais pas le fichier FEC réglementaire).

> Le choix A vs B dépend surtout du **volume réel de pièces PDF** et du **tarif Data Sharing** — deux inconnues à lever au POC.

---

## 6. Plan de POC sandbox (à faire avant chiffrage ferme)

Priorité aux points 🔴/🟡 :
1. **Obtenir une sandbox Firm** (contact équipe Partenariats / support) et un token `:readonly`.
2. **Téléchargement de pièces** : sur un dossier test, vérifier que `public_file_url` (factures) **renvoie bien le binaire**, tester `dms_files` (GED), et **constater ce qui manque** (transactions, notes de frais). ← *le plus structurant.*
3. **Export FEC** : lancer un `POST .../exports/fecs`, poller, télécharger, **ouvrir le fichier** → valider format/conformité et libellés `status`.
4. **Débit réel** : mesurer le rate limit Firm effectif (4 vs 5 req/s), le comportement 429/`retry-after`, et **extrapoler le temps de tirage** pour 4000 dossiers.
5. **Changelogs** : valider `operation`, `processed_at`, la **fenêtre 4 semaines** et la pagination curseur sur 1–2 ressources.
6. **Data Sharing** : demander à PennyLane **activation, plan requis, tarif, fréquence de rafraîchissement**.

## 7. Questions à poser directement à PennyLane
- **Validation d'usage** : une sauvegarde externe systématique de 4000 dossiers est-elle qualifiée « intended use scenario » au regard des CGU API ? (écrit)
- **Data Sharing** : éligibilité, plan, **tarif**, latence de rafraîchissement.
- **GED via Firm** : périmètre exact des `dms_files` et modalité de téléchargement du binaire.
- **Justificatifs hors factures** (transactions, notes de frais) : existe-t-il un moyen officiel de les récupérer ?
- **Partenariat / homologation** OAuth : délais et conditions (si app non purement interne).

---

## 8. Risques à porter au chiffrage
- 🔴 **Angle mort justificatifs hors factures** — peut laisser une partie du besoin « pièces » non couverte.
- 🔴 **Débit API** — le tirage de masse initial sur 4000 dossiers peut être long ; dimensionner la fenêtre nocturne.
- 🔴 **Contractuel** — clause anti-copie + plafond 50 € + révocation sans préavis : sécuriser un accord écrit.
- 🟡 **Rétention changelog 4 semaines** — impose une supervision robuste (pas de trou > 4 sem.).
- 🟡 **Breaking changes 2026** (cleanup 01/07/2026) — construire d'emblée sur v2 « 2026 ».
- 🟡 **Tarif Data Sharing inconnu** — conditionne l'option hybride.

---

## Annexe — Sources principales
- Aperçu & APIs : `pennylane.readme.io/docs/what-apis-are-available`, `/docs/getting-started`, `help.pennylane.com/fr/articles/18770`
- Auth : `/docs/oauth-20-walkthrough`, `/docs/generating-my-api-token`, `/docs/firm-api`, `/docs/v2-scopes`, `firm-pennylane.readme.io/reference/scopes`
- Dossiers & FEC : `firm-pennylane.readme.io/reference/companies-1`, `/reference/postfecexport-1`, `/reference/getfecexport-1`, `/reference/company-fiscal-years`, `/reference/getledgerentrylines`
- Justificatifs : `pennylane.readme.io/reference/getsupplierinvoice(s).md`, `/reference/getcustomerinvoice(s).md`, `/reference/getcustomerinvoiceappendices.md`, `/reference/gettransaction.md`, `/reference/postfileattachments.md`, `/llms.txt`
- Volumétrie : `/docs/rate-limiting-1`, `firm-pennylane.readme.io/reference/rate-limiting`, `/docs/using-cursor-based-pagination`, `/docs/should-i-use-data-sharing-or-the-api-1`
- Synchro : `/docs/tracking-data-changes-with-pennylane-api`, `/docs/webhooks`, `/docs/2026-api-changes-guide`
- Contractuel & exploitation : `/page/api-contract-terms`, `/docs/error-handling-status-codes`, `status.pennylane.com`, `/changelog`
- Data Sharing : `data-sharing.pennylane.com/docs/en/getting_started.html`, `/docs/en/pennylane/models/general_ledger.html`

> ⚠️ Les pages `/reference/*` de ReadMe sont rendues en JavaScript : les schémas de champs et libellés exacts sont **fiables au niveau documentaire mais à revalider par un appel API réel** (sandbox) avant chiffrage définitif.
