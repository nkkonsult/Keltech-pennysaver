# Keltech PennySaver

**Sauvegarde externe automatisée des données comptables PennyLane vers un stockage immuable**, pour cabinets d'expertise comptable.

Un agent auto-hébergé : on lui donne les **accès API PennyLane** (un token par cabinet) et une **destination S3 immuable**, il sauvegarde chaque nuit — FEC, justificatifs, paramétrage comptable — de façon continue, reprenable et vérifiable.

> Produit porté par **Keltech / AFID**. Premier client cible : cabinet **AVEIA** (interlocuteur : Julien Gentile).

---

## Le besoin

Le cabinet a migré sa production vers PennyLane et veut une **sauvegarde externe descendante** (lecture seule) de ses données, pour se prémunir d'une indisponibilité ou d'une perte d'accès (les données restent la propriété du cabinet, mais à la résiliation PennyLane coupe l'accès). L'historique d'avant-migration reste sur l'ancien système (DIA, conservé 10 ans) — **hors périmètre**.

**Périmètre (défini par Samuel LASRY) :**
- **FEC** (fichier des écritures comptables, format légal) ✅
- **Justificatifs** associés aux écritures (factures clients / fournisseurs) ✅
- **Documents GED** (option) — partiellement
- **Paramètres entreprise** (si possible) — partiellement

Volumétrie : **~4000 dossiers** (le « groupe »).

---

## État du projet (au 08/07/2026)

| Sujet | État |
|---|---|
| Faisabilité API REST PennyLane | ✅ **Validée par un POC réel** (voir `docs/03`) |
| Chaîne FEC → download → dépôt | ✅ prouvée bout-en-bout |
| Justificatifs (PDF) | ✅ prouvée (via `ledger_entries.attachment`) |
| Lien justificatif ↔ FEC | ✅ prouvé (`piece_number` == `PieceRef`) |
| Rate limit | ✅ mesuré : **par token**, 25 req/5s |
| Data Sharing (Redshift) | ❌ **Abandonné** — scans en timeout côté PennyLane |
| Changelogs (diff incrémental) | ✅ prouvé — Company API v2, rétention 28 j pile |
| Architecture cible | ✅ décidée (voir `docs/04`) |
| Chiffrage | ✅ fait (voir `docs/05`) |
| Développement de l'app | ✅ **V1 fonctionnelle** (voir `docs/08-v1-resultats.md`) |

---

## Structure du repo

```
docs/
  01-contexte-besoin.md      Le besoin, les acteurs, le périmètre
  02-faisabilite-api.md      Étude de faisabilité API PennyLane (recherche doc)
  03-poc-resultats.md        ★ Résultats du POC réel (ce qui marche, prouvé)
  04-architecture.md         Architecture cible décidée
  05-devis.md                Chiffrage (TJM 550 €)
  06-decisions-suite.md      Décisions actées, points ouverts, prochaines étapes
  07-brief-v1-fable.md       Cahier des charges du run autonome V1
  07b-plan-v1.md             Plan d'exécution V1 (structure, schéma, contrats)
  08-v1-resultats.md         ★ Résultats V1 : ce qui tourne (preuves), ce qui reste
src/                         Solution .NET 10 (Core, PennyLane, Storage.S3, Data, Worker, Web)
tests/                       Tests unitaires par composant + Pennysaver.IntegrationTests (réel)
poc/
  *.py                       Scripts du POC (API REST) — reproductibles
  sample_output/             Preuves : 1 FEC + 13 justificatifs PDF réels
  _datasharing_ko/           Scripts Data Sharing (abandonné, gardés pour trace)
docker-compose.yml           App Blazor + PostgreSQL + MinIO (Object Lock)
.env.example                 Template des variables d'environnement
```

---

## V1 — lancer l'application

Prérequis : Docker (+ Compose v2) ; .NET SDK 10 pour développer/tester.

```powershell
# 1. Copier .env.example en .env, renseigner PL_TOKEN et générer la clé maître :
#    PENNYSAVER_MASTER_KEY = openssl rand -base64 32

# 2. Tout monter (app + PostgreSQL + MinIO avec Object Lock)
docker compose up -d --build

# 3. UI : http://localhost:8080  (Monitoring sur /, Configuration sur /config)
#    MinIO console : http://localhost:9011 (minioadmin/minioadmin — test uniquement)
```

Dans l'UI : créer un **client** → ajouter un **cabinet** (avec son token PennyLane) → ajouter les
**dossiers** (ou « Importer depuis PennyLane ») → configurer le **S3** du client → **Backfill**.
Le planificateur relance chaque nuit (02:00) : passe changelog + rattrapage backfill.

> Endpoint S3 depuis le conteneur app vers le MinIO du compose : `http://minio:9000`
> (depuis la machine hôte : `http://localhost:9010`).

### Tests

```powershell
dotnet test                       # tout : 108 tests unitaires + test d'intégration réel*
docker compose up -d postgres minio   # prérequis du test d'intégration réel
```

\* Le test d'intégration réel (`tests/Pennysaver.IntegrationTests`) exige `PL_TOKEN` dans `.env`
et Postgres (5433) + MinIO (9010) démarrés — sinon il se **skippe** proprement. Il exécute un
**vrai backfill** du dossier de test 100195 (exercice 2023) : FEC + 13 PDF dans MinIO,
`PieceIndex` peuplé (sha256), Object Lock COMPLIANCE vérifié, puis une double passe changelog v2
avec persistance du curseur.

---

## Démarrage rapide (rejouer le POC)

Prérequis : Python 3 + `pip install pg8000` (uniquement pour les scripts Data Sharing archivés ; les scripts API REST n'utilisent que la stdlib).

```powershell
# 1. Renseigner le token dans .env (copié depuis .env.example)
$env:PL_TOKEN = '<firm_api_token>'

# 2. Rejouer la chaîne FEC + justificatifs sur le dossier de test 100195
python poc/pl_poc_fec.py        # export FEC -> download -> dépôt
python poc/pl_poc_pieces2.py    # justificatifs via ledger_entries
python poc/pl_link.py           # lien justif <-> écriture <-> FEC
python poc/pl_ratelimit.py      # test du rate limit
```

Les fichiers récupérés atterrissent dans `poc/nas_poc/` (NAS simulé, gitignoré).

---

## Décisions structurantes (résumé)

- **API REST uniquement** (Data Sharing abandonné).
- **App mono-tenant configurable**, packagée Docker, **instanciée par client** (« 1 instance = 1 client »). Le multi-client est un choix de *déploiement*, pas de code.
- **Stockage S3 immuable** (Object Lock/WORM), en Europe, idéalement au nom du client. Variante NAS possible.
- **État & index dans PostgreSQL via EF Core** (checkpoints, dédup, `PieceRef → fichier → sha256`), provider-agnostique (SQLite possible) ; manifest mirroré sur S3 — **la source de vérité reste S3**.
- **Cron nocturne** : backfill initial reprenable, puis **diff quotidien via changelogs** (rétention 4 semaines).
- Stack pressentie : **.NET 10** (cross-platform Win/Linux).

Détails et justifications dans `docs/`.
