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
| Architecture cible | ✅ décidée (voir `docs/04`) |
| Chiffrage | ✅ fait (voir `docs/05`) |
| Développement de l'app | ⬜ pas commencé |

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
poc/
  *.py                       Scripts du POC (API REST) — reproductibles
  sample_output/             Preuves : 1 FEC + 13 justificatifs PDF réels
  _datasharing_ko/           Scripts Data Sharing (abandonné, gardés pour trace)
.env.example                 Template des variables d'environnement
```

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
- **État & index dans SQLite** (checkpoints, dédup, `PieceRef → fichier → sha256`), mirroré sur S3 (VPS jetable).
- **Cron nocturne** : backfill initial reprenable, puis **diff quotidien via changelogs** (rétention 4 semaines).
- Stack pressentie : **.NET 10** (cross-platform Win/Linux).

Détails et justifications dans `docs/`.
