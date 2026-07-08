# Architecture cible

## Concept

> **Un agent de sauvegarde PennyLane auto-hébergé.** On l'installe (VPS Windows ou Linux),
> on lui donne les **accès API** (un token par cabinet) + une **destination S3 immuable**,
> il sauvegarde **chaque nuit**, seul : FEC, justificatifs, paramétrage comptable — en continu,
> reprenable et vérifiable. Modèle « set & forget ».

## Principe directeur : mono-tenant, instancié

- On code une app **mono-client**, **entièrement pilotée par configuration** (rien en dur).
- **« 1 instance = 1 client ».** Reproduire pour un autre client = **déployer une nouvelle instance**
  avec une nouvelle config. **Pas de code multi-tenant.**
- « Mutualisé vs dédié » devient un **choix de déploiement réversible**, pas d'architecture :
  - démarrage / petits clients → une instance peut porter plusieurs clients (config multi-clients) ;
  - gros client / exigence RGPD → une instance dédiée (même binaire).
- Le rate limit étant **par token** (pas par IP), un seul VPS peut piloter beaucoup de tokens sans
  bridage (cf. `03-poc-resultats.md` §4). L'IP n'est pas un goulot.

**Pour AVEIA (premier client) : une instance, une config, un S3.** On ne construit pas la flotte
tout de suite (YAGNI).

## Composants

```
┌─────────────────────── VPS (Win/Linux, Docker) ───────────────────────┐
│                                                                        │
│   ┌──────────┐   cron nuit    ┌───────────────┐   stream    ┌───────┐  │
│   │  UI web  │──configure────▶│  Worker de     │───────────▶│  S3   │  │
│   │  locale  │  tokens + S3   │  sauvegarde    │  (pas de    │ WORM  │  │
│   └──────────┘                │  (backfill +   │   disque)   └───────┘  │
│                               │   diff)        │                       │
│                               └──────┬─────────┘                       │
│                                      │ état / index                    │
│                                 ┌────▼─────┐  miroir régulier ──▶ S3   │
│                                 │  SQLite  │                           │
│                                 └──────────┘                           │
└────────────────────────────────────────────────────────────────────────┘
                    │ lecture seule (Bearer, 1 token/cabinet)
                    ▼
              API REST PennyLane (Firm)
```

## Flux de données

1. **Backfill initial** (reprenable) : pour chaque cabinet (token) → chaque dossier :
   - export **FEC** par exercice (`fiscal_years` → `exports/fecs`),
   - **écritures + justificatifs** via `ledger_entries` (télécharger `attachment.url`),
   - **paramétrage** (`journals`, `ledger_accounts`, `bank_accounts`).
   - Checkpoint par dossier/curseur dans SQLite → reprise « jusqu'à tout rattraper ».
2. **Diff quotidien** via les **changelogs** (`insert`/`update`/`delete`).
   ⚠️ **Rétention 4 semaines** → le job changelog doit tourner **dès J1**, en parallèle du backfill,
   sinon trous. (À tester en réel — cf. `06`.)
3. **FEC** : pas de changelog → **régénérer** l'exercice courant périodiquement (mensuel + après clôture).
4. **Suppressions** : `operation: delete` du changelog → sur S3 immuable, on pose un **tombstone**
   (marqueur « supprimé le… »), on **garde** le fichier (c'est l'intérêt de la sauvegarde).

## Stockage

- **S3 immuable** : **Object Lock (WORM) + versioning**, en **Europe** (OVH / Scaleway / AWS Paris).
- **Idéalement au nom du client** (données chez lui, Keltech opère le flux) → argument souveraineté.
- Arborescence : `{cabinet}/{dossier}/{exercice}/fec_*.txt` et `.../justificatifs/{PieceRef}__...pdf`.
- **Ne pas stocker les fichiers sur le VPS** : streamer PennyLane → S3. Le VPS ne garde que
  l'état en base + logs → VPS **jetable** (l'état vit dans PostgreSQL, lui-même sauvegardé).
- Variante **NAS** (chez le cabinet) possible : retire le coût S3 récurrent, ajoute un matériel
  one-shot ; WORM plus difficile à garantir qu'avec Object Lock.

## État & index (PostgreSQL)

> **Décision (08/07/2026)** : la persistance passe de SQLite à **PostgreSQL via EF Core**.
> Raison : robustesse en concurrence/volume (backfill + changelog + UI Blazor sur le même état),
> et un provider EF Core reste changeable. **Contrepartie assumée** : chaque instance porte un
> serveur Postgres à héberger/sauvegarder → le VPS n'est plus « jetable » au sens strict, mais
> **la source de vérité reste S3** (Postgres = cache de travail reconstructible par re-scan/manifest).

- Checkpoints/curseurs de reprise, dernier `processed_at` des changelogs, déduplication.
- **Index des liens** : `PieceRef → fichier PDF`, avec `sha256` (intégrité) + métadonnées
  (`invoice_number`, `ecriture_num`, date, journal, tiers, montant).
- **Miroir régulier d'un manifest sur S3** → un état perdu se reconstruit depuis S3.
  **Source de vérité = S3**, Postgres est un cache de travail.
- Accès EF Core **provider-agnostique** : basculer SQLite ↔ Npgsql ne doit pas toucher la logique métier.

## Sécurité (non négociable)

- **Secrets chiffrés au repos** (tokens PennyLane + credentials S3) — jamais en clair.
- UI de config **non exposée publiquement** (VPN / localhost / IP allowlist + HTTPS).
- Cloisonnement strict entre tenants si une instance en porte plusieurs.
- Limiteur de débit **par token** (25 req/5 s), backoff sur `retry-after`.

## Supervision

- Rapport par run (OK/KO, nb pièces, volume). Alertes : échec N nuits, **trou changelog > 4 sem**.
- Multi-clients (plus tard) : chaque instance envoie un **heartbeat** à un point central.

## Stack pressentie

- **.NET 10** (cross-platform Win/Linux, self-contained, Worker Service → Windows Service / systemd,
  **PostgreSQL via EF Core**, **AWSSDK.S3** avec endpoint custom pour OVH/Scaleway). Cohérent avec
  les compétences de l'équipe. **UI Blazor Server** pour la config (ajout client → cabinets/tokens → S3).
- Packaging **Docker** versionné dès la V1 → « reproduire » = redéployer, et MAJ centralisée
  (indispensable vu les **breaking changes API PennyLane de juillet 2026**).
- Alternative envisagée : Go (binaire unique) — écartée pour rester sur .NET.
